#nullable enable
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using YTray.Native;

namespace YTray.Tests
{
    [TestClass]
    public class WindowUpdatesTests
    {
        [TestMethod, TestCategory("ControlProtocol")]
        public void DirtyAndMoveBoundsStayInsideTheClient()
        {
            var client = new Rectangle(100, 200, 240, 180);
            var area = DxgiDamage.Include(client, Rectangle.Empty, new Rectangle(5, 5, 40, 40));
            Assert.IsTrue(area.IsEmpty);
            area = DxgiDamage.Include(client, area, new Rectangle(90, 210, 30, 10));
            Assert.AreEqual(new Rectangle(100, 210, 20, 10), area);
            area = DxgiDamage.Include(client, area, new Rectangle(300, 350, 100, 100));
            Assert.AreEqual(new Rectangle(100, 210, 240, 170), area);
            Assert.AreEqual(area, DxgiDamage.Include(client, area, new Rectangle(340, 280, 10, 10)));
        }

        [TestMethod, TestCategory("ControlProtocol")]
        public void ScaledCropCannotIncludeWindowBorders()
        {
            var bounds = new Rectangle(50, 90, 800, 600);
            var client = new Rectangle(58, 130, 784, 552);
            Assert.IsTrue(WindowUpdates.ContainsCrop(bounds, client, 400, new Rectangle(4, 20, 392, 276)));
            Assert.IsFalse(WindowUpdates.ContainsCrop(bounds, client, 400, new Rectangle(3, 20, 392, 276)));
            Assert.IsFalse(WindowUpdates.ContainsCrop(bounds, client, 400, new Rectangle(4, 19, 392, 276)));
            Assert.IsFalse(WindowUpdates.ContainsCrop(bounds, client, 400, new Rectangle(4, 20, 392, 277)));
        }

        [TestMethod, TestCategory("ControlProtocol")]
        public void UnscaledDirtyRectUsesWindowPixelsAndCropLocalPatchCoordinates()
        {
            using var image = new Bitmap(171, 97, PixelFormat.Format24bppRgb);
            for (int y = 0; y < image.Height; y++) for (int x = 0; x < image.Width; x++)
                image.SetPixel(x, y, Color.FromArgb(x * y % 255, x, y));
            var crop = new Rectangle(21, 9, 143, 79);
            var previous = WindowsNativeCapture.Format(image, 400, "dxgi_screen", crop);
            var baseline = (string)previous["_cropped_image"]!["data"]!;
            var region = new Rectangle(18, 7, 11, 13);
            using var dirty = image.Clone(region, image.PixelFormat);
            Assert.IsTrue(WindowUpdates.MergePixels(image, dirty, region.Location, null).IsEmpty);
            dirty.SetPixel(0, 1, Color.Red);
            dirty.SetPixel(10, 12, Color.Green);
            var changed = WindowUpdates.MergePixels(image, dirty, region.Location, null);
            Assert.AreEqual(new Rectangle(18, 8, 11, 12), changed);
            Assert.AreEqual(Color.Red.ToArgb(), image.GetPixel(18, 8).ToArgb());
            Assert.AreEqual(Color.Green.ToArgb(), image.GetPixel(28, 19).ToArgb());
            Assert.IsTrue(WindowUpdates.MergePixels(image, dirty, region.Location, null).IsEmpty);

            var result = WindowsNativeCapture.Format(image, 400, "dxgi_screen", crop);
            WindowUpdates.ApplyDelta(result, baseline, "first", null, image, crop, changed);
            var delta = result["image_delta"]!;
            Assert.AreEqual(0, delta.Value<int>("x"));
            Assert.AreEqual(0, delta.Value<int>("y"));
            Assert.AreEqual(8, delta.Value<int>("width"));
            Assert.AreEqual(11, delta.Value<int>("height"));
            using var stream = new MemoryStream(Convert.FromBase64String((string)result["_cropped_image"]!["data"]!));
            using var patch = new Bitmap(stream);
            for (int y = 0; y < patch.Height; y++) for (int x = 0; x < patch.Width; x++)
                Assert.AreEqual(image.GetPixel(crop.X + x, crop.Y + y), patch.GetPixel(x, y));
        }

        [TestMethod, TestCategory("ControlProtocol")]
        public void DeltasAreLosslessAndNeverReplaceTheVerificationFrame()
        {
            using var image = new Bitmap(140, 80, PixelFormat.Format24bppRgb);
            for (int y = 0; y < image.Height; y++) for (int x = 0; x < image.Width; x++)
                image.SetPixel(x, y, Color.FromArgb(x * y % 255, x, y));
            var original = WindowsNativeCapture.Encode(image);
            var baseline = original.Value<string>("data")!;
            var result = new JObject { ["image"] = original.DeepClone(), ["_cropped_image"] = original };
            WindowUpdates.ApplyDelta(result, baseline, "old", null);
            Assert.IsTrue(result["image_delta"]!.Value<bool>("unchanged"));
            Assert.IsNull(result["_cropped_image"]);
            Assert.AreEqual(baseline, result["image"]!.Value<string>("data"));

            image.SetPixel(139, 79, Color.Red);
            image.SetPixel(137, 75, Color.Blue);
            var fresh = WindowsNativeCapture.Encode(image);
            result = new JObject { ["image"] = fresh.DeepClone(), ["_cropped_image"] = fresh };
            WindowUpdates.ApplyDelta(result, baseline, "old", null);
            var delta = result["image_delta"]!;
            Assert.AreEqual("old", delta.Value<string>("base_state_id"));
            Assert.AreEqual(137, delta.Value<int>("x"));
            Assert.AreEqual(75, delta.Value<int>("y"));
            Assert.AreEqual(3, delta.Value<int>("width"));
            Assert.AreEqual(5, delta.Value<int>("height"));
            using var stream = new MemoryStream(Convert.FromBase64String((string)result["_cropped_image"]!["data"]!));
            using var patch = new Bitmap(stream);
            for (int y = 0; y < patch.Height; y++) for (int x = 0; x < patch.Width; x++)
                Assert.AreEqual(image.GetPixel(137 + x, 75 + y), patch.GetPixel(x, y));
            Assert.IsTrue(JToken.DeepEquals(fresh, result["image"]));

            image.SetPixel(0, 0, Color.White);
            var full = new JObject { ["_cropped_image"] = WindowsNativeCapture.Encode(image) };
            WindowUpdates.ApplyDelta(full, baseline, "old", null);
            Assert.IsNull(full["image_delta"], "A full-size change must return a standalone PNG.");
        }
    }
}
