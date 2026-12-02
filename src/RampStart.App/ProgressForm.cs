using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using RampStart.Core.Engine;

namespace RampStart.App;

/// <summary>
/// Small read-only progress panel in the bottom-right corner for pre-flight and post-flight.
/// It must never get in the way: it never activates or takes focus, and it is click-through
/// (layered + WS_EX_TRANSPARENT), so mouse input always reaches whatever is underneath.
/// </summary>
internal sealed class ProgressForm : Form
{
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WM_MOUSEACTIVATE = 0x0021;
    private const int WM_NCHITTEST = 0x0084;
    private const int MA_NOACTIVATE = 3;
    private const int HTTRANSPARENT = -1;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_ROUND = 2;

    private const int VisibleSteps = 6;

    private static readonly Color Back = Color.FromArgb(0x20, 0x20, 0x20);
    private static readonly Color Fore = Color.FromArgb(0xF3, 0xF3, 0xF3);
    private static readonly Color Dim = Color.FromArgb(0x9A, 0x9A, 0x9A);
    private static readonly Color Track = Color.FromArgb(0x3A, 0x3A, 0x3A);
    private static readonly Color Accent = Color.FromArgb(0x4C, 0xC2, 0xFF);
    private static readonly Color Green = Color.FromArgb(0x6C, 0xCB, 0x5F);
    private static readonly Color Amber = Color.FromArgb(0xFC, 0xE1, 0x00);
    private static readonly Color Red = Color.FromArgb(0xFF, 0x99, 0xA4);

    private readonly System.Windows.Forms.Timer _hideTimer = new();
    private ProgressUpdate? _update;
    private Font? _titleFont, _bodyFont, _smallFont, _iconFont;
    private float _k = 1f;

    public ProgressForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None; // sized by hand from DeviceDpi
        BackColor = Back;
        Opacity = 0.96; // makes WinForms create a layered window, which WS_EX_TRANSPARENT needs for click-through
        DoubleBuffered = true;
        Text = "RampStart";
        _hideTimer.Tick += (_, _) => { _hideTimer.Stop(); Hide(); };
        CreateFonts();
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            // Topmost via the style rather than the TopMost property, which can activate the window.
            cp.ExStyle |= WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT;
            return cp;
        }
    }

    protected override void WndProc(ref Message m)
    {
        switch (m.Msg)
        {
            case WM_MOUSEACTIVATE: m.Result = MA_NOACTIVATE; return;
            case WM_NCHITTEST: m.Result = HTTRANSPARENT; return;
        }
        base.WndProc(ref m);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // DeviceDpi is now that of the monitor the window is actually on.
        if (Math.Abs(DeviceDpi / 96f - _k) > 0.001f) { CreateFonts(); Relayout(); }
        try
        {
            var pref = DWMWCP_ROUND; // Windows 11 rounded corners; ignored elsewhere
            DwmSetWindowAttribute(Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, sizeof(int));
        }
        catch { }
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        CreateFonts();
        Relayout();
    }

    /// <summary>Show the latest snapshot. Call on the UI thread.</summary>
    public void Apply(ProgressUpdate u)
    {
        _update = u;
        if (u.Finished)
        {
            _hideTimer.Stop();
            _hideTimer.Interval = u.HasProblems ? 12_000 : 4_000;
            _hideTimer.Start();
        }
        else _hideTimer.Stop();

        Relayout();
        if (!Visible) Show(); // SW_SHOWNOACTIVATE because of ShowWithoutActivation
        Invalidate();
    }

    // ---------- layout ----------

    private int S(float px) => (int)Math.Round(px * _k);

    private int Pad => S(16);
    private int RowHeight => S(22);
    private int ListTop => Pad + S(24) + S(22) + S(4) + S(12);

    private void CreateFonts()
    {
        _k = DeviceDpi / 96f;
        _titleFont?.Dispose(); _bodyFont?.Dispose(); _smallFont?.Dispose(); _iconFont?.Dispose();
        _titleFont = new Font("Segoe UI Semibold", 15 * _k, GraphicsUnit.Pixel);
        _bodyFont = new Font("Segoe UI", 13 * _k, GraphicsUnit.Pixel);
        _smallFont = new Font("Segoe UI", 12 * _k, GraphicsUnit.Pixel);
        _iconFont = IconFont(12 * _k);
    }

    /// <summary>Segoe Fluent Icons (Windows 11), else Segoe MDL2 Assets (Windows 10).</summary>
    private static Font IconFont(float px)
    {
        foreach (var family in new[] { "Segoe Fluent Icons", "Segoe MDL2 Assets" })
        {
            var f = new Font(family, px, GraphicsUnit.Pixel);
            if (string.Equals(f.Name, family, StringComparison.OrdinalIgnoreCase)) return f;
            f.Dispose(); // GDI+ substituted another font: not installed
        }
        return new Font("Segoe UI", px, GraphicsUnit.Pixel);
    }

    private void Relayout()
    {
        var rows = Math.Min(VisibleSteps, _update?.Steps.Count ?? 0);
        var size = new Size(S(400), ListTop + rows * RowHeight + (rows > 0 ? S(10) : 0));
        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        var margin = S(12);
        var bounds = new Rectangle(area.Right - size.Width - margin, area.Bottom - size.Height - margin, size.Width, size.Height);
        if (Bounds != bounds) Bounds = bounds;
    }

    // ---------- painting ----------

    protected override void OnPaint(PaintEventArgs e)
    {
        var u = _update;
        if (u is null || _titleFont is null || _bodyFont is null || _smallFont is null || _iconFont is null) return;
        var g = e.Graphics;
        var w = ClientSize.Width;
        var inner = w - 2 * Pad;
        const TextFormatFlags oneLine = TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis |
                                        TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter;

        // Title, with "x of y" on the right.
        var y = Pad;
        var count = u.Total > 0 ? $"{u.Done} of {u.Total}" : "";
        var countWidth = count.Length > 0 ? TextRenderer.MeasureText(g, count, _smallFont).Width : 0;
        TextRenderer.DrawText(g, count, _smallFont, new Rectangle(w - Pad - countWidth, y, countWidth, S(24)), Dim,
            oneLine | TextFormatFlags.Right);
        TextRenderer.DrawText(g, u.Title, _titleFont, new Rectangle(Pad, y, inner - countWidth - S(8), S(24)), Fore, oneLine);

        // What's happening now (or the closing message).
        y += S(24);
        var running = u.Steps.LastOrDefault(s => s.Outcome == StepOutcome.Running);
        var now = u.Finished ? u.Message ?? "Done" : running?.Text ?? "Working…";
        TextRenderer.DrawText(g, now, _bodyFont, new Rectangle(Pad, y, inner, S(22)),
            u.Finished && u.HasProblems ? Amber : Fore, oneLine);

        // Progress bar.
        y += S(22) + S(4);
        var barH = Math.Max(2, S(4));
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var track = new SolidBrush(Track)) FillPill(g, track, new RectangleF(Pad, y, inner, barH));
        var fraction = u.Total > 0 ? Math.Clamp(u.Done / (float)u.Total, 0f, 1f) : u.Finished ? 1f : 0f;
        if (fraction > 0)
        {
            using var fill = new SolidBrush(u.Finished && u.HasProblems ? Amber : Accent);
            FillPill(g, fill, new RectangleF(Pad, y, Math.Max(barH, inner * fraction), barH));
        }
        g.SmoothingMode = SmoothingMode.None;

        // The most recent steps, oldest at the top.
        y = ListTop;
        var iconW = S(22);
        foreach (var step in u.Steps.Skip(Math.Max(0, u.Steps.Count - VisibleSteps)))
        {
            var (glyph, colour) = step.Outcome switch
            {
                StepOutcome.Done => ("", Green),
                StepOutcome.Warning => ("", Amber),
                StepOutcome.Failed => ("", Red),
                StepOutcome.Skipped => ("", Dim),
                _ => ("", Accent),
            };
            TextRenderer.DrawText(g, glyph, _iconFont, new Rectangle(Pad, y, iconW, RowHeight), colour,
                TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter);

            var textColour = step.Outcome is StepOutcome.Skipped ? Dim : Fore;
            var textRect = new Rectangle(Pad + iconW, y, inner - iconW, RowHeight);
            if (string.IsNullOrEmpty(step.Note))
            {
                TextRenderer.DrawText(g, step.Text, _bodyFont, textRect, textColour, oneLine);
            }
            else
            {
                // Step text first (up to ~60% of the row), the note fills what's left in grey.
                var textW = Math.Min(TextRenderer.MeasureText(g, step.Text, _bodyFont).Width, (int)(textRect.Width * 0.6));
                TextRenderer.DrawText(g, step.Text, _bodyFont, textRect with { Width = textW }, textColour, oneLine);
                var noteRect = new Rectangle(textRect.X + textW + S(6), y, textRect.Width - textW - S(6), RowHeight);
                TextRenderer.DrawText(g, step.Note, _smallFont, noteRect,
                    step.Outcome is StepOutcome.Warning or StepOutcome.Failed ? colour : Dim, oneLine);
            }
            y += RowHeight;
        }
    }

    private static void FillPill(Graphics g, Brush brush, RectangleF r)
    {
        var d = r.Height;
        if (r.Width <= d) { g.FillEllipse(brush, r.X, r.Y, d, d); return; }
        using var path = new GraphicsPath();
        path.AddArc(r.X, r.Y, d, d, 90, 180);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 180);
        path.CloseFigure();
        g.FillPath(brush, path);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _hideTimer.Dispose();
            _titleFont?.Dispose(); _bodyFont?.Dispose(); _smallFont?.Dispose(); _iconFont?.Dispose();
        }
        base.Dispose(disposing);
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
