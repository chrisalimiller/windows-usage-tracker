using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using UsageTracker.Core;
using UsageTracker.Native;
using static UsageTracker.Native.Win32;

namespace UsageTracker;

/// <summary>One provider's card in the side-by-side details panel, with all text already formatted.</summary>
internal sealed record PanelProvider(
    ProviderKind Kind,
    string Name,
    string? PlanLabel,
    string? UpdatedText,
    string SessionLabel,
    string WeeklyLabel,
    UsageWindow? Session,
    UsageWindow? Weekly,
    double? SessionPace,
    double? WeeklyPace,
    string SessionText,
    string WeeklyText,
    string? PaceDelta,
    IReadOnlyList<QuotaPool>? Pools,
    IReadOnlyList<(DateTimeOffset At, double Percent)> History,
    DateTimeOffset Now,
    string? Message,
    bool Dim);

/// <summary>
/// The Fluent Bento flyout panel that opens above the taskbar when you click the widget:
/// side-by-side provider cards with pace markers, reset times, optional quota pool breakdowns,
/// 5-hour trend sparklines, and a header Refresh button. Closes on Esc, outside click, or clicking
/// the widget again.
/// </summary>
internal sealed class DetailsPanel : IDisposable
{
    public const string WindowClass = "WindowsUsageTracker.Panel";

    private readonly IntPtr _instance;
    private readonly IntPtr _owner;
    private readonly PanelRenderer _renderer = new();
    private IntPtr _hwnd;
    private DateTime _hiddenAt = DateTime.MinValue;
    private IReadOnlyList<PanelProvider> _content = Array.Empty<PanelProvider>();
    private string? _headerUpdated;
    private bool _light;
    private RECT _anchor;
    private IntPtr _taskbar;
    private RectangleF _refreshButtonRect;
    private bool _refreshHover;
    private bool _trackingMouse;

    public DetailsPanel(IntPtr instance, IntPtr owner)
    {
        _instance = instance;
        _owner = owner;
    }

    /// <summary>Raised when the user clicks the Refresh button in the panel header.</summary>
    public event Action? RefreshRequested;

    public bool Visible => _hwnd != IntPtr.Zero && IsWindowVisible(_hwnd);

    /// <summary>Opens the panel above <paramref name="anchor"/>, or closes it if it's open.</summary>
    public void Toggle(RECT anchor, IntPtr taskbar)
    {
        if (Visible)
        {
            Hide();
            return;
        }

        // Clicking the widget while the panel is open first deactivates (and hides) the panel;
        // don't let that same click open it again.
        if (DateTime.UtcNow - _hiddenAt < TimeSpan.FromMilliseconds(400)) return;
        Show(anchor, taskbar);
    }

    public void SetContent(IReadOnlyList<PanelProvider> content, string? headerUpdated, bool lightTheme)
    {
        _content = content;
        _headerUpdated = headerUpdated;
        _light = lightTheme;
        if (Visible) Present(activate: false);
    }

    private void Show(RECT anchor, IntPtr taskbar)
    {
        if (anchor.Width <= 0) return;
        _anchor = anchor;
        _taskbar = taskbar;
        _refreshHover = false;
        _trackingMouse = false;
        if (_hwnd == IntPtr.Zero || !IsWindow(_hwnd))
        {
            _hwnd = CreateWindowExW(WS_EX_TOOLWINDOW | WS_EX_TOPMOST | WS_EX_LAYERED, WindowClass, "Usage details",
                WS_POPUP, 0, 0, 1, 1, _owner, IntPtr.Zero, _instance, IntPtr.Zero);
            if (_hwnd == IntPtr.Zero)
            {
                Log.Error($"Couldn't create the details panel (error {Marshal.GetLastWin32Error()})");
                return;
            }
        }

        Present(activate: true);
    }

    public void Hide()
    {
        if (!Visible) return;
        _refreshHover = false;
        _trackingMouse = false;
        ShowWindow(_hwnd, SW_HIDE);
        _hiddenAt = DateTime.UtcNow;
    }

    private void Present(bool activate)
    {
        var dpi = GetDpiForWindow(_taskbar != IntPtr.Zero ? _taskbar : _owner);
        var scale = (dpi == 0 ? 96 : dpi) / 96f;
        var palette = PanelPalette.For(_light);
        var (pixels, width, height, refreshRect) = _renderer.Render(_content, _headerUpdated, _refreshHover, scale, palette);
        _refreshButtonRect = refreshRect;

        // Above the widget, right-aligned with it, inside the monitor's work area. Below it if
        // the taskbar is at the top of the screen.
        var monitor = MonitorFromWindow(_taskbar != IntPtr.Zero ? _taskbar : _owner, MONITOR_DEFAULTTONEAREST);
        var info = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
        var work = GetMonitorInfoW(monitor, ref info) ? info.rcWork : new RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1080 };
        var margin = PanelRenderer.ShadowMargin(scale);
        var gap = (int)Math.Round(8 * scale);
        var x = _anchor.Right - width + margin;
        x = Math.Clamp(x, work.Left + gap - margin, Math.Max(work.Left, work.Right - width - gap + margin));
        var taskbarAtTop = _anchor.Top <= work.Top;
        var y = taskbarAtTop ? work.Top + gap - margin : work.Bottom - height - gap + margin;

        var screenDc = GetDC(IntPtr.Zero);
        var memDc = CreateCompatibleDC(screenDc);
        var bmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = width,
                biHeight = -height,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = BI_RGB,
            },
        };

        var bitmap = CreateDIBSection(memDc, ref bmi, DIB_RGB_COLORS, out var bits, IntPtr.Zero, 0);
        if (bitmap != IntPtr.Zero && bits != IntPtr.Zero)
        {
            var old = SelectObject(memDc, bitmap);
            CopyPixels(pixels, bits);
            var size = new SIZE { Cx = width, Cy = height };
            var source = new POINT();
            var dest = new POINT { X = x, Y = y };
            var blend = new BLENDFUNCTION { BlendOp = AC_SRC_OVER, SourceConstantAlpha = 255, AlphaFormat = AC_SRC_ALPHA };
            var destPtr = Marshal.AllocHGlobal(Marshal.SizeOf<POINT>());
            try
            {
                Marshal.StructureToPtr(dest, destPtr, false);
                if (!UpdateLayeredWindow(_hwnd, screenDc, destPtr, ref size, memDc, ref source, 0, ref blend, ULW_ALPHA))
                {
                    Log.Error($"UpdateLayeredWindow failed for the details panel (error {Marshal.GetLastWin32Error()})");
                }
            }
            finally
            {
                Marshal.FreeHGlobal(destPtr);
            }

            SelectObject(memDc, old);
            DeleteObject(bitmap);
        }

        DeleteDC(memDc);
        ReleaseDC(IntPtr.Zero, screenDc);

        if (activate)
        {
            SetWindowPos(_hwnd, HWND_TOPMOST, x, y, width, height, SWP_SHOWWINDOW);
            // Taking focus is what lets a click anywhere else close the panel (WM_ACTIVATE).
            if (!SetForegroundWindow(_hwnd)) Log.Verbose("Details panel couldn't take focus; click the widget again to close it");
        }
    }

    private static unsafe void CopyPixels(uint[] pixels, IntPtr bits)
    {
        fixed (uint* src = pixels)
        {
            Buffer.MemoryCopy(src, (void*)bits, pixels.Length * 4L, pixels.Length * 4L);
        }
    }

    private static (int X, int Y) ClientPoint(IntPtr lParam)
    {
        var raw = lParam.ToInt64();
        var x = (short)(raw & 0xFFFF);
        var y = (short)((raw >> 16) & 0xFFFF);
        return (x, y);
    }

    public IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_ACTIVATE:
                if ((wParam.ToInt64() & 0xFFFF) == WA_INACTIVE) Hide();
                return IntPtr.Zero;

            case WM_KEYDOWN:
                if (wParam.ToInt64() == VK_ESCAPE) Hide();
                return IntPtr.Zero;

            case WM_MOUSEMOVE:
                if (!_trackingMouse)
                {
                    var tme = new TRACKMOUSEEVENT
                    {
                        cbSize = (uint)Marshal.SizeOf<TRACKMOUSEEVENT>(),
                        dwFlags = TME_LEAVE,
                        hwndTrack = hwnd,
                    };
                    _trackingMouse = TrackMouseEvent(ref tme);
                }

                var (mx, my) = ClientPoint(lParam);
                var hover = _refreshButtonRect.Contains(mx, my);
                if (hover != _refreshHover)
                {
                    _refreshHover = hover;
                    if (Visible) Present(activate: false);
                }

                return IntPtr.Zero;

            case WM_MOUSELEAVE:
                _trackingMouse = false;
                if (_refreshHover)
                {
                    _refreshHover = false;
                    if (Visible) Present(activate: false);
                }

                return IntPtr.Zero;

            case WM_LBUTTONUP:
                var (cx, cy) = ClientPoint(lParam);
                if (_refreshButtonRect.Contains(cx, cy))
                {
                    RefreshRequested?.Invoke();
                }

                return IntPtr.Zero;

            case WM_NCHITTEST:
                return new IntPtr(HTCLIENT);
        }

        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        if (_hwnd != IntPtr.Zero && IsWindow(_hwnd)) DestroyWindow(_hwnd);
        _hwnd = IntPtr.Zero;
        _renderer.Dispose();
    }
}

internal sealed record PanelPalette(
    Color Background,
    Color Border,
    Color SubCard,
    Color SubCardBorder,
    Color ButtonBg,
    Color ButtonHover,
    Color Text,
    Color Muted,
    Color Divider,
    BandPalette Band)
{
    public static PanelPalette For(bool light) => light
        ? new PanelPalette(
            Background: Color.FromArgb(250, 249, 250, 252),
            Border: Color.FromArgb(28, 0, 0, 0),
            SubCard: Color.FromArgb(9, 0, 0, 0),
            SubCardBorder: Color.FromArgb(20, 0, 0, 0),
            ButtonBg: Color.FromArgb(12, 0, 0, 0),
            ButtonHover: Color.FromArgb(26, 0, 0, 0),
            Text: Color.FromArgb(255, 26, 26, 26),
            Muted: Color.FromArgb(255, 96, 96, 96),
            Divider: Color.FromArgb(20, 0, 0, 0),
            Band: BandPalette.For(lightTaskbar: true))
        : new PanelPalette(
            Background: Color.FromArgb(248, 38, 40, 46),
            Border: Color.FromArgb(30, 255, 255, 255),
            SubCard: Color.FromArgb(12, 255, 255, 255),
            SubCardBorder: Color.FromArgb(24, 255, 255, 255),
            ButtonBg: Color.FromArgb(16, 255, 255, 255),
            ButtonHover: Color.FromArgb(34, 255, 255, 255),
            Text: Color.FromArgb(255, 255, 255, 255),
            Muted: Color.FromArgb(255, 168, 173, 182),
            Divider: Color.FromArgb(26, 255, 255, 255),
            Band: BandPalette.For(lightTaskbar: false));
}

/// <summary>Draws the Fluent Bento side-by-side details panel card, with a soft shadow, into premultiplied pixels.</summary>
internal sealed class PanelRenderer : IDisposable
{
    private const string FontFamilyName = "Segoe UI";
    private readonly StringFormat _format;
    private readonly StringFormat _noWrap;
    private float _fontScale;
    private Font? _header;
    private Font? _title;
    private Font? _body;
    private Font? _bodyBold;
    private Font? _small;
    private Font? _micro;

    public PanelRenderer()
    {
        _format = (StringFormat)StringFormat.GenericTypographic.Clone();
        _format.FormatFlags |= StringFormatFlags.NoClip;
        _noWrap = (StringFormat)StringFormat.GenericTypographic.Clone();
        _noWrap.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.NoClip;
    }

    public static int ShadowMargin(float scale) => (int)Math.Round(12 * scale);

    // Layout constants, in 100%-scale pixels.
    private const float Pad = 14;
    private const float TopBarHeight = 24;
    private const float TopBarGap = 10;
    private const float ColGap = 10;
    private const float SingleColWidth = 268;
    private const float MultiColWidth = 176;
    private const float SubPad = 11;
    private const float CardHeaderHeight = 18;
    private const float MetricLabelHeight = 15;
    private const float BarHeight = 6;
    private const float ResetHeight = 14;
    private const float PoolRowHeight = 15;
    private const float SparkHeight = 24;
    private const float FooterHeight = 14;

    public (uint[] Pixels, int Width, int Height, RectangleF RefreshRect) Render(
        IReadOnlyList<PanelProvider> providers,
        string? headerUpdated,
        bool refreshHover,
        float scale,
        PanelPalette palette)
    {
        EnsureFonts(scale);
        var margin = ShadowMargin(scale);
        var count = Math.Max(1, providers.Count);
        var colWidth = (count == 1 ? SingleColWidth : MultiColWidth) * scale;
        var cardWidth = (int)Math.Ceiling(2 * Pad * scale + count * colWidth + (count - 1) * ColGap * scale);
        var subCardHeight = MeasureSubCardHeight(providers, colWidth, scale);
        var cardHeight = (int)Math.Ceiling(Pad * scale + TopBarHeight * scale + TopBarGap * scale + subCardHeight + Pad * scale);
        var width = cardWidth + 2 * margin;
        var height = cardHeight + 2 * margin;

        RectangleF refreshRect = RectangleF.Empty;
        var pixels = new uint[width * height];
        using (var bitmap = new Bitmap(width, height, PixelFormat.Format32bppPArgb))
        {
            using (var g = Graphics.FromImage(bitmap))
            {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

                var card = new RectangleF(margin, margin, cardWidth, cardHeight);
                var radius = 10 * scale;
                DrawShadow(g, card, radius, margin);
                using (var path = BandRenderer.RoundedRect(card, radius))
                using (var bg = new SolidBrush(palette.Background))
                using (var border = new Pen(palette.Border, Math.Max(1, scale)))
                {
                    g.FillPath(bg, path);
                    g.DrawPath(border, path);
                }

                refreshRect = DrawHeader(g, card, headerUpdated, refreshHover, scale, palette);
                var bodyY = card.Y + Pad * scale + TopBarHeight * scale + TopBarGap * scale;
                DrawCards(g, providers, card.X + Pad * scale, bodyY, colWidth, subCardHeight, scale, palette);
            }

            BandRenderer.CopyOut(bitmap, pixels, width, height);
        }

        return (pixels, width, height, refreshRect);
    }

    private RectangleF DrawHeader(Graphics g, RectangleF card, string? headerUpdated, bool refreshHover, float s, PanelPalette palette)
    {
        var x = card.X + Pad * s;
        var right = card.Right - Pad * s;
        var y = card.Y + Pad * s;

        TextNoWrap(g, "AI Usage", _header!, palette.Text, x, y + 1 * s);
        if (!string.IsNullOrWhiteSpace(headerUpdated))
        {
            var titleW = g.MeasureString("AI Usage", _header!, PointF.Empty, _noWrap).Width;
            TextNoWrap(g, "· " + headerUpdated, _small!, palette.Muted, x + titleW + 6 * s, y + 3 * s);
        }

        const string btnLabel = "↻ Refresh";
        var btnTextW = g.MeasureString(btnLabel, _small!, PointF.Empty, _noWrap).Width;
        var btnW = btnTextW + 14 * s;
        var btnH = 20 * s;
        var btnRect = new RectangleF(right - btnW, y, btnW, btnH);
        using (var path = BandRenderer.RoundedRect(btnRect, 5 * s))
        using (var bg = new SolidBrush(refreshHover ? palette.ButtonHover : palette.ButtonBg))
        {
            g.FillPath(bg, path);
        }

        TextNoWrap(g, btnLabel, _small!, refreshHover ? palette.Text : palette.Muted, btnRect.X + 7 * s, btnRect.Y + 2.5f * s);

        var divY = y + TopBarHeight * s;
        using (var div = new SolidBrush(palette.Divider))
        {
            g.FillRectangle(div, x, divY, right - x, Math.Max(1, s));
        }

        return btnRect;
    }

    private float MeasureSubCardHeight(IReadOnlyList<PanelProvider> providers, float colWidth, float s)
    {
        if (providers.Count == 0) return 44 * s;
        var max = 0f;
        foreach (var p in providers)
        {
            var h = MeasureProviderCard(p, colWidth, s);
            if (h > max) max = h;
        }

        return max;
    }

    private float MeasureProviderCard(PanelProvider p, float colWidth, float s)
    {
        var h = SubPad * s;
        h += CardHeaderHeight * s + 8 * s;
        // Two metric blocks: label + bar + reset line.
        h += 2 * (MetricLabelHeight * s + 4 * s + BarHeight * s + 5 * s + ResetHeight * s + 8 * s);
        if (p.Pools is { Count: > 1 } pools)
        {
            h += 6 * s + 1 + 4 * s + pools.Count * PoolRowHeight * s + 6 * s;
        }

        h += SparkHeight * s + 3 * s + FooterHeight * s;
        if (p.Message is { } m)
        {
            h += 6 * s + MessageHeight(m, colWidth - 2 * SubPad * s);
        }

        return h + SubPad * s;
    }

    private float MessageHeight(string message, float width)
    {
        using var probe = new Bitmap(1, 1);
        using var g = Graphics.FromImage(probe);
        return g.MeasureString(message, _micro!, (int)Math.Max(40, width), _format).Height;
    }

    private void DrawCards(Graphics g, IReadOnlyList<PanelProvider> providers, float startX, float topY, float colWidth, float cardHeight, float s, PanelPalette palette)
    {
        if (providers.Count == 0)
        {
            TextNoWrap(g, "Loading…", _body!, palette.Muted, startX, topY + 6 * s);
            return;
        }

        var x = startX;
        for (var i = 0; i < providers.Count; i++)
        {
            var rect = new RectangleF(x, topY, colWidth, cardHeight);
            DrawProviderCard(g, providers[i], rect, s, palette);
            x += colWidth + ColGap * s;
        }
    }

    private void DrawProviderCard(Graphics g, PanelProvider p, RectangleF card, float s, PanelPalette palette)
    {
        var band = palette.Band;
        var accent = band.Accent(p.Kind);

        using (var path = BandRenderer.RoundedRect(card, 7 * s))
        using (var bg = new SolidBrush(palette.SubCard))
        using (var border = new Pen(palette.SubCardBorder, Math.Max(1, s)))
        {
            g.FillPath(bg, path);
            g.DrawPath(border, path);
        }

        var x = card.X + SubPad * s;
        var right = card.Right - SubPad * s;
        var innerW = right - x;
        var y = card.Y + SubPad * s;

        // Card header: colored rounded mark + provider name + plan label on right.
        var mark = 8 * s;
        using (var markPath = BandRenderer.RoundedRect(new RectangleF(x, y + (CardHeaderHeight * s - mark) / 2f, mark, mark), 2 * s))
        using (var markBrush = new SolidBrush(accent))
        {
            g.FillPath(markBrush, markPath);
        }

        TextNoWrap(g, p.Name, _title!, palette.Text, x + mark + 6 * s, y);
        if (!string.IsNullOrWhiteSpace(p.PlanLabel))
        {
            var pw = g.MeasureString(p.PlanLabel, _micro!, PointF.Empty, _noWrap).Width;
            TextNoWrap(g, p.PlanLabel, _micro!, palette.Muted, right - pw, y + 2 * s);
        }

        y += CardHeaderHeight * s + 8 * s;

        // Primary & secondary usage meters with pace markers.
        y = DrawMetricBlock(g, p.SessionLabel, accent, p.Session, p.SessionPace, p.SessionText, p.Dim, x, right, y, s, palette);
        y = DrawMetricBlock(g, p.WeeklyLabel, accent, p.Weekly, p.WeeklyPace, p.WeeklyText, p.Dim, x, right, y, s, palette);

        // Optional multi-pool breakdown (e.g., Antigravity Gemini Models vs Claude & GPT).
        if (p.Pools is { Count: > 1 } pools)
        {
            y += 2 * s;
            using (var div = new SolidBrush(palette.Divider))
            {
                g.FillRectangle(div, x, y, innerW, Math.Max(1, s));
            }

            y += 5 * s;
            foreach (var pool in pools)
            {
                var summary = $"{Format.Percent(pool.Session)} · {Format.Percent(pool.Weekly)}";
                var sw = g.MeasureString(summary, _micro!, PointF.Empty, _noWrap).Width;
                var maxNameW = Math.Max(30 * s, innerW - sw - 6 * s);
                DrawTrimmed(g, pool.Name, _micro!, palette.Muted, new RectangleF(x, y, maxNameW, PoolRowHeight * s));
                TextNoWrap(g, summary, _micro!, p.Dim ? palette.Muted : palette.Text, right - sw, y);
                y += PoolRowHeight * s;
            }

            y += 6 * s;
        }

        // 5-hour sparkline + footer ("5h trend" + pace delta).
        var severity = p.Session is null ? Severity.Normal : Format.SeverityOf(p.Session.UsedPercent);
        var sparkColor = p.Dim ? palette.Muted : severity == Severity.Normal ? accent : band.BarFor(severity);
        DrawSpark(g, p.History, p.Now, new RectangleF(x, y, innerW, SparkHeight * s), sparkColor, palette, s);
        y += SparkHeight * s + 3 * s;

        TextNoWrap(g, "5h trend", _micro!, palette.Muted, x, y);
        if (!string.IsNullOrWhiteSpace(p.PaceDelta))
        {
            var dw = g.MeasureString(p.PaceDelta, _micro!, PointF.Empty, _noWrap).Width;
            var paceColor = p.PaceDelta.EndsWith("fast", StringComparison.Ordinal) ? band.Warning : palette.Muted;
            TextNoWrap(g, p.PaceDelta, _micro!, paceColor, right - dw, y);
        }

        y += FooterHeight * s;

        if (p.Message is { } message)
        {
            y += 6 * s;
            using var brush = new SolidBrush(band.Warning);
            g.DrawString(message, _micro!, brush, new RectangleF(x, y, innerW, 1000), _format);
        }
    }

    private float DrawMetricBlock(
        Graphics g,
        string label,
        Color accent,
        UsageWindow? window,
        double? pace,
        string resetText,
        bool dim,
        float x,
        float right,
        float y,
        float s,
        PanelPalette palette)
    {
        var band = palette.Band;
        var severity = window is null ? Severity.Normal : Format.SeverityOf(window.UsedPercent);
        var pctText = Format.Percent(window);
        var pctColor = window is null || dim ? palette.Muted : severity == Severity.Normal ? palette.Text : band.For(severity);

        TextNoWrap(g, label, _small!, palette.Muted, x, y);
        var pw = g.MeasureString(pctText, _bodyBold!, PointF.Empty, _noWrap).Width;
        TextNoWrap(g, pctText, _bodyBold!, pctColor, right - pw, y - 0.5f * s);
        y += MetricLabelHeight * s + 4 * s;

        var fill = window is null || dim ? palette.Muted : severity == Severity.Normal ? accent : band.BarFor(severity);
        var track = Color.FromArgb(40, palette.Text);
        BandRenderer.DrawBar(g, x, y, right - x, BarHeight * s, window?.UsedPercent, track, fill, pace, palette.Text);
        y += BarHeight * s + 5 * s;

        DrawTrimmed(g, resetText, _micro!, palette.Muted, new RectangleF(x, y, right - x, ResetHeight * s));
        return y + ResetHeight * s + 8 * s;
    }

    private static void DrawSpark(Graphics g, IReadOnlyList<(DateTimeOffset At, double Percent)> history, DateTimeOffset now, RectangleF r, Color color, PanelPalette palette, float s)
    {
        using (var baseline = new SolidBrush(palette.Divider))
        {
            g.FillRectangle(baseline, r.X, r.Bottom - Math.Max(1, s), r.Width, Math.Max(1, s));
        }

        if (history.Count < 2) return;

        var start = now - UsageHistory.Span;
        PointF At((DateTimeOffset At, double Percent) p)
        {
            var fx = (float)Math.Clamp((p.At - start).TotalSeconds / UsageHistory.Span.TotalSeconds, 0, 1);
            var fy = (float)Math.Clamp(p.Percent / 100, 0, 1);
            return new PointF(r.X + fx * r.Width, r.Bottom - 2 * s - fy * (r.Height - 4 * s));
        }

        var points = history.Select(At).ToArray();
        using (var area = new GraphicsPath())
        {
            area.AddLines(points);
            area.AddLine(points[^1], new PointF(points[^1].X, r.Bottom));
            area.AddLine(new PointF(points[^1].X, r.Bottom), new PointF(points[0].X, r.Bottom));
            area.CloseFigure();
            using var fill = new SolidBrush(Color.FromArgb(42, color));
            g.FillPath(fill, area);
        }

        using (var pen = new Pen(color, 1.5f * s) { LineJoin = LineJoin.Round })
        {
            g.DrawLines(pen, points);
        }

        var last = points[^1];
        var dot = 4.5f * s;
        using var dotBrush = new SolidBrush(color);
        g.FillEllipse(dotBrush, last.X - dot / 2, last.Y - dot / 2, dot, dot);
    }

    private static void DrawShadow(Graphics g, RectangleF card, float radius, int margin)
    {
        for (var i = margin; i > 0; i -= 2)
        {
            var spread = i;
            var r = new RectangleF(card.X - spread / 2f, card.Y - spread / 2f + margin / 4f, card.Width + spread, card.Height + spread);
            using var path = BandRenderer.RoundedRect(r, radius + spread / 2f);
            using var brush = new SolidBrush(Color.FromArgb(Math.Max(2, 14 - i), 0, 0, 0));
            g.FillPath(brush, path);
        }
    }

    private void TextNoWrap(Graphics g, string text, Font font, Color color, float x, float y)
    {
        using var brush = new SolidBrush(color);
        g.DrawString(text, font, brush, x, y, _noWrap);
    }

    private static void DrawTrimmed(Graphics g, string text, Font font, Color color, RectangleF rect)
    {
        using var fmt = (StringFormat)StringFormat.GenericTypographic.Clone();
        fmt.FormatFlags |= StringFormatFlags.NoWrap;
        fmt.Trimming = StringTrimming.EllipsisCharacter;
        using var brush = new SolidBrush(color);
        g.DrawString(text, font, brush, rect, fmt);
    }

    private void EnsureFonts(float scale)
    {
        if (_header is not null && Math.Abs(scale - _fontScale) < 0.01f) return;
        _header?.Dispose();
        _title?.Dispose();
        _body?.Dispose();
        _bodyBold?.Dispose();
        _small?.Dispose();
        _micro?.Dispose();
        _fontScale = scale;
        _header = new Font(FontFamilyName, 13.5f * scale, FontStyle.Bold, GraphicsUnit.Pixel);
        _title = new Font(FontFamilyName, 13f * scale, FontStyle.Bold, GraphicsUnit.Pixel);
        _body = new Font(FontFamilyName, 12f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
        _bodyBold = new Font(FontFamilyName, 12.5f * scale, FontStyle.Bold, GraphicsUnit.Pixel);
        _small = new Font(FontFamilyName, 11.5f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
        _micro = new Font(FontFamilyName, 10.5f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
    }

    public void Dispose()
    {
        _header?.Dispose();
        _title?.Dispose();
        _body?.Dispose();
        _bodyBold?.Dispose();
        _small?.Dispose();
        _micro?.Dispose();
        _format.Dispose();
        _noWrap.Dispose();
    }
}
