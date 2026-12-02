using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SheikzAmpMod.Audio.Dsp;

/// <summary>One voice character. All values can be edited in girlvoice.json without rebuilding.</summary>
public sealed class GirlPreset
{
    public double PitchRatio { get; set; } = 1.0;      // 2.5 = 2.5x the natural pitch
    public double FormantScale { get; set; } = 1.0;    // >1 = smaller vocal tract
    public double IntonationExpand { get; set; } = 1.0; // reserved: not applied in realtime yet
    public double Breathiness { get; set; } = 0.0;     // noise above 3 kHz, follows the voice envelope
    public double LowCutHz { get; set; } = 60;
    public double ChestCutDb { get; set; } = 0;        // around 350 Hz (negative = cut)
    public double PresenceDb { get; set; } = 0;        // 2.5-5 kHz
    public double AirDb { get; set; } = 0;             // 7-11 kHz
}

public sealed class CurvePoint
{
    public double At { get; set; }          // slider position 0..1
    public string Preset { get; set; } = "neutral";
}

/// <summary>One extra voice layered behind the main voice in Singer mode (a double, a backing harmony, ...).</summary>
public sealed class SingerVoice
{
    public bool Enabled { get; set; } = true;
    public double Semitones { get; set; }     // pitch offset from the main voice
    public double Cents { get; set; }         // fine detune on top
    public double GainDb { get; set; } = -9;
    public double DelayMs { get; set; }       // small delay so the layers don't phase-lock with the main voice
    public double Pan { get; set; }           // -1 = hard left, +1 = hard right
}

/// <summary>Everything that makes the voice feel like a singer. Tune freely in girlvoice.json.</summary>
public sealed class SingerSettings
{
    /// <summary>Multiplies the preset's IntonationExpand: >1 exaggerates how far your pitch moves from your average.</summary>
    public double ExpandBoost { get; set; } = 1.4;
    public double VibratoCents { get; set; } = 35;     // +-cents on held sounds
    public double VibratoHz { get; set; } = 5.6;
    public double VibratoOnsetMs { get; set; } = 250;  // vibrato only starts after the voice has been held this long...
    public double VibratoRampMs { get; set; } = 350;   // ...and fades in over this
    public double ReverbMix { get; set; } = 0.08;      // 0 = dry
    public double ReverbRoom { get; set; } = 0.75;     // 0..1 tail length
    public double ReverbDamp { get; set; } = 0.45;     // 0..1 darker tail
    public List<SingerVoice> Voices { get; set; } = new()
    {
        new SingerVoice { Cents = -12, GainDb = -8, DelayMs = 14, Pan = -0.9 },    // double-tracked, slightly flat, left
        new SingerVoice { Cents = +12, GainDb = -8, DelayMs = 22, Pan = +0.9 },    // double-tracked, slightly sharp, right
        new SingerVoice { Semitones = -5, GainDb = -14, DelayMs = 9, Pan = 0 },    // backing voice a fourth below
    };
}

public sealed class GirlVoiceConfig
{
    /// <summary>Slider 0..1 walks through these points; values between two points are interpolated.</summary>
    public List<CurvePoint> Curve { get; set; } = new();
    public Dictionary<string, GirlPreset> Presets { get; set; } = new();
    /// <summary>Rubber Band window: false = short (lower latency), true = medium (a bit smoother, more latency).</summary>
    public bool WindowMedium { get; set; } = false;

    /// <summary>Bumped when the built-in presets are corrected; an older girlvoice.json is then backed up and replaced.</summary>
    public int Version { get; set; } = 1;   // a file without this field is version 1
    public const int CurrentVersion = 3;

    /// <summary>Settings of the Singer switch on the Girl Voice card.</summary>
    public SingerSettings Singer { get; set; } = new();

    public static GirlVoiceConfig CreateDefault() => new()
    {
        Version = CurrentVersion,
        Curve =
        {
            new CurvePoint { At = 0.00, Preset = "neutral" },
            new CurvePoint { At = 0.35, Preset = "A" },
            new CurvePoint { At = 0.70, Preset = "B" },
            new CurvePoint { At = 1.00, Preset = "C" },
        },
        Presets =
        {
            ["neutral"] = new GirlPreset(),
            // Starting values from the offline WORLD tests on the owner's voice (natural pitch ~98 Hz).
            ["A"] = new GirlPreset { PitchRatio = 2.5, FormantScale = 1.30, IntonationExpand = 1.25, Breathiness = 0.05, LowCutHz = 200, ChestCutDb = -5, PresenceDb = 4, AirDb = 1.5 },
            ["B"] = new GirlPreset { PitchRatio = 2.8, FormantScale = 1.40, IntonationExpand = 1.40, Breathiness = 0.10, LowCutHz = 220, ChestCutDb = -6, PresenceDb = 5, AirDb = 2 },
            ["C"] = new GirlPreset { PitchRatio = 3.1, FormantScale = 1.50, IntonationExpand = 1.50, Breathiness = 0.12, LowCutHz = 250, ChestCutDb = -7, PresenceDb = 6, AirDb = 2.5 },
            // Not on the slider by default: swap "D" into the Curve to try it.
            ["D"] = new GirlPreset { PitchRatio = 2.7, FormantScale = 1.38, IntonationExpand = 1.30, Breathiness = 0.20, LowCutHz = 220, ChestCutDb = -6, PresenceDb = 3, AirDb = 3 },
        },
    };

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DictionaryKeyPolicy = null,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string DefaultPath => Path.Combine(AppContext.BaseDirectory, "girlvoice.json");

    /// <summary>Loads girlvoice.json next to the exe; writes the defaults there if it doesn't exist or can't be read.</summary>
    public static GirlVoiceConfig LoadOrCreate(string? path = null)
    {
        path ??= DefaultPath;
        try
        {
            if (File.Exists(path))
            {
                var cfg = JsonSerializer.Deserialize<GirlVoiceConfig>(File.ReadAllText(path), Json);
                string why = "empty file";
                if (cfg != null && cfg.Version < CurrentVersion)
                {
                    // Built-in presets were corrected (e.g. breathiness scaling): keep the user's old file as a backup
                    // and start from the new defaults.
                    try { File.Copy(path, path + ".old", overwrite: true); } catch { }
                    var fresh = CreateDefault();
                    File.WriteAllText(path, JsonSerializer.Serialize(fresh, Json));
                    Log.Write($"girlvoice.json was version {cfg.Version}; replaced by version {CurrentVersion} (old copy saved as girlvoice.json.old).");
                    return fresh;
                }
                if (cfg != null && cfg.Validate(out why)) return cfg;
                Log.Write($"girlvoice.json invalid ({why}); using built-in defaults.");
            }
            else
            {
                File.WriteAllText(path, JsonSerializer.Serialize(CreateDefault(), Json));
            }
        }
        catch (Exception ex)
        {
            Log.Write("Could not load girlvoice.json: " + ex.Message);
        }
        return CreateDefault();
    }

    public bool Validate(out string reason)
    {
        if (Curve.Count < 2) { reason = "curve needs at least 2 points"; return false; }
        foreach (var c in Curve)
            if (!Presets.ContainsKey(c.Preset)) { reason = $"curve refers to unknown preset '{c.Preset}'"; return false; }
        for (int i = 1; i < Curve.Count; i++)
            if (Curve[i].At <= Curve[i - 1].At) { reason = "curve positions must increase"; return false; }
        foreach (var (name, p) in Presets)
            if (p.PitchRatio < 0.25 || p.PitchRatio > 4 || p.FormantScale < 0.5 || p.FormantScale > 2.5)
            { reason = $"preset '{name}' has an out-of-range pitch ratio or formant scale"; return false; }
        reason = "";
        return true;
    }

    /// <summary>Slider position (0..1) -> interpolated voice parameters. Pitch is interpolated geometrically.</summary>
    public GirlPreset Evaluate(double s)
    {
        s = Math.Clamp(s, 0, 1);
        int i = 0;
        while (i < Curve.Count - 2 && s > Curve[i + 1].At) i++;
        var a = Presets[Curve[i].Preset];
        var b = Presets[Curve[i + 1].Preset];
        double t = Math.Clamp((s - Curve[i].At) / (Curve[i + 1].At - Curve[i].At), 0, 1);
        double L(double x, double y) => x + (y - x) * t;
        return new GirlPreset
        {
            PitchRatio = Math.Exp(L(Math.Log(a.PitchRatio), Math.Log(b.PitchRatio))),
            FormantScale = L(a.FormantScale, b.FormantScale),
            IntonationExpand = L(a.IntonationExpand, b.IntonationExpand),
            Breathiness = L(a.Breathiness, b.Breathiness),
            LowCutHz = L(a.LowCutHz, b.LowCutHz),
            ChestCutDb = L(a.ChestCutDb, b.ChestCutDb),
            PresenceDb = L(a.PresenceDb, b.PresenceDb),
            AirDb = L(a.AirDb, b.AirDb),
        };
    }
}
