#nullable enable
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Newtonsoft.Json.Linq;
using YTray.Core.SystemControl;

namespace YTray.Native
{
    // One worker, one foreground HWND, one short-lived client image. No pixels
    // outside the client are read, even when the dirty area spans multiple apps.
    internal sealed class WindowUpdates : IDisposable
    {
        private readonly object _sync = new object();
        private Timer? _idle;
        private DxgiDamage? _damage;
        private WindowsControlTarget? _target;
        private Rectangle _screen, _client, _crop;
        private int _maximum;
        private Bitmap? _image;
        private JObject? _encoded;
        private string? _stateId;

        internal static bool Eligible(WindowsControlTarget target) =>
            !target.IsOwned && !target.IsLayered && target.IsDisplayed && !target.IsCaptureRestricted
            && WindowsApplicationControl.IsForeground(target.Handle) && target.FindOccluder(IntPtr.Zero, 0) == IntPtr.Zero;

        internal static bool ContainsCrop(Rectangle bounds, Rectangle client, int maximum, Rectangle crop)
        {
            var scale = Math.Min(1.0, maximum / (double)Math.Max(bounds.Width, bounds.Height));
            var width = (int)Math.Round(bounds.Width * scale);
            var height = (int)Math.Round(bounds.Height * scale);
            return (long)crop.Left * bounds.Width >= (long)(client.Left - bounds.Left) * width
                && (long)crop.Top * bounds.Height >= (long)(client.Top - bounds.Top) * height
                && (long)crop.Right * bounds.Width <= (long)(client.Right - bounds.Left) * width
                && (long)crop.Bottom * bounds.Height <= (long)(client.Bottom - bounds.Top) * height;
        }

        internal JObject? Read(WindowsControlTarget target, Rectangle bounds, int maximum, Rectangle crop,
            string stateId, string? since, WaitHandle? cancellation, Action<string> stage)
        {
            lock (_sync) {
                var keep = false;
                try {
                    var screen = System.Windows.Forms.Screen.PrimaryScreen?.Bounds ?? Rectangle.Empty;
                    var client = WindowsNativeCapture.ClientBounds(target.Handle, bounds);
                    if (screen.Location != Point.Empty || client.IsEmpty || !screen.Contains(client)
                        || (long)bounds.Width * bounds.Height > 4096 * 2160 || !ContainsCrop(bounds, client, maximum, crop)
                        || !Eligible(target)) return null;
                    if (_target == null || _target.Handle != target.Handle || _target.Created != target.Created
                        || _target.Pid != target.Pid || !_target.Bounds.Equals(target.Bounds) || !_target.SameDisplay(target)
                        || _screen != screen || _client != client || _maximum != maximum || _crop != crop) Reset();
                    stage("capture_screen");
                    ControlCancellation.Check(cancellation);
                    _damage ??= new DxgiDamage(screen);
                    var baseline = since != null && since == _stateId ? (string?)_encoded?["_cropped_image"]?["data"] : null;
                    var area = _damage.Next(client, _image == null);
                    if (!area.IsEmpty) {
                        area = UpdatePixels(bounds, area, cancellation);
                        if (!area.IsEmpty) _encoded = WindowsNativeCapture.Format(_image!, maximum, "dxgi_screen", crop);
                    }
                    ControlCancellation.Check(cancellation);
                    target.Revalidate(requireGeometry: true);
                    if (!Eligible(target) || client != WindowsNativeCapture.ClientBounds(target.Handle, bounds)) return null;
                    _target = target; _screen = screen; _client = client; _maximum = maximum; _crop = crop;
                    var result = (JObject)_encoded!.DeepClone();
                    result["image_update"] = area.IsEmpty ? "unchanged" : area == client ? "full" : "partial";
                    if (baseline != null) {
                        var unscaled = Math.Max(bounds.Width, bounds.Height) <= maximum;
                        if (!area.IsEmpty) area.Offset(-bounds.Left, -bounds.Top);
                        ApplyDelta(result, baseline, since!, cancellation, unscaled ? _image : null, crop, area);
                    }
                    _stateId = stateId;
                    _idle ??= new Timer(_ => { lock (_sync) Reset(); }, null, Timeout.Infinite, Timeout.Infinite);
                    _idle.Change(5000, Timeout.Infinite);
                    keep = true;
                    return result;
                } catch (Exception e) when (e is ExternalException or InvalidOperationException or DllNotFoundException or EntryPointNotFoundException) {
                    // Lost output, unsupported adapter or duplication in use. Fall
                    // back to the existing window capture without any cached data.
                    return null;
                } finally { if (!keep) Reset(); }
            }
        }

        // Compare the actual output pixels after scaling, so interpolation at
        // a crop edge cannot leave stale pixels. Only replace the outgoing copy.
        internal static void ApplyDelta(JObject result, string previous, string since, WaitHandle? cancellation,
            Bitmap? unscaled = null, Rectangle crop = default, Rectangle changed = default)
        {
            var data = (string)result["_cropped_image"]!["data"]!;
            var delta = new JObject { ["base_state_id"] = since };
            if (data == previous) {
                delta["unchanged"] = true;
                result.Remove("_cropped_image");
            } else if (unscaled != null) {
                // Already compared these exact pixels before encoding. Avoid
                // decoding both PNGs again when no resampling took place.
                var part = Rectangle.Intersect(crop, changed);
                if (part.Width <= 0 || part.Height <= 0 || part == crop) return;
                if (!Patch(unscaled, part, crop.Location)) return;
            } else {
                using var oldStream = new MemoryStream(Convert.FromBase64String(previous));
                using var newStream = new MemoryStream(Convert.FromBase64String(data));
                using var before = new Bitmap(oldStream);
                using var after = new Bitmap(newStream);
                if (before.Size != after.Size) return;
                var area = WindowsClickVerification.FindChangedPixels(before, after, new Rectangle(Point.Empty, after.Size), cancellation).Bounds;
                if (area.IsEmpty || area.Size == after.Size) return;
                if (!Patch(after, area, Point.Empty)) return;
            }
            result["image_delta"] = delta;

            bool Patch(Bitmap source, Rectangle area, Point origin)
            {
                using var part = source.Clone(area, PixelFormat.Format24bppRgb);
                var patch = WindowsNativeCapture.Encode(part);
                // Account for the additional structured and text metadata.
                if (patch.Value<string>("data")!.Length + 320 >= data.Length) return false;
                result["_cropped_image"] = patch;
                delta["x"] = area.X - origin.X; delta["y"] = area.Y - origin.Y;
                delta["width"] = area.Width; delta["height"] = area.Height;
                return true;
            }
        }

        // Compositors can invalidate a whole client for a tiny update, or
        // continuously repaint identical pixels. Compare before PNG encoding.
        private Rectangle UpdatePixels(Rectangle bounds, Rectangle area, WaitHandle? cancellation)
        {
            if (_image == null) {
                _image = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb);
                WindowsNativeCapture.CopyArea(_image, bounds, area);
                return area;
            }
            // The second bitmap is only as large as this dirty region and is
            // released before PNG encoding, even for a full-client repaint.
            using var pixels = new Bitmap(area.Width, area.Height, PixelFormat.Format24bppRgb);
            WindowsNativeCapture.CopyArea(pixels, area, area);
            var changed = MergePixels(_image, pixels, new Point(area.Left - bounds.Left, area.Top - bounds.Top), cancellation);
            if (changed.IsEmpty) return Rectangle.Empty;
            changed.Offset(bounds.Location);
            return changed;
        }

        internal static Rectangle MergePixels(Bitmap image, Bitmap pixels, Point offset, WaitHandle? cancellation)
        {
            var local = new Rectangle(offset, pixels.Size);
            var changed = WindowsClickVerification.FindChangedPixels(image, pixels, local, cancellation, Point.Empty).Bounds;
            if (changed.IsEmpty) return Rectangle.Empty;
            using var graphics = Graphics.FromImage(image);
            graphics.SetClip(changed);
            graphics.DrawImageUnscaled(pixels, offset);
            return changed;
        }

        private void Reset()
        {
            _damage?.Dispose(); _damage = null;
            _image?.Dispose(); _image = null;
            _encoded = null; _target = null; _stateId = null;
        }

        public void Dispose() { lock (_sync) { _idle?.Dispose(); Reset(); } }
    }
}
