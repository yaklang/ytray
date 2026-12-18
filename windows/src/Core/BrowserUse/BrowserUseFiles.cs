#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace YTray.Core.BrowserUse
{
    // Paths stay on the desktop. Only file names, opaque references and sizes
    // go back to the caller. The extension holds the approved bytes in memory.
    internal static class BrowserUseFiles
    {
        private const int ChunkBytes = 144 * 1024;
        private const int BatchBytes = 8 * 1024 * 1024;

        internal static string[] Paths(JToken? value)
        {
            var invalid = new BrowserUseException("invalid_arguments", "Use 1–12 absolute local file paths on the YTray computer.");
            if (value is not JArray paths || paths.Count is < 1 or > 12) throw invalid;
            var result = new List<string>();
            foreach (var item in paths)
            {
                if (item.Type != JTokenType.String || item.Value<string>() is not string raw || raw.Length > 260
                    || raw.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format
                        || c == '\u2028' || c == '\u2029')) throw invalid;
                // WSL clients often provide the mounted form of a Windows path.
                var path = Regex.Replace(raw, @"^/mnt/([a-zA-Z])/", "$1:/").Replace('/', '\\');
                if (!Regex.IsMatch(path, @"^[A-Za-z]:\\") || path.Substring(3).Split('\\').Any(part =>
                    part.Length == 0 || part.EndsWith(".") || part.EndsWith(" ") || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                    || Regex.IsMatch(part, @"^(CON|AUX|PRN|NUL|COM\d|LPT\d)(\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)))
                    throw invalid;
                if (result.Contains(path, StringComparer.OrdinalIgnoreCase)) throw invalid;
                result.Add(path);
            }
            if (result.Sum(path => path.Length) > 1200) throw invalid;
            return result.ToArray();
        }

        private static (string Name, string Type, byte[] Data) Read(string path, int remaining)
        {
            var invalid = new BrowserUseException("file_unavailable", "Select nonempty regular local files, at most 8 MiB in total.");
            try
            {
                var drive = new DriveInfo(path.Substring(0, 3));
                if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram)) throw invalid;
                for (var part = path; !string.IsNullOrEmpty(part); part = Path.GetDirectoryName(part))
                    if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0) throw invalid;
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (stream.Length < 1 || stream.Length > remaining) throw invalid;
                var bytes = new byte[(int)stream.Length];
                for (var offset = 0; offset < bytes.Length;)
                {
                    var count = stream.Read(bytes, offset, bytes.Length - offset);
                    if (count == 0) throw invalid;
                    offset += count;
                }
                var name = Path.GetFileName(path);
                var mime = Path.GetExtension(name).ToLowerInvariant() switch
                {
                    ".webp" => "image/webp", ".md" => "text/markdown", ".avif" => "image/avif",
                    _ => System.Web.MimeMapping.GetMimeMapping(name).ToLowerInvariant(),
                };
                return (name, mime, bytes);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                or NotSupportedException or System.Security.SecurityException) { throw invalid; }
        }

        internal static async Task<JObject> ShareAsync(string[] paths, string capture, Func<Task<bool>> approve,
            Func<JObject, Task<JObject>> deliver, CancellationToken cancellation)
        {
            if (!await approve().ConfigureAwait(false))
                throw new BrowserUseException("file_access_denied", "File sharing was not approved. Do not retry automatically.");
            var remaining = BatchBytes;
            var files = new JArray();
            foreach (var path in paths)
            {
                cancellation.ThrowIfCancellationRequested();
                var (name, mime, bytes) = Read(path, remaining);
                remaining -= bytes.Length;
                var id = Guid.NewGuid().ToString("N");
                for (int offset = 0; offset < bytes.Length; offset += ChunkBytes)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var count = Math.Min(ChunkBytes, bytes.Length - offset);
                    var response = await deliver(new JObject
                    {
                        ["capture_id"] = capture, ["file_id"] = id, ["name"] = name, ["mime"] = mime,
                        ["size"] = bytes.Length, ["offset"] = offset, ["reset"] = files.Count == 0 && offset == 0,
                        ["data"] = Convert.ToBase64String(bytes, offset, count),
                    }).ConfigureAwait(false);
                    if (response["verification_required"] != null) return response;
                    if (response.Value<int?>("received") != offset + count)
                        throw new BrowserUseException("file_transfer_failed", "File transfer was interrupted. No file input was changed.");
                }
                files.Add(new JObject { ["file_id"] = id, ["name"] = name, ["size"] = bytes.Length, ["mime"] = mime });
            }
            return new JObject { ["files"] = files, ["status"] = "prepared" };
        }
    }
}
