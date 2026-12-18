#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using YTray.Core.BrowserUse;

namespace YTray.Tests
{
    [TestClass]
    public class BrowserFileTests
    {
        [TestMethod]
        public void UsesOnlyExplicitLocalPathsAndPageReferences()
        {
            Assert.AreEqual(@"c:\Work\图 01.png", BrowserUseFiles.Paths(new JArray("/mnt/c/Work/图 01.png")).Single());
            foreach (var path in new[] { "image.png", @"\\server\share\a", @"C:\..\a", @"C:\a:b", @"C:\NUL.txt", "C:\\x\nz" })
                Assert.ThrowsExactly<BrowserUseException>(() => BrowserUseFiles.Paths(new JArray(path)));
            var args = new JObject { ["page_id"] = "p1", ["node_id"] = "n2", ["capture_id"] = "p1c1", ["file_ids"] = new JArray("a.png") };
            var request = new JObject { ["name"] = "browser_set_files", ["arguments"] = args };
            Assert.ThrowsExactly<BrowserUseException>(() => BrowserUseTools.Parse(request));
            args["file_ids"] = new JArray(Guid.NewGuid().ToString("N"));
            Assert.AreEqual("set_files", BrowserUseTools.Parse(request).Method);
            args["paths"] = new JArray(@"C:\a.txt");
            Assert.ThrowsExactly<BrowserUseException>(() => BrowserUseTools.Parse(request));
        }

        [TestMethod]
        public async Task DeclinePrecedesFileAccess()
        {
            var error = await Assert.ThrowsExactlyAsync<BrowserUseException>(() => BrowserUseFiles.ShareAsync(
                new[] { @"C:\does-not-exist.txt" }, "p1c1", () => Task.FromResult(false),
                _ => throw new AssertFailedException("No file may be delivered."), CancellationToken.None));
            Assert.AreEqual("file_access_denied", error.Code);
        }

        [TestMethod]
        public async Task CancelledOrOversizeFileNeverReachesTheExtension()
        {
            var path = Path.GetTempFileName();
            try
            {
                using (var file = File.OpenWrite(path)) file.SetLength(8 * 1024 * 1024 + 1);
                Task<JObject> Share(CancellationToken cancellation) => BrowserUseFiles.ShareAsync(
                    new[] { path }, "p1c1", () => Task.FromResult(true),
                    _ => throw new AssertFailedException("Unexpected file delivery"), cancellation);
                var error = await Assert.ThrowsExactlyAsync<BrowserUseException>(() => Share(CancellationToken.None));
                Assert.AreEqual("file_unavailable", error.Code);
                await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => Share(new CancellationToken(true)));
            }
            finally { File.Delete(path); }
        }

        [TestMethod]
        public async Task ChunksFitNativeMessagesAndResultsOmitBytesAndPaths()
        {
            var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "ytray-files-" + Guid.NewGuid().ToString("N")));
            try
            {
                var path = Path.Combine(directory.FullName, "插图 01.png");
                var data = new byte[315497];
                new Random(23).NextBytes(data);
                File.WriteAllBytes(path, data);
                using var received = new MemoryStream();
                int count = 0;
                var result = await BrowserUseFiles.ShareAsync(new[] { path }, "p1c1", () => Task.FromResult(true),
                    async chunk =>
                    {
                        using var wire = new MemoryStream();
                        await BrowserUseWire.WriteAsync(wire, chunk, CancellationToken.None);
                        wire.Position = 0;
                        var parsed = await BrowserUseWire.ReadAsync(wire, CancellationToken.None);
                        Assert.AreEqual("image/png", parsed.Value<string>("mime"));
                        Assert.AreEqual(count++ == 0, parsed.Value<bool>("reset"));
                        Assert.AreEqual(received.Length, parsed.Value<long>("offset"));
                        Assert.AreEqual("p1c1", parsed.Value<string>("capture_id"));
                        var bytes = Convert.FromBase64String(parsed.Value<string>("data")!);
                        received.Write(bytes, 0, bytes.Length);
                        return new JObject { ["received"] = received.Length };
                    }, CancellationToken.None);
                Assert.AreEqual(3, count);
                CollectionAssert.AreEqual(data, received.ToArray());
                Assert.IsTrue(BrowserUseTools.IsReferenceId(result["files"]![0]!.Value<string>("file_id")));
                Assert.IsFalse(result.ToString().Contains(directory.Name));
                Assert.IsTrue(result.ToString().Length < 512);
                var interrupted = await Assert.ThrowsExactlyAsync<BrowserUseException>(() => BrowserUseFiles.ShareAsync(
                    new[] { path }, "p1c1", () => Task.FromResult(true),
                    _ => Task.FromResult(new JObject { ["received"] = 0 }), CancellationToken.None));
                Assert.AreEqual("file_transfer_failed", interrupted.Code);
            }
            finally { directory.Delete(true); }
        }
    }
}
