using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using MCPForUnity.Editor.Helpers;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.Compilation;

namespace MCPForUnity.Editor.Services
{
    [InitializeOnLoad]
    internal static class EditorExecutionGuard
    {
        private const string PendingKey = "MCPForUnity.Execution.CompilationPending";
        private const string FailedKey = "MCPForUnity.Execution.CompilationFailed";
        private const string GenerationKey = "MCPForUnity.Execution.CompilationGeneration";
        private const string ErrorsKey = "MCPForUnity.Execution.CompilationErrors";
        private const int MaxReportedErrors = 20;
        // How long a state that Unity normally leaves within a tick must last before it is final.
        private const double StalledSeconds = 5;
        private static readonly int MainThreadId = Thread.CurrentThread.ManagedThreadId;
        private static readonly CodeExecutionGate Gate = new CodeExecutionGate(
            SessionState.GetBool(PendingKey, false), SessionState.GetBool(FailedKey, false),
            SessionState.GetInt(GenerationKey, 0));
        // Capture the generation loaded into this domain before other reload callbacks
        // can request another compilation. That newer request must keep its own gate.
        private static readonly int LoadedGeneration = Gate.Generation;
        private static readonly List<CompilerMessage> _compileErrors = new List<CompilerMessage>();
        private static double? _compilationRequestedAt;
        private static double? _compilationDeferredSince;
        private static int _editorAssembliesCompiled;
        private static bool _changingPlayMode;
        private static volatile bool _buildingPlayer;
        private static long _buildStartedUnixMs;

        internal static bool CompilationPending => Gate.CompilationPending;
        // Readable from transport threads while a player build holds the main thread.
        internal static bool IsBuildingPlayer => _buildingPlayer;
        internal static bool CompilationFailed => Gate.CompilationFailed;
        internal static bool IsChangingPlayMode => _changingPlayMode ||
            EditorApplication.isPlaying != EditorApplication.isPlayingOrWillChangePlaymode;

        static EditorExecutionGuard()
        {
            CompilationPipeline.compilationStarted += _ =>
            {
                _compileErrors.Clear();
                _compilationRequestedAt = null;
                _editorAssembliesCompiled = 0;
                Gate.CompilationStarted();
                SaveCompilationState();
            };
            CompilationPipeline.assemblyCompilationFinished += (path, messages) =>
            {
                _compileErrors.AddRange(messages.Where(m => m.type == CompilerMessageType.Error));
                if (IsEditorAssembly(path)) _editorAssembliesCompiled++;
            };
            CompilationPipeline.compilationFinished += _ =>
            {
                // Only a rebuilt Editor assembly is followed by a domain reload.
                Gate.CompilationFinished(_compileErrors.Count > 0, _editorAssembliesCompiled > 0);
                SessionState.SetString(ErrorsKey, DescribeErrors(_compileErrors).ToString(Formatting.None));
                SaveCompilationState();
            };
            AssemblyReloadEvents.beforeAssemblyReload += () =>
            {
                Gate.CompilationRequested();
                SaveCompilationState();
            };
            AssemblyReloadEvents.afterAssemblyReload += () =>
            {
                // Assemblies are loaded at this notification. Inspector updates can be
                // deferred independently, so they are not part of compilation readiness.
                Gate.ReloadCompleted(LoadedGeneration);
                SaveCompilationState();
            };
            EditorApplication.playModeStateChanged += state =>
                _changingPlayMode = state == PlayModeStateChange.ExitingEditMode
                    || state == PlayModeStateChange.ExitingPlayMode;
            // Post-process callbacks are not a reliable end signal (a failed build skips them);
            // the main thread ticking again with no build running is.
            EditorApplication.update += () =>
            {
                if (_buildingPlayer && !BuildPipeline.isBuildingPlayer) _buildingPlayer = false;
                DetectSilentCompilationFailure();
                DetectDeferredCompilation();
            };
        }

        internal static void PlayerBuildStarted()
        {
            _buildStartedUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _buildingPlayer = true;
        }

        internal static string BuildingPlayerState() => Newtonsoft.Json.JsonConvert.SerializeObject(new
        {
            status = "success",
            result = new
            {
                success = true,
                data = new
                {
                    observed_at_unix_ms = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    build = new { is_building_player = true, started_at_unix_ms = _buildStartedUnixMs },
                    execution = new { is_running = Gate.Active != null }
                }
            }
        });

        // Editor assemblies are written to Library/ScriptAssemblies. Player builds compile into
        // other folders (PlayerScriptAssemblies, Bee artifacts) and never reload the Editor domain.
        internal static bool IsEditorAssembly(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string normalized = path.Replace('\\', '/');
            return normalized.IndexOf("/PlayerScriptAssemblies/", StringComparison.OrdinalIgnoreCase) < 0 &&
                (normalized.StartsWith("Library/ScriptAssemblies/", StringComparison.OrdinalIgnoreCase) ||
                 normalized.IndexOf("/Library/ScriptAssemblies/", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        internal static void RequestScriptCompilation()
        {
            // Mark before queuing: isCompiling may still be false until the next Editor tick.
            bool wasPending = Gate.CompilationPending;
            Gate.CompilationRequested();
            int generation = Gate.Generation;
            SaveCompilationState();
            _compilationRequestedAt = EditorApplication.timeSinceStartup;
            try { CompilationPipeline.RequestScriptCompilation(); }
            catch
            {
                _compilationRequestedAt = null;
                Gate.CompilationRequestFailed(generation, wasPending);
                SaveCompilationState();
                throw;
            }
        }

        // An assembly setup error (asmdef cycle, duplicate assembly name...) fails without compiler
        // messages: Unity logs it and either ends the build with no message (6000.7, cycle added
        // after a successful compilation) or drops the request without raising compilationStarted.
        private static void DetectSilentCompilationFailure()
        {
            // isCompiling is true from the request until Unity picks it up.
            if (EditorApplication.isCompiling || (Gate.CompilationFailed && !Gate.CompilationPending)) return;
            bool dropped = _compilationRequestedAt.HasValue
                && EditorApplication.timeSinceStartup - _compilationRequestedAt.Value > StalledSeconds;
            bool failed = !Gate.CompilationPending && EditorUtility.scriptCompilationFailed;
            if (!dropped && !failed) return;
            _compilationRequestedAt = null;
            Gate.CompilationFailedWithoutErrors();
            SessionState.SetString(ErrorsKey, DescribeErrors(new List<CompilerMessage>()).ToString(Formatting.None));
            SaveCompilationState();
        }

        // "Recompile After Finished Playing" holds a requested compilation until Play Mode ends.
        private static void DetectDeferredCompilation()
        {
            bool deferred = EditorApplication.isPlaying && !IsChangingPlayMode
                && EditorApplication.isCompiling && !EditorStateCache.GetActualIsCompiling();
            if (!deferred) _compilationDeferredSince = null;
            else if (!_compilationDeferredSince.HasValue) _compilationDeferredSince = EditorApplication.timeSinceStartup;
        }

        internal static JObject DescribeErrors(IReadOnlyCollection<CompilerMessage> errors) => new JObject
        {
            ["error_count"] = errors.Count,
            ["errors"] = new JArray(errors.Take(MaxReportedErrors).Select(e => new JObject
            {
                ["file"] = e.file,
                ["line"] = e.line,
                ["column"] = e.column,
                ["message"] = e.message
            }))
        };

        /// <summary>
        /// The failure that keeps C# execution from starting until the caller acts, or null when
        /// execution can start or an ordinary transition will end by itself. Main thread only.
        /// </summary>
        internal static ErrorResponse GetExecutionBlocker()
        {
            if (_compilationDeferredSince.HasValue
                && EditorApplication.timeSinceStartup - _compilationDeferredSince.Value > StalledSeconds)
                return Blocker("compilation_deferred_by_play_mode", new JObject(),
                    "Scripts changed during Play Mode and Unity recompiles them only after Play Mode ends. Nothing was executed.",
                    "Stop Play Mode (manage_editor action=stop), then run the code again.");

            // A probe can run before this tick's update callback.
            DetectSilentCompilationFailure();
            string reason = Gate.ReadinessReason(EditorApplication.isCompiling,
                EditorApplication.isUpdating, IsChangingPlayMode);
            return reason == "compilation_failed"
                ? CompilationFailedBlocker(JObject.Parse(SessionState.GetString(ErrorsKey, "{}")))
                : null;
        }

        internal static ErrorResponse CompilationFailedBlocker(JObject errors)
        {
            const string next = "Fix the errors, call refresh_unity with compile=request, then run the code again.";
            return errors["errors"] is JArray list && list.Count > 0
                ? Blocker("compilation_failed", errors,
                    "Unity's last script compilation failed, so the loaded assemblies are out of date. Nothing was executed.", next)
                : Blocker("compilation_failed", errors,
                    "Unity's last script compilation failed without compiler errors, usually because of an assembly setup "
                    + "error (asmdef or plugin). Nothing was executed.", "Read the error with read_console. " + next);
        }

        private static ErrorResponse Blocker(string error, JObject details, string message, string nextAction)
        {
            details["reason"] = error;
            details["message"] = message;
            details["next_action"] = nextAction;
            details["state"] = "not_started";
            details["execution_started"] = false;
            return new ErrorResponse(error, details);
        }

        private static void SaveCompilationState()
        {
            SessionState.SetBool(PendingKey, Gate.CompilationPending);
            SessionState.SetBool(FailedKey, Gate.CompilationFailed);
            SessionState.SetInt(GenerationKey, Gate.Generation);
        }

        internal static ErrorResponse CheckReadiness()
        {
            if (Thread.CurrentThread.ManagedThreadId != MainThreadId)
                return Busy("not_main_thread");
            var blocker = GetExecutionBlocker();
            if (blocker != null) return blocker;
            string reason = Gate.ReadinessReason(EditorApplication.isCompiling,
                EditorApplication.isUpdating, IsChangingPlayMode);
            return reason == null ? null : Busy(reason);
        }

        internal static bool TryBegin(out CodeExecutionGate.Execution execution, out ErrorResponse error)
        {
            execution = null;
            error = CheckReadiness();
            if (error != null) return false;
            if (Gate.TryBegin(EditorApplication.isCompiling, EditorApplication.isUpdating,
                IsChangingPlayMode, out execution, out string reason)) return true;
            error = Busy(reason);
            return false;
        }

        // Safe on a transport thread; no Unity API calls. Cancellation of a response wait
        // never disposes this lease: only returning from the C# handler does.
        internal static ErrorResponse GetActiveExecutionError()
        {
            var active = Gate.Active;
            return active == null ? null : new ErrorResponse("execution_in_progress", new
            {
                reason = "execution_in_progress",
                execution_id = active.Id,
                started_at_unix_ms = active.StartedUnixMs,
                retry_after_ms = 500,
                execution_stopped = false
            });
        }

        private static ErrorResponse Busy(string reason) => new ErrorResponse("editor_busy", new
        {
            reason,
            retry_after_ms = 500,
            execution_started = false
        });
    }

    internal sealed class PlayerBuildExecutionGuard : UnityEditor.Build.IPreprocessBuildWithReport
    {
        public int callbackOrder => int.MinValue;

        public void OnPreprocessBuild(UnityEditor.Build.Reporting.BuildReport report) =>
            EditorExecutionGuard.PlayerBuildStarted();
    }

    // SessionState survives assembly reloads and is cleared when the Editor exits, which is
    // exactly the lifetime of the execution ledger. Main thread only.
    internal sealed class SessionStateJournalStore : IExecutionJournalStore
    {
        public string Read(string key)
        {
            string value = SessionState.GetString(key, null);
            return string.IsNullOrEmpty(value) ? null : value;
        }

        public void Write(string key, string value) => SessionState.SetString(key, value);

        public void Erase(string key) => SessionState.EraseString(key);
    }
}
