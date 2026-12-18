#nullable enable
using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using YTray.Core.SystemControl;
using YTray.Models;

namespace YTray.Tests
{
    [TestClass]
    public class ControlRequestScopeTests
    {
        [TestMethod, TestCategory("ControlAuthorization")]
        public async Task FileConsentExcludesDesktopInputAndCannotInterruptAnActiveAction()
        {
            using var controller = new SystemControlController(Path.Combine(Path.GetTempPath(), "ytray-consent-" + Guid.NewGuid().ToString("N")));
            var flags = BindingFlags.NonPublic | BindingFlags.Instance;
            var type = typeof(SystemControlController);
            type.GetField("_grant", flags)!.SetValue(controller, new ControlSessionOptions());
            type.GetProperty(nameof(SystemControlController.IsEnabled))!.SetValue(controller, true);
            foreach (var name in new[] { "_interaction", "_operation" }) {
                var gate = (SemaphoreSlim)type.GetField(name, flags)!.GetValue(controller)!;
                gate.Wait();
                try { Assert.IsFalse(await controller.ConfirmFileAccessAsync(() => throw new AssertFailedException("unexpected question"))); }
                finally { gate.Release(); }
            }
            Assert.IsTrue(await controller.ConfirmFileAccessAsync(async () => {
                await Task.Yield();
                var input = controller.CallAsync("click", new JObject());
                Assert.IsTrue(input.IsCompleted, "Desktop input must not queue behind user consent");
                Assert.AreEqual("UserApprovalPending", Assert.ThrowsExactly<ControlException>(() => input.GetAwaiter().GetResult()).Code);
                return true;
            }));
            Assert.IsTrue(await controller.ConfirmFileAccessAsync(() => Task.FromResult(true)));
            Assert.IsNull(controller.WorkerProcessId);
        }

        [TestMethod, TestCategory("ControlAuthorization")]
        public void ReconnectionKeepsTheSameGrantButReenablingRevokesQueuedWork()
        {
            var grant = new ControlSessionOptions();
            var scope = new ControlRequestScope(grant);
            scope.RequireActive(grant, true);
            var revoked = Assert.ThrowsExactly<ControlException>(() => scope.RequireActive(new ControlSessionOptions(), true));
            Assert.AreEqual("GrantRevoked", revoked.Code);
            Assert.AreEqual("NotStarted", revoked.ExecutionState);
            Assert.ThrowsExactly<ControlException>(() => scope.RequireActive(grant, false));
        }

        [TestMethod, TestCategory("ControlAuthorization")]
        public void RevocationDuringComposedInputRetainsTheAlreadyAttemptedInput()
        {
            var grant = new ControlSessionOptions();
            var typing = new ControlRequestScope(grant) { InputMayHaveExecuted = true };
            var queued = new ControlRequestScope(grant);
            var interrupted = Assert.ThrowsExactly<ControlException>(() => typing.RequireActive(null, false));
            Assert.AreEqual("Unknown", interrupted.ExecutionState);
            Assert.AreEqual("reobserve_do_not_replay", (string?)interrupted.Result()["structuredContent"]?["error"]?["recovery"]);
            var neverStarted = Assert.ThrowsExactly<ControlException>(() => queued.RequireActive(null, false));
            Assert.AreEqual("NotStarted", neverStarted.ExecutionState, "Input state must belong to one call, not leak to concurrent queued calls");
            Assert.AreEqual("Unknown", typing.Failure(new ControlException("ElementChanged", "Submit target disappeared after typing")).ExecutionState);
        }
    }
}
