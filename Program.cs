using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace EmberHUD;

internal static class Program
{
    [DllImport("psapi.dll")]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private static readonly IntPtr HWND_BROADCAST = new(0xFFFF);
    private static uint _showSettingsMsg;

    private static Mutex? _singleInstanceMutex;
    private static HudSettings _settings = null!;
    private static SystemSensors? _sensors;
    private static EtwFrameTracker? _frameTracker;
    private static LayeredHudForm? _hud;
    private static SettingsForm? _settingsForm;
    private static NotifyIcon? _trayIcon;
    private static System.Windows.Forms.Timer? _trimTimer;
    private static Icon _appIcon = SystemIcons.Application;
    private static bool _ownsAppIcon;
    private static Image? _logoPng;

    [STAThread]
    private static void Main()
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        _showSettingsMsg = RegisterWindowMessageW("EmberHUD_ShowSettings_Msg");

        _singleInstanceMutex = new Mutex(true, "Global\\EmberHUD_SingleInstance_Mutex", out bool createdNew);
        if (!createdNew)
        {
            if (_showSettingsMsg != 0)
                PostMessageW(HWND_BROADCAST, _showSettingsMsg, IntPtr.Zero, IntPtr.Zero);
            return;
        }

        // Keep below normal priority so games take scheduling precedence
        try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }

        Application.ThreadException += (_, e) => LogError("ThreadException", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex) LogError("UnhandledException", ex);
            Cleanup();
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Cleanup();

        LoadAssets();

        _settings = SettingsStore.Load();
        _sensors = new SystemSensors();
        _frameTracker = new EtwFrameTracker();
        _frameTracker.Start();

        _hud = new LayeredHudForm(_settings, _sensors, _frameTracker, ShowSettings, RebuildTrayMenu, _showSettingsMsg);
        if (_settings.Mode == HudDisplayMode.Hidden)
            _ = _hud.Handle; // Create handle so global hotkeys stay active while hidden
        else
            _hud.Show();

        SetupTray();

        // Trim startup working set once UI is initialized
        _trimTimer = new System.Windows.Forms.Timer { Interval = 2500 };
        _trimTimer.Tick += (_, _) =>
        {
            _trimTimer?.Stop();
            _trimTimer?.Dispose();
            _trimTimer = null;
            try
            {
                GC.Collect(2, GCCollectionMode.Optimized, false);
                EmptyWorkingSet(Process.GetCurrentProcess().Handle);
            }
            catch { }
        };
        _trimTimer.Start();

        Application.Run();
        Cleanup();
    }

    private static void LoadAssets()
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            using Stream? icoStream = asm.GetManifestResourceStream("EmberHUD.Assets.ember-logo.ico");
            if (icoStream != null) { _appIcon = new Icon(icoStream); _ownsAppIcon = true; }
            using Stream? pngStream = asm.GetManifestResourceStream("EmberHUD.Assets.ember-logo.png");
            if (pngStream != null)
            {
                using var tmp = Image.FromStream(pngStream);
                _logoPng = new Bitmap(tmp);
            }
        }
        catch { }
    }

    private static void SetupTray()
    {
        _trayIcon = new NotifyIcon
        {
            Icon = _appIcon,
            Text = "EmberHUD (Alt+R: Mode | Alt+Shift+R: Settings)",
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) => ShowSettings();
        RebuildTrayMenu();
    }

    private static void RebuildTrayMenu()
    {
        if (_trayIcon == null) return;
        var oldMenu = _trayIcon.ContextMenuStrip;
        var menu = new ContextMenuStrip();
        menu.Items.Add(MakeModeItem("Compact (FPS / 1%)", HudDisplayMode.Compact));
        menu.Items.Add(MakeModeItem("Standard (Slim Gaming Bar)", HudDisplayMode.Standard));
        menu.Items.Add(MakeModeItem("Detailed (+ Frame Graph)", HudDisplayMode.Detailed));
        menu.Items.Add(MakeModeItem("Hidden (Alt+R to show)", HudDisplayMode.Hidden));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Settings...  (Alt+Shift+R)", null, (_, _) => ShowSettings());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Quit EmberHUD", null, (_, _) => QuitApp());
        _trayIcon.ContextMenuStrip = menu;
        oldMenu?.Dispose();
    }

    private static ToolStripMenuItem MakeModeItem(string text, HudDisplayMode mode)
    {
        var item = new ToolStripMenuItem(text) { Checked = _settings.Mode == mode };
        item.Click += (_, _) =>
        {
            _settings.Mode = mode;
            SettingsStore.Save(_settings);
            _hud?.ApplySettings();
            _settingsForm?.SyncUi();
            RebuildTrayMenu();
        };
        return item;
    }

    private static void ShowSettings()
    {
        if (_settingsForm == null || _settingsForm.IsDisposed)
        {
            _settingsForm = new SettingsForm(_settings, _appIcon, _logoPng, _hud?.AltRHotkeyFailed ?? false, () =>
            {
                _hud?.ApplySettings();
                RebuildTrayMenu();
            }, QuitApp);
        }
        _settingsForm.SyncUi();
        _settingsForm.Show();
        _settingsForm.Activate();
    }

    private static void QuitApp()
    {
        Cleanup();
        Application.Exit();
    }

    private static void Cleanup()
    {
        try { _trimTimer?.Stop(); _trimTimer?.Dispose(); _trimTimer = null; } catch { }
        try { if (_trayIcon != null) { _trayIcon.Visible = false; _trayIcon.Dispose(); _trayIcon = null; } } catch { }
        try { _settingsForm?.ForceClose(); _settingsForm = null; } catch { }
        try { _hud?.Close(); _hud?.Dispose(); _hud = null; } catch { }
        try { _frameTracker?.Dispose(); _frameTracker = null; } catch { }
        try { _sensors?.Dispose(); _sensors = null; } catch { }
        try { if (_ownsAppIcon) { _appIcon.Dispose(); _ownsAppIcon = false; } } catch { }
        try { _logoPng?.Dispose(); _logoPng = null; } catch { }
        try { _singleInstanceMutex?.Dispose(); _singleInstanceMutex = null; } catch { }
    }

    private static void LogError(string tag, Exception ex)
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "EmberHUD");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "error.log"), $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {tag}: {ex}\r\n\r\n");
        }
        catch { }
    }
}
