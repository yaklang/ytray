#nullable enable
using System;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace YTray.Core
{
    // A successful CONNECT changes protocols immediately after the blank line.
    // Do not buffer past it: the caller hands the same stream to SslStream.
    internal sealed class ProbeHttpResponse
    {
        private const int MaxBody = 65536;
        private readonly Stream _stream;
        private readonly CancellationToken _token;
        private readonly byte[] _octet = new byte[1];
        private int _remainingMetadata = 16384;

        private ProbeHttpResponse(Stream stream, CancellationToken token)
        {
            _stream = stream;
            _token = token;
        }

        public static async Task<(byte[] Header, byte[] Body)> ReadAsync(Stream stream, bool readBody, CancellationToken token)
        {
            var reader = new ProbeHttpResponse(stream, token);
            while (true)
            {
                var status = await reader.LineAsync().ConfigureAwait(false);
                var header = Encoding.ASCII.GetBytes(status + "\r\n");
                var code = ProxyConnectivityChecker.InterpretResponse(header, false).ResponseCode;
                var fields = new System.Collections.Generic.List<string>();
                while (await reader.LineAsync().ConfigureAwait(false) is string line && line.Length > 0)
                    fields.Add(line);
                if (code >= 100 && code < 200 && code != 101) continue;
                if (!readBody || code != 200) return (header, Array.Empty<byte>());

                string[] Values(string name) => fields.Where(field => field.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase))
                    .SelectMany(field => field.Substring(name.Length + 1).Split(',')).Select(value => value.Trim()).ToArray();
                var transfers = Values("Transfer-Encoding").Select(value => value.ToLowerInvariant()).ToArray();
                var lengths = Values("Content-Length").Distinct().ToArray();
                using var body = new MemoryStream();
                if (transfers.Length > 0)
                {
                    if (transfers.Last() != "chunked" || transfers.Length > 2 ||
                        (transfers.Length == 2 && transfers[0] != "gzip"))
                        throw new InvalidDataException("不支持的 HTTP 传输编码");
                    await reader.ChunksAsync(body).ConfigureAwait(false);
                    if (transfers[0] == "gzip")
                    {
                        body.Position = 0;
                        using var gzip = new GZipStream(body, CompressionMode.Decompress);
                        using var decoded = new MemoryStream();
                        await CopyAsync(gzip, decoded, null, token).ConfigureAwait(false);
                        return (header, decoded.ToArray());
                    }
                }
                else
                {
                    int? length = null;
                    if (lengths.Length > 0)
                    {
                        if (lengths.Length != 1 || !int.TryParse(lengths[0], NumberStyles.None, CultureInfo.InvariantCulture, out var count))
                            throw new InvalidDataException("无效的 Content-Length");
                        length = count;
                    }
                    await CopyAsync(stream, body, length, token).ConfigureAwait(false);
                }
                return (header, body.ToArray());
            }
        }

        private async Task<string> LineAsync()
        {
            var line = new StringBuilder();
            while (_remainingMetadata-- > 0)
            {
                if (await _stream.ReadAsync(_octet, 0, 1, _token).ConfigureAwait(false) != 1)
                    throw new InvalidDataException("HTTP 响应不完整");
                if (_octet[0] == '\r')
                {
                    if (await _stream.ReadAsync(_octet, 0, 1, _token).ConfigureAwait(false) != 1 || _octet[0] != '\n')
                        throw new InvalidDataException("HTTP 行结尾无效");
                    return line.ToString();
                }
                if (_octet[0] == '\n') throw new InvalidDataException("缺少 HTTP 回车符");
                line.Append((char)_octet[0]);
            }
            throw new InvalidDataException("HTTP 响应头超出大小限制");
        }

        private async Task ChunksAsync(MemoryStream body)
        {
            while (true)
            {
                var line = await LineAsync().ConfigureAwait(false);
                if (!int.TryParse(line.Split(';')[0].Trim(), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture,
                    out var size) || size < 0) throw new InvalidDataException("分块大小无效");
                if (size == 0)
                {
                    while ((await LineAsync().ConfigureAwait(false)).Length > 0) { /* trailers */ }
                    return;
                }
                await CopyAsync(_stream, body, size, _token).ConfigureAwait(false);
                if ((await LineAsync().ConfigureAwait(false)).Length != 0)
                    throw new InvalidDataException("分块结尾无效");
            }
        }

        private static async Task CopyAsync(Stream source, MemoryStream output, int? length, CancellationToken token)
        {
            if (length > MaxBody - output.Length) throw new InvalidDataException("响应超出大小限制");
            var buffer = new byte[Math.Min(4096, length ?? 4096)];
            while (length != 0)
            {
                int read = await source.ReadAsync(buffer, 0, Math.Min(length ?? buffer.Length, buffer.Length), token).ConfigureAwait(false);
                if (read == 0)
                {
                    if (length.HasValue) throw new InvalidDataException("出口数据不完整");
                    return;
                }
                if (output.Length + read > MaxBody) throw new InvalidDataException("响应超出大小限制");
                output.Write(buffer, 0, read);
                length -= read;
            }
        }
    }
}
