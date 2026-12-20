using System.Drawing.Drawing2D;
using PaperlessAgent.Host.Presentation;

namespace PaperlessAgent.Tray;

/// <summary>
/// Notification area icons drawn at the system small-icon size (high DPI aware): a document
/// glyph with a colored status dot that reads well on dark and light taskbars.
/// </summary>
internal sealed class TrayIcons : IDisposable
{
    private readonly Dictionary<TrayState, Icon> _icons = [];

    public Icon Get(TrayState state)
    {
        if (!_icons.TryGetValue(state, out var icon))
        {
            icon = Create(state, SystemInformation.SmallIconSize.Width);
            _icons[state] = icon;
        }

        return icon;
    }

    private static Color DotColor(TrayState state) => state switch
    {
        TrayState.Connected => Color.FromArgb(0x17, 0x9C, 0x52),
        TrayState.Syncing => Color.FromArgb(0x1E, 0x88, 0xE5),
        TrayState.Paused => Color.FromArgb(0x9E, 0x9E, 0x9E),
        TrayState.Offline => Color.FromArgb(0xF5, 0x9E, 0x0B),
        TrayState.PairingRequired => Color.FromArgb(0xF5, 0x9E, 0x0B),
        _ => Color.FromArgb(0xD3, 0x2F, 0x2F),
    };

    private static Icon Create(TrayState state, int size)
    {
        using var bitmap = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            var s = size / 16f;

            // Document with folded corner, white fill and dark outline (visible on both themes).
            using var outline = new Pen(Color.FromArgb(0x26, 0x32, 0x38), Math.Max(1f, s));
            using var paper = new SolidBrush(Color.White);
            var doc = new[]
            {
                new PointF(2 * s, 1 * s), new PointF(9 * s, 1 * s), new PointF(12 * s, 4 * s),
                new PointF(12 * s, 14 * s), new PointF(2 * s, 14 * s),
            };
            g.FillPolygon(paper, doc);
            g.DrawPolygon(outline, doc);
            g.DrawLine(outline, 4 * s, 6 * s, 10 * s, 6 * s);
            g.DrawLine(outline, 4 * s, 8.5f * s, 10 * s, 8.5f * s);

            // Status dot.
            using var dot = new SolidBrush(DotColor(state));
            using var ring = new Pen(Color.White, Math.Max(1f, s));
            var r = new RectangleF(8.5f * s, 8.5f * s, 7 * s, 7 * s);
            g.FillEllipse(dot, r);
            g.DrawEllipse(ring, r);
            if (state == TrayState.Paused)
            {
                using var bars = new SolidBrush(Color.White);
                g.FillRectangle(bars, 10.6f * s, 10.4f * s, 1.1f * s, 3.2f * s);
                g.FillRectangle(bars, 12.4f * s, 10.4f * s, 1.1f * s, 3.2f * s);
            }
        }

        var handle = bitmap.GetHicon();
        using var temp = Icon.FromHandle(handle);
        var icon = (Icon)temp.Clone();
        NativeMethods.DestroyIcon(handle);
        return icon;
    }

    public void Dispose()
    {
        foreach (var icon in _icons.Values)
        {
            icon.Dispose();
        }

        _icons.Clear();
    }
}

internal static partial class NativeMethods
{
    [System.Runtime.InteropServices.LibraryImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    internal static partial bool DestroyIcon(IntPtr handle);
}
