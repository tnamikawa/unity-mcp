using System;
using System.Threading;
using NUnit.Framework;
using Newtonsoft.Json.Linq;
using MCPForUnity.Editor.Services;

namespace MCPForUnityTests.Editor.Services
{
    [TestFixture]
    public class EditorStateCacheObservationTests
    {
        [Test]
        public void GetSnapshot_UnchangedEditor_ReportsCurrentObservationWithoutRebuild()
        {
            // The server reads an old observed_at_unix_ms as stale_status and holds
            // execute_code. A focused Editor whose scene, play mode and compilation do
            // not change must still report that it was looked at just now.
            var first = EditorStateCache.GetSnapshot();
            Thread.Sleep(50);
            long before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            var second = EditorStateCache.GetSnapshot();

            Assert.GreaterOrEqual(second.Value<long>("observed_at_unix_ms"), before);
            Assert.AreEqual(first.Value<long>("sequence"), second.Value<long>("sequence"),
                "an unchanged Editor only re-stamps the snapshot; it is not rebuilt");
        }
    }
}
