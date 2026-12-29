using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace EmberHUD;

/// <summary>
/// Win32 UpdateLayeredWindow overlay rendering per-pixel ARGB text with drop shadow.
/// </summary>
public sealed class LayeredHudForm : Form
{
    private const int HotkeyCycleModeId = 9101;
    private const int HotkeyOpenSettingsId = 9102;

    private const int WM_HOTKEY = 0x0312;
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_SHIFT = 0x0004;
    private const uint MOD_NOREPEAT = 0x4000;
    private const uint VK_R = 0x52;

    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint GW_HWNDPREV = 3;
    private const byte AC_SRC_OVER = 0x00;
    private const byte AC_SRC_ALPHA = 0x01;
    private const int ULW_ALPHA = 0x02;

    private readonly HudSettings _settings;
    private readonly SystemSensors _sensors;
    private readonly EtwFrameTracker _frameTracker;
    private readonly Action _onOpenSettings;
    private readonly Action _onModeChanged;
    private readonly uint _showSettingsMsg;

    private readonly System.Windows.Forms.Timer _updateTimer;
    private IntPtr _lastForegroundHwnd;

    public bool AltRHotkeyFailed { get; private set; }

    // Cached GDI+ objects to avoid per-tick allocations and handle churn
    private readonly StringFormat _sf;
    private readonly SolidBrush _shadowBrush = new(ColShadow);
    private readonly Pen _sepPen = new(Color.FromArgb(52, 255, 255, 255), 1f);
    private readonly Dictionary<int, SolidBrush> _brushCache = new();
    private readonly Bitmap _measureBmp = new(1, 1, PixelFormat.Format32bppPArgb);
    private Font? _fontLbl, _fontVal;
    private float _cachedFontScale = -1f;

    private static readonly Color ColLabel = Color.FromArgb(255, 162, 172, 186);
    private static readonly Color ColWhite = Color.FromArgb(255, 245, 247, 250);
    private static readonly Color ColSoft = Color.FromArgb(255, 210, 218, 228);
    private static readonly Color ColMuted = Color.FromArgb(255, 148, 158, 174);
    private static readonly Color ColSleep = Color.FromArgb(255, 147, 197, 253);
    private static readonly Color ColAmber = Color.FromArgb(255, 251, 191, 36);
    private static readonly Color ColRed = Color.FromArgb(255, 248, 113, 113);
    private static readonly Color ColGreen = Color.FromArgb(255, 74, 222, 128);
    private static readonly Color ColShadow = Color.FromArgb(225, 0, 0, 0);

    private readonly record struct Token(string Text, Color Color, bool IsLabel, float SpaceAfter);

    public LayeredHudForm(HudSettings settings, SystemSensors sensors, EtwFrameTracker frameTracker, Action onOpenSettings, Action onModeChanged, uint showSettingsMsg = 0)
    {
        _settings = settings;
        _sensors = sensors;
        _frameTracker = frameTracker;
        _onOpenSettings = onOpenSettings;
        _onModeChanged = onModeChanged;
        _showSettingsMsg = showSettingsMsg;

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        Location = new Point(-32000, -32000);
        Size = new Size(1, 1);

        _sf = new StringFormat(StringFormat.GenericTypographic);
        _sf.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;

        _updateTimer = new System.Windows.Forms.Timer { Interval = _settings.UpdateIntervalMs };
        _updateTimer.Tick += (_, _) => RefreshHud();
    }

    private void EnsureFonts(float scale)
    {
        if (Math.Abs(_cachedFontScale - scale) < 0.001f && _fontLbl != null) return;
        _fontLbl?.Dispose();
        _fontVal?.Dispose();
        _fontLbl = new Font("Segoe UI", 8.2f * scale, FontStyle.Bold, GraphicsUnit.Point);
        _fontVal = new Font("Segoe UI", 9.6f * scale, FontStyle.Bold, GraphicsUnit.Point);
        _cachedFontScale = scale;
    }

    private SolidBrush GetBrush(Color c)
    {
        int argb = c.ToArgb();
        if (!_brushCache.TryGetValue(argb, out var b))
        {
            b = new SolidBrush(c);
            _brushCache[argb] = b;
        }
        return b;
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_TOPMOST | WS_EX_NOACTIVATE;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        AltRHotkeyFailed = !RegisterHotKey(Handle, HotkeyCycleModeId, MOD_ALT | MOD_NOREPEAT, VK_R);
        RegisterHotKey(Handle, HotkeyOpenSettingsId, MOD_ALT | MOD_SHIFT | MOD_NOREPEAT, VK_R);
        ApplySettings();
    }

    protected override void WndProc(ref Message m)
    {
        if (_showSettingsMsg != 0 && (uint)m.Msg == _showSettingsMsg)
        {
            _onOpenSettings();
            return;
        }
        if (m.Msg == WM_HOTKEY)
        {
            int id = m.WParam.ToInt32();
            if (id == HotkeyCycleModeId)
            {
                CycleMode();
                return;
            }
            if (id == HotkeyOpenSettingsId)
            {
                _onOpenSettings();
                return;
            }
        }
        base.WndProc(ref m);
    }

    public void CycleMode()
    {
        _settings.Mode = (HudDisplayMode)(((int)_settings.Mode + 1) % 4);
        SettingsStore.Save(_settings);
        ApplySettings();
        _onModeChanged();
    }

    public void ApplySettings()
    {
        _updateTimer.Interval = _settings.UpdateIntervalMs;

        if (_settings.Mode == HudDisplayMode.Hidden)
        {
            _updateTimer.Stop();
            _frameTracker.SetPaused(true);
            _sensors.SetPaused(true);
            if (Visible) Hide(); // Remove from DWM composition while keeping HWND alive for WM_HOTKEY
            return;
        }

        _frameTracker.SetPaused(false);
        _sensors.SetPaused(_settings.Mode == HudDisplayMode.Compact);
        if (!Visible)
        {
            Show();
            SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
        if (!_updateTimer.Enabled) _updateTimer.Start();
        RefreshHud();
    }

    private bool IsCoveredByForeground(IntPtr fg)
    {
        if (fg == IntPtr.Zero || fg == Handle) return false;
        IntPtr cur = GetWindow(Handle, GW_HWNDPREV);
        int guard = 0;
        while (cur != IntPtr.Zero && guard++ < 64)
        {
            if (cur == fg) return true;
            cur = GetWindow(cur, GW_HWNDPREV);
        }
        return false;
    }

    private void RefreshHud()
    {
        if (_settings.Mode == HudDisplayMode.Hidden || !IsHandleCreated) return;

        // Re-assert topmost only when foreground changes or covers the HUD
        IntPtr fg = GetForegroundWindow();
        if (fg != IntPtr.Zero && (fg != _lastForegroundHwnd || IsCoveredByForeground(fg)))
        {
            _lastForegroundHwnd = fg;
            SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }

        bool detailed = _settings.Mode == HudDisplayMode.Detailed;
        var frames = _frameTracker.Sample(includeGraph: detailed && _settings.ShowFrameTimeGraph);
        var sys = _settings.Mode == HudDisplayMode.Compact
            ? default
            : _sensors.Sample(_settings.OptimusSleepSafe, detailed);

        float scale = (float)_settings.Scale;
        EnsureFonts(scale);
        var fontLbl = _fontLbl!;
        var fontVal = _fontVal!;

        var rows = new List<List<Token>>();
        bool showGraph = false;

        string fpsStr = frames.HasActiveFrames ? $"{Math.Round(frames.Fps):0}" : "--";
        string lowStr = frames.HasActiveFrames ? $"{Math.Round(frames.OnePercentLowFps):0}" : "--";
        string msStr = frames.HasActiveFrames ? $"{frames.AvgFrameTimeMs:F1}ms" : "--";
        Color fpsCol = frames.HasActiveFrames ? GetFpsColor(frames.Fps) : ColMuted;
        Color lowCol = frames.HasActiveFrames ? GetFpsColor(frames.OnePercentLowFps) : ColMuted;

        if (_settings.Mode == HudDisplayMode.Compact)
        {
            rows.Add(new List<Token>
            {
                new("FPS", ColLabel, true, 4),
                new(fpsStr, fpsCol, false, 10),
                new("1%", ColLabel, true, 4),
                new(lowStr, lowCol, false, 0)
            });
        }
        else if (_settings.Mode == HudDisplayMode.Standard)
        {
            var r = new List<Token>
            {
                new("FPS", ColLabel, true, 4),
                new(fpsStr, fpsCol, false, 9),
                new("1%", ColLabel, true, 4),
                new(lowStr, lowCol, false, 9),
                new(msStr, ColSoft, false, 0),
                new("|", ColMuted, true, 0),
                new("GPU", ColLabel, true, 4)
            };

            if (!sys.HasNvidiaGpu)
                r.Add(new("N/A", ColMuted, false, 0));
            else if (sys.IsGpuSleeping)
                r.Add(new("SLEEP", ColSleep, false, 0));
            else
            {
                r.Add(new($"{Math.Round(sys.GpuUsagePercent):0}%", ColWhite, false, 6));
                r.Add(new($"{Math.Round(sys.GpuTempC):0}°", GetTempColor(sys.GpuTempC), false, 6));
                r.Add(new($"{Math.Round(sys.GpuPowerW):0}W", ColSoft, false, 0));
            }

            r.Add(new("|", ColMuted, true, 0));
            r.Add(new("CPU", ColLabel, true, 4));
            r.Add(new($"{Math.Round(sys.CpuUsagePercent):0}%", ColWhite, false, (sys.HasCpuTemp || sys.HasCpuPower) ? 6 : 0));
            if (sys.HasCpuTemp)
                r.Add(new($"{Math.Round(sys.CpuTempC):0}°", GetTempColor(sys.CpuTempC), false, sys.HasCpuPower ? 6 : 0));
            if (sys.HasCpuPower)
                r.Add(new($"{Math.Round(sys.CpuPowerW):0}W", ColSoft, false, 0));

            r.Add(new("|", ColMuted, true, 0));
            r.Add(new("RAM", ColLabel, true, 4));
            r.Add(new($"{sys.RamUsedGb:F1}G", ColWhite, false, 0));

            rows.Add(r);
        }
        else // Detailed
        {
            string proc = !string.IsNullOrEmpty(frames.ActiveProcessName)
                ? $"{frames.ActiveProcessName}.exe"
                : (frames.IsEtwActive ? "Desktop" : "ETW Off");

            rows.Add(new List<Token>
            {
                new("FPS", ColLabel, true, 4),
                new(fpsStr, fpsCol, false, 10),
                new("1% LOW", ColLabel, true, 4),
                new(lowStr, lowCol, false, 10),
                new(msStr, ColSoft, false, 0),
                new("|", ColMuted, true, 0),
                new(proc, ColLabel, true, 0)
            });

            var r2 = new List<Token> { new("GPU", ColLabel, true, 4) };
            if (!sys.HasNvidiaGpu)
                r2.Add(new("N/A", ColMuted, false, 0));
            else if (sys.IsGpuSleeping)
                r2.Add(new("SLEEP", ColSleep, false, 0));
            else
            {
                r2.Add(new($"{Math.Round(sys.GpuUsagePercent):0}%", ColWhite, false, 5));
                r2.Add(new($"{Math.Round(sys.GpuTempC):0}°C", GetTempColor(sys.GpuTempC), false, 5));
                r2.Add(new($"{sys.GpuPowerW:F0}W", ColSoft, false, 5));
                r2.Add(new($"{sys.GpuClockMhz}MHz", ColLabel, true, 6));
                r2.Add(new($"VRAM {sys.VramUsedGb:F1}/{sys.VramTotalGb:F0}G", ColLabel, true, 0));
            }

            r2.Add(new("|", ColMuted, true, 0));
            r2.Add(new("CPU", ColLabel, true, 4));
            r2.Add(new($"{Math.Round(sys.CpuUsagePercent):0}%", ColWhite, false, 5));
            if (sys.HasCpuTemp)
                r2.Add(new($"{Math.Round(sys.CpuTempC):0}°C", GetTempColor(sys.CpuTempC), false, 5));
            if (sys.HasCpuPower)
                r2.Add(new($"{sys.CpuPowerW:F0}W", ColSoft, false, 5));
            r2.Add(new($"{sys.CpuClockGhz:F2}GHz", ColLabel, true, 0));

            r2.Add(new("|", ColMuted, true, 0));
            r2.Add(new("RAM", ColLabel, true, 4));
            r2.Add(new($"{sys.RamUsedGb:F1}/{sys.RamTotalGb:F0}G", ColWhite, false, 0));
            rows.Add(r2);

            showGraph = _settings.ShowFrameTimeGraph && frames.HasActiveFrames && frames.RecentFrameTimesMs.Length >= 2;
        }

        // Measure exact pixel dimensions
        int padX = (int)Math.Round(10 * scale);
        int padY = (int)Math.Round(5 * scale);
        int rowGap = (int)Math.Round(3 * scale);
        int graphH = showGraph ? (int)Math.Round(20 * scale) : 0;
        int sepPad = (int)Math.Round(8 * scale);

        float maxRowW = 0;
        float rowH = 0;

        using (var mg = Graphics.FromImage(_measureBmp))
        {
            mg.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            rowH = mg.MeasureString("FPS 999°", fontVal, PointF.Empty, _sf).Height + (1.5f * scale);

            foreach (var row in rows)
            {
                float w = 0;
                foreach (var t in row)
                {
                    if (t.Text == "|") { w += sepPad * 2 + 1; continue; }
                    var f = t.IsLabel ? fontLbl : fontVal;
                    w += mg.MeasureString(t.Text, f, PointF.Empty, _sf).Width + (t.SpaceAfter * scale);
                }
                if (w > maxRowW) maxRowW = w;
            }
        }

        int bmpW = Math.Max(40, (int)Math.Ceiling(maxRowW + padX * 2 + 2));
        int bmpH = Math.Max(22, (int)Math.Ceiling(padY * 2 + rows.Count * rowH + Math.Max(0, rows.Count - 1) * rowGap + (showGraph ? graphH + 5 : 0)));

        using var bmp = new Bitmap(bmpW, bmpH, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);

            int bgAlpha = (int)Math.Round(Math.Clamp(_settings.Opacity, 0.0, 0.95) * 255.0);
            if (bgAlpha > 8)
            {
                using var path = CreateRoundedRect(0, 0, bmpW - 1, bmpH - 1, (int)Math.Round(6 * scale));
                using var bgBrush = new SolidBrush(Color.FromArgb(bgAlpha, 10, 12, 16));
                g.FillPath(bgBrush, path);

                int borderAlpha = Math.Min(45, bgAlpha / 3);
                using var pen = new Pen(Color.FromArgb(borderAlpha, 255, 255, 255), 1f);
                g.DrawPath(pen, path);
            }

            float y = padY;
            foreach (var row in rows)
            {
                float x = padX;
                foreach (var t in row)
                {
                    if (t.Text == "|")
                    {
                        float sx = x + sepPad;
                        g.DrawLine(_sepPen, sx, y + 2, sx, y + rowH - 2);
                        x += sepPad * 2 + 1;
                        continue;
                    }

                    var f = t.IsLabel ? fontLbl : fontVal;
                    SizeF sz = g.MeasureString(t.Text, f, PointF.Empty, _sf);
                    float ty = y + (rowH - sz.Height) / 2f;

                    // 1px drop shadow for readability over bright or dark backgrounds
                    g.DrawString(t.Text, f, _shadowBrush, x + 1f, ty + 1f, _sf);
                    g.DrawString(t.Text, f, GetBrush(t.Color), x, ty, _sf);

                    x += sz.Width + (t.SpaceAfter * scale);
                }
                y += rowH + rowGap;
            }

            // Frame-time sparkline in Detailed mode
            if (showGraph)
            {
                float gy = y + 1;
                float gw = bmpW - padX * 2;
                using var gBg = new SolidBrush(Color.FromArgb(75, 0, 0, 0));
                g.FillRectangle(gBg, padX, gy, gw, graphH);

                // 16.6 ms (60 FPS) reference line
                using var guidePen = new Pen(Color.FromArgb(40, 255, 255, 255), 1f) { DashStyle = DashStyle.Dot };
                float midY = gy + graphH * 0.5f;
                g.DrawLine(guidePen, padX, midY, padX + gw, midY);

                var samples = frames.RecentFrameTimesMs;
                var pts = new PointF[samples.Length];
                float step = gw / Math.Max(1, samples.Length - 1);
                double peak = 0;
                for (int i = 0; i < samples.Length; i++)
                {
                    double dt = samples[i];
                    if (dt > peak) peak = dt;
                    float clamped = (float)Math.Clamp(dt, 0.0, 33.3);
                    pts[i] = new PointF(padX + i * step, gy + graphH - 1 - (clamped / 33.3f) * (graphH - 2));
                }
                Color lineCol = peak > 25.0 ? ColRed : (peak > 16.8 ? ColAmber : ColGreen);
                using var linePen = new Pen(lineCol, 1.3f);
                g.DrawLines(linePen, pts);
            }
        }

        // Compute exact screen position on primary working area
        Rectangle work = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        int m = _settings.EdgeMargin;
        int dstX = _settings.Corner is HudCorner.TopLeft or HudCorner.BottomLeft ? work.Left + m : work.Right - bmpW - m;
        int dstY = _settings.Corner is HudCorner.TopLeft or HudCorner.TopRight ? work.Top + m : work.Bottom - bmpH - m;

        CommitLayeredBitmap(bmp, dstX, dstY);
    }

    private void CommitLayeredBitmap(Bitmap bitmap, int dstX, int dstY)
    {
        IntPtr screenDc = GetDC(IntPtr.Zero);
        IntPtr memDc = CreateCompatibleDC(screenDc);
        IntPtr hBitmap = IntPtr.Zero;
        IntPtr oldBitmap = IntPtr.Zero;
        try
        {
            hBitmap = bitmap.GetHbitmap(Color.FromArgb(0));
            oldBitmap = SelectObject(memDc, hBitmap);

            var size = new SIZE { cx = bitmap.Width, cy = bitmap.Height };
            var srcLoc = new POINT { x = 0, y = 0 };
            var dstLoc = new POINT { x = dstX, y = dstY };
            var blend = new BLENDFUNCTION
            {
                BlendOp = AC_SRC_OVER,
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = AC_SRC_ALPHA
            };

            UpdateLayeredWindow(Handle, screenDc, ref dstLoc, ref size, memDc, ref srcLoc, 0, ref blend, ULW_ALPHA);
        }
        finally
        {
            if (oldBitmap != IntPtr.Zero) SelectObject(memDc, oldBitmap);
            if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private static GraphicsPath CreateRoundedRect(int x, int y, int w, int h, int r)
    {
        var p = new GraphicsPath();
        r = Math.Clamp(r, 1, Math.Max(1, Math.Min(w, h) / 2));
        int d = r * 2;
        p.AddArc(x, y, d, d, 180, 90);
        p.AddArc(x + w - d, y, d, d, 270, 90);
        p.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        p.AddArc(x, y + h - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    private static Color GetFpsColor(double fps) => fps >= 55 ? ColWhite : (fps >= 38 ? ColAmber : ColRed);
    private static Color GetTempColor(double tempC) => tempC < 78 ? ColWhite : (tempC < 88 ? ColAmber : ColRed);

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _updateTimer.Stop();
        _updateTimer.Dispose();
        if (IsHandleCreated)
        {
            UnregisterHotKey(Handle, HotkeyCycleModeId);
            UnregisterHotKey(Handle, HotkeyOpenSettingsId);
        }
        _sf.Dispose();
        _shadowBrush.Dispose();
        _sepPen.Dispose();
        _measureBmp.Dispose();
        _fontLbl?.Dispose();
        _fontVal?.Dispose();
        foreach (var b in _brushCache.Values) b.Dispose();
        _brushCache.Clear();
        base.OnFormClosing(e);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int x;
        public int y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE
    {
        public int cx;
        public int cy;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct BLENDFUNCTION
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UpdateLayeredWindow(
        IntPtr hwnd,
        IntPtr hdcDst,
        ref POINT pptDst,
        ref SIZE psize,
        IntPtr hdcSrc,
        ref POINT pptSrc,
        int crKey,
        ref BLENDFUNCTION pblend,
        int dwFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int X,
        int Y,
        int cx,
        int cy,
        uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);
}
