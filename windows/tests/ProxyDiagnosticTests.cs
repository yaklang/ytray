using System;
using System.IO;
using System.Threading;
using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using YTray.Core;
using YTray.Models;

namespace YTray.Tests
{
    [TestClass]
    public class ProxyDiagnosticTests
    {
        [TestMethod]
        [DataRow(false, true)]
        [DataRow(true, false)]
        [DataRow(true, true)]
        [Timeout(20000)]
        public async Task ProxyAndTargetNegotiateIndependentTlsLayers(bool secureProxy, bool secureTarget)
        {
            using var key = new RSACng(2048);
            var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var names = new SubjectAlternativeNameBuilder();
            names.AddIpAddress(IPAddress.Loopback);
            names.AddDnsName("target.test");
            request.CertificateExtensions.Add(names.Build());
            using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
            // Schannel needs a key container for the server. Importing a PFX without
            // PersistKeySet removes the temporary container on disposal.
            using var certificate = new X509Certificate2(generated.Export(X509ContentType.Pfx));
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var endpoint = HTTPProxyAddress.Split($"{(secureProxy ? "https" : "http")}://{listener.LocalEndpoint}");
                var target = new Uri((secureTarget ? "https" : "http") + "://target.test/health");
                var validations = 0;
                var probe = ProxyConnectivityChecker.ProbeAsync(endpoint, "fixture", "proxy-only", target,
                    TimeSpan.FromSeconds(12), requestTarget: true, lookup: false,
                    validateCertificate: (_, peer, __, errors) =>
                    {
                        Interlocked.Increment(ref validations);
                        return peer != null && peer.GetCertHashString() == certificate.Thumbprint &&
                            (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == SslPolicyErrors.None;
                    });

                using var client = await listener.AcceptTcpClientAsync();
                using var network = client.GetStream();
                using var outer = secureProxy ? new SslStream(network, true) : null;
                if (outer != null) await outer.AuthenticateAsServerAsync(certificate, false, SslProtocols.Tls12, false);
                var proxyStream = (Stream)outer ?? network;
                var connect = await ReadHeadersAsync(proxyStream);
                StringAssert.StartsWith(connect, $"CONNECT target.test:{target.Port} HTTP/1.1");
                StringAssert.Contains(connect, "Proxy-Authorization: Basic ");
                await SendAsync(proxyStream, "HTTP/1.1 200 Connection established\r\n\r\n");

                using var inner = secureTarget ? new SslStream(proxyStream, true) : null;
                if (inner != null) await inner.AuthenticateAsServerAsync(certificate, false, SslProtocols.Tls12, false);
                var tunnel = (Stream)inner ?? proxyStream;
                var head = await ReadHeadersAsync(tunnel);
                StringAssert.StartsWith(head, "HEAD /health HTTP/1.1\r\nHost: target.test\r\n");
                Assert.IsFalse(head.Contains("Authorization"));
                await SendAsync(tunnel, "HTTP/1.1 204 No Content\r\nConnection: keep-alive\r\n\r\n");
                var result = await probe;
                Assert.IsTrue(result.IsSuccess, result.Message);
                Assert.AreEqual(200, result.ResponseCode);
                Assert.AreEqual(204, result.TargetStatus);
                Assert.AreEqual(secureProxy, result.TlsMilliseconds.HasValue);
                Assert.AreEqual(secureTarget, result.TargetTlsMilliseconds.HasValue);
                Assert.AreEqual((secureProxy ? 1 : 0) + (secureTarget ? 1 : 0), validations);
            }
            finally { listener.Stop(); }
        }

        internal static async Task<string> ReadHeadersAsync(Stream stream)
        {
            using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
            var headers = new StringBuilder();
            while (headers.Length < 16384)
            {
                var line = await reader.ReadLineAsync() ?? throw new EndOfStreamException(headers.ToString());
                if (line.Length == 0) return headers.ToString();
                headers.Append(line).Append("\r\n");
            }
            throw new InvalidDataException("Oversized request");
        }

        internal static Task SendAsync(Stream stream, string response)
        {
            var bytes = Encoding.ASCII.GetBytes(response);
            return stream.WriteAsync(bytes, 0, bytes.Length);
        }

        [TestMethod]
        [Timeout(10000)]
        public async Task ExitLookupThroughConnectDoesNotWaitForCloseOrForwardCredentials()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var endpoint = HTTPProxyAddress.Split($"http://{listener.LocalEndpoint}");
                var probe = ProxyConnectivityChecker.CheckExitAsync(endpoint, "fixture", "proxy-only", new Uri("http://target.test/geoip"));
                using var client = await listener.AcceptTcpClientAsync();
                using var stream = client.GetStream();
                var connect = await ReadHeadersAsync(stream);
                StringAssert.StartsWith(connect, "CONNECT target.test:80 HTTP/1.1");
                StringAssert.Contains(connect, "Proxy-Authorization:");
                await SendAsync(stream, "HTTP/1.1 200 OK\r\n\r\n");
                var get = await ReadHeadersAsync(stream);
                StringAssert.StartsWith(get, "GET /geoip HTTP/1.1");
                Assert.IsFalse(get.Contains("Authorization"));
                const string json = "{\"ip\":\"2001:db8::1\"}";
                await SendAsync(stream, $"HTTP/1.1 200 OK\r\nContent-Length: {json.Length}\r\nConnection: keep-alive\r\n\r\n{json}");
                Assert.AreSame(probe, await Task.WhenAny(probe, Task.Delay(3000)));
                var result = await probe;
                Assert.IsTrue(result.IsSuccess, result.Message);
                Assert.AreEqual("2001:db8::1", result.ExitAddress);
            }
            finally { listener.Stop(); }
        }

        private static async Task<(byte[] Header, byte[] Body)> ReadExit(string data)
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(data));
            return await ProbeHttpResponse.ReadAsync(stream, true, CancellationToken.None);
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        [Timeout(7000)]
        public async Task ExitLookupCompletesBeforeKeepAliveSocketCloses(bool chunked)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var probe = ProxyConnectivityChecker.CheckExitAsync(null, "", "", new Uri($"http://{listener.LocalEndpoint}/geoip"));
                using var client = await listener.AcceptTcpClientAsync();
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream);
                Assert.AreEqual("GET /geoip HTTP/1.1", await reader.ReadLineAsync());
                while (await reader.ReadLineAsync() is string line && line.Length != 0) { }
                const string json = "{\"ip\":\"192.0.2.1\"}";
                var response = "HTTP/1.1 200 OK\r\nConnection: keep-alive\r\n" + (chunked
                    ? $"Transfer-Encoding:\tChunked\r\n\r\n{json.Length:X};a=b\r\n{json}\r\n0\r\nX-End: yes\r\n\r\n"
                    : $"Content-Length: {json.Length}\r\n\r\n{json}");
                var bytes = Encoding.ASCII.GetBytes(response);
                await stream.WriteAsync(bytes, 0, bytes.Length - 1);
                await stream.WriteAsync(bytes, bytes.Length - 1, 1);
                Assert.AreSame(probe, await Task.WhenAny(probe, Task.Delay(3000)));
                var result = await probe;
                Assert.IsTrue(result.IsSuccess, result.Message);
                Assert.AreEqual("192.0.2.1", result.ExitAddress);
            }
            finally { listener.Stop(); }
        }

        [TestMethod]
        public async Task ConnectReaderPreservesTunnelBytes()
        {
            using var stream = new MemoryStream(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\n\r\nabc"));
            await ProbeHttpResponse.ReadAsync(stream, false, CancellationToken.None);
            Assert.AreEqual((int)'a', stream.ReadByte());
        }

        [TestMethod]
        public async Task TransferCodingsAreDecodedInReverseOrder()
        {
            using var compressed = new MemoryStream();
            using (var gzip = new System.IO.Compression.GZipStream(compressed, System.IO.Compression.CompressionMode.Compress, true))
                gzip.WriteByte(42);
            using var stream = new MemoryStream();
            var header = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nTransfer-Encoding: gzip,\tchunked\r\n\r\n{compressed.Length:X}\r\n");
            stream.Write(header, 0, header.Length);
            compressed.Position = 0;
            compressed.CopyTo(stream);
            stream.Write(Encoding.ASCII.GetBytes("\r\n0\r\n\r\n"), 0, 7);
            stream.Position = 0;
            var response = await ProbeHttpResponse.ReadAsync(stream, true, CancellationToken.None);
            CollectionAssert.AreEqual(new byte[] { 42 }, response.Body);
        }

        [TestMethod]
        [DataRow("Transfer-Encoding: chunked\r\n\r\n1\r\nxXY0\r\n\r\n")]
        [DataRow("Transfer-Encoding: chunked\r\n\r\n0\r\n")]
        [DataRow("Content-Length: 5\r\n\r\nhi")]
        [DataRow("Content-Length: 1\r\nContent-Length: 2\r\n\r\nhi")]
        [DataRow("Content-Length: 65537\r\n\r\n")]
        public async Task InvalidFramingFails(string data) =>
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => ReadExit("HTTP/1.1 200 OK\r\n" + data));

        [TestMethod]
        [DataRow("http://")]
        [DataRow("ftp://example.org")]
        [DataRow("https://me@host/")]
        [DataRow("https://host:65536")]
        public void InvalidTargetsShareOneError(string input)
        {
            var error = Assert.ThrowsExactly<YTrayException>(() => ProxyConnectivityChecker.NormalizeTarget(input));
            Assert.AreEqual(YTrayError.InvalidURL, error.Error);
        }

        [TestMethod]
        public void HostAndReportValuesAreNormalized()
        {
            Assert.AreEqual("::1", ProxyConnectivityChecker.ConnectionHost("[::1]"));
            Assert.AreEqual("xn--bcher-kva.example", ProxyConnectivityChecker.ConnectionHost("bücher.example"));
            var first = new ProxyCheckReport { Details = { new ProxyCheckDetail { TargetStatus = 204 } } };
            var second = new ProxyCheckReport { Details = { new ProxyCheckDetail { TargetStatus = 204 } } };
            Assert.AreEqual(first, second);
            Assert.AreEqual(first.GetHashCode(), second.GetHashCode());
            second.Details[0].TcpMilliseconds = 1;
            Assert.AreNotEqual(first, second);
            Assert.AreNotEqual(new ProxyCheckResult(), new ProxyCheckResult { ExitAddress = "192.0.2.1" });
        }

        [TestMethod]
        [DataRow(407, 0)]
        [DataRow(200, 204)]
        [DataRow(200, 403)]
        public async Task TargetStatusIsIndependentOfProxyStatus(int connect, int target)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var endpoint = HTTPProxyAddress.Split($"http://{listener.LocalEndpoint}");
                var probe = ProxyConnectivityChecker.CheckAsync(endpoint, "sample", "test-only",
                    new Uri("http://example.test/health?test=1"), TimeSpan.FromSeconds(4), requestTarget: true);
                using var client = await listener.AcceptTcpClientAsync();
                using var stream = client.GetStream();
                using var reader = new System.IO.StreamReader(stream, Encoding.ASCII);
                async Task<string> Receive()
                {
                    var request = "";
                    while (await reader.ReadLineAsync() is string line && line.Length > 0) request += line + "\r\n";
                    return request;
                }
                async Task Respond(int code)
                {
                    var bytes = Encoding.ASCII.GetBytes($"HTTP/1.1 {code} Test\r\nX-Test: true\r\n\r\n");
                    await stream.WriteAsync(bytes, 0, bytes.Length - 2);
                    await stream.WriteAsync(bytes, bytes.Length - 2, 2);
                }
                StringAssert.Contains(await Receive(), "Proxy-Authorization: Basic");
                await Respond(connect);
                if (connect == 200)
                {
                    var request = await Receive();
                    StringAssert.StartsWith(request, "HEAD /health?test=1 HTTP/1.1\r\nHost: example.test\r\n");
                    Assert.IsFalse(request.Contains("Authorization"));
                    await Respond(target);
                }
                var report = await probe;
                Assert.AreEqual(connect, report.ResponseCode);
                Assert.IsNotNull(report.ConnectMilliseconds);
                Assert.AreEqual(target, report.TargetStatus ?? 0);
                Assert.AreEqual(target == 204, report.IsSuccess);
                Assert.IsTrue(report.SentCredentials);
                if (connect != 407) Assert.IsNotNull(report.TargetMilliseconds);
            }
            finally { listener.Stop(); }
        }

        [TestMethod]
        public async Task SavedReportsFollowPresetIdentityAndDiscardStaleCompletions()
        {
            var directory = Path.Combine(Path.GetTempPath(), "ytray-probe-" + Guid.NewGuid());
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                using var store = new InstanceStore(directory, false, false, new[] { new Uri("http://example.test/") });
                var proxy = new ProxyPreset($"http://{listener.LocalEndpoint}", "first");
                store.RememberPresetProxy(proxy, "");
                async Task RejectAsync(Action beforeResponse)
                {
                    using var client = await listener.AcceptTcpClientAsync();
                    using var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII);
                    while (await reader.ReadLineAsync() is string line && line.Length != 0) { }
                    beforeResponse();
                    var response = Encoding.ASCII.GetBytes("HTTP/1.1 407 Proxy Authentication Required\r\n\r\n");
                    await stream.WriteAsync(response, 0, response.Length);
                }
                var probe = store.CheckPresetProxyAsync();
                await RejectAsync(() => Assert.AreEqual(ProxyCheckPhase.Checking, store.ProxyCheckPhase));
                var result = await probe;
                Assert.IsNotNull(result);
                Assert.AreEqual(407, result.Details[0].ResponseCode);
                Assert.AreSame(result, store.ReportFor(proxy));
                Assert.AreSame(result, store.ReportFor(store.QuickLaunchConfiguration(true)!));
                store.RememberPresetProxy(new ProxyPreset("http://other.test:8888", "second"), "");
                Assert.IsNull(store.ProxyCheckReport);
                Assert.AreSame(result, store.ReportFor(proxy));
                var pending = store.CheckProxyAsync(proxy, "", true);
                await RejectAsync(() => store.RemoveProxyPreset(proxy));
                Assert.IsNull(await pending);
                Assert.IsNull(store.ReportFor(proxy));
            }
            finally
            {
                listener.Stop();
                if (Directory.Exists(directory)) Directory.Delete(directory, true);
            }
        }

        [TestMethod]
        public async Task UnresponsiveProxyStopsAtDeadline()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var endpoint = HTTPProxyAddress.Split($"http://{listener.LocalEndpoint}");
                var result = await ProxyConnectivityChecker.CheckAsync(endpoint, "", "", new Uri("https://example.test/"),
                    TimeSpan.FromMilliseconds(300), requestTarget: true);
                Assert.IsFalse(result.IsSuccess);
                Assert.IsTrue(result.TimedOut);
            }
            finally { listener.Stop(); }
        }

        [TestMethod]
        public async Task ExitLookupHandlesUtf8AndChunkedResponses()
        {
            const string json = "{\"ip\":\"2001:db8::1\",\"country\":\"中国\",\"region\":\"上海\",\"city\":\"上海\",\"isp\":\"示例\"}";
            var head = "HTTP/1.1 200 OK\r\n";
            var chunk = $"{Encoding.UTF8.GetByteCount(json):X}\r\n{json}\r\n0\r\n\r\n";
            foreach (var data in new[] { head + "\r\n" + json, head + "Transfer-Encoding: chunked\r\n\r\n" + chunk })
            {
                var response = await ReadExit(data);
                var exit = ProxyConnectivityChecker.ParseExit(response.Body);
                Assert.AreEqual("2001:db8::1 · 中国 · 上海 · 示例", exit.Description);
            }
            Assert.ThrowsExactly<System.IO.InvalidDataException>(() =>
                ProxyConnectivityChecker.ParseExit(Encoding.UTF8.GetBytes("{\"ip\":\"invalid\"}")));
        }

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task LocalProxyHandshakeOnlySendsHttpOnPlainConnections(bool https)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                var endpoint = HTTPProxyAddress.Split((https ? "https" : "http") + "://127.0.0.1:" + port);
                var probe = ProxyConnectivityChecker.CheckAsync(endpoint, "sample", "test-only",
                    new Uri("https://example.com"), TimeSpan.FromSeconds(4));
                var connection = listener.AcceptTcpClientAsync();
                Assert.AreSame(connection, await Task.WhenAny(connection, Task.Delay(5000)));
                using (var client = await connection)
                using (var stream = client.GetStream())
                {
                    var bytes = new byte[4096];
                    var length = await stream.ReadAsync(bytes, 0, bytes.Length);
                    Assert.IsTrue(length > 0);
                    if (https)
                    {
                        Assert.AreEqual(0x16, (int)bytes[0], "Expected TLS handshake");
                        Assert.IsFalse(Encoding.ASCII.GetString(bytes, 0, length).Contains("Proxy-Authorization"));
                    }
                    else
                    {
                        StringAssert.StartsWith(Encoding.ASCII.GetString(bytes, 0, length), "CONNECT");
                        foreach (var line in new[] { "HTTP/1.1 2", "00 OK\r\n\r\n" })
                        {
                            var data = Encoding.ASCII.GetBytes(line);
                            await stream.WriteAsync(data, 0, data.Length);
                        }
                    }
                }
                var report = await probe;
                Assert.IsNotNull(report.TcpMilliseconds);
                Assert.AreEqual(!https, report.IsSuccess);
                if (https) { Assert.IsNull(report.TlsMilliseconds); Assert.IsNull(report.ResponseCode); }
                else Assert.AreEqual(200, report.ResponseCode);
            }
            finally { listener.Stop(); }
        }
    }
}
