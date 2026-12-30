using System;
using System.IO;
using System.Text.Json;

namespace EmberHUD;

public enum HudDisplayMode
{
    Compact = 0,   // FPS | 1%
    Standard = 1,  // Single-line bar: FPS | 1% | ms | GPU | CPU | RAM
    Detailed = 2,  // Two-line stats + VRAM, clocks, optional frame-time graph
    Hidden = 3     // Hidden until Alt+R
}

public enum HudCorner
{
    TopRight = 0,
    TopLeft = 1,
    BottomRight = 2,
    BottomLeft = 3
}

public sealed class HudSettings
{
    public HudDisplayMode Mode { get; set; } = HudDisplayMode.Standard;
    public HudCorner Corner { get; set; } = HudCorner.TopRight;
    public double Scale { get; set; } = 1.0;          // 0.85 .. 1.35
    public double Opacity { get; set; } = 0.56;       // 0.00 .. 0.92
    public int EdgeMargin { get; set; } = 10;         // px from screen edge
    public int UpdateIntervalMs { get; set; } = 1000; // 1000 or 500 ms
    public bool OptimusSleepSafe { get; set; } = true;
    public bool ShowFrameTimeGraph { get; set; } = true;

    public void ResetToDefaults()
    {
        Mode = HudDisplayMode.Standard;
        Corner = HudCorner.TopRight;
        Scale = 1.0;
        Opacity = 0.56;
        EdgeMargin = 10;
        UpdateIntervalMs = 1000;
        OptimusSleepSafe = true;
        ShowFrameTimeGraph = true;
    }
}

public static class SettingsStore
{
    private static readonly string StorePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "EmberHUD",
        "settings.json");

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static HudSettings Load()
    {
        try
        {
            if (File.Exists(StorePath))
            {
                var loaded = JsonSerializer.Deserialize<HudSettings>(File.ReadAllText(StorePath), JsonOpts);
                if (loaded != null)
                {
                    loaded.Scale = Math.Clamp(loaded.Scale, 0.85, 1.35);
                    loaded.Opacity = Math.Clamp(loaded.Opacity, 0.0, 0.95);
                    loaded.EdgeMargin = Math.Clamp(loaded.EdgeMargin, 4, 60);
                    loaded.UpdateIntervalMs = loaded.UpdateIntervalMs <= 600 ? 500 : 1000;
                    return loaded;
                }
            }
        }
        catch { }
        return new HudSettings();
    }

    public static void Save(HudSettings settings)
    {
        try
        {
            string? dir = Path.GetDirectoryName(StorePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(StorePath, JsonSerializer.Serialize(settings, JsonOpts));
        }
        catch { }
    }
}
