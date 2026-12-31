#if UNITY_EDITOR_OSX
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Tools;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using ThreadState = System.Threading.ThreadState;

namespace MCPForUnityTests.Editor.Services
{
    [TestFixture]
    public class CommandMemoryGuardTests
    {
        private const int Chunk = 4 << 20;
        private const int MaxChunks = 64;
        private const string TextureName = "CommandMemoryGuardTests";
        private readonly List<IntPtr> _held = new List<IntPtr>();
        private long _limit;
        private int _timeout;

        [SetUp]
        public void SetUp()
        {
            _limit = CommandMemoryGuard.LimitBytes;
            _timeout = CommandMemoryGuard.StopTimeoutMs;
            CommandMemoryGuard.LimitBytes = 64L << 20;
        }

        [TearDown]
        public void TearDown()
        {
            CommandMemoryGuard.LimitBytes = _limit;
            CommandMemoryGuard.StopTimeoutMs = _timeout;
            foreach (var p in _held) munmap(p, (IntPtr)Chunk);
            _held.Clear();
            foreach (var t in GuardTextures()) UnityEngine.Object.DestroyImmediate(t);
            Assert.AreEqual(0, (int)(Thread.CurrentThread.ThreadState & ThreadState.AbortRequested),
                "an abort request was left on the main thread");
        }

        [Test]
        public void HandlerWithinTheLimit_KeepsItsResult()
        {
            var expected = new object();
            Assert.AreSame(expected, CommandMemoryGuard.Run(() => { Take(); return expected; }, Unexpected));
        }

        [Test]
        public void HandlerException_IsPassedOn()
        {
            Assert.Throws<InvalidOperationException>(() =>
                CommandMemoryGuard.Run(() => throw new InvalidOperationException("own error"), Unexpected));
        }

        [Test]
        public void GrowingHandler_IsStoppedPartway()
        {
            var data = Data(CommandMemoryGuard.Run(Grow, Unexpected), "memory_limit_exceeded");
            Assert.Less(_held.Count, MaxChunks, "the handler ran to its end");
            Assert.IsTrue((bool)data["execution_stopped"]);
            Assert.GreaterOrEqual((long)data["increase_mb"], 64);
            StringAssert.Contains("stopped partway", (string)data["message"]);
        }

        [Test]
        public void SecondHandler_IsStoppedToo()
        {
            Data(CommandMemoryGuard.Run(Grow, Unexpected), "memory_limit_exceeded");
            int first = _held.Count;
            Data(CommandMemoryGuard.Run(Grow, Unexpected), "memory_limit_exceeded");
            Assert.Less(_held.Count - first, MaxChunks);
        }

        [Test]
        public void ExecutedCode_IsReportedAsStoppedPartway()
        {
            // execute_code turns exceptions of the snippet into results; an abort must pass through.
            var request = new JObject
            {
                ["action"] = "execute",
                ["code"] = "for (int i = 0; i < 64; i++) { var t = new Texture2D(1024, 1024, TextureFormat.RGBA32, false);"
                    + " t.name = \"" + TextureName + "\"; t.Apply(false, true); System.Threading.Thread.Sleep(5); } return 1;"
            };
            var data = Data(CommandMemoryGuard.Run(() => ExecuteCode.HandleCommand(request), Unexpected), "memory_limit_exceeded");
            StringAssert.Contains("stopped partway", (string)data["message"]);
            Assert.That(GuardTextures().Length, Is.InRange(1, 63));
        }

        [Test]
        public void HandlerThatCannotBeStopped_IsAnsweredWhileItRuns()
        {
            CommandMemoryGuard.StopTimeoutMs = 200;
            long answeredAt = -1;
            ErrorResponse answer = null;
            var clock = Stopwatch.StartNew();
            var result = CommandMemoryGuard.Run(() =>
            {
                try { }
                finally
                {
                    // An abort waits for a finally block, like it waits for a native call.
                    Grow();
                    while (clock.ElapsedMilliseconds < 2500) Thread.SpinWait(1000);
                }
                return null;
            }, r => { answer = r; answeredAt = clock.ElapsedMilliseconds; });

            Assert.IsNotNull(answer, "the caller was left waiting");
            Assert.Less(answeredAt, 2000);
            Assert.IsFalse((bool)Data(answer, "memory_limit_stop_failed")["execution_stopped"]);
            Data(result, "memory_limit_exceeded");
        }

        private static UnityEngine.Texture2D[] GuardTextures() =>
            UnityEngine.Resources.FindObjectsOfTypeAll<UnityEngine.Texture2D>().Where(t => t.name == TextureName).ToArray();

        private object Grow()
        {
            for (int i = 0; i < MaxChunks; i++)
            {
                Take();
                Thread.Sleep(5);
            }
            return null;
        }

        private void Take()
        {
            var p = mmap(IntPtr.Zero, (IntPtr)Chunk, 3, 0x1002, -1, IntPtr.Zero);
            _held.Add(p);
            for (int i = 0; i < Chunk; i += 4096) Marshal.WriteByte(p, i, 1);
        }

        private static void Unexpected(ErrorResponse response) => throw new InvalidOperationException(response.Error);

        private static JObject Data(object response, string error)
        {
            Assert.IsInstanceOf<ErrorResponse>(response);
            Assert.AreEqual(error, ((ErrorResponse)response).Error);
            return JObject.FromObject(((ErrorResponse)response).Data);
        }

        [DllImport("/usr/lib/libSystem.B.dylib")]
        private static extern IntPtr mmap(IntPtr addr, IntPtr length, int prot, int flags, int fd, IntPtr offset);

        [DllImport("/usr/lib/libSystem.B.dylib")]
        private static extern int munmap(IntPtr addr, IntPtr length);
    }
}
#endif
