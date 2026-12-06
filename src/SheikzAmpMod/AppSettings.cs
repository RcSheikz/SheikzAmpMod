using System.IO;
using System.Text.Json;

namespace SheikzAmpMod;

/// <summary>
/// What the app remembers between launches: %LOCALAPPDATA%\SheikzAmpMod\settings.json.
/// Amplifier / Girl Voice ON-OFF are deliberately NOT remembered (they always start off, so nothing surprising
/// comes out loud right after launch); their slider positions are.
/// </summary>
public sealed class AppSettings
{
    public string? InputDeviceId { get; set; }
    public string? InputDeviceName { get; set; }
    public string? OutputDeviceId { get; set; }
    public string? OutputDeviceName { get; set; }
    public bool SelfHear { get; set; } = true;
    public double SelfHearDb { get; set; } = -12;
    public double AmpValue { get; set; } = 50;
    public double GirlValue { get; set; } = 50;
    public bool GirlSinger { get; set; } = true;
    public double DestroyValue { get; set; } = 50;
    public double EchoScalePct { get; set; } = 100;
    public double LoopOutPct { get; set; } = 100;
    public bool DestroyNoGaps { get; set; }
    public bool DestroyPower2 { get; set; }
    public bool NoiseClean { get; set; } = true;
    public double NoiseValue { get; set; } = 50;

    public double? Left { get; set; }
    public double? Top { get; set; }
    public double? Width { get; set; }
    public double? Height { get; set; }
    public bool Maximized { get; set; }

    private static string FilePath => Path.Combine(SheikzAmpMod.Audio.Loops.LoopManager.DataRoot, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
        }
        catch (Exception ex) { Log.Write("Could not read settings.json: " + ex.Message); }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) { Log.Write("Could not save settings.json: " + ex.Message); }
    }
}
