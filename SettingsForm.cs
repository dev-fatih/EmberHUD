using System;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace EmberHUD;

/// <summary>
/// Custom-painted dark slider control.
/// </summary>
internal sealed class ModernSlider : Control
{
    private int _min = 0;
    private int _max = 100;
    private int _value = 50;
    private int _step = 1;
    private bool _dragging;

    public event EventHandler? ValueChanged;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int Minimum { get => _min; set { _min = value; Invalidate(); } }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int Maximum { get => _max; set { _max = value; Invalidate(); } }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int Step { get => _step; set { _step = Math.Max(1, value); } }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int Value
    {
        get => _value;
        set
        {
            int snapped = _min + (int)Math.Round((double)(value - _min) / _step) * _step;
            snapped = Math.Clamp(snapped, _min, _max);
            if (_value != snapped)
            {
                _value = snapped;
                Invalidate();
                ValueChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    public ModernSlider()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Cursor = Cursors.Hand;
        Height = 24;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Parent?.BackColor ?? Color.FromArgb(21, 24, 31));

        int pad = 9;
        int trackW = Math.Max(10, Width - pad * 2);
        int trackH = 5;
        int cy = Height / 2;
        int ty = cy - trackH / 2;

        float pct = _max > _min ? (float)(_value - _min) / (_max - _min) : 0f;
        int thumbX = pad + (int)Math.Round(pct * trackW);

        // Background track
        using (var bgPath = RoundedRect(pad, ty, trackW, trackH, 2.5f))
        using (var bgBrush = new SolidBrush(Color.FromArgb(46, 54, 72)))
            g.FillPath(bgBrush, bgPath);

        // Active orange gradient fill
        int fillW = Math.Max(0, thumbX - pad);
        if (fillW >= 3)
        {
            using var fillPath = RoundedRect(pad, ty, fillW, trackH, 2.5f);
            using var fillBrush = new LinearGradientBrush(
                new Rectangle(pad, ty, Math.Max(4, trackW), trackH),
                Color.FromArgb(255, 85, 16),
                Color.FromArgb(255, 174, 48),
                0f);
            g.FillPath(fillBrush, fillPath);
        }

        // Thumb
        int thumbR = 7;
        using (var glow = new SolidBrush(Color.FromArgb(60, 255, 115, 25)))
            g.FillEllipse(glow, thumbX - thumbR - 2, cy - thumbR - 2, (thumbR + 2) * 2, (thumbR + 2) * 2);
        using (var thumbBrush = new SolidBrush(Color.FromArgb(248, 250, 252)))
            g.FillEllipse(thumbBrush, thumbX - thumbR, cy - thumbR, thumbR * 2, thumbR * 2);
        using (var thumbPen = new Pen(Color.FromArgb(255, 107, 26), 2f))
            g.DrawEllipse(thumbPen, thumbX - thumbR, cy - thumbR, thumbR * 2, thumbR * 2);
    }

    private void UpdateFromMouse(int mouseX)
    {
        int pad = 9;
        int trackW = Math.Max(1, Width - pad * 2);
        double pct = Math.Clamp((double)(mouseX - pad) / trackW, 0.0, 1.0);
        Value = _min + (int)Math.Round(pct * (_max - _min));
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left)
        {
            _dragging = true;
            Capture = true;
            UpdateFromMouse(e.X);
        }
        base.OnMouseDown(e);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_dragging) UpdateFromMouse(e.X);
        base.OnMouseMove(e);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (_dragging) { _dragging = false; Capture = false; }
        base.OnMouseUp(e);
    }

    private static GraphicsPath RoundedRect(float x, float y, float w, float h, float r)
    {
        var p = new GraphicsPath();
        r = Math.Clamp(r, 0.5f, Math.Max(0.5f, Math.Min(w, h) / 2f));
        float d = r * 2f;
        p.AddArc(x, y, d, d, 180, 90);
        p.AddArc(x + w - d, y, d, d, 270, 90);
        p.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        p.AddArc(x, y + h - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}

/// <summary>
/// DPI-aware settings window for EmberHUD.
/// </summary>
public sealed class SettingsForm : Form
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_CAPTION_COLOR = 35;

    private static readonly Color BgDark = Color.FromArgb(21, 24, 31);
    private static readonly Color BgHeader = Color.FromArgb(16, 19, 26);
    private static readonly Color BgCard = Color.FromArgb(30, 35, 46);
    private static readonly Color BorderSubtle = Color.FromArgb(52, 60, 78);
    private static readonly Color OrangeAccent = Color.FromArgb(255, 107, 26);
    private static readonly Color OrangeFill = Color.FromArgb(46, 28, 18);
    private static readonly Color TextPrimary = Color.FromArgb(242, 245, 250);
    private static readonly Color TextMuted = Color.FromArgb(152, 162, 180);

    private readonly HudSettings _settings;
    private readonly Action _onApply;
    private readonly Action _onQuit;
    private readonly TableLayoutPanel _root;

    private readonly Button[] _modeBtns = new Button[4];
    private readonly Button[] _cornerBtns = new Button[4];
    private readonly Button _btnRate500;
    private readonly Button _btnRate1000;
    private readonly ModernSlider _sliderScale;
    private readonly Label _lblScaleVal;
    private readonly ModernSlider _sliderOpacity;
    private readonly Label _lblOpacityVal;
    private readonly ModernSlider _sliderMargin;
    private readonly Label _lblMarginVal;
    private readonly CheckBox _chkOptimus;
    private readonly CheckBox _chkGraph;
    private readonly Font _fontBase = new("Segoe UI", 9.2f);
    private readonly Font _fontTitle = new("Segoe UI", 13f, FontStyle.Bold);
    private readonly Font _fontSub = new("Segoe UI", 8.5f, FontStyle.Regular);
    private readonly Font _fontSection = new("Segoe UI", 9.2f, FontStyle.Bold);
    private readonly Font _fontBtn = new("Segoe UI", 8.8f, FontStyle.Bold);

    private bool _updating = true;
    private bool _forceClose;

    public SettingsForm(HudSettings settings, Icon appIcon, Image? logoPng, bool altRConflict, Action onApply, Action onQuit)
    {
        _settings = settings;
        _onApply = onApply;
        _onQuit = onQuit;
        _updating = true;

        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96f, 96f);
        Text = "EmberHUD Settings";
        Icon = appIcon;
        BackColor = BgDark;
        ForeColor = TextPrimary;
        Font = _fontBase;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        KeyPreview = true;
        StartPosition = FormStartPosition.CenterScreen;

        // Header / Body / Footer layout sized in FitToContent
        _root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 3,
            BackColor = BgDark,
            Margin = Padding.Empty,
            Padding = Padding.Empty
        };
        _root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        _root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        Controls.Add(_root);

        // Header
        var header = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = BgHeader,
            Padding = new Padding(18, 12, 18, 12),
            Margin = Padding.Empty
        };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        if (logoPng != null)
        {
            header.Controls.Add(new PictureBox
            {
                Image = logoPng,
                SizeMode = PictureBoxSizeMode.Zoom,
                Size = new Size(34, 34),
                Margin = new Padding(0, 2, 12, 0)
            }, 0, 0);
        }

        var titleStack = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, RowCount = altRConflict ? 3 : 2, Dock = DockStyle.Fill, Margin = Padding.Empty };
        titleStack.Controls.Add(new Label
        {
            Text = "EmberHUD",
            Font = _fontTitle,
            ForeColor = TextPrimary,
            AutoSize = true,
            Margin = Padding.Empty
        }, 0, 0);
        titleStack.Controls.Add(new Label
        {
            Text = "Alt + R: Switch Mode   ·   Alt + Shift + R: Settings",
            Font = _fontSub,
            ForeColor = Color.FromArgb(255, 164, 91),
            AutoSize = true,
            Margin = new Padding(0, 2, 0, 0)
        }, 0, 1);
        if (altRConflict)
        {
            titleStack.Controls.Add(new Label
            {
                Text = "Note: Alt + R is in use by another overlay (e.g. NVIDIA / AMD). Use tray or disable it.",
                Font = _fontSub,
                ForeColor = Color.FromArgb(251, 191, 36),
                AutoSize = true,
                Margin = new Padding(0, 3, 0, 0)
            }, 0, 2);
        }
        header.Controls.Add(titleStack, 1, 0);
        _root.Controls.Add(header, 0, 0);

        // Body
        var body = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 14,
            BackColor = BgDark,
            Padding = new Padding(20, 14, 20, 14),
            Margin = Padding.Empty
        };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        for (int r = 0; r < 14; r++) body.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        int row = 0;

        // Display mode
        body.Controls.Add(MakeSectionLabel("Display Mode (Alt + R)", new Padding(0, 0, 0, 6)), 0, row++);
        var modeGrid = MakeEqualRowGrid(4, new Padding(0, 0, 0, 14));
        string[] modeNames = ["Compact", "Standard", "Detailed", "Hidden"];
        for (int i = 0; i < 4; i++)
        {
            int idx = i;
            var btn = MakePillButton(modeNames[i], () => { _settings.Mode = (HudDisplayMode)idx; Commit(); });
            btn.Margin = new Padding(i == 0 ? 0 : 4, 0, i == 3 ? 0 : 4, 0);
            _modeBtns[i] = btn;
            modeGrid.Controls.Add(btn, i, 0);
        }
        body.Controls.Add(modeGrid, 0, row++);

        // Screen position
        body.Controls.Add(MakeSectionLabel("Screen Position", new Padding(0, 0, 0, 6)), 0, row++);
        var cornerGrid = MakeEqualRowGrid(4, new Padding(0, 0, 0, 14));
        string[] cornerNames = ["Top-Right", "Top-Left", "Bottom-Right", "Bottom-Left"];
        for (int i = 0; i < 4; i++)
        {
            int idx = i;
            var btn = MakePillButton(cornerNames[i], () => { _settings.Corner = (HudCorner)idx; Commit(); });
            btn.Margin = new Padding(i == 0 ? 0 : 4, 0, i == 3 ? 0 : 4, 0);
            _cornerBtns[i] = btn;
            cornerGrid.Controls.Add(btn, i, 0);
        }
        body.Controls.Add(cornerGrid, 0, row++);

        // Sliders
        body.Controls.Add(MakeSliderHeader("Text && HUD Scale", out _lblScaleVal), 0, row++);
        _sliderScale = new ModernSlider { Dock = DockStyle.Top, Minimum = 85, Maximum = 135, Step = 5, Margin = new Padding(0, 2, 0, 12) };
        _sliderScale.ValueChanged += (_, _) => { if (_updating) return; _settings.Scale = Math.Round(_sliderScale.Value / 100.0, 2); Commit(); };
        body.Controls.Add(_sliderScale, 0, row++);

        body.Controls.Add(MakeSliderHeader("Background Opacity (0% = Frameless)", out _lblOpacityVal), 0, row++);
        _sliderOpacity = new ModernSlider { Dock = DockStyle.Top, Minimum = 0, Maximum = 92, Step = 2, Margin = new Padding(0, 2, 0, 12) };
        _sliderOpacity.ValueChanged += (_, _) => { if (_updating) return; _settings.Opacity = Math.Round(_sliderOpacity.Value / 100.0, 2); Commit(); };
        body.Controls.Add(_sliderOpacity, 0, row++);

        body.Controls.Add(MakeSliderHeader("Edge Margin", out _lblMarginVal), 0, row++);
        _sliderMargin = new ModernSlider { Dock = DockStyle.Top, Minimum = 4, Maximum = 48, Step = 2, Margin = new Padding(0, 2, 0, 14) };
        _sliderMargin.ValueChanged += (_, _) => { if (_updating) return; _settings.EdgeMargin = _sliderMargin.Value; Commit(); };
        body.Controls.Add(_sliderMargin, 0, row++);

        // Refresh rate
        body.Controls.Add(MakeSectionLabel("Sensor Refresh Rate", new Padding(0, 0, 0, 6)), 0, row++);
        var rateGrid = MakeEqualRowGrid(2, new Padding(0, 0, 0, 14));
        _btnRate500 = MakePillButton("500 ms (Responsive)", () => { _settings.UpdateIntervalMs = 500; Commit(); });
        _btnRate500.Margin = new Padding(0, 0, 5, 0);
        _btnRate1000 = MakePillButton("1000 ms (Default)", () => { _settings.UpdateIntervalMs = 1000; Commit(); });
        _btnRate1000.Margin = new Padding(5, 0, 0, 0);
        rateGrid.Controls.Add(_btnRate500, 0, 0);
        rateGrid.Controls.Add(_btnRate1000, 1, 0);
        body.Controls.Add(rateGrid, 0, row++);

        // Toggles
        _chkOptimus = new CheckBox
        {
            Text = "Optimus sleep-safe mode (allow idle NVIDIA dGPU to enter D3)",
            AutoSize = true,
            ForeColor = TextPrimary,
            Margin = new Padding(0, 2, 0, 6)
        };
        _chkOptimus.CheckedChanged += (_, _) => { if (_updating) return; _settings.OptimusSleepSafe = _chkOptimus.Checked; Commit(); };
        body.Controls.Add(_chkOptimus, 0, row++);

        _chkGraph = new CheckBox
        {
            Text = "Show frame-time graph in Detailed mode",
            AutoSize = true,
            ForeColor = TextPrimary,
            Margin = new Padding(0, 2, 0, 4)
        };
        _chkGraph.CheckedChanged += (_, _) => { if (_updating) return; _settings.ShowFrameTimeGraph = _chkGraph.Checked; Commit(); };
        body.Controls.Add(_chkGraph, 0, row++);

        _root.Controls.Add(body, 0, 1);

        // Footer
        var footer = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            ColumnCount = 4,
            RowCount = 1,
            BackColor = BgHeader,
            Padding = new Padding(20, 12, 20, 12),
            Margin = Padding.Empty
        };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        var btnQuit = MakePillButton("Quit EmberHUD", () => { _forceClose = true; _onQuit(); });
        btnQuit.Dock = DockStyle.None;
        btnQuit.Size = new Size(134, 34);
        btnQuit.BackColor = Color.FromArgb(40, 22, 26);
        btnQuit.ForeColor = Color.FromArgb(252, 165, 165);
        btnQuit.FlatAppearance.BorderColor = Color.FromArgb(120, 46, 52);

        var btnReset = MakePillButton("Reset to Defaults", () => { _settings.ResetToDefaults(); Commit(); });
        btnReset.Dock = DockStyle.None;
        btnReset.Size = new Size(146, 34);
        btnReset.BackColor = BgCard;
        btnReset.ForeColor = Color.FromArgb(214, 222, 234);
        btnReset.FlatAppearance.BorderColor = BorderSubtle;
        btnReset.Margin = new Padding(0, 3, 8, 3);

        var btnHide = MakePillButton("Hide to Tray", Hide);
        btnHide.Dock = DockStyle.None;
        btnHide.Size = new Size(124, 34);
        btnHide.BackColor = OrangeFill;
        btnHide.ForeColor = TextPrimary;
        btnHide.FlatAppearance.BorderColor = OrangeAccent;

        footer.Controls.Add(btnQuit, 0, 0);
        footer.Controls.Add(btnReset, 2, 0);
        footer.Controls.Add(btnHide, 3, 0);
        _root.Controls.Add(footer, 0, 2);

        SyncUi();
        FitToContent();
    }

    private void FitToContent()
    {
        int targetW = LogicalToDeviceUnits(540);
        _root.PerformLayout();
        Size pref = _root.GetPreferredSize(new Size(targetW, 0));
        int finalW = Math.Max(targetW, pref.Width);
        int finalH = pref.Height + LogicalToDeviceUnits(4);
        ClientSize = new Size(finalW, finalH);
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        FitToContent();
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        FitToContent();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int dark = 1;
        DwmSetWindowAttribute(Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
        int round = 2;
        DwmSetWindowAttribute(Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
        int capCol = 0x001A1310; // #10131A
        DwmSetWindowAttribute(Handle, DWMWA_CAPTION_COLOR, ref capCol, sizeof(int));
    }

    public void SyncUi()
    {
        _updating = true;
        for (int i = 0; i < 4; i++)
        {
            StylePill(_modeBtns[i], (int)_settings.Mode == i);
            StylePill(_cornerBtns[i], (int)_settings.Corner == i);
        }
        StylePill(_btnRate500, _settings.UpdateIntervalMs <= 500);
        StylePill(_btnRate1000, _settings.UpdateIntervalMs > 500);

        _sliderScale.Value = Math.Clamp((int)Math.Round(_settings.Scale * 100), _sliderScale.Minimum, _sliderScale.Maximum);
        _lblScaleVal.Text = $"{_sliderScale.Value}%";

        _sliderOpacity.Value = Math.Clamp((int)Math.Round(_settings.Opacity * 100), _sliderOpacity.Minimum, _sliderOpacity.Maximum);
        _lblOpacityVal.Text = $"{_sliderOpacity.Value}%";

        _sliderMargin.Value = Math.Clamp(_settings.EdgeMargin, _sliderMargin.Minimum, _sliderMargin.Maximum);
        _lblMarginVal.Text = $"{_sliderMargin.Value} px";

        _chkOptimus.Checked = _settings.OptimusSleepSafe;
        _chkGraph.Checked = _settings.ShowFrameTimeGraph;
        _updating = false;
    }

    private void Commit()
    {
        SettingsStore.Save(_settings);
        SyncUi();
        _onApply();
    }

    private Label MakeSectionLabel(string text, Padding margin) => new()
    {
        Text = text,
        Font = _fontSection,
        ForeColor = Color.FromArgb(224, 230, 240),
        AutoSize = true,
        Margin = margin
    };

    private TableLayoutPanel MakeSliderHeader(string title, out Label valueLabel)
    {
        var g = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 2,
            RowCount = 1,
            Margin = new Padding(0, 0, 0, 2)
        };
        g.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        g.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        g.Controls.Add(new Label
        {
            Text = title,
            Font = _fontSection,
            ForeColor = Color.FromArgb(224, 230, 240),
            AutoSize = true,
            Margin = Padding.Empty
        }, 0, 0);

        valueLabel = new Label
        {
            Text = "100%",
            Font = _fontSection,
            ForeColor = Color.FromArgb(255, 164, 91),
            AutoSize = true,
            Margin = Padding.Empty
        };
        g.Controls.Add(valueLabel, 1, 0);
        return g;
    }

    private static TableLayoutPanel MakeEqualRowGrid(int cols, Padding margin)
    {
        var g = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 36,
            ColumnCount = cols,
            RowCount = 1,
            Margin = margin
        };
        float pct = 100f / cols;
        for (int i = 0; i < cols; i++) g.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, pct));
        g.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        return g;
    }

    private Button MakePillButton(string text, Action onClick)
    {
        var b = new Button
        {
            Text = text,
            Dock = DockStyle.Fill,
            FlatStyle = FlatStyle.Flat,
            BackColor = BgCard,
            ForeColor = TextMuted,
            Font = _fontBtn,
            Cursor = Cursors.Hand,
            UseCompatibleTextRendering = false
        };
        b.FlatAppearance.BorderSize = 1;
        b.FlatAppearance.BorderColor = BorderSubtle;
        b.Click += (_, _) => onClick();
        return b;
    }

    private static void StylePill(Button b, bool active)
    {
        b.BackColor = active ? OrangeFill : BgCard;
        b.ForeColor = active ? TextPrimary : TextMuted;
        b.FlatAppearance.BorderColor = active ? OrangeAccent : BorderSubtle;
    }

    public void ForceClose()
    {
        _forceClose = true;
        Close();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape)
        {
            Hide();
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_forceClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _fontBase.Dispose();
            _fontTitle.Dispose();
            _fontSub.Dispose();
            _fontSection.Dispose();
            _fontBtn.Dispose();
        }
        base.Dispose(disposing);
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
}
