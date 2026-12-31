using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Models;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Tools;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;

namespace MCPForUnity.Editor.Services.Transport
{
    /// <summary>
    /// Centralised command execution pipeline shared by all transport implementations.
    /// Guarantees that MCP commands are executed on the Unity main thread while preserving
    /// the legacy response format expected by the server.
    /// </summary>
    [InitializeOnLoad]
    internal static class TransportCommandDispatcher
    {
        private static SynchronizationContext _mainThreadContext;
        private static int _mainThreadId;
        private static int _processingFlag;
        private static readonly CommandExecutionLedger Ledger;

        private sealed class PendingCommand
        {
            public PendingCommand(
                string commandJson,
                TaskCompletionSource<string> completionSource,
                CancellationToken cancellationToken,
                string executionId,
                int attempt)
            {
                CommandJson = commandJson;
                CompletionSource = completionSource;
                CancellationToken = cancellationToken;
                ExecutionId = executionId;
                Attempt = attempt;
                ResponseSource = executionId == null ? completionSource
                    : new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                QueuedAt = DateTime.UtcNow;
            }

            public string CommandJson { get; }
            public TaskCompletionSource<string> CompletionSource { get; }
            public TaskCompletionSource<string> ResponseSource { get; }
            public string ExecutionId { get; }
            public int Attempt { get; }
            public CancellationToken CancellationToken { get; }
            public CancellationTokenRegistration CancellationRegistration { get; set; }
            public bool IsExecuting { get; set; }
            public DateTime QueuedAt { get; }

            public void Dispose()
            {
                CancellationRegistration.Dispose();
            }

            public void TrySetResult(string payload)
            {
                CompletionSource.TrySetResult(payload);
            }

            public void TrySetCanceled()
            {
                CompletionSource.TrySetCanceled(CancellationToken);
            }
        }

        private static readonly Dictionary<string, PendingCommand> Pending = new();
        private static readonly object PendingLock = new();
        private static bool updateHooked;
        private static bool initialised;

        static TransportCommandDispatcher()
        {
            // Ensure this runs on the Unity main thread at editor load.
            _mainThreadContext = SynchronizationContext.Current;
            _mainThreadId = Thread.CurrentThread.ManagedThreadId;
            using (var process = System.Diagnostics.Process.GetCurrentProcess())
            {
                var started = process.StartTime.ToUniversalTime();
                Ledger = new CommandExecutionLedger(new SessionStateJournalStore(),
                    process.Id + ":" + started.Ticks, new DateTimeOffset(started).ToUnixTimeMilliseconds());
            }
            DeleteLegacyJournal();
            // The last main-thread moment of this domain: persist completions recorded off-thread.
            AssemblyReloadEvents.beforeAssemblyReload += () => Ledger.Flush();

            EnsureInitialised();

            // Always keep the update hook installed so commands arriving from background
            // websocket tasks don't depend on a background-thread event subscription.
            if (!updateHooked)
            {
                updateHooked = true;
                EditorApplication.update += ProcessQueue;
            }
        }

        /// <summary>
        /// Schedule a command for execution on the Unity main thread and await its JSON response.
        /// </summary>
        public static Task<string> ExecuteCommandJsonAsync(string commandJson, CancellationToken cancellationToken)
        {
            if (commandJson is null)
            {
                throw new ArgumentNullException(nameof(commandJson));
            }

            EnsureInitialised();

            string executionId = null;
            int attempt = 0;
            if (TryGetExecutionRequest(commandJson, out var type, out var parameters))
            {
                if (type == "execute_code" && parameters.Value<string>("action") == "get_execution_status")
                    return Task.FromResult(GetExecutionStatus(parameters));
                if (cancellationToken.IsCancellationRequested)
                    return Task.FromResult(SerializeError("Request cancelled before admission"));
                var rejection = Ledger.Admit(type, parameters, out executionId, out attempt, EditorExecutionGuard.CompilationPending);
                if (rejection != null) return Task.FromResult(rejection);
            }
            else if (type == "get_editor_state" && EditorExecutionGuard.IsBuildingPlayer)
            {
                // A player build holds the main thread; answer from this thread so callers
                // see a known transition instead of an unresponsive Editor.
                return Task.FromResult(EditorExecutionGuard.BuildingPlayerState());
            }

            var id = Guid.NewGuid().ToString("N");
            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

            var pending = new PendingCommand(commandJson, tcs, cancellationToken, executionId, attempt);

            lock (PendingLock)
            {
                Pending[id] = pending;
            }

            // C# completion remains alive after its caller stops waiting, so the ledger
            // can retain an unknown outcome until the actual handler finishes.
            if (executionId != null) tcs.Task.ContinueWith(task =>
            {
                string response = task.IsCompletedSuccessfully ? task.Result
                    : SerializeError(task.Exception?.GetBaseException().Message ?? "Handler cancelled");
                try
                {
                    response = Ledger.Complete(executionId, attempt, response);
                    pending.ResponseSource.TrySetResult(response);
                }
                catch (Exception ex) { pending.ResponseSource.TrySetResult(SerializeError(ex.Message)); }
                finally { RemovePending(id, pending); }
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            pending.CancellationRegistration = cancellationToken.CanBeCanceled
                ? cancellationToken.Register(() => CancelPending(id, cancellationToken)) : default;
            if (tcs.Task.IsCompleted) pending.Dispose();

            // Proactively wake up the main thread execution loop. This improves responsiveness
            // in scenarios where EditorApplication.update is throttled or temporarily not firing
            // (e.g., Unity unfocused, compiling, or during domain reload transitions).
            RequestMainThreadPump();

            return pending.ResponseSource.Task;
        }

        internal static string GetExecutionStatus(JObject parameters)
        {
            var settleAttempt = parameters?["settle_attempt"];
            var admittedAt = parameters?["admitted_at_unix_ms"];
            return Ledger.Status(parameters?.Value<string>("execution_id"), parameters?.Value<bool?>("settle_unstarted") ?? false,
                settleAttempt == null || settleAttempt.Type == JTokenType.Null ? null : settleAttempt.Value<int>(),
                admittedAt == null || admittedAt.Type == JTokenType.Null ? null : admittedAt.Value<long>());
        }

        private static void DeleteLegacyJournal()
        {
            // Superseded by SessionState; the file journal could not survive Windows sharing
            // violations during reloads. Its entries no longer describe this process.
            string legacy = Path.GetFullPath(Path.Combine(UnityEngine.Application.dataPath, "../Library/MCPForUnity/command-executions.json"));
            foreach (var file in new[] { legacy, legacy + ".pending" })
                try { if (File.Exists(file)) File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        internal static bool TryGetExecutionRequest(string commandJson, out string type, out JObject parameters)
        {
            type = null;
            parameters = null;
            try
            {
                var request = JObject.Parse(commandJson);
                type = request["type"]?.Type == JTokenType.String ? (string)request["type"] : null;
                parameters = request["params"] as JObject ?? new JObject();
                return CommandExecutionLedger.RequiresCodeExecution(type, parameters)
                    || (type == "execute_code" && parameters["action"]?.ToString() == "get_execution_status");
            }
            catch (JsonException) { return false; }
            catch (ArgumentException) { return false; }
        }

        internal static Task<T> RunOnMainThreadAsync<T>(Func<T> func, CancellationToken cancellationToken)
        {
            if (func is null)
            {
                throw new ArgumentNullException(nameof(func));
            }

            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

            var registration = cancellationToken.CanBeCanceled
                ? cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken))
                : default;

            void Invoke()
            {
                try
                {
                    if (tcs.Task.IsCompleted)
                    {
                        return;
                    }

                    var result = func();
                    tcs.TrySetResult(result);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
                finally
                {
                    registration.Dispose();
                }
            }

            // Best-effort nudge: if we're posting from a background thread (e.g., websocket receive),
            // encourage Unity to run a loop iteration so the posted callback can execute even when unfocused.
            try { EditorApplication.QueuePlayerLoopUpdate(); } catch { }

            if (_mainThreadContext != null && Thread.CurrentThread.ManagedThreadId != _mainThreadId)
            {
                _mainThreadContext.Post(_ => Invoke(), null);
                return tcs.Task;
            }

            Invoke();
            return tcs.Task;
        }

        private static void RequestMainThreadPump()
        {
            void Pump()
            {
                try
                {
                    // Hint Unity to run a loop iteration soon.
                    EditorApplication.QueuePlayerLoopUpdate();
                }
                catch
                {
                    // Best-effort only.
                }

                ProcessQueue();
            }

            if (_mainThreadContext != null && Thread.CurrentThread.ManagedThreadId != _mainThreadId)
            {
                _mainThreadContext.Post(_ => Pump(), null);
                return;
            }

            Pump();
        }

        private static void EnsureInitialised()
        {
            if (initialised)
            {
                return;
            }

            CommandRegistry.Initialize();
            initialised = true;
        }

        private static void HookUpdate()
        {
            // Deprecated: we keep the update hook installed permanently (see static ctor).
            if (updateHooked) return;
            updateHooked = true;
            EditorApplication.update += ProcessQueue;
        }

        private static void UnhookUpdateIfIdle()
        {
            // Intentionally no-op: keep update hook installed so background commands always process.
            // This avoids "must focus Unity to re-establish contact" edge cases.
            return;
        }

        private static void ProcessQueue()
        {
            if (Interlocked.Exchange(ref _processingFlag, 1) == 1)
            {
                return;
            }

            try
            {
            if (Ledger.IsDirty) Ledger.Flush();

            List<(string id, PendingCommand pending)> ready;

            lock (PendingLock)
            {
                // Early exit inside lock to prevent per-frame List allocations (GitHub issue #577)
                if (Pending.Count == 0)
                {
                    return;
                }

                ready = new List<(string, PendingCommand)>(Pending.Count);
                foreach (var kvp in Pending)
                {
                    if (kvp.Value.IsExecuting)
                    {
                        continue;
                    }

                    kvp.Value.IsExecuting = true;
                    ready.Add((kvp.Key, kvp.Value));
                }

                if (ready.Count == 0)
                {
                    UnhookUpdateIfIdle();
                    return;
                }
            }

            foreach (var (id, pending) in ready)
            {
                ProcessCommand(id, pending);
            }
            }
            finally
            {
                Interlocked.Exchange(ref _processingFlag, 0);
            }
        }

        private static void ProcessCommand(string id, PendingCommand pending)
        {
            if (pending.CancellationToken.IsCancellationRequested)
            {
                if (pending.ExecutionId == null)
                {
                    RemovePending(id, pending);
                    pending.TrySetCanceled();
                }
                else
                {
                    CancelPending(id, pending.CancellationToken);
                    pending.TrySetResult(SerializeError("Request cancelled before handler start"));
                }
                return;
            }
            if (pending.ExecutionId != null)
            {
                // One readiness check, then yield to Python on a race with busy.
                // No Editor polling or wait loop is introduced.
                var readiness = EditorExecutionGuard.CheckReadiness();
                if (readiness != null)
                {
                    pending.TrySetResult(JsonConvert.SerializeObject(new { status = "success", result = readiness }));
                    return;
                }
            }
            if (pending.ExecutionId != null && !Ledger.Start(pending.ExecutionId, pending.Attempt))
            {
                pending.TrySetResult(Ledger.CancelWait(pending.ExecutionId, pending.Attempt));
                return;
            }

            string commandText = pending.CommandJson?.Trim();
            if (string.IsNullOrEmpty(commandText))
            {
                pending.TrySetResult(SerializeError("Empty command received"));
                RemovePending(id, pending);
                return;
            }

            if (string.Equals(commandText, "ping", StringComparison.OrdinalIgnoreCase))
            {
                var pingResponse = new
                {
                    status = "success",
                    result = new { message = "pong" }
                };
                pending.TrySetResult(JsonConvert.SerializeObject(pingResponse));
                RemovePending(id, pending);
                return;
            }

            if (!IsValidJson(commandText))
            {
                var invalidJsonResponse = new
                {
                    status = "error",
                    error = "Invalid JSON format",
                    receivedText = commandText.Length > 50 ? commandText[..50] + "..." : commandText
                };
                pending.TrySetResult(JsonConvert.SerializeObject(invalidJsonResponse));
                RemovePending(id, pending);
                return;
            }

            try
            {
                var command = JsonConvert.DeserializeObject<Command>(commandText);
                if (command == null)
                {
                    pending.TrySetResult(SerializeError("Command deserialized to null", "Unknown", commandText));
                    RemovePending(id, pending);
                    return;
                }

                if (string.IsNullOrWhiteSpace(command.type))
                {
                    pending.TrySetResult(SerializeError("Command type cannot be empty"));
                    RemovePending(id, pending);
                    return;
                }

                if (string.Equals(command.type, "ping", StringComparison.OrdinalIgnoreCase))
                {
                    var pingResponse = new
                    {
                        status = "success",
                        result = new { message = "pong" }
                    };
                    pending.TrySetResult(JsonConvert.SerializeObject(pingResponse));
                    RemovePending(id, pending);
                    return;
                }

                var parameters = command.@params ?? new JObject();

                // An unknown command is the caller's mistake or a version mismatch (a server or
                // CLI newer than this package), not an Editor fault: answer it without logging
                // an error and a stack trace to the user's console.
                if (!CommandRegistry.HasHandler(command.type))
                {
                    string unknown = $"Unity has no tool or resource named '{command.type}'. If the MCP server " +
                        "or CLI is newer than the MCP for Unity package in this project, update the package.";
                    McpLog.Warn(unknown);
                    pending.TrySetResult(SerializeError(unknown, command.type));
                    RemovePending(id, pending);
                    return;
                }

                // Block execution of disabled resources
                var resourceMeta = MCPServiceLocator.ResourceDiscovery.GetResourceMetadata(command.type);
                if (resourceMeta != null && !MCPServiceLocator.ResourceDiscovery.IsResourceEnabled(command.type))
                {
                    pending.TrySetResult(SerializeError(
                        $"Resource '{command.type}' is disabled in the Unity Editor."));
                    RemovePending(id, pending);
                    return;
                }

                // Block execution of disabled tools
                var toolMeta = MCPServiceLocator.ToolDiscovery.GetToolMetadata(command.type);
                if (toolMeta != null && !MCPServiceLocator.ToolDiscovery.IsToolEnabled(command.type))
                {
                    pending.TrySetResult(SerializeError(
                        $"Tool '{command.type}' is disabled in the Unity Editor."));
                    RemovePending(id, pending);
                    return;
                }

                var logType = resourceMeta != null ? "resource" : toolMeta != null ? "tool" : "unknown";
                var sw = McpLogRecord.IsEnabled ? System.Diagnostics.Stopwatch.StartNew() : null;
                var result = CommandMemoryGuard.Run(
                    () => CommandRegistry.ExecuteCommand(command.type, parameters, pending.CompletionSource),
                    error =>
                    {
                        // The handler still holds the main thread. End only the caller's wait: the
                        // ledger keeps further C# execution blocked until the handler returns.
                        if (pending.ExecutionId != null) Ledger.CancelWait(pending.ExecutionId, pending.Attempt);
                        pending.ResponseSource.TrySetResult(
                            JsonConvert.SerializeObject(new { status = "success", result = error }));
                    });

                if (result == null)
                {
                    // Ordinary async commands retain cleanup on the next Editor frame.
                    var capturedType = command.type;
                    var capturedParams = parameters;
                    var capturedLogType = logType;
                    pending.CompletionSource.Task.ContinueWith(t =>
                    {
                        sw?.Stop();
                        var logStatus = "SUCCESS";
                        string logError = null;
                        if (t.IsFaulted)
                        {
                            logStatus = "ERROR";
                            logError = t.Exception?.InnerException?.Message;
                        }
                        else if (t.IsCompletedSuccessfully && t.Result != null)
                        {
                            try
                            {
                                var resultObj = JObject.Parse(t.Result);
                                if (string.Equals(resultObj.Value<string>("status"), "error", StringComparison.OrdinalIgnoreCase))
                                {
                                    logStatus = "ERROR";
                                    logError = resultObj.Value<string>("error");
                                }
                            }
                            catch { }
                        }
                        McpLogRecord.Log(capturedType, capturedParams, capturedLogType,
                            logStatus, sw?.ElapsedMilliseconds ?? 0, logError);
                        if (pending.ExecutionId == null)
                            EditorApplication.delayCall += () => RemovePending(id, pending);
                    }, TaskScheduler.Default);
                    return;
                }

                sw?.Stop();

                string syncLogStatus = "SUCCESS";
                string syncLogError = null;
                if (result is ErrorResponse errResp)
                {
                    syncLogStatus = "ERROR";
                    syncLogError = errResp.Error;
                }
                McpLogRecord.Log(command.type, parameters, logType, syncLogStatus, sw?.ElapsedMilliseconds ?? 0, syncLogError);

                var response = new { status = "success", result };
                pending.TrySetResult(JsonConvert.SerializeObject(response));
                RemovePending(id, pending);
            }
            catch (Exception ex)
            {
                McpLog.Error($"Error processing command: {ex.Message}\n{ex.StackTrace}");
                pending.TrySetResult(SerializeError(ex.Message, "Unknown (error during processing)", ex.StackTrace));
                RemovePending(id, pending);
            }
        }

        private static void CancelPending(string id, CancellationToken token)
        {
            PendingCommand pending = null;
            lock (PendingLock)
            {
                Pending.TryGetValue(id, out pending);
                if (pending != null && pending.ExecutionId == null)
                {
                    Pending.Remove(id);
                    UnhookUpdateIfIdle();
                }
            }
            if (pending != null && pending.ExecutionId == null)
            {
                pending.TrySetCanceled();
                pending.Dispose();
                return;
            }
            if (pending == null || pending.CompletionSource.Task.IsCompleted || pending.ResponseSource.Task.IsCompleted) return;
            string response = Ledger.CancelWait(pending.ExecutionId, pending.Attempt);
            pending.ResponseSource.TrySetResult(response);
            if (!pending.IsExecuting) pending.TrySetResult(response);
        }

        private static void RemovePending(string id, PendingCommand pending)
        {
            lock (PendingLock)
            {
                Pending.Remove(id);
                UnhookUpdateIfIdle();
            }

            pending.Dispose();
        }

        private static string SerializeError(string message, string commandType = null, string stackTrace = null)
        {
            var errorResponse = new
            {
                status = "error",
                error = message,
                command = commandType ?? "Unknown",
                stackTrace
            };
            return JsonConvert.SerializeObject(errorResponse);
        }

        private static bool IsValidJson(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            text = text.Trim();
            if ((text.StartsWith("{") && text.EndsWith("}")) || (text.StartsWith("[") && text.EndsWith("]")))
            {
                try
                {
                    JToken.Parse(text);
                    return true;
                }
                catch
                {
                    return false;
                }
            }

            return false;
        }
    }
}
