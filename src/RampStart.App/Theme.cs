using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using RampStart.Core.Config;

namespace RampStart.App;

/// <summary>The colours of one theme.</summary>
internal sealed record Palette(
    bool Dark,
    Color Back,       // window background: tree, toolbar, bottom bar, the page behind the cards
    Color Card,       // section cards, menus, tooltips
    Color Border,     // card and menu borders, separators
    Color Input,      // text boxes, drop-downs, lists
    Color Control,    // button face
    Color Hover,      // hovered buttons and menu items
    Color Pressed,
    Color Text,
    Color Secondary,  // descriptions and hints
    Color Tertiary,   // disabled, "off"
    Color Accent,     // links, ticks, the main button
    Color OnAccent,   // text and marks on the accent colour
    Color Glyph,      // outline of an unticked checkbox or radio button
    Color Track,      // progress bar track
    Color Success,
    Color Warning,
    Color Danger);

/// <summary>
/// Light and dark themes for RampStart's windows and menus, or follow Windows' app mode.
/// <see cref="Apply"/> colours a window; windows listen to <see cref="Changed"/> to recolour themselves.
/// </summary>
internal static class Theme
{
    public static readonly Palette LightPalette = new(
        Dark: false,
        Back: Rgb(0xF3F3F3), Card: Rgb(0xFFFFFF), Border: Rgb(0xE0E0E0), Input: Rgb(0xFFFFFF),
        Control: Rgb(0xFBFBFB), Hover: Rgb(0xEAEAEA), Pressed: Rgb(0xDEDEDE),
        Text: Rgb(0x1A1A1A), Secondary: Rgb(0x5F5F5F), Tertiary: Rgb(0x8A8A8A),
        Accent: Rgb(0x005FB8), OnAccent: Rgb(0xFFFFFF), Glyph: Rgb(0x8A8A8A), Track: Rgb(0xE0E0E0),
        Success: Rgb(0x0F7B0F), Warning: Rgb(0x9D5D00), Danger: Rgb(0xC42B1C));

    public static readonly Palette DarkPalette = new(
        Dark: true,
        Back: Rgb(0x202020), Card: Rgb(0x2B2B2B), Border: Rgb(0x3B3B3B), Input: Rgb(0x1F1F1F),
        Control: Rgb(0x353535), Hover: Rgb(0x3D3D3D), Pressed: Rgb(0x303030),
        Text: Rgb(0xF3F3F3), Secondary: Rgb(0xC5C5C5), Tertiary: Rgb(0x9A9A9A),
        Accent: Rgb(0x4CC2FF), OnAccent: Rgb(0x000000), Glyph: Rgb(0x9E9E9E), Track: Rgb(0x3A3A3A),
        Success: Rgb(0x6CCB5F), Warning: Rgb(0xFCE100), Danger: Rgb(0xFF99A4));

    private static ThemeMode _mode = ThemeMode.System;
    private static SynchronizationContext? _ui;

    public static Palette Current { get; private set; } = WindowsUsesDarkApps() ? DarkPalette : LightPalette;
    public static bool IsDark => Current.Dark;

    /// <summary>The palette changed (raised on the UI thread).</summary>
    public static event Action? Changed;

    // Shorthands for colours with a meaning.
    public static Color Text => Current.Text;
    public static Color Hint => Current.Secondary;
    public static Color Muted => Current.Tertiary;
    public static Color Success => Current.Success;
    public static Color Warning => Current.Warning;
    public static Color Danger => Current.Danger;

    /// <summary>Call once, on the UI thread, at start-up.</summary>
    public static void Initialize()
    {
        _ui = SynchronizationContext.Current;
        ToolStripManager.Renderer = new ThemedRenderer();
        try { SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged; }
        catch { /* no system events: "follow Windows" is then read at start-up only */ }
    }

    /// <summary>Follow Windows, or always light or dark. Raises <see cref="Changed"/> if the colours change.</summary>
    public static void SetMode(ThemeMode mode)
    {
        _mode = mode;
        Refresh();
    }

    private static void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        // Switching Windows between light and dark arrives as a "General" change.
        if (e.Category != UserPreferenceCategory.General || _mode != ThemeMode.System) return;
        if (_ui != null) _ui.Post(_ => Refresh(), null);
        else Refresh();
    }

    private static void Refresh()
    {
        var next = _mode switch
        {
            ThemeMode.Light => LightPalette,
            ThemeMode.Dark => DarkPalette,
            _ => WindowsUsesDarkApps() ? DarkPalette : LightPalette,
        };
        if (ReferenceEquals(next, Current)) return;
        Current = next;
        Changed?.Invoke();
    }

    /// <summary>Windows' "Choose your app mode" is Dark.</summary>
    private static bool WindowsUsesDarkApps()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int light && light == 0;
        }
        catch { return false; }
    }

    // ------------------------------------------------------------------ applying

    /// <summary>Colour a window (and its title bar) or part of one, and everything in it, for the current theme.</summary>
    public static void Apply(Control root)
    {
        var p = Current;
        if (root is Form form)
        {
            form.BackColor = p.Back;
            form.ForeColor = p.Text;
            ApplyTitleBar(form);
        }
        Style(root, p);
    }

    /// <summary>Colour one control again after changing something Apply looks at (a button's Tag).</summary>
    public static void Restyle(Control c) => Style(c, Current);

    private static void Style(Control c, Palette p)
    {
        switch (c)
        {
            case SectionCard card:
                card.BackColor = p.Card;
                card.ForeColor = p.Text;
                card.Invalidate();
                break;
            case TextBox box:
                box.BackColor = p.Input;
                box.ForeColor = p.Text;
                if (box.BorderStyle != BorderStyle.None) // borderless boxes (the help text) stay that way
                    box.BorderStyle = p.Dark ? BorderStyle.FixedSingle : BorderStyle.Fixed3D;
                SetNativeTheme(box);
                break;
            case ComboBox combo:
                combo.BackColor = p.Input;
                combo.ForeColor = p.Text;
                SetNativeTheme(combo);
                break;
            case TreeView tree:
                tree.BackColor = p.Back;
                tree.ForeColor = p.Text;
                SetNativeTheme(tree);
                break;
            case ListView list:
                list.BackColor = p.Input;
                list.ForeColor = p.Text;
                SetNativeTheme(list);
                break;
            case Button button:
                StyleButton(button, p);
                break;
            case LinkLabel link:
                link.LinkColor = p.Accent;
                link.ActiveLinkColor = p.Accent;
                link.VisitedLinkColor = p.Accent;
                break;
            case HintLabel hint:
                hint.ForeColor = p.Secondary;
                break;
            case ToolStrip strip:
                strip.BackColor = p.Back;
                strip.ForeColor = p.Text;
                strip.Invalidate();
                break;
            case SplitContainer split:
                split.BackColor = p.Back;
                break;
            case OptionButton or OptionCheck:
                c.Invalidate();
                break;
        }
        // Panels that scroll get dark scrollbars.
        if (c is ScrollableControl { AutoScroll: true } and not Form) SetNativeTheme(c);
        foreach (Control child in c.Controls) Style(child, p);
    }

    /// <summary>Buttons: native in the light theme; flat in the dark one. Tag = "primary" marks the main button (accent colour).</summary>
    private static void StyleButton(Button b, Palette p)
    {
        var primary = b.Tag is "primary";
        if (!p.Dark && !primary)
        {
            b.FlatStyle = FlatStyle.Standard;
            b.UseVisualStyleBackColor = true;
            b.ForeColor = SystemColors.ControlText;
            return;
        }
        b.FlatStyle = FlatStyle.Flat;
        b.UseVisualStyleBackColor = false;
        b.BackColor = primary ? p.Accent : p.Control;
        b.ForeColor = primary ? p.OnAccent : p.Text;
        b.FlatAppearance.BorderSize = 1;
        b.FlatAppearance.BorderColor = primary ? p.Accent : p.Border;
        b.FlatAppearance.MouseOverBackColor = primary ? Blend(p.Accent, p.Back, 0.15f) : p.Hover;
        b.FlatAppearance.MouseDownBackColor = primary ? Blend(p.Accent, p.Back, 0.3f) : p.Pressed;
    }

    /// <summary>The native part of a control (scrollbars, tree arrows, drop-down button) in light or dark.</summary>
    private static void SetNativeTheme(Control c)
    {
        c.HandleCreated -= OnControlHandleCreated;
        c.HandleCreated += OnControlHandleCreated; // handles can be recreated; apply again then
        if (c.IsHandleCreated) ApplyNativeTheme(c);
    }

    private static void OnControlHandleCreated(object? sender, EventArgs e)
    {
        if (sender is Control c) ApplyNativeTheme(c);
    }

    private static void ApplyNativeTheme(Control c)
    {
        var dark = Current.Dark;
        string? name = c switch
        {
            TextBox or ComboBox => dark ? "DarkMode_CFD" : null,
            _ => dark ? "DarkMode_Explorer" : "Explorer",
        };
        try { SetWindowTheme(c.Handle, name, null); }
        catch { /* older Windows: stays light */ }
        if (c is TreeView tree)
        {
            // Explorer-style: double-buffered, arrows that fade in on hover.
            const int TVM_SETEXTENDEDSTYLE = 0x112C, TVS_EX_DOUBLEBUFFER = 0x0004, TVS_EX_FADEINOUTEXPANDOS = 0x0040;
            const int style = TVS_EX_DOUBLEBUFFER | TVS_EX_FADEINOUTEXPANDOS;
            try { SendMessage(tree.Handle, TVM_SETEXTENDEDSTYLE, (IntPtr)style, (IntPtr)style); } catch { }
        }
    }

    /// <summary>A dark or light title bar to match.</summary>
    public static void ApplyTitleBar(Form form)
    {
        form.HandleCreated -= OnFormHandleCreated;
        form.HandleCreated += OnFormHandleCreated;
        if (!form.IsHandleCreated) return;
        var dark = Current.Dark ? 1 : 0;
        try
        {
            if (DwmSetWindowAttribute(form.Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int)) != 0)
                DwmSetWindowAttribute(form.Handle, DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1, ref dark, sizeof(int));
            // Windows 10 only repaints the title bar when the frame changes.
            if (form.Visible)
                SetWindowPos(form.Handle, IntPtr.Zero, 0, 0, 0, 0,
                    SWP_NOSIZE | SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
        }
        catch { /* older Windows: a light title bar */ }
    }

    private static void OnFormHandleCreated(object? sender, EventArgs e)
    {
        if (sender is Form f) ApplyTitleBar(f);
    }

    /// <summary>Owner-drawn tooltips in the theme's colours (native ones are always light).</summary>
    public static void StyleToolTip(ToolTip tips)
    {
        tips.BackColor = Current.Card;
        tips.ForeColor = Current.Text;
        if (tips.OwnerDraw) return;
        tips.OwnerDraw = true;
        tips.Draw += (_, e) =>
        {
            e.DrawBackground();
            using (var pen = new Pen(Current.Border))
                e.Graphics.DrawRectangle(pen, e.Bounds.X, e.Bounds.Y, e.Bounds.Width - 1, e.Bounds.Height - 1);
            e.DrawText();
        };
    }

    // ------------------------------------------------------------------ drawing helpers

    public static Color Blend(Color from, Color to, float amount) => Color.FromArgb(
        (int)Math.Round(from.R + (to.R - from.R) * amount),
        (int)Math.Round(from.G + (to.G - from.G) * amount),
        (int)Math.Round(from.B + (to.B - from.B) * amount));

    public static GraphicsPath RoundedRectangle(Rectangle r, int radius)
    {
        var d = Math.Max(1, radius * 2);
        var path = new GraphicsPath();
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    /// <summary>Segoe Fluent Icons (Windows 11), else Segoe MDL2 Assets (Windows 10).</summary>
    public static Font IconFont(float size, GraphicsUnit unit = GraphicsUnit.Point)
    {
        foreach (var family in new[] { "Segoe Fluent Icons", "Segoe MDL2 Assets" })
        {
            var f = new Font(family, size, unit);
            if (string.Equals(f.Name, family, StringComparison.OrdinalIgnoreCase)) return f;
            f.Dispose(); // GDI+ substituted another font: not installed
        }
        return new Font("Segoe UI", size, unit);
    }

    /// <summary>An icon-font glyph as a bitmap with a transparent background, for image lists and toolbars.</summary>
    public static Bitmap GlyphBitmap(string glyph, int size, Color color)
    {
        var bitmap = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bitmap);
        using var font = IconFont(size * 0.8f, GraphicsUnit.Pixel);
        using var brush = new SolidBrush(color);
        using var format = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center,
        };
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        g.DrawString(glyph, font, brush, new RectangleF(0, 0, size, size), format);
        return bitmap;
    }

    private static Color Rgb(int rgb) => Color.FromArgb((rgb >> 16) & 0xFF, (rgb >> 8) & 0xFF, rgb & 0xFF);

    // ------------------------------------------------------------------ native

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1 = 19;
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const uint SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002, SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010, SWP_FRAMECHANGED = 0x0020;

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr hwnd, string? subAppName, string? subIdList);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);
}

/// <summary>Menus (the tray menu included) and toolbars in the current theme's colours.</summary>
internal sealed class ThemedRenderer : ToolStripProfessionalRenderer
{
    public ThemedRenderer() : base(new ThemedColors()) => RoundedEdges = false;

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        var p = Theme.Current;
        var item = e.Item;
        var ambient = e.ToolStrip?.ForeColor ?? item.ForeColor;
        // A colour set on purpose (a warning in the tray menu) is kept; everything else follows the theme.
        e.TextColor = !item.Enabled ? p.Tertiary
            : item.ForeColor.ToArgb() != ambient.ToArgb() ? item.ForeColor
            : p.Text;
        base.OnRenderItemText(e);
    }

    protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
    {
        e.ArrowColor = e.Item?.Enabled == false ? Theme.Current.Tertiary : Theme.Current.Text;
        base.OnRenderArrow(e);
    }

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        // The stock tick is a black bitmap; draw one in the text colour instead.
        using var font = Theme.IconFont(9f);
        TextRenderer.DrawText(e.Graphics, "", font, e.ImageRectangle, Theme.Current.Text,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
    }

    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
        if (e.ToolStrip is not ToolStripDropDown) return; // toolbars: no border
        using var pen = new Pen(Theme.Current.Border);
        var r = e.AffectedBounds;
        e.Graphics.DrawRectangle(pen, r.X, r.Y, r.Width - 1, r.Height - 1);
    }
}

internal sealed class ThemedColors : ProfessionalColorTable
{
    private static Palette P => Theme.Current;

    public override Color ToolStripGradientBegin => P.Back;
    public override Color ToolStripGradientMiddle => P.Back;
    public override Color ToolStripGradientEnd => P.Back;
    public override Color ToolStripBorder => P.Back;
    public override Color ToolStripDropDownBackground => P.Card;
    public override Color ImageMarginGradientBegin => P.Card;
    public override Color ImageMarginGradientMiddle => P.Card;
    public override Color ImageMarginGradientEnd => P.Card;
    public override Color MenuBorder => P.Border;
    public override Color MenuItemBorder => P.Hover;
    public override Color MenuItemSelected => P.Hover;
    public override Color MenuItemSelectedGradientBegin => P.Hover;
    public override Color MenuItemSelectedGradientEnd => P.Hover;
    public override Color MenuItemPressedGradientBegin => P.Pressed;
    public override Color MenuItemPressedGradientMiddle => P.Pressed;
    public override Color MenuItemPressedGradientEnd => P.Pressed;
    public override Color MenuStripGradientBegin => P.Back;
    public override Color MenuStripGradientEnd => P.Back;
    public override Color ButtonSelectedHighlight => P.Hover;
    public override Color ButtonSelectedHighlightBorder => P.Hover;
    public override Color ButtonSelectedBorder => P.Hover;
    public override Color ButtonSelectedGradientBegin => P.Hover;
    public override Color ButtonSelectedGradientMiddle => P.Hover;
    public override Color ButtonSelectedGradientEnd => P.Hover;
    public override Color ButtonPressedHighlight => P.Pressed;
    public override Color ButtonPressedHighlightBorder => P.Pressed;
    public override Color ButtonPressedBorder => P.Pressed;
    public override Color ButtonPressedGradientBegin => P.Pressed;
    public override Color ButtonPressedGradientMiddle => P.Pressed;
    public override Color ButtonPressedGradientEnd => P.Pressed;
    public override Color ButtonCheckedHighlight => P.Pressed;
    public override Color ButtonCheckedHighlightBorder => P.Pressed;
    public override Color ButtonCheckedGradientBegin => P.Pressed;
    public override Color ButtonCheckedGradientMiddle => P.Pressed;
    public override Color ButtonCheckedGradientEnd => P.Pressed;
    public override Color CheckBackground => P.Hover;
    public override Color CheckSelectedBackground => P.Hover;
    public override Color CheckPressedBackground => P.Pressed;
    public override Color SeparatorDark => P.Border;
    public override Color SeparatorLight => P.Border;
    public override Color GripDark => P.Back;
    public override Color GripLight => P.Back;
    public override Color OverflowButtonGradientBegin => P.Back;
    public override Color OverflowButtonGradientMiddle => P.Back;
    public override Color OverflowButtonGradientEnd => P.Back;
    public override Color StatusStripGradientBegin => P.Back;
    public override Color StatusStripGradientEnd => P.Back;
}

/// <summary>Grey explanatory text next to or under a control.</summary>
internal sealed class HintLabel : Label
{
    public HintLabel()
    {
        AutoSize = true;
        UseMnemonic = false;
        ForeColor = Theme.Hint;
    }
}

/// <summary>A group of settings on a rounded card, with an optional title: a two-column table (labels, editors).</summary>
internal sealed class SectionCard : TableLayoutPanel
{
    private static readonly Font TitleFont = new("Segoe UI Semibold", 10.5f);

    public SectionCard(string? title)
    {
        DoubleBuffered = true;
        ResizeRedraw = true;
        ColumnCount = 2;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(14, 12, 14, 10);
        Margin = new Padding(0, 0, 0, 12);
        BackColor = Theme.Current.Card;
        ForeColor = Theme.Current.Text;
        ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        if (string.IsNullOrEmpty(title)) return;
        var heading = new Label { Text = title, AutoSize = true, Font = TitleFont, UseMnemonic = false, Margin = new Padding(3, 0, 3, 8) };
        Controls.Add(heading, 0, 0);
        SetColumnSpan(heading, 2);
        RowCount = 1;
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Theme.Current.Back);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var radius = Math.Max(4, (int)Math.Round(6 * DeviceDpi / 96f));
        using var path = Theme.RoundedRectangle(new Rectangle(0, 0, Width - 1, Height - 1), radius);
        using (var fill = new SolidBrush(BackColor)) g.FillPath(fill, path);
        using (var pen = new Pen(Theme.Current.Border)) g.DrawPath(pen, path);
        g.SmoothingMode = SmoothingMode.None;
    }
}

/// <summary>
/// Layout and drawing shared by <see cref="OptionButton"/> and <see cref="OptionCheck"/>: a Windows 11 style
/// glyph, the label, and an optional grey hint after the label if it fits, otherwise wrapped underneath.
/// </summary>
internal static class OptionLayout
{
    private const TextFormatFlags OneLine = TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter;
    private const TextFormatFlags Wrapped = TextFormatFlags.NoPrefix | TextFormatFlags.WordBreak;

    private static int Px(Control c, float px) => (int)Math.Round(px * c.DeviceDpi / 96f);

    public static Size Measure(Control c, string text, string hint, Size proposed)
    {
        var glyph = Px(c, 16);
        var gap = Px(c, 8);
        var t = TextRenderer.MeasureText(text, c.Font, Size.Empty, OneLine);
        var line = Math.Max(glyph, t.Height);
        var width = glyph + gap + t.Width;
        if (hint.Length == 0) return new Size(width, line);
        var h = TextRenderer.MeasureText(hint, c.Font, Size.Empty, OneLine);
        var max = proposed.Width is > 0 and < int.MaxValue / 2 ? proposed.Width : int.MaxValue;
        if (width + gap + h.Width <= max) return new Size(width + gap + h.Width, line);
        var room = Math.Max(Px(c, 120), max - glyph - gap);
        var under = TextRenderer.MeasureText(hint, c.Font, new Size(room, int.MaxValue), Wrapped);
        return new Size(Math.Max(width, glyph + gap + under.Width), line + under.Height);
    }

    public static void Paint(ButtonBase c, Graphics g, string hint, bool round, CheckState state, bool hot, bool pressed, bool focusCue)
    {
        var p = Theme.Current;
        using (var back = new SolidBrush(c.BackColor)) g.FillRectangle(back, c.ClientRectangle);

        var glyph = Px(c, 16);
        var gap = Px(c, 8);
        var t = TextRenderer.MeasureText(g, c.Text, c.Font, Size.Empty, OneLine);
        var line = Math.Max(glyph, t.Height);
        var box = new Rectangle(0, (line - glyph) / 2, glyph - 1, glyph - 1);
        var on = state != CheckState.Unchecked;
        var enabled = c.Enabled;
        var accent = !enabled ? p.Tertiary : hot ? Theme.Blend(p.Accent, p.Text, 0.12f) : p.Accent;

        g.SmoothingMode = SmoothingMode.AntiAlias;
        if (round)
        {
            if (on)
            {
                using (var fill = new SolidBrush(accent)) g.FillEllipse(fill, box);
                var dot = (int)Math.Round(glyph * (pressed ? 0.32 : hot ? 0.52 : 0.42));
                var centre = new Rectangle(box.X + (glyph - dot) / 2, box.Y + (glyph - dot) / 2, dot, dot);
                using var inner = new SolidBrush(p.OnAccent);
                g.FillEllipse(inner, centre);
            }
            else
            {
                using (var fill = new SolidBrush(hot ? p.Hover : p.Input)) g.FillEllipse(fill, box);
                using var pen = new Pen(enabled ? p.Glyph : p.Tertiary);
                g.DrawEllipse(pen, box);
            }
        }
        else
        {
            using var path = Theme.RoundedRectangle(box, Math.Max(2, Px(c, 3)));
            if (on)
            {
                using (var fill = new SolidBrush(accent)) g.FillPath(fill, path);
                using var pen = new Pen(p.OnAccent, Math.Max(1.5f, glyph / 9f))
                {
                    StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round,
                };
                if (state == CheckState.Indeterminate)
                    g.DrawLine(pen, box.Left + glyph * 0.28f, box.Top + glyph * 0.5f, box.Right - glyph * 0.28f, box.Top + glyph * 0.5f);
                else
                    g.DrawLines(pen, new[]
                    {
                        new PointF(box.Left + glyph * 0.24f, box.Top + glyph * 0.52f),
                        new PointF(box.Left + glyph * 0.42f, box.Top + glyph * 0.70f),
                        new PointF(box.Left + glyph * 0.76f, box.Top + glyph * 0.32f),
                    });
            }
            else
            {
                using (var fill = new SolidBrush(hot ? p.Hover : p.Input)) g.FillPath(fill, path);
                using var pen = new Pen(enabled ? p.Glyph : p.Tertiary);
                g.DrawPath(pen, path);
            }
        }
        g.SmoothingMode = SmoothingMode.None;

        var x = glyph + gap;
        TextRenderer.DrawText(g, c.Text, c.Font, new Rectangle(x, 0, t.Width, line), enabled ? c.ForeColor : p.Tertiary, OneLine);
        if (hint.Length > 0)
        {
            var h = TextRenderer.MeasureText(g, hint, c.Font, Size.Empty, OneLine);
            var after = x + t.Width + gap;
            if (after + h.Width <= c.ClientSize.Width || c.ClientSize.Height < line * 2)
                // After the label (if layout didn't make room underneath, it's cut short with "…").
                TextRenderer.DrawText(g, hint, c.Font, new Rectangle(after, 0, Math.Max(1, c.ClientSize.Width - after), line), p.Secondary,
                    OneLine | TextFormatFlags.EndEllipsis);
            else
                TextRenderer.DrawText(g, hint, c.Font, new Rectangle(x, line, Math.Max(1, c.ClientSize.Width - x), c.ClientSize.Height - line),
                    p.Secondary, Wrapped);
        }
        if (focusCue)
            ControlPaint.DrawFocusRectangle(g, new Rectangle(x - 2, 0, t.Width + 4, line), p.Text, c.BackColor);
    }
}

/// <summary>A radio button drawn in the current theme, with optional grey text after (or under) its label.</summary>
internal sealed class OptionButton : RadioButton
{
    private string _hint = "";
    private bool _hot, _pressed;

    public OptionButton()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.ResizeRedraw, true);
        AutoSize = true;
        UseMnemonic = false;
    }

    public string Hint
    {
        get => _hint;
        set
        {
            _hint = value ?? "";
            Invalidate();
            Parent?.PerformLayout(this, nameof(Hint));
        }
    }

    public override Size GetPreferredSize(Size proposedSize) => OptionLayout.Measure(this, Text, _hint, proposedSize);

    protected override void OnPaint(PaintEventArgs e) =>
        OptionLayout.Paint(this, e.Graphics, _hint, round: true, Checked ? CheckState.Checked : CheckState.Unchecked,
            _hot, _pressed, Focused && ShowFocusCues);

    protected override void OnMouseEnter(EventArgs e) { _hot = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hot = _pressed = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs mevent) { if (mevent.Button == MouseButtons.Left) _pressed = true; Invalidate(); base.OnMouseDown(mevent); }
    protected override void OnMouseUp(MouseEventArgs mevent) { _pressed = false; Invalidate(); base.OnMouseUp(mevent); }
    protected override void OnCheckedChanged(EventArgs e) { Invalidate(); base.OnCheckedChanged(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
}

/// <summary>A checkbox drawn in the current theme, with optional grey text after (or under) its label.</summary>
internal sealed class OptionCheck : CheckBox
{
    private string _hint = "";
    private bool _hot, _pressed;

    public OptionCheck()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.ResizeRedraw, true);
        AutoSize = true;
        UseMnemonic = false;
    }

    public string Hint
    {
        get => _hint;
        set
        {
            _hint = value ?? "";
            Invalidate();
            Parent?.PerformLayout(this, nameof(Hint));
        }
    }

    public override Size GetPreferredSize(Size proposedSize) => OptionLayout.Measure(this, Text, _hint, proposedSize);

    protected override void OnPaint(PaintEventArgs e) =>
        OptionLayout.Paint(this, e.Graphics, _hint, round: false, CheckState, _hot, _pressed, Focused && ShowFocusCues);

    protected override void OnMouseEnter(EventArgs e) { _hot = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hot = _pressed = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs mevent) { if (mevent.Button == MouseButtons.Left) _pressed = true; Invalidate(); base.OnMouseDown(mevent); }
    protected override void OnMouseUp(MouseEventArgs mevent) { _pressed = false; Invalidate(); base.OnMouseUp(mevent); }
    protected override void OnCheckStateChanged(EventArgs e) { Invalidate(); base.OnCheckStateChanged(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
}
