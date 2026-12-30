#nullable enable
using System;
using System.Windows;
using System.Windows.Controls;

namespace YTray.Views
{
    // Measures the available content area in device-independent units. Only changes
    // to a layout category should rearrange panes while dragging a window edge.
    internal readonly struct WorkspaceLayout
    {
        private const double TileWidth = 290;
        private const double RailWidth = 260;
        private const double EditorWidth = 520;
        internal const double SplitPaneWidth = RailWidth + EditorWidth;
        internal bool SinglePane { get; }
        internal bool Compact { get; }
        internal bool Wide { get; }
        internal bool Short { get; }
        internal bool CompactHeader { get; }
        internal bool IconsOnly { get; }
        internal int Columns { get; }

        internal WorkspaceLayout(double width, double height)
        {
            SinglePane = width < SplitPaneWidth;
            Compact = width < 3 * TileWidth + 24;
            Wide = width >= 2 * EditorWidth;
            Short = height < 650;
            CompactHeader = width < 2 * TileWidth;
            IconsOnly = width < EditorWidth;
            Columns = TileColumns(width);
        }

        internal static int TileColumns(double width) => Math.Max(1, Math.Min(3, (int)(width / TileWidth)));

        internal static void Observe(FrameworkElement owner, Action<WorkspaceLayout> apply)
        {
            WorkspaceLayout? previous = null;
            owner.SizeChanged += (_, args) =>
            {
                var next = new WorkspaceLayout(args.NewSize.Width, args.NewSize.Height);
                if (previous.HasValue && previous.Value.Equals(next)) return;
                previous = next;
                apply(next);
            };
        }

        internal static void ShowDetails(FrameworkElement details, bool fullWidth)
        {
            Grid.SetColumn(details, fullWidth ? 0 : 2);
            Grid.SetColumnSpan(details, fullWidth ? 3 : 1);
        }

        internal static void ArrangeCards(FrameworkElement first, FrameworkElement second, bool stacked)
        {
            Grid.SetColumnSpan(first, stacked ? 3 : 1);
            ShowDetails(second, stacked);
            Grid.SetRow(second, stacked ? 1 : 0);
            second.Margin = new Thickness(0, stacked ? 12 : 0, 0, 0);
        }
    }

    // Nested model-to-control assignments must not become user edits.
    internal sealed class FormUpdate
    {
        private int _depth;
        public bool Active => _depth != 0;
        public void Run(Action assign)
        {
            _depth++;
            try { assign(); }
            finally { _depth--; }
        }
    }
}
