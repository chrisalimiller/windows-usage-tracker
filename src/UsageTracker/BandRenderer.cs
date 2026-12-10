using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using UsageTracker.Core;

namespace UsageTracker;

/// <summary>One provider's line in the taskbar widget.</summary>
internal sealed record BandRow(ProviderKind Kind, string Label, UsageWindow? Session, UsageWindow? Weekly, bool Dim, bool NeedsAttention);

/// <summary>Colors that read well on the current taskbar.</summary>
internal sealed record BandPalette(
    Color Text,
    Color Muted,
    Color Divider,
    Color Warning,
    Color Critical,
    Color Hover,
    Color Track,
    Color Fill,
    Color Claude,
    Color Codex,
    Color Google)
{
    public static BandPalette For(bool lightTaskbar) => lightTaskbar
        ? new BandPalette(
            Text: Color.FromArgb(255, 26, 26, 26),
            Muted: Color.FromArgb(150, 0, 0, 0),
            Divider: Color.FromArgb(28, 0, 0, 0),
            Warning: Color.FromArgb(255, 157, 93, 0),
            Critical: Color.FromArgb(255, 196, 43, 28),
            Hover: Color.FromArgb(18, 0, 0, 0),
            Track: Color.FromArgb(34, 0, 0, 0),
            Fill: Color.FromArgb(190, 0, 0, 0),
            Claude: Color.FromArgb(255, 198, 97, 63),
            Codex: Color.FromArgb(255, 66, 88, 214),
            Google: Color.FromArgb(255, 22, 138, 78))
        : new BandPalette(
            Text: Color.FromArgb(255, 255, 255, 255),
            Muted: Color.FromArgb(165, 255, 255, 255),
            Divider: Color.FromArgb(32, 255, 255, 255),
            Warning: Color.FromArgb(255, 255, 185, 0),
            Critical: Color.FromArgb(255, 255, 99, 97),
            Hover: Color.FromArgb(24, 255, 255, 255),
            Track: Color.FromArgb(48, 255, 255, 255),
            Fill: Color.FromArgb(225, 255, 255, 255),
            Claude: Color.FromArgb(255, 217, 119, 87),
            Codex: Color.FromArgb(255, 123, 147, 255),
            Google: Color.FromArgb(255, 52, 199, 123));

    public Color For(Severity severity) => severity switch
    {
        Severity.Critical => Critical,
        Severity.Warning => Warning,
        _ => Text,
    };

    public Color BarFor(Severity severity) => severity switch
    {
        Severity.Critical => Critical,
        Severity.Warning => Warning,
        _ => Fill,
    };

    /// <summary>A provider's bar: its brand color, turning amber or red as the limit gets close.</summary>
    public Color BarFor(Severity severity, ProviderKind kind) => severity == Severity.Normal ? Accent(kind) : BarFor(severity);

    public Color Accent(ProviderKind kind) => kind switch
    {
        ProviderKind.Claude => Claude,
        ProviderKind.Codex => Codex,
        ProviderKind.Google => Google,
        _ => Fill,
    };
}

/// <summary>How the widget is drawn this time.</summary>
/// <param name="Backing">
/// Opaque background colors, one per row from the top (scaled to the widget's height), copied from
/// the taskbar so the freed strip looks like the rest of it; null to stay transparent.
/// </param>
internal sealed record BandStyle(bool Compact, bool Hover, int[]? Backing);

/// <summary>
/// Draws the widget into a premultiplied 32-bit pixel buffer for UpdateLayeredWindow.
/// Full form (Option A — Side-by-Side Tiles): one 2-line tile per provider matching the Windows 11
/// taskbar clock height, with a left brand accent stripe, top "Name  5h%", and bottom "[bar]  7d%".
/// Compact form: one small ring per provider showing whichever limit is closer.
/// Text uses grayscale antialiasing because ClearType needs an opaque background.
/// </summary>
internal sealed class BandRenderer : IDisposable
{
    private const string FontFamilyName = "Segoe UI";

    private readonly StringFormat _format;
    private float _fontPx;
    private Font? _label;
    private Font? _secondary;
    private Font? _ringFont;

    public BandRenderer()
    {
        _format = (StringFormat)StringFormat.GenericTypographic.Clone();
        _format.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.NoClip;
    }

    private sealed record TileLayout(
        float PadX,
        float PillWidth,
        float PillGap,
        float DividerPad,
        float DividerWidth,
        float SecondaryValueWidth,
        float BarGap,
        float BarHeight,
        float TopLineHeight,
        float BottomLineHeight,
        float RowGap,
        float Top,
        float[] TileWidths,
        int Width);

    /// <summary>Width in pixels the full form needs at this height and scale.</summary>
    public int MeasureWidth(IReadOnlyList<BandRow> rows, int height, float scale) => ComputeLayout(rows, height, scale).Width;

    /// <summary>Width in pixels the compact form needs.</summary>
    public static int MeasureCompactWidth(IReadOnlyList<BandRow> rows, int height, float scale)
    {
        var count = Math.Max(1, rows.Count);
        var d = RingDiameter(height, scale);
        return (int)Math.Ceiling(count * d + (count - 1) * 6 * scale + 2 * 6 * scale);
    }

    private static float RingDiameter(int height, float scale) => Math.Min(30 * scale, height - 10 * scale);

    private static void FillRows(Graphics g, int[] colors, int width, int height)
    {
        var smoothing = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.None;
        var start = 0;
        while (start < height)
        {
            var color = colors[Math.Min(colors.Length - 1, start * colors.Length / height)];
            var end = start + 1;
            while (end < height && colors[Math.Min(colors.Length - 1, end * colors.Length / height)] == color) end++;
            using var brush = new SolidBrush(Color.FromArgb(color));
            g.FillRectangle(brush, 0, start, width, end - start);
            start = end;
        }

        g.SmoothingMode = smoothing;
    }

    /// <summary>Renders and returns premultiplied BGRA pixels, top-down, width * height.</summary>
    public uint[] Render(IReadOnlyList<BandRow> rows, int width, int height, float scale, BandPalette palette, BandStyle style)
    {
        var pixels = new uint[width * height];
        using (var bitmap = new Bitmap(width, height, PixelFormat.Format32bppPArgb))
        {
            using (var g = Graphics.FromImage(bitmap))
            {
                g.Clear(Color.Transparent);
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;

                if (style.Backing is { Length: > 0 } backing) FillRows(g, backing, width, height);

                var contentWidth = style.Compact ? MeasureCompactWidth(rows, height, scale) : MeasureWidth(rows, height, scale);
                var offset = Math.Max(0, (width - contentWidth) / 2f);

                if (style.Hover)
                {
                    var inset = 3 * scale;
                    using var path = RoundedRect(new RectangleF(offset + 1, inset, contentWidth - 2, height - 2 * inset), 5 * scale);
                    using var brush = new SolidBrush(palette.Hover);
                    g.FillPath(brush, path);
                }

                if (style.Compact) DrawCompact(g, rows, height, scale, palette, offset);
                else DrawFull(g, rows, height, scale, palette, offset);
            }

            CopyOut(bitmap, pixels, width, height);
        }

        // Layered windows let clicks fall through fully transparent pixels. An alpha of 1
        // keeps the whole widget clickable and hoverable without being visible.
        for (var i = 0; i < pixels.Length; i++)
        {
            if (pixels[i] >> 24 == 0) pixels[i] = 0x01000000;
        }

        return pixels;
    }

    private void DrawFull(Graphics g, IReadOnlyList<BandRow> rows, int height, float scale, BandPalette palette, float offset)
    {
        var layout = ComputeLayout(rows, height, scale);
        var blockHeight = layout.TopLineHeight + layout.RowGap + layout.BottomLineHeight;
        var dividerHeight = Math.Min(height - 14 * scale, Math.Max(16 * scale, blockHeight - 4 * scale));
        var dividerY = (height - dividerHeight) / 2f;
        var pillHeight = Math.Max(14 * scale, blockHeight - 4 * scale);
        var pillY = layout.Top + (blockHeight - pillHeight) / 2f;

        var x = offset + layout.PadX;
        for (var i = 0; i < rows.Count; i++)
        {
            if (i > 0)
            {
                x += layout.DividerPad;
                using (var divBrush = new SolidBrush(palette.Divider))
                {
                    g.FillRectangle(divBrush, x, dividerY, layout.DividerWidth, dividerHeight);
                }

                x += layout.DividerWidth + layout.DividerPad;
            }

            var row = rows[i];
            var tileWidth = layout.TileWidths[i];
            var primary = row.Session ?? row.Weekly;
            var secondary = row.Session is not null ? row.Weekly : null;
            var worst = WorstWindow(row.Session, row.Weekly);

            // Left vertical brand accent stripe (shifts to amber/red on high usage or warning state).
            var pillColor = row.NeedsAttention
                ? palette.Warning
                : worst is null || row.Dim
                    ? palette.Muted
                    : palette.BarFor(Format.SeverityOf(worst.UsedPercent), row.Kind);
            using (var pillPath = RoundedRect(new RectangleF(x, pillY, layout.PillWidth, pillHeight), layout.PillWidth / 2f))
            using (var pillBrush = new SolidBrush(pillColor))
            {
                g.FillPath(pillBrush, pillPath);
            }

            var contentX = x + layout.PillWidth + layout.PillGap;
            var contentRight = x + tileWidth;

            // Top line: provider name on the left, primary percentage right-aligned.
            var labelColor = row.NeedsAttention ? palette.Warning : row.Dim ? palette.Muted : palette.Text;
            DrawText(g, row.Label, _label!, labelColor, contentX, layout.Top);

            var primaryText = Format.Percent(primary);
            var primarySeverity = primary is null ? Severity.Normal : Format.SeverityOf(primary.UsedPercent);
            var primaryColor = primary is null || row.Dim ? palette.Muted : palette.For(primarySeverity);
            var primaryWidth = g.MeasureString(primaryText, _label!, PointF.Empty, _format).Width;
            DrawText(g, primaryText, _label!, primaryColor, contentRight - primaryWidth, layout.Top);

            // Bottom line: meter bar for primary window + secondary (weekly) percentage right-aligned.
            var bottomY = layout.Top + layout.TopLineHeight + layout.RowGap;
            var secondaryText = Format.Percent(secondary);
            var secondarySeverity = secondary is null ? Severity.Normal : Format.SeverityOf(secondary.UsedPercent);
            var secondaryColor = secondary is null || row.Dim
                ? palette.Muted
                : secondarySeverity == Severity.Normal
                    ? palette.Muted
                    : palette.For(secondarySeverity);
            var secondaryWidth = g.MeasureString(secondaryText, _secondary!, PointF.Empty, _format).Width;
            DrawText(g, secondaryText, _secondary!, secondaryColor, contentRight - secondaryWidth, bottomY);

            var barWidth = Math.Max(18 * scale, (contentRight - layout.SecondaryValueWidth - layout.BarGap) - contentX);
            var barY = bottomY + (layout.BottomLineHeight - layout.BarHeight) / 2f + 0.5f * scale;
            var barFill = primary is null || row.Dim ? palette.Muted : palette.BarFor(primarySeverity, row.Kind);
            DrawBar(g, contentX, barY, barWidth, layout.BarHeight, primary?.UsedPercent, palette.Track, barFill, tick: null, tickColor: palette.Text);

            x += tileWidth;
        }
    }

    private static UsageWindow? WorstWindow(UsageWindow? a, UsageWindow? b)
    {
        if (a is null) return b;
        if (b is null) return a;
        return b.UsedPercent > a.UsedPercent ? b : a;
    }

    /// <summary>A rounded bar with an optional tick; shared with the details panel.</summary>
    internal static void DrawBar(Graphics g, float x, float y, float width, float height, double? percent, Color track, Color fill, double? tick, Color tickColor)
    {
        var radius = height / 2f;
        using (var trackPath = RoundedRect(new RectangleF(x, y, width, height), radius))
        using (var trackBrush = new SolidBrush(track))
        {
            g.FillPath(trackBrush, trackPath);
        }

        if (percent is { } p && p > 0)
        {
            var w = Math.Max(height, (float)(width * Math.Min(100, p) / 100));
            using var fillPath = RoundedRect(new RectangleF(x, y, w, height), radius);
            using var fillBrush = new SolidBrush(fill);
            g.FillPath(fillBrush, fillPath);
        }

        if (tick is { } t)
        {
            var tx = x + (float)(width * Math.Clamp(t, 0, 1));
            var tw = Math.Max(1.5f, height * 0.35f);
            using var tickBrush = new SolidBrush(tickColor);
            g.FillRectangle(tickBrush, tx - tw / 2, y - height * 0.45f, tw, height * 1.9f);
        }
    }

    private void DrawCompact(Graphics g, IReadOnlyList<BandRow> rows, int height, float scale, BandPalette palette, float offset)
    {
        var d = RingDiameter(height, scale);
        var stroke = 3.5f * scale;
        EnsureRingFont(d * 0.36f);
        var x = offset + 6 * scale;
        var y = (height - d) / 2f;
        foreach (var row in rows)
        {
            var worst = WorstWindow(row.Session, row.Weekly);
            var rect = new RectangleF(x + stroke / 2, y + stroke / 2, d - stroke, d - stroke);
            using (var trackPen = new Pen(palette.Track, stroke))
            {
                g.DrawEllipse(trackPen, rect);
            }

            if (worst is not null && worst.UsedPercent > 0)
            {
                var color = row.Dim ? palette.Muted : palette.BarFor(Format.SeverityOf(worst.UsedPercent), row.Kind);
                using var pen = new Pen(color, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawArc(pen, rect, -90, (float)(360 * Math.Min(100, worst.UsedPercent) / 100));
            }

            var letter = row.Kind switch
            {
                ProviderKind.Claude => "C",
                ProviderKind.Codex => "X",
                ProviderKind.Google => "G",
                _ => "?",
            };
            var size = g.MeasureString(letter, _ringFont!, PointF.Empty, _format);
            DrawText(g, letter, _ringFont!, row.NeedsAttention ? palette.Warning : palette.Accent(row.Kind),
                x + (d - size.Width) / 2, y + (d - size.Height) / 2);
            x += d + 6 * scale;
        }
    }

    private void DrawText(Graphics g, string text, Font font, Color color, float x, float y)
    {
        using var brush = new SolidBrush(color);
        g.DrawString(text, font, brush, x, y, _format);
    }

    private TileLayout ComputeLayout(IReadOnlyList<BandRow> rows, int height, float scale)
    {
        var rowGap = 1f * scale;
        // 11.5px at 100% matches the Windows 11 taskbar clock rhythm; shrink only if taskbar is unusually short.
        var fontPx = Math.Min(11.5f * scale, (height - 10 * scale - rowGap) / 2.55f);
        fontPx = Math.Max(fontPx, 8f);
        EnsureFonts(fontPx);

        using var probe = new Bitmap(1, 1, PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(probe);
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

        float Measure(string s, Font f) => g.MeasureString(s, f, PointF.Empty, _format).Width;

        var topLineHeight = _label!.GetHeight(g);
        var bottomLineHeight = _secondary!.GetHeight(g);
        var primaryValueWidth = Measure("100%", _label!);
        var secondaryValueWidth = Measure("100%", _secondary!);

        var padX = 8f * scale;
        var pillWidth = Math.Max(2.5f, 3f * scale);
        var pillGap = 5f * scale;
        var dividerPad = 7f * scale;
        var dividerWidth = Math.Max(1f, MathF.Round(scale));
        var barGap = 5f * scale;
        var barHeight = Math.Max(3f, 4f * scale);
        var minBarWidth = 40f * scale;
        var minTopGap = 7f * scale;

        var tileWidths = new float[rows.Count];
        var totalTiles = 0f;
        for (var i = 0; i < rows.Count; i++)
        {
            var labelW = Measure(rows[i].Label, _label!);
            var topNeeded = labelW + minTopGap + primaryValueWidth;
            var bottomNeeded = minBarWidth + barGap + secondaryValueWidth;
            var contentW = Math.Max(topNeeded, bottomNeeded);
            tileWidths[i] = pillWidth + pillGap + contentW;
            totalTiles += tileWidths[i];
        }

        if (rows.Count == 0)
        {
            totalTiles = pillWidth + pillGap + Measure("Claude", _label!) + minTopGap + primaryValueWidth;
        }

        var dividersTotal = rows.Count > 1 ? (rows.Count - 1) * (2 * dividerPad + dividerWidth) : 0f;
        var width = (int)Math.Ceiling(2 * padX + totalTiles + dividersTotal);
        var block = topLineHeight + rowGap + bottomLineHeight;
        var top = (height - block) / 2f;

        return new TileLayout(
            padX,
            pillWidth,
            pillGap,
            dividerPad,
            dividerWidth,
            secondaryValueWidth,
            barGap,
            barHeight,
            topLineHeight,
            bottomLineHeight,
            rowGap,
            top,
            tileWidths,
            width);
    }

    private void EnsureFonts(float px)
    {
        if (_label is not null && Math.Abs(px - _fontPx) < 0.01f) return;
        _label?.Dispose();
        _secondary?.Dispose();
        _fontPx = px;
        _label = new Font(FontFamilyName, px, FontStyle.Bold, GraphicsUnit.Pixel);
        _secondary = new Font(FontFamilyName, Math.Max(7.5f, px * 0.91f), FontStyle.Regular, GraphicsUnit.Pixel);
    }

    private float _ringFontPx;

    private void EnsureRingFont(float px)
    {
        if (_ringFont is not null && Math.Abs(px - _ringFontPx) < 0.01f) return;
        _ringFont?.Dispose();
        _ringFontPx = px;
        _ringFont = new Font(FontFamilyName, px, FontStyle.Bold, GraphicsUnit.Pixel);
    }

    internal static void CopyOut(Bitmap bitmap, uint[] pixels, int width, int height)
    {
        var rect = new Rectangle(0, 0, width, height);
        var data = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
        try
        {
            unsafe
            {
                fixed (uint* dst = pixels)
                {
                    for (var y = 0; y < height; y++)
                    {
                        var src = (void*)(data.Scan0 + y * data.Stride);
                        Buffer.MemoryCopy(src, dst + y * width, width * 4L, width * 4L);
                    }
                }
            }
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }

    internal static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        var d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        var path = new GraphicsPath();
        if (d <= 0)
        {
            path.AddRectangle(r);
            return path;
        }

        path.AddArc(r.Left, r.Top, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Top, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public void Dispose()
    {
        _label?.Dispose();
        _secondary?.Dispose();
        _ringFont?.Dispose();
        _format.Dispose();
    }
}
