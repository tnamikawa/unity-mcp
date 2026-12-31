using System;
using System.Runtime.InteropServices;
using System.Threading;
using MCPForUnity.Editor.Helpers;

namespace MCPForUnity.Editor.Services
{
    /// <summary>
    /// Stops a command handler whose memory growth would make the Editor unresponsive.
    /// A watcher thread measures the process while the handler holds the main thread and
    /// aborts the main thread once the process has grown by <see cref="LimitBytes"/>.
    /// </summary>
    /// <remarks>
    /// Covers the part of a command that runs inside its handler call. Work that continues on
    /// later Editor ticks (test runs, builds, Play Mode frames) is not measured.
    /// The abort takes effect when the current native call returns. It is lost when it lands in
    /// managed code called back from native code, because Unity swallows the exception there;
    /// the caller is then told that the handler could not be stopped.
    /// macOS only: other platforms run the handler unmeasured.
    /// </remarks>
    internal static class CommandMemoryGuard
    {
        internal static long LimitBytes = 4L << 30;
        // How long the handler may keep running after the abort before the caller is answered.
        internal static int StopTimeoutMs = 5000;

#if UNITY_EDITOR_OSX
        private const int PollMs = 10;
        private const int Running = 0;
        private const int Finished = 1;
        private const int Stopping = 2;

        /// <param name="handler">Runs on the calling (main) thread.</param>
        /// <param name="answerUnstoppable">Called on the watcher thread while the handler still runs.</param>
        internal static object Run(Func<object> handler, Action<ErrorResponse> answerUnstoppable)
        {
            var main = Thread.CurrentThread;
            long limit = LimitBytes;
            int stopTimeout = StopTimeoutMs;
            long start = ReadFootprint();
            long increase = 0;
            int state = Running;
            var finished = new ManualResetEvent(false);
            var abortSent = new ManualResetEvent(false);

            new Thread(() =>
            {
                while (!finished.WaitOne(PollMs))
                {
                    long grown = ReadFootprint() - start;
                    if (grown <= limit) continue;
                    // Claim first: an abort must never reach the main thread after Run returned.
                    if (Interlocked.CompareExchange(ref state, Stopping, Running) != Running) return;
                    increase = grown;
                    main.Abort();
                    abortSent.Set();
                    if (!finished.WaitOne(stopTimeout))
                        answerUnstoppable(StopFailed(ReadFootprint() - start, limit));
                    return;
                }
            }) { IsBackground = true, Name = "MCP command memory guard" }.Start();

            try
            {
                object result;
                try { result = handler(); }
                finally
                {
                    // A claimed abort that is still on its way has to arrive inside this method.
                    if (Interlocked.CompareExchange(ref state, Finished, Running) != Running) abortSent.WaitOne();
                }
                return state == Stopping ? Exceeded(increase, limit, returned: true) : result;
            }
            catch (Exception) when (state == Stopping)
            {
                ClearAbort(main);
                return Exceeded(increase, limit, returned: false);
            }
            finally
            {
                finished.Set();
                ClearAbort(main);
            }
        }

        // A request that was swallowed stays set on the thread and would mask every later abort.
        private static void ClearAbort(Thread main)
        {
            if ((main.ThreadState & ThreadState.AbortRequested) != 0) Thread.ResetAbort();
        }

        private static ErrorResponse Exceeded(long increase, long limit, bool returned) =>
            new ErrorResponse("memory_limit_exceeded", new
            {
                message = $"Unity's memory grew by {increase >> 20} MB during this command (limit {limit >> 20} MB). "
                    + (returned
                        ? "The command handled the stop request itself and returned: it may have run partly or to its end. Its result was discarded."
                        : "The command was stopped partway; side effects made before that remain."),
                next_action = "Process fewer items per call and release textures and meshes as you go "
                    + "(Object.DestroyImmediate, Resources.UnloadAsset). Memory taken by this command stays allocated until released.",
                increase_mb = increase >> 20,
                limit_mb = limit >> 20,
                execution_stopped = true
            });

        private static ErrorResponse StopFailed(long increase, long limit) =>
            new ErrorResponse("memory_limit_stop_failed", new
            {
                message = $"Unity's memory grew by {increase >> 20} MB during this command (limit {limit >> 20} MB) "
                    + "and the command could not be stopped. It is still running and Unity's main thread is blocked.",
                next_action = "Ask the user to quit Unity if it does not respond again shortly. Do not send the command again.",
                increase_mb = increase >> 20,
                limit_mb = limit >> 20,
                execution_stopped = false
            });

        // Physical footprint counts memory held for the GPU; the resident size does not.
        private static long ReadFootprint()
        {
            if (proc_pid_rusage(getpid(), 0, out var info) != 0)
                throw new InvalidOperationException($"proc_pid_rusage failed (errno {Marshal.GetLastWin32Error()})");
            return (long)info.PhysFootprint;
        }

        // struct rusage_info_v0 from <sys/resource.h>
        [StructLayout(LayoutKind.Sequential)]
        private struct RusageInfoV0
        {
            public ulong Uuid0, Uuid1, UserTime, SystemTime, PkgIdleWakeups, InterruptWakeups,
                PageIns, WiredSize, ResidentSize, PhysFootprint, ProcStartAbsTime, ProcExitAbsTime;
        }

        [DllImport("/usr/lib/libSystem.B.dylib")]
        private static extern int getpid();

        [DllImport("/usr/lib/libSystem.B.dylib", SetLastError = true)]
        private static extern int proc_pid_rusage(int pid, int flavor, out RusageInfoV0 info);
#else
        internal static object Run(Func<object> handler, Action<ErrorResponse> answerUnstoppable) => handler();
#endif
    }
}
