#nullable enable
using System;

namespace YTray.Models
{
    public enum BrowserEnvironmentNetwork { LaunchChoice, Direct, SavedProxy }
    public enum BrowserEnvironmentColorScheme { Default, Light, Dark }
    public enum BrowserEnvironmentMotion { Default, Normal, Reduced }
    public enum BrowserEnvironmentWebRtc { Default, PublicInterfaceOnly, DisableNonProxiedUdp }
    public enum BrowserEnvironmentCookies { Default, BlockThirdParty }
    public enum BrowserEnvironmentPermission { Default, Ask, Block }

    public readonly struct WindowSize : IEquatable<WindowSize>
    {
        public int Width { get; }
        public int Height { get; }
        [Newtonsoft.Json.JsonConstructor]
        public WindowSize(int width, int height) => (Width, Height) = (width, height);
        public bool Equals(WindowSize other) => Width == other.Width && Height == other.Height;
        public override bool Equals(object? obj) => obj is WindowSize other && Equals(other);
        public override int GetHashCode() => (Width, Height).GetHashCode();
    }

    public sealed class BrowserEnvironment
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public string Name { get; set; } = "";
        public Guid? RuntimeId { get; set; }
        public string Language { get; set; } = "";
        public string TimeZone { get; set; } = "";
        public int? WindowWidth { get; set; }
        public int? WindowHeight { get; set; }
        public int? ViewportWidth { get; set; }
        public int? ViewportHeight { get; set; }
        public BrowserEnvironmentNetwork Network { get; set; }
        public Guid? ProxyPresetId { get; set; }
        public bool RandomizeOnLaunch { get; set; }
        public string[]? RegionCandidates { get; set; }
        public WindowSize[]? WindowCandidates { get; set; }
        public double? PixelRatio { get; set; }
        public BrowserEnvironmentColorScheme ColorScheme { get; set; }
        public BrowserEnvironmentMotion Motion { get; set; }
        public BrowserEnvironmentWebRtc WebRtc { get; set; }
        public BrowserEnvironmentCookies Cookies { get; set; }
        public BrowserEnvironmentPermission Location { get; set; }
        public BrowserEnvironmentPermission Camera { get; set; }
        public BrowserEnvironmentPermission Microphone { get; set; }

        internal bool RequiresPageEmulation => !string.IsNullOrWhiteSpace(TimeZone) || ViewportWidth != null || PixelRatio != null
            || ColorScheme != BrowserEnvironmentColorScheme.Default || Motion != BrowserEnvironmentMotion.Default;

        public BrowserEnvironment Clone()
        {
            var copy = (BrowserEnvironment)MemberwiseClone();
            copy.Name = Name ?? "";
            copy.RegionCandidates = (string[]?)RegionCandidates?.Clone();
            copy.WindowCandidates = (WindowSize[]?)WindowCandidates?.Clone();
            copy.Language = Language ?? "";
            copy.TimeZone = TimeZone ?? "";
            return copy;
        }
    }
}
