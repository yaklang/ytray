#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using Newtonsoft.Json.Linq;
using System.Net.Security;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using YTray.Models;

namespace YTray.Core
{
    public class ProxyCheckResult : IEquatable<ProxyCheckResult>
    {
        public bool IsSuccess { get; set; }
        public bool TimedOut { get; set; }
        public bool SentCredentials { get; set; }
        public string Message { get; set; } = "";
        public long? TcpMilliseconds { get; set; }
        public long? TlsMilliseconds { get; set; }
        public int? ResponseCode { get; set; }
        public long? ConnectMilliseconds { get; set; }
        public int? TargetStatus { get; set; }
        public long? TargetMilliseconds { get; set; }
        internal string? ExitAddress { get; set; }
        public long? TargetTlsMilliseconds { get; set; }
        private ((bool, bool, bool, string, long?, long?), (int?, long?, int?, long?, long?), string?) ComparisonKey =>
            ((IsSuccess, TimedOut, SentCredentials, Message, TcpMilliseconds, TlsMilliseconds),
             (ResponseCode, ConnectMilliseconds, TargetStatus, TargetMilliseconds, TargetTlsMilliseconds), ExitAddress);
        public bool Equals(ProxyCheckResult? other) => other != null && ComparisonKey.Equals(other.ComparisonKey);
        public override bool Equals(object? obj) => Equals(obj as ProxyCheckResult);
        public override int GetHashCode() => ComparisonKey.GetHashCode();
    }

    public class ProxyCheckDetail : IEquatable<ProxyCheckDetail>
    {
        public string Target { get; set; } = "";
        public bool IsSuccess { get; set; }
        public bool TimedOut { get; set; }
        public bool SentCredentials { get; set; }
        public string Message { get; set; } = "";
        public long? TcpMilliseconds { get; set; }
        public long? TlsMilliseconds { get; set; }
        public int? ResponseCode { get; set; }
        public long? ConnectMilliseconds { get; set; }
        public int? TargetStatus { get; set; }
        public long? TargetMilliseconds { get; set; }
        public int ElapsedMilliseconds { get; set; }
        public string Id => Target;
        public long? TargetTlsMilliseconds { get; set; }
        private ((bool, bool, bool, string, long?, long?), (int?, long?, int?, long?, long?), string, int) ComparisonKey =>
            ((IsSuccess, TimedOut, SentCredentials, Message, TcpMilliseconds, TlsMilliseconds),
             (ResponseCode, ConnectMilliseconds, TargetStatus, TargetMilliseconds, TargetTlsMilliseconds), Target, ElapsedMilliseconds);
        public bool Equals(ProxyCheckDetail? other) => other != null && ComparisonKey.Equals(other.ComparisonKey);
        public override bool Equals(object? obj) => Equals(obj as ProxyCheckDetail);
        public override int GetHashCode() => ComparisonKey.GetHashCode();
    }

    public class ProxyCheckReport : IEquatable<ProxyCheckReport>
    {
        public List<ProxyCheckDetail> Details { get; set; } = new List<ProxyCheckDetail>();
        public int SuccessCount => Details.Count(d => d.IsSuccess);
        public bool IsSuccess => SuccessCount > 0;
        public string Message => $"{(IsSuccess ? "检测成功" : "检测失败")} · {SuccessCount}/{Details.Count} 个目标可访问";
        public bool Equals(ProxyCheckReport? other) => other != null && Details.SequenceEqual(other.Details);
        public override bool Equals(object? obj) => Equals(obj as ProxyCheckReport);
        public override int GetHashCode() => Details.Aggregate(17, (hash, detail) => unchecked(hash * 31 + detail.GetHashCode()));
    }

    /// <summary>
    /// Mirrors macOS ProxyConnectivityChecker using raw TcpClient + CONNECT probe.
    /// </summary>
    public static class ProxyConnectivityChecker
    {
        public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);
        public static readonly string[] DefaultTargetStrings =
        {
            "https://example.com/", "https://baidu.com/", "https://google.com/",
        };

        public static Uri NormalizeTarget(string? raw)
        {
            var trimmed = (raw ?? "").Trim();
            if (string.IsNullOrEmpty(trimmed)) throw new YTrayException(YTrayError.InvalidURL, raw);
            var candidate = trimmed.Contains("://") ? trimmed : "https://" + trimmed;
            if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
                uri.Host.Length == 0 || uri.UserInfo.Length > 0 || uri.Port <= 0)
                throw new YTrayException(YTrayError.InvalidURL, raw);
            return uri;
        }

        public static async Task<ProxyCheckReport> CheckDefaultTargetsAsync(ProxyEndpoint endpoint, string username, string password, string customTarget, TimeSpan timeout, IEnumerable<Uri>? baseTargets = null)
        {
            var targets = (baseTargets ?? DefaultTargetStrings.Select(NormalizeTarget)).ToList();
            var validationFailures = new List<ProxyCheckDetail>();
            var trimmedCustom = (customTarget ?? "").Trim();
            if (!string.IsNullOrEmpty(trimmedCustom))
            {
                try
                {
                    var cu = NormalizeTarget(trimmedCustom);
                    if (!targets.Any(t => string.Equals(t.AbsoluteUri, cu.AbsoluteUri, StringComparison.OrdinalIgnoreCase)))
                        targets.Add(cu);
                }
                catch (Exception ex)
                {
                    validationFailures.Add(new ProxyCheckDetail { Target = trimmedCustom, IsSuccess = false, Message = ex.Message, ElapsedMilliseconds = 0 });
                }
            }
            // Targets are independent. Sequential 10-second probes made the UI wait up to 30–40
            // seconds despite advertising a 10-second budget.
            var checks = targets.Select(async target =>
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var res = await CheckAsync(endpoint, username, password, target, timeout, requestTarget: true);
                sw.Stop();
                return new ProxyCheckDetail
                {
                    Target = target.AbsoluteUri,
                    IsSuccess = res.IsSuccess, SentCredentials = res.SentCredentials, TimedOut = res.TimedOut,
                    Message = res.Message, TcpMilliseconds = res.TcpMilliseconds, TlsMilliseconds = res.TlsMilliseconds,
                    ResponseCode = res.ResponseCode, ConnectMilliseconds = res.ConnectMilliseconds,
                    TargetTlsMilliseconds = res.TargetTlsMilliseconds, TargetStatus = res.TargetStatus, TargetMilliseconds = res.TargetMilliseconds,
                    ElapsedMilliseconds = (int)sw.ElapsedMilliseconds,
                };
            }).ToArray();
            var details = (await Task.WhenAll(checks)).ToList();
            return new ProxyCheckReport { Details = details.Concat(validationFailures).ToList() };
        }

        public static Task<ProxyCheckResult> CheckAsync(ProxyEndpoint endpoint, string username, string password, Uri target,
            TimeSpan timeout, bool requestTarget = false) =>
            ProbeAsync(endpoint, username, password, target, timeout, requestTarget, lookup: false);

        internal static Task<ProxyCheckResult> CheckExitAsync(ProxyEndpoint? endpoint, string username, string password, Uri? target = null) =>
            ProbeAsync(endpoint, username, password, target ?? new Uri("https://api.ip.sb/geoip"), DefaultTimeout, requestTarget: true, lookup: true);

        internal static string ConnectionHost(string host)
        {
            var name = host.Trim('[', ']');
            return IPAddress.TryParse(name, out var address) ? address.ToString() : new System.Globalization.IdnMapping().GetAscii(name);
        }

        internal static async Task<ProxyCheckResult> ProbeAsync(ProxyEndpoint? endpoint, string username, string password, Uri target,
            TimeSpan timeout, bool requestTarget, bool lookup, RemoteCertificateValidationCallback? validateCertificate = null)
        {
            var result = new ProxyCheckResult();
            var stage = "TCP 连接";
            using var client = new TcpClient();
            using var cts = new CancellationTokenSource(timeout);
            // Closing the socket also interrupts .NET Framework TLS handshakes.
            using var deadline = cts.Token.Register(client.Close);
            try
            {
                var timer = System.Diagnostics.Stopwatch.StartNew();
                var host = ConnectionHost(endpoint?.Host ?? target.IdnHost);
                await client.ConnectAsync(host, endpoint?.Port ?? target.Port).ConfigureAwait(false);
                result.TcpMilliseconds = timer.ElapsedMilliseconds;
                using var network = client.GetStream();
                using var tls = endpoint?.Scheme == ProxyScheme.Https ? new SslStream(network, true, validateCertificate) : null;
                if (tls != null)
                {
                    stage = "代理 TLS 握手";
                    timer.Restart();
                    await tls.AuthenticateAsClientAsync(host).ConfigureAwait(false);
                    result.TlsMilliseconds = timer.ElapsedMilliseconds;
                }
                Stream stream = (Stream?)tls ?? network;
                if (endpoint.HasValue)
                {
                    stage = "代理 CONNECT";
                    timer.Restart();
                    var requestBytes = ProbeRequest(target, username, password);
                    await WriteRequestAsync(stream, requestBytes, cts.Token).ConfigureAwait(false);
                    result.SentCredentials = username.Length > 0 || password.Length > 0;
                    var response = await ProbeHttpResponse.ReadAsync(stream, false, cts.Token).ConfigureAwait(false);
                    result.ConnectMilliseconds = timer.ElapsedMilliseconds;
                    var tunnel = InterpretResponse(response.Header, result.SentCredentials);
                    result.ResponseCode = tunnel.ResponseCode;
                    result.Message = tunnel.Message;
                    if (!tunnel.IsSuccess || !requestTarget)
                    {
                        result.IsSuccess = tunnel.IsSuccess;
                        return result;
                    }
                }

                // Credentials are confined to CONNECT. Never retry a failed proxy using a direct socket.
                timer.Restart();
                using var secure = target.Scheme == "https" ? new SslStream(stream, true, validateCertificate) : null;
                if (secure != null)
                {
                    stage = "目标 TLS 握手";
                    await secure.AuthenticateAsClientAsync(target.IdnHost).ConfigureAwait(false);
                    result.TargetTlsMilliseconds = timer.ElapsedMilliseconds;
                    stream = secure;
                }
                stage = lookup ? "出口查询" : "目标请求";
                var request = Encoding.ASCII.GetBytes($"{(lookup ? "GET" : "HEAD")} {target.PathAndQuery} HTTP/1.1\r\n" +
                    $"Host: {Authority(target, false)}\r\nUser-Agent: YTray/1.0\r\nAccept-Encoding: identity\r\nConnection: close\r\n\r\n");
                timer.Restart();
                await WriteRequestAsync(stream, request, cts.Token).ConfigureAwait(false);
                var data = await ProbeHttpResponse.ReadAsync(stream, lookup, cts.Token).ConfigureAwait(false);
                result.TargetMilliseconds = timer.ElapsedMilliseconds;
                var status = InterpretResponse(data.Header, false).ResponseCode ?? throw new InvalidDataException("无效的 HTTP 响应");
                result.TargetStatus = status;
                result.Message = $"目标 HTTP {status}";
                if (lookup && status == 200)
                {
                    var exit = ParseExit(data.Body);
                    result.ExitAddress = exit.Address;
                    result.Message = exit.Description;
                }
                result.IsSuccess = lookup ? status == 200 : status >= 200 && status < 400;
            }
            catch (Exception ex)
            {
                result.TimedOut = cts.IsCancellationRequested;
                result.Message = stage + (result.TimedOut ? "超时" : "失败 · " + ex.Message);
            }
            return result;
        }

        private static async Task WriteRequestAsync(Stream stream, byte[] request, CancellationToken token)
        {
            await stream.WriteAsync(request, 0, request.Length, token).ConfigureAwait(false);
            await stream.FlushAsync(token).ConfigureAwait(false);
        }

        internal static (string Address, string Description) ParseExit(byte[] payload)
        {
            var json = JObject.Parse(Encoding.UTF8.GetString(payload));
            if (!IPAddress.TryParse((string?)json["ip"], out var address)) throw new InvalidDataException("未返回有效的出口 IP");
            var labels = new[] { "country", "region", "city", "isp" }.Select(k => (string?)json[k])
                .Where(v => !string.IsNullOrWhiteSpace(v)).Distinct();
            return (address.ToString(), string.Join(" · ", new[] { address.ToString() }.Concat(labels)));
        }

        private static string Authority(Uri target, bool includeDefault)
        {
            var host = target.HostNameType == UriHostNameType.IPv6 ? $"[{target.IdnHost}]" : target.IdnHost;
            return !includeDefault && target.IsDefaultPort ? host : $"{host}:{target.Port}";
        }

        public static ProxyCheckResult InterpretResponse(byte[] data, bool usedCredentials)
        {
            var response = Encoding.UTF8.GetString(data);
            var firstLine = response.Split(new[] { "\r\n" }, StringSplitOptions.None).FirstOrDefault() ?? "";
            var parts = firstLine.Split(' ');
            if (!firstLine.StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase) || parts.Length < 2 || !int.TryParse(parts[1], out int status))
                return new ProxyCheckResult { IsSuccess = false, Message = "代理返回了无法识别的状态" };
            if (status >= 200 && status < 300)
                return new ProxyCheckResult { ResponseCode = status, IsSuccess = true, Message = usedCredentials ? "检测成功 · 代理和认证可用" : "检测成功 · 代理可用" };
            if (status == 407)
                return new ProxyCheckResult { ResponseCode = status, IsSuccess = false, Message = usedCredentials ? "认证失败 · 请检查用户名和密码" : "代理需要认证 · 请开启认证并填写凭据" };
            return new ProxyCheckResult { ResponseCode = status, IsSuccess = false, Message = "代理响应异常 · HTTP " + status };
        }

        public static byte[] ProbeRequest(Uri target, string username, string password)
        {
            var authority = Authority(target, true);
            var lines = new List<string> { $"CONNECT {authority} HTTP/1.1", $"Host: {authority}", "Proxy-Connection: keep-alive" };
            if (!string.IsNullOrEmpty(username) || !string.IsNullOrEmpty(password))
            {
                var token = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}"));
                lines.Add($"Proxy-Authorization: Basic {token}");
            }
            return Encoding.UTF8.GetBytes(string.Join("\r\n", lines) + "\r\n\r\n");
        }
    }
}
