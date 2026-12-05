using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using NAudio.Wave;

namespace SheikzAmpMod.Audio.Loops;

public enum SlotState { Empty, Recording, Saving, Ready }

/// <summary>One loop module. Fields written by the audio thread are only touched there.</summary>
public sealed class LoopSlot
{
    /// <summary>Stable number of the module. Its recording lives in loop{Id}.wav and the id is never reused.</summary>
    public int Id;
    /// <summary>The name the owner gave it ("" = not renamed, shown as "LOOP {Id}").</summary>
    public string Name = "";
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? $"LOOP {Id}" : Name;

    public volatile SlotState State = SlotState.Empty;

    // the recording (stereo interleaved 16-bit, 48 kHz) and a thumbnail for the UI
    public short[]? Clip;
    public int ClipFrames;
    public float[] Waveform = Array.Empty<float>();

    // settings, saved with the module
    public double Speed = 1.0;          // 1.00 .. 1.50 (faster only); the voice pitch is always kept
    public double TrimStart = 0.0;      // the part of the recording that loops, as fractions 0..1 of the clip
    public double TrimEnd = 1.0;        // (non-destructive: the full recording is kept)
    public double VolumePct = 100;      // 0 .. 400

    // playback
    public volatile bool Playing;       // the user wants it looping
    public volatile PlayBuffer? Buffer; // loop-ready, speed-baked; swapped atomically when a new speed/trim is ready
    public volatile bool Rendering;     // a new speed/trim is being prepared
    public CancellationTokenSource? RenderCts;
    public double Position;             // audio thread only
    public float Fade, Gain;            // audio thread only
    public PlayBuffer? LastBuffer;      // audio thread only

    // recording
    public readonly List<short[]> Chunks = new();
    public short[]? Cur;
    public int CurFrames;
    public volatile int RecordedFrames;

    public double Seconds => (State == SlotState.Recording ? RecordedFrames : ClipFrames) / 48000.0;
    /// <summary>Length of the part that loops (after trimming, before any speed-up).</summary>
    public double RegionSeconds => (TrimEnd - TrimStart) * ClipFrames / 48000.0;
    public bool IsTrimmed => TrimStart > 0.0005 || TrimEnd < 0.9995;
    /// <summary>Approximate memory this module holds (recording + the prepared loop).</summary>
    public long MemoryBytes => (Clip?.LongLength ?? 0) * 2 + (Buffer?.Data.LongLength ?? 0) * 2;

    /// <summary>Playback position 0..1 inside the loop (for the UI playhead).</summary>
    public double PlayFraction { get { var b = Buffer; return b == null || b.Frames == 0 ? 0 : Math.Clamp(Position / b.Frames, 0, 1); } }
}

/// <summary>
/// Live loop recorder. Records the FINAL mic output (after noise cleaner, Girl Voice, Amplifier and Echo, before the loops are
/// mixed in), keeps clips in modules on disk until the owner deletes them, and plays them on loop mixed into the live signal.
/// Any number of modules can be added; nothing is ever removed automatically.
/// </summary>
public sealed class LoopManager
{
    public const int DefaultSlotCount = 4;                  // what a brand-new install starts with
    public const int MaxNameLength = 24;
    public const int MaxFrames = 48000 * 60 * 5;            // 5 minutes per clip
    private const int ChunkFrames = 9600;                   // 0.2 s chunks (small enough to stay out of the large-object heap)

    // copy-on-write list: the audio thread reads the array reference once per block, the UI replaces it when modules change
    private volatile LoopSlot[] _slots = Array.Empty<LoopSlot>();
    private int _nextId = 1;
    public IReadOnlyList<LoopSlot> Slots => _slots;

    public volatile bool EngineRunning;
    /// <summary>Raised on any thread when a module's state changed (recording finished, saved, prepared...).</summary>
    public event Action? Changed;

    private readonly object _recLock = new();
    private readonly object _saveLock = new();
    private LoopSlot? _recSlot;
    private bool _settingsDamaged;
    private readonly string _dir;
    /// <summary>The owner's data folder. SHEIKZAMPMOD_DATA_DIR redirects it (used by automated tests so they can never touch real recordings).</summary>
    internal static string DataRoot =>
        Environment.GetEnvironmentVariable("SHEIKZAMPMOD_DATA_DIR") is { Length: > 0 } o ? o
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SheikzAmpMod");
    private static string DefaultDir => Path.Combine(DataRoot, "loops");

    private sealed class ModuleSettings
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public double Speed { get; set; } = 1;
        public double VolumePct { get; set; } = 100;
        public double TrimStart { get; set; } = 0;
        public double TrimEnd { get; set; } = 1;
    }
    private sealed class SettingsFile
    {
        public int NextId { get; set; } = 1;
        public List<ModuleSettings> Modules { get; set; } = new();
    }

    /// <param name="directory">Where clips and settings are stored (default: %LOCALAPPDATA%\SheikzAmpMod\loops). Tests pass a temp folder.</param>
    public LoopManager(string? directory = null)
    {
        _dir = directory ?? DefaultDir;
        try { Load(); } catch (Exception ex) { Log.Write("Loops: load failed: " + ex.Message); }
        if (_slots.Length == 0 && (_settingsDamaged || (!File.Exists(SettingsPath) && !HasClipFiles())))
        {   // brand-new install (or a damaged settings file with nothing to recover): start with the default modules
            for (int i = 0; i < DefaultSlotCount; i++) _slots = _slots.Append(new LoopSlot { Id = _nextId++ }).ToArray();
            SaveSettings();
        }
    }

    // ------------------------------------------------------------------ audio-thread hooks

    public ISampleProvider CreateRecorder(ISampleProvider source) => new RecorderStage(this, source);
    public ISampleProvider CreatePlayer(ISampleProvider source) => new PlayerStage(this, source);

    private sealed class RecorderStage : ISampleProvider
    {
        private readonly LoopManager _m; private readonly ISampleProvider _src;
        public WaveFormat WaveFormat => _src.WaveFormat;
        public RecorderStage(LoopManager m, ISampleProvider src) { _m = m; _src = src; }
        public int Read(float[] buffer, int offset, int count)
        {
            int n = _src.Read(buffer, offset, count);
            if (_m._recSlot != null) _m.Record(buffer, offset, n);
            return n;
        }
    }

    private sealed class PlayerStage : ISampleProvider
    {
        private readonly LoopManager _m; private readonly ISampleProvider _src;
        public WaveFormat WaveFormat => _src.WaveFormat;
        public PlayerStage(LoopManager m, ISampleProvider src) { _m = m; _src = src; }
        public int Read(float[] buffer, int offset, int count)
        {
            int n = _src.Read(buffer, offset, count);
            _m.Mix(buffer, offset, n);
            return n;
        }
    }

    private void Record(float[] buf, int offset, int n)
    {
        LoopSlot? finished = null;
        lock (_recLock)
        {
            var s = _recSlot;
            if (s == null) return;
            int frames = n / 2;
            for (int i = 0; i < frames; i++)
            {
                s.Cur ??= new short[ChunkFrames * 2];
                int p = offset + 2 * i;
                s.Cur[2 * s.CurFrames] = ClipRenderer.ToShort(buf[p]);
                s.Cur[2 * s.CurFrames + 1] = ClipRenderer.ToShort(buf[p + 1]);
                if (++s.CurFrames == ChunkFrames) { s.Chunks.Add(s.Cur); s.Cur = null; s.CurFrames = 0; }
                s.RecordedFrames++;
                if (s.RecordedFrames >= MaxFrames) { _recSlot = null; finished = s; break; }   // 5-minute limit reached
            }
        }
        if (finished != null) Task.Run(() => Finalize(finished));
    }

    private const float FadeStep = 1f / (0.010f * 48000);

    private void Mix(float[] buf, int offset, int n)
    {
        int frames = n / 2;
        bool any = false;
        foreach (var s in _slots)
        {
            bool want = s.Playing;
            var pb = s.Buffer;
            if (pb == null || pb.Frames == 0) { s.Fade = 0; continue; }
            if (!want && s.Fade <= 0f) continue;
            if (!ReferenceEquals(pb, s.LastBuffer))
            {   // a new speed/trim was prepared: keep the same relative place in the loop
                if (s.LastBuffer != null && s.LastBuffer.Frames > 0) s.Position = s.Position * pb.Frames / s.LastBuffer.Frames;
                s.LastBuffer = pb;
            }
            any = true;
            float target = (float)(s.VolumePct / 100.0);
            var data = pb.Data; int len = pb.Frames; double pos = s.Position; float fade = s.Fade, gain = s.Gain;
            for (int i = 0; i < frames; i++)
            {
                fade += want ? FadeStep : -FadeStep; if (fade < 0f) fade = 0f; else if (fade > 1f) fade = 1f;
                gain += (target - gain) * 0.002f;
                int idx = (int)pos; if (idx >= len) { pos -= len; idx = (int)pos; }
                float g = gain * fade * (1f / 32768f);
                int p = offset + 2 * i;
                buf[p] += data[2 * idx] * g;
                buf[p + 1] += data[2 * idx + 1] * g;
                pos += 1;
            }
            s.Position = pos; s.Fade = fade; s.Gain = gain;
        }
        if (!any) return;
        // overflow protection only (NOT a limiter on the volume setting): nothing can go past full scale
        for (int i = 0; i < frames * 2; i++) buf[offset + i] = Safe(buf[offset + i]);
    }

    private static float Safe(float x)
    {
        float a = Math.Abs(x);
        if (a <= 0.95f) return x;
        a = 0.95f + 0.05f * (float)Math.Tanh((a - 0.95f) / 0.05f);
        if (a > 0.9886f) a = 0.9886f;
        return x < 0 ? -a : a;
    }

    // ------------------------------------------------------------------ modules (UI thread)

    /// <summary>Adds a new empty module at the end of the list. There is no limit.</summary>
    public LoopSlot AddSlot()
    {
        var s = new LoopSlot { Id = _nextId++ };
        _slots = _slots.Append(s).ToArray();
        SaveSettings();
        return s;
    }

    /// <summary>Removes the whole module (and its saved recording). Only ever called because the owner asked for it.</summary>
    public void RemoveSlot(LoopSlot s)
    {
        s.Playing = false;
        lock (_recLock) { if (_recSlot == s) _recSlot = null; s.Chunks.Clear(); s.Cur = null; s.CurFrames = 0; s.RecordedFrames = 0; }
        s.RenderCts?.Cancel(); s.Rendering = false;
        _slots = _slots.Where(x => !ReferenceEquals(x, s)).ToArray();
        s.Buffer = null;
        try { var f = ClipPath(s.Id); if (File.Exists(f)) File.Delete(f); } catch (Exception ex) { Log.Write("Loops: delete failed: " + ex.Message); }
        SaveSettings();
        Changed?.Invoke();
    }

    /// <summary>Gives a module a name (max 24 characters). An empty name goes back to "LOOP n".</summary>
    public void Rename(LoopSlot s, string? name)
    {
        name = (name ?? "").Trim();
        if (name.Length > MaxNameLength) name = name[..MaxNameLength].TrimEnd();
        if (name == $"LOOP {s.Id}") name = "";
        s.Name = name;
        SaveSettings();
    }

    /// <summary>Stops every looping module.</summary>
    public void StopAll()
    {
        foreach (var s in _slots) s.Playing = false;
        Changed?.Invoke();
    }

    public bool AnyPlaying => _slots.Any(s => s.Playing);
    public long TotalMemoryBytes => _slots.Sum(s => s.MemoryBytes);

    // ------------------------------------------------------------------ control (UI thread)

    /// <summary>Starts recording into an empty module. Needs the audio engine to be running.</summary>
    public bool StartRecording(LoopSlot s)
    {
        if (!EngineRunning || s.State != SlotState.Empty) return false;
        lock (_recLock)
        {
            if (_recSlot != null) return false;
            s.Chunks.Clear(); s.Cur = null; s.CurFrames = 0; s.RecordedFrames = 0;
            s.State = SlotState.Recording;
            _recSlot = s;
        }
        Changed?.Invoke();
        return true;
    }

    /// <summary>Stops the running recording and saves it into its module.</summary>
    public void StopRecording()
    {
        LoopSlot? s;
        lock (_recLock) { s = _recSlot; _recSlot = null; }
        if (s != null) Task.Run(() => Finalize(s));
    }

    private void Finalize(LoopSlot s)
    {
        s.State = SlotState.Saving; Changed?.Invoke();
        short[] clip; int total;
        lock (_recLock)
        {
            total = s.Chunks.Count * ChunkFrames + s.CurFrames;
            clip = new short[total * 2];
            int pos = 0;
            foreach (var c in s.Chunks) { Array.Copy(c, 0, clip, pos, ChunkFrames * 2); pos += ChunkFrames * 2; }
            if (s.Cur != null && s.CurFrames > 0) Array.Copy(s.Cur, 0, clip, pos, s.CurFrames * 2);
            s.Chunks.Clear(); s.Cur = null; s.CurFrames = 0; s.RecordedFrames = 0;
        }
        if (total < 4800)   // under 0.1 s: nothing worth keeping
        {
            s.State = SlotState.Empty; Changed?.Invoke(); return;
        }
        s.Clip = clip; s.ClipFrames = total; s.TrimStart = 0; s.TrimEnd = 1;
        s.Waveform = MakeWaveform(clip, total);
        try
        {
            s.Buffer = BuildBuffer(s);
            s.State = SlotState.Ready;
            Changed?.Invoke();
            SaveClip(s); SaveSettings();
        }
        catch (Exception ex) { Log.Write("Loops: finalize failed: " + ex); s.State = SlotState.Empty; Changed?.Invoke(); }
    }

    private static PlayBuffer BuildBuffer(LoopSlot s, CancellationToken ct = default)
    {
        var clip = s.Clip!; int frames = s.ClipFrames;
        // 1) the trimmed part of the recording
        if (s.IsTrimmed)
        {
            int a = Math.Clamp((int)Math.Round(s.TrimStart * frames), 0, frames - 1);
            int b = Math.Clamp((int)Math.Round(s.TrimEnd * frames), a + 1, frames);
            var region = new short[(b - a) * 2];
            Array.Copy(clip, a * 2, region, 0, region.Length);
            clip = region; frames = b - a;
        }
        // 2) speed (faster only), 3) seamless loop point
        if (Math.Abs(s.Speed - 1.0) < 0.005) return ClipRenderer.BakeLoop(clip, frames);
        var rendered = ClipRenderer.ChangeSpeed(clip, frames, s.Speed, ct);
        return ClipRenderer.BakeLoop(rendered, rendered.Length / 2);
    }

    /// <summary>Shortest part that may be kept when trimming: 0.1 s.</summary>
    private static double MinSpan(LoopSlot s) => Math.Min(0.5, 4800.0 / Math.Max(1, s.ClipFrames));

    /// <summary>Moves the start of the loop (fraction 0..1 of the recording). The loop keeps playing and swaps to the new part in the background.</summary>
    public void SetTrimStart(LoopSlot s, double fraction)
    {
        if (s.Clip == null) return;
        double v = Math.Clamp(fraction, 0, s.TrimEnd - MinSpan(s));
        if (Math.Abs(v - s.TrimStart) < 1e-6) return;
        s.TrimStart = v; ScheduleRebuild(s);
    }

    /// <summary>Moves the end of the loop (fraction 0..1 of the recording).</summary>
    public void SetTrimEnd(LoopSlot s, double fraction)
    {
        if (s.Clip == null) return;
        double v = Math.Clamp(fraction, s.TrimStart + MinSpan(s), 1);
        if (Math.Abs(v - s.TrimEnd) < 1e-6) return;
        s.TrimEnd = v; ScheduleRebuild(s);
    }

    /// <summary>Back to the full recording.</summary>
    public void ResetTrim(LoopSlot s)
    {
        if (s.Clip == null || !s.IsTrimmed) return;
        s.TrimStart = 0; s.TrimEnd = 1; ScheduleRebuild(s);
    }

    /// <summary>Re-bakes the loop in the background (trim and/or speed changed). Waits 300 ms for the user to stop dragging; the old version keeps playing until the new one is ready.</summary>
    private void ScheduleRebuild(LoopSlot s)
    {
        SaveSettings();
        if (s.Clip == null) return;
        s.RenderCts?.Cancel();
        var cts = new CancellationTokenSource(); s.RenderCts = cts; s.Rendering = true;
        Changed?.Invoke();
        Task.Run(async () =>
        {
            try
            {
                await Task.Delay(300, cts.Token);
                var buf = BuildBuffer(s, cts.Token);
                if (!cts.IsCancellationRequested) { s.Buffer = buf; s.Rendering = false; Changed?.Invoke(); }
            }
            catch (OperationCanceledException) { }
            catch (AggregateException ae) when (ae.InnerExceptions.All(e => e is OperationCanceledException)) { }
            catch (Exception ex) { Log.Write("Loops: render failed: " + ex); s.Rendering = false; Changed?.Invoke(); }
        });
    }

    /// <summary>Start / stop looping a recorded module.</summary>
    public void SetPlaying(LoopSlot s, bool play)
    {
        if (play)
        {
            if (!EngineRunning || s.State != SlotState.Ready) return;
            s.Buffer ??= BuildBuffer(s);
            s.Position = 0; s.Gain = (float)(s.VolumePct / 100.0);
            s.Playing = true;
        }
        else s.Playing = false;
        Changed?.Invoke();
    }

    /// <summary>Playback speed 1.00..1.50 (faster only; the voice pitch is kept). The new version is prepared in the background (about 1 s per 20 s of clip).</summary>
    public void SetSpeed(LoopSlot s, double speed)
    {
        speed = Math.Round(Math.Clamp(speed, ClipRenderer.MinSpeed, ClipRenderer.MaxSpeed), 2);
        if (Math.Abs(speed - s.Speed) < 0.0001) return;
        s.Speed = speed;
        ScheduleRebuild(s);
    }

    /// <summary>Volume 0..400 %. No limiter: above 100 % the clip gets louder and, past full scale, more crushed.</summary>
    public void SetVolume(LoopSlot s, double pct)
    {
        s.VolumePct = Math.Clamp(pct, 0, 400);
        SaveSettings();
    }

    /// <summary>Clears the recording of a module (the module itself stays). The file is removed from disk.</summary>
    public void Delete(LoopSlot s)
    {
        s.Playing = false;
        lock (_recLock) { if (_recSlot == s) _recSlot = null; s.Chunks.Clear(); s.Cur = null; s.CurFrames = 0; s.RecordedFrames = 0; }
        s.RenderCts?.Cancel(); s.Rendering = false;
        s.Buffer = null; s.Clip = null; s.ClipFrames = 0; s.Waveform = Array.Empty<float>(); s.TrimStart = 0; s.TrimEnd = 1;
        s.State = SlotState.Empty;
        try { var f = ClipPath(s.Id); if (File.Exists(f)) File.Delete(f); } catch (Exception ex) { Log.Write("Loops: delete failed: " + ex.Message); }
        SaveSettings();
        Changed?.Invoke();
    }

    /// <summary>Called when the audio engine stops: a running recording is kept, loops stop.</summary>
    public void OnEngineStopped()
    {
        EngineRunning = false;
        foreach (var s in _slots) s.Playing = false;
        StopRecording();
        Changed?.Invoke();
    }

    // ------------------------------------------------------------------ persistence

    private string ClipPath(int id) => Path.Combine(_dir, $"loop{id}.wav");
    private string SettingsPath => Path.Combine(_dir, "loops.json");
    private static readonly Regex ClipFileName = new(@"^loop(\d+)\.wav$", RegexOptions.IgnoreCase);

    private bool HasClipFiles() => Directory.Exists(_dir) && Directory.GetFiles(_dir, "loop*.wav").Any(f => ClipFileName.IsMatch(Path.GetFileName(f)));

    private void SaveClip(LoopSlot s)
    {
        try
        {
            Directory.CreateDirectory(_dir);
            var path = ClipPath(s.Id); var tmp = path + ".tmp";
            using (var w = new WaveFileWriter(tmp, new WaveFormat(48000, 16, 2)))
            {
                var bytes = new byte[s.ClipFrames * 4];
                Buffer.BlockCopy(s.Clip!, 0, bytes, 0, bytes.Length);
                w.Write(bytes, 0, bytes.Length);
            }
            File.Move(tmp, path, overwrite: true);   // write-then-swap: a crash can never leave half a recording
        }
        catch (Exception ex) { Log.Write("Loops: could not save clip: " + ex.Message); }
    }

    private void SaveSettings()
    {
        lock (_saveLock)
        {
            try
            {
                Directory.CreateDirectory(_dir);
                var file = new SettingsFile
                {
                    NextId = _nextId,
                    Modules = _slots.Select(s => new ModuleSettings { Id = s.Id, Name = s.Name, Speed = s.Speed, VolumePct = s.VolumePct, TrimStart = s.TrimStart, TrimEnd = s.TrimEnd }).ToList(),
                };
                var tmp = SettingsPath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(file, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(tmp, SettingsPath, overwrite: true);
            }
            catch (Exception ex) { Log.Write("Loops: could not save settings: " + ex.Message); }
        }
    }

    /// <summary>Reads loops.json (new format, or the old fixed-4-slot array) and the clip files. Never drops a recording:
    /// clips without a settings entry (or with a damaged settings file) become modules again.</summary>
    private void Load()
    {
        var modules = new List<ModuleSettings>();
        int savedNextId = 1;
        if (File.Exists(SettingsPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(SettingsPath));
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {   // old format: [{ "Index": 0, "Speed": ..., "VolumePct": ... }, ...]; module id = index + 1 (same file names as before)
                    foreach (var e in doc.RootElement.EnumerateArray())
                    {
                        var m = e.Deserialize<ModuleSettings>(new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new ModuleSettings();
                        m.Id = e.TryGetProperty("Index", out var ix) && ix.TryGetInt32(out var i0) ? i0 + 1 : m.Id;
                        if (m.Id > 0) modules.Add(m);
                    }
                }
                else
                {
                    var f = doc.RootElement.Deserialize<SettingsFile>(new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new SettingsFile();
                    modules = f.Modules; savedNextId = f.NextId;
                }
            }
            catch (Exception ex)
            {
                Log.Write("Loops: loops.json is damaged (" + ex.Message + "); keeping a copy and recovering the modules from the clip files.");
                try { File.Copy(SettingsPath, SettingsPath + ".bad", overwrite: true); } catch { }
                _settingsDamaged = true;
                modules = new List<ModuleSettings>();
            }
        }

        // recordings that have no settings entry become modules again (nothing is lost)
        if (Directory.Exists(_dir))
            foreach (var f in Directory.GetFiles(_dir, "loop*.wav"))
            {
                var m = ClipFileName.Match(Path.GetFileName(f));
                if (m.Success && int.TryParse(m.Groups[1].Value, out int id) && id > 0 && modules.All(x => x.Id != id)) modules.Add(new ModuleSettings { Id = id });
            }

        var list = new List<LoopSlot>();
        foreach (var m in modules.GroupBy(x => x.Id).Select(g => g.First()).OrderBy(x => x.Id))
        {
            var s = new LoopSlot { Id = m.Id };
            s.Name = (m.Name ?? "").Trim(); if (s.Name.Length > MaxNameLength) s.Name = s.Name[..MaxNameLength];
            s.Speed = Math.Clamp(m.Speed, ClipRenderer.MinSpeed, ClipRenderer.MaxSpeed);     // an old file with a slower speed becomes 1.00x
            s.VolumePct = Math.Clamp(m.VolumePct, 0, 400);
            double ts = Math.Clamp(m.TrimStart, 0, 1), te = Math.Clamp(m.TrimEnd, 0, 1);
            if (te - ts > 0.001) { s.TrimStart = ts; s.TrimEnd = te; }                        // bad values = full clip
            LoadClip(s);
            list.Add(s);
        }
        _slots = list.ToArray();
        _nextId = Math.Max(savedNextId, (list.Count == 0 ? 0 : list.Max(x => x.Id)) + 1);
    }

    private void LoadClip(LoopSlot s)
    {
        var f = ClipPath(s.Id);
        if (!File.Exists(f)) return;
        try
        {
            using var r = new WaveFileReader(f);
            if (r.WaveFormat.SampleRate != 48000 || r.WaveFormat.Channels != 2 || r.WaveFormat.BitsPerSample != 16) { Log.Write($"Loops: {f} has an unexpected format; ignored."); return; }
            var bytes = new byte[r.Length]; int got = 0; while (got < bytes.Length) { int k = r.Read(bytes, got, bytes.Length - got); if (k <= 0) break; got += k; }
            int frames = got / 4; var clip = new short[frames * 2]; Buffer.BlockCopy(bytes, 0, clip, 0, frames * 4);
            if (frames < 4800) return;
            s.Clip = clip; s.ClipFrames = frames; s.Waveform = MakeWaveform(clip, frames); s.State = SlotState.Ready;
        }
        catch (Exception ex) { Log.Write($"Loops: could not load {f}: {ex.Message}"); }
    }

    private static float[] MakeWaveform(short[] clip, int frames)
    {
        const int cols = 240;
        var w = new float[cols];
        for (int c = 0; c < cols; c++)
        {
            int a = (int)((long)frames * c / cols), b = (int)((long)frames * (c + 1) / cols);
            int step = Math.Max(1, (b - a) / 64); int peak = 0;
            for (int i = a; i < b; i += step) peak = Math.Max(peak, Math.Max(Math.Abs((int)clip[2 * i]), Math.Abs((int)clip[2 * i + 1])));
            w[c] = peak / 32768f;
        }
        return w;
    }
}
