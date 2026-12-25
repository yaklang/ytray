#nullable enable
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace YTray.Core
{
    internal static class BrowserEngineControl
    {
        internal static async Task<JObject> CallAsync(int port, string extensionId, Guid instanceId, BrowserEngineTarget? target)
        {
            var action = target == null ? "bridge.managed-connection.get" : "bridge.managed-connection.set";
            var message = new JObject { ["action"] = action, ["payload"] = new JObject { ["instanceId"] = instanceId.ToString("D") } };
            if (target != null) message["payload"]!["launchTarget"] = target.ToWire();
            var response = await EvaluateControlAsync(port, extensionId,
                "chrome.runtime.sendMessage(" + message.ToString(Formatting.None) + ")", CancellationToken.None);
            if ((bool?)response["ok"] != true)
                throw new IOException((string?)response["error"] ?? "插件无法处理接入请求。");
            return response["data"] as JObject ?? throw new IOException("插件接入状态不完整。");
        }

        // A restored profile may run a cached MV3 worker even though getManifest()
        // already reports the new version. Check before sending the one-use ticket.
        internal static async Task VerifyWorkerAsync(int port, string expected, bool developerMode, CancellationToken token)
        {
            var id = new Uri(BrowserUse.BrowserUseNativeHost.AllowedOrigin).Host;
            const string probe = "chrome.runtime.sendMessage({action:'bridge.worker.version'})";
            try
            {
                await VerifyWorkerAsync(expected, developerMode, async () =>
                {
                    var result = await EvaluateControlAsync(port, id, probe, token);
                    return (string?)result["data"]?["version"];
                }, async () =>
                {
                    await EvaluateControlAsync(port, id, "(() => { setTimeout(() => chrome.runtime.reload(), 50); return {ok:true} })()", token,
                        waitForReload: true);
                });
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (ExtensionLoadingException) { throw; }
            catch (Exception error) { throw new ExtensionLoadingException("无法核验插件后台版本：" + error.Message, error); }
        }

        internal static async Task VerifyWorkerAsync(string expected, bool developerMode,
            Func<Task<string?>> probe, Func<Task> reload)
        {
            var actual = await probe();
            if (actual == expected) return;
            if (!developerMode)
                throw new ExtensionLoadingException("插件后台版本过旧。请确认此测试实例的开发者模式已开启，再重新加载 Yakit Browser Agent。", requiresReload: true);
            await reload();
            actual = await probe();
            if (actual != expected)
                throw new ExtensionLoadingException($"重新加载后插件后台版本仍不匹配，期望 {expected}，实际 {actual ?? "未知"}。");
            DiagnosticLog.Info("extension.worker", "插件后台已更新至 " + actual);
        }

        private static async Task<JObject> EvaluateControlAsync(int port, string extensionId, string script,
            CancellationToken cancellation, bool waitForReload = false)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(6));
            var token = timeout.Token;
            using var browser = new BrowserDevTools();
            await browser.ConnectAsync(port, token);
            var url = "chrome-extension://" + extensionId + "/ytray-bootstrap.html?connectionOnly=1";
            var created = await browser.SendAsync("Target.createTarget", new JObject
            {
                ["url"] = "about:blank", ["hidden"] = true, ["background"] = true,
            }, token);
            var targetId = (string?)created["targetId"] ?? throw new IOException("浏览器未返回插件控制页。");
            try
            {
                var attached = await browser.SendAsync("Target.attachToTarget", new JObject
                {
                    ["targetId"] = targetId, ["flatten"] = true,
                }, token);
                var session = (string?)attached["sessionId"] ?? throw new IOException("无法连接插件控制页。");
                var nav = await browser.SendAsync("Page.navigate", new JObject { ["url"] = url }, token, session);
                if ((string?)nav["errorText"] is string error) throw new IOException(error);
                var encodedUrl = JsonConvert.SerializeObject(url);
                var expression = "location.href === " + encodedUrl + " && !!globalThis.chrome?.runtime?.id";
                while (true)
                {
                    var ready = await browser.SendAsync("Runtime.evaluate", new JObject { ["expression"] = expression, ["returnByValue"] = true }, token, session);
                    if ((bool?)ready["result"]?["value"] == true) break;
                    await Task.Delay(40, token);
                }
                var call = await browser.SendAsync("Runtime.evaluate", new JObject
                {
                    ["expression"] = script,
                    ["returnByValue"] = true, ["awaitPromise"] = true,
                }, token, session);
                if (call["result"]?["value"] is not JObject response)
                    throw new IOException("插件未返回接入状态，请确认浏览器使用内置插件的当前版本。");
                if (waitForReload) await Task.Delay(1200, token);
                return response;
            }
            finally
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                try { await browser.SendAsync("Target.closeTarget", new JObject { ["targetId"] = targetId }, cleanup.Token); }
                catch (Exception error) { DiagnosticLog.Error("browser.engine.control.close", error); }
            }
        }
    }
}
