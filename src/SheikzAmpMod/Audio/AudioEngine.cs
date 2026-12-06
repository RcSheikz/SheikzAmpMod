using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using SheikzAmpMod.Audio.Dsp;

namespace SheikzAmpMod.Audio;

/// <summary>
/// Capture (WASAPI shared) -> ring buffer -> stereo 48 kHz float -> [processing stages, later] -> WASAPI render.
/// Step 2: plain passthrough input -> CABLE Input.
/// </summary>
public sealed class AudioEngine : IDisposable
{
    public const int SampleRate = 48000;

    private WasapiCapture? _capture;
    private WasapiOut? _output;
    private AudioRing? _ring;
    private float[] _convert = new float[0];
    private bool _stopping;

    /// <summary>Raised (on a worker thread) if a device disappears or errors while running.</summary>
    public event Action<string>? Faulted;

    public bool IsRunning { get; private set; }
    public float InputPeak { get; private set; }
    public string? InputFormatText { get; private set; }

    public void Start(string inputDeviceId, string outputDeviceId)
    {
        if (IsRunning) return;
        _stopping = false;

        using var enumerator = new MMDeviceEnumerator();
        using var inDev = enumerator.GetDevice(inputDeviceId);
        using var outDev = enumerator.GetDevice(outputDeviceId);

        try
        {
            // --- capture (device's own mix format, ~10 ms buffers) ---
            _capture = new WasapiCapture(inDev, true, 10);
            var fmt = _capture.WaveFormat;
            InputFormatText = $"{fmt.SampleRate} Hz, {fmt.Channels} ch, {fmt.BitsPerSample}-bit";
            var ringFormat = WaveFormat.CreateIeeeFloatWaveFormat(fmt.SampleRate, fmt.Channels);
            _ring = new AudioRing(ringFormat, 80);
            _capture.DataAvailable += OnData;
            _capture.RecordingStopped += OnCaptureStopped;

            // --- conform to 48 kHz stereo ---
            ISampleProvider chain = _ring;
            chain = ToStereo(chain);
            if (chain.WaveFormat.SampleRate != SampleRate)
                chain = new WdlResamplingSampleProvider(chain, SampleRate);
            // --- Noise cleaner (steady hiss / static, e.g. noisy soundboard clips). First, so nothing downstream boosts the noise. ---
            var nc = new NoiseCleaner(chain) { Enabled = _ncOn, Amount = _ncAmount };
            _nc = nc;
            chain = nc;

            // --- Girl Voice (pitch + formant shift + tone shaping). Runs BEFORE the amplifier. ---
            try
            {
                _girl = new GirlVoiceProcessor(chain, GirlVoiceConfig.LoadOrCreate()) { Enabled = _girlOn, Amount = _girlAmount, Singer = _girlSinger };
                chain = _girl;
            }
            catch (Exception ex)
            {
                // Missing/blocked rbwrap.dll must not stop the amplifier and passthrough from working.
                Log.Write("Girl Voice unavailable: " + ex);
                _girl = null;
                _girlOn = false;
                _girlStartupError = "Girl Voice unavailable (" + ex.GetType().Name + ")";
            }

            // --- Amplifier (low-cut, gate, adaptive gain, presence, saturation, limiter) ---
            // the amplifier places its gate / boost floor above the noise level the cleaner measured
            _amp = new AmplifierProcessor(chain) { Enabled = _ampOn, Amount = _ampAmount, NoiseFloorSource = () => nc.NoiseRmsOut };
            var ampStage = _amp;
            chain = _amp;

            // --- Destroy v2 (extra HARSH / BASS layers ADDED on top of the amplifier), before Echo so the echoes carry the layers ---
            _destroy = new DestroyProcessor(chain) { Enabled = _destroyOn, Amount = _destroyAmount, HarshOn = _destroyHarsh, BassOn = _destroyBass, NoGaps = _destroyNoGaps, Power2 = _destroyPower2, Amp = ampStage };
            chain = _destroy;

            // --- Echo mode (after the amplifier, so the echoes are as loud as the amplified voice) ---
            _echo = new EchoProcessor(chain) { Enabled = _echoOn, Amount = _echoAmount, Scale = _echoScale };
            chain = _echo;

            // --- Loop recorder: records exactly this signal (mic out incl. amp + echo), then mixes the looping clips in ---
            chain = LoopRecorder.CreateRecorder(chain);
            chain = LoopRecorder.CreatePlayer(chain);
            LoopRecorder.EngineRunning = true;

            // --- self-hear tap: copies exactly what goes to the cable ---
            _tap = new TapSampleProvider(chain);
            chain = _tap;

            // --- render to CABLE Input ---
            _output = CreateOutput(outDev, chain);
            _output.PlaybackStopped += OnPlaybackStopped;

            _output.Play();
            _capture.StartRecording();
            IsRunning = true;

            ApplySelfHear();

            if (_girlStartupError != null)
            {
                var msg = _girlStartupError; _girlStartupError = null;
                GirlVoiceFailed?.Invoke(msg);
            }
        }
        catch
        {
            Teardown();
            throw;
        }
    }

    // ===================== Noise cleaner =====================

    private NoiseCleaner? _nc;
    private volatile bool _ncOn = true;
    private float _ncAmount = 0.5f;

    /// <summary>Noise cleaner on/off and strength (0..1). Works before Start and live while running.</summary>
    public void SetNoiseCleaner(bool enabled, float amount)
    {
        _ncOn = enabled;
        _ncAmount = Math.Clamp(amount, 0f, 1f);
        var n = _nc;
        if (n != null) { n.Enabled = enabled; n.Amount = _ncAmount; }
    }

    // ===================== Girl Voice =====================

    private GirlVoiceProcessor? _girl;
    private volatile bool _girlOn;
    private float _girlAmount = 0.5f;
    private string? _girlStartupError;

    /// <summary>Raised when Girl Voice can't be used (e.g. rbwrap.dll missing); everything else keeps running.</summary>
    public event Action<string>? GirlVoiceFailed;

    /// <summary>Girl Voice on/off and intensity (0..1). Works before Start and live while running.</summary>
    public void SetGirlVoice(bool enabled, float amount)
    {
        _girlOn = enabled;
        _girlAmount = Math.Clamp(amount, 0f, 1f);
        var g = _girl;
        if (g != null) { g.Enabled = enabled; g.Amount = _girlAmount; }
    }

    private volatile bool _girlSinger = true;

    /// <summary>Singer mode for Girl Voice (live pitch movement, vibrato, layered voices, reverb). Works before Start and live.</summary>
    public void SetGirlSinger(bool on)
    {
        _girlSinger = on;
        var g = _girl;
        if (g != null) g.Singer = on;
    }

    /// <summary>Extra delay (ms) Girl Voice adds while it is on; 0 when off or unavailable.</summary>
    public double GirlVoiceLatencyMs => _girl != null && _girlOn ? _girl.LatencyFrames * 1000.0 / SampleRate : 0;

    // ===================== Destroy =====================

    private DestroyProcessor? _destroy;
    private volatile bool _destroyOn;
    private float _destroyAmount = 0.5f;
    private bool _destroyHarsh, _destroyBass;
    private bool _destroyNoGaps, _destroyPower2;
    /// <summary>Extra attenuation of the SELF-HEAR copy only (never the cable) while Destroy is on: its output is brutal.</summary>
    public const float DestroySelfHearExtraDb = -6f;

    /// <summary>Destroy main on/off, slider (0..1), the two independent layers (HARSH, BASS) and the optional NO GAPS bed. Works before Start and live while running.</summary>
    public void SetDestroy(bool enabled, float amount, bool harsh, bool bass, bool noGaps = false, bool power2 = false)
    {
        bool changed = _destroyOn != enabled;
        _destroyOn = enabled;
        _destroyAmount = Math.Clamp(amount, 0f, 1f);
        _destroyHarsh = harsh; _destroyBass = bass;
        _destroyNoGaps = noGaps; _destroyPower2 = power2;
        var d = _destroy;
        if (d != null) { d.Enabled = enabled; d.Amount = _destroyAmount; d.HarshOn = harsh; d.BassOn = bass; d.NoGaps = noGaps; d.Power2 = power2; }
        LoopRecorder.SetDestroyBus(_destroyAmount, harsh, bass, power2);
        if (changed) lock (_hearLock) _hearGain?.SetDb(EffectiveHearDb());
    }

    private float EffectiveHearDb() => Math.Clamp(_hearDb + (_destroyOn ? DestroySelfHearExtraDb : 0f), -60f, 0f);

    // ===================== Echo mode =====================

    private EchoProcessor? _echo;

    /// <summary>Live loop recorder (records the final mic output, loops clips back in). Lives as long as the engine.</summary>
    public SheikzAmpMod.Audio.Loops.LoopManager LoopRecorder { get; } = new();
    private volatile bool _echoOn;
    private float _echoAmount = 0.5f;
    private float _echoScale = 1f;

    /// <summary>Echo mode on/off and intensity (0..1). Works before Start and live while running.</summary>
    public void SetEcho(bool enabled, float amount, float scale = 1f)
    {
        _echoOn = enabled;
        _echoAmount = Math.Clamp(amount, 0f, 1f);
        _echoScale = Math.Clamp(scale, 1f, 4f);
        var e = _echo;
        if (e != null) { e.Enabled = enabled; e.Amount = _echoAmount; e.Scale = _echoScale; }
    }

    // ===================== Amplifier =====================

    private AmplifierProcessor? _amp;
    private volatile bool _ampOn;
    private float _ampAmount = 0.5f;

    /// <summary>Amplifier on/off and intensity (0..1). Works before Start and live while running.</summary>
    public void SetAmplifier(bool enabled, float amount)
    {
        _ampOn = enabled;
        _ampAmount = Math.Clamp(amount, 0f, 1f);
        var a = _amp;
        if (a != null) { a.Enabled = enabled; a.Amount = _ampAmount; }
    }

    /// <summary>Current adaptive gain of the amplifier in dB (diagnostics / future meter).</summary>
    public float AmplifierGainDb => _amp?.GainDb ?? 0f;

    // ===================== Self-hear =====================
    // The final signal (what goes into the cable) is also played to the chosen headphones,
    // scaled by a separate volume cap. Never routed to a VB-Cable device.

    private TapSampleProvider? _tap;
    private WasapiOut? _hearOut;
    private GainSampleProvider? _hearGain;
    private bool _hearWanted;
    private string? _hearDeviceId;
    private float _hearDb = DefaultSelfHearDb;
    private readonly object _hearLock = new();

    public const float DefaultSelfHearDb = -12f;

    /// <summary>Raised if the self-hear output can't be opened or dies (the cable output keeps running).</summary>
    public event Action<string>? SelfHearFailed;

    /// <summary>Turn self-hear on/off and/or change its device. Works before Start and while running.</summary>
    public void SetSelfHear(bool enabled, string? deviceId)
    {
        lock (_hearLock)
        {
            _hearWanted = enabled;
            _hearDeviceId = deviceId;
        }
        if (IsRunning) ApplySelfHear();
    }

    /// <summary>Self-hear volume in dB relative to the cable signal (0 = same level, never louder).</summary>
    public void SetSelfHearGainDb(float db)
    {
        db = Math.Clamp(db, -60f, 0f);
        lock (_hearLock)
        {
            _hearDb = db;
            _hearGain?.SetDb(EffectiveHearDb());
        }
    }

    private void ApplySelfHear()
    {
        lock (_hearLock)
        {
            StopSelfHearLocked();
            var tap = _tap;
            if (!_hearWanted || string.IsNullOrEmpty(_hearDeviceId) || tap == null) return;

            try
            {
                using var en = new MMDeviceEnumerator();
                using var dev = en.GetDevice(_hearDeviceId);
                string name = dev.FriendlyName;
                if (name.Contains("CABLE", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Self-hear can't use a VB-Cable device");

                _hearGain = new GainSampleProvider(tap.Ring);
                _hearGain.SetDb(EffectiveHearDb());
                tap.Ring.Clear();
                _hearOut = CreateOutput(dev, _hearGain);
                _hearOut.PlaybackStopped += OnHearStopped;
                tap.Enabled = true;
                _hearOut.Play();
            }
            catch (Exception ex)
            {
                Log.Write("Self-hear failed: " + ex);
                StopSelfHearLocked();
                _hearWanted = false;
                SelfHearFailed?.Invoke(ex.Message);
            }
        }
    }

    private void StopSelfHearLocked()
    {
        if (_tap != null) _tap.Enabled = false;
        var o = _hearOut;
        _hearOut = null; _hearGain = null;
        if (o != null)
        {
            o.PlaybackStopped -= OnHearStopped;
            try { o.Stop(); } catch { }
            o.Dispose();
        }
    }

    private void OnHearStopped(object? sender, StoppedEventArgs e)
    {
        if (_stopping) return;
        Log.Write("Self-hear output stopped: " + e.Exception);
        lock (_hearLock) { StopSelfHearLocked(); _hearWanted = false; }
        SelfHearFailed?.Invoke(e.Exception?.Message ?? "Self-hear device stopped.");
    }

    public void Stop()
    {
        if (!IsRunning && _capture == null && _output == null) return;
        _stopping = true;
        Teardown();
        IsRunning = false;
        InputPeak = 0;
    }

    private static WasapiOut CreateOutput(MMDevice device, ISampleProvider source)
    {
        // Try 10 ms first, fall back to 20 ms if the driver won't do it.
        foreach (int latency in new[] { 10, 20, 40 })
        {
            WasapiOut? o = null;
            try
            {
                o = new WasapiOut(device, AudioClientShareMode.Shared, true, latency);
                o.Init(new SampleToWaveProvider(source));
                return o;
            }
            catch
            {
                o?.Dispose();
                if (latency == 40) throw;
            }
        }
        throw new InvalidOperationException("Could not open output device.");
    }

    private static ISampleProvider ToStereo(ISampleProvider src)
    {
        int ch = src.WaveFormat.Channels;
        if (ch == 2) return src;
        if (ch == 1) return new MonoToStereoSampleProvider(src);
        // >2 channels (e.g. 5.1 mic arrays): use the first two
        var mux = new MultiplexingSampleProvider(new[] { src }, 2);
        mux.ConnectInputToOutput(0, 0);
        mux.ConnectInputToOutput(Math.Min(1, ch - 1), 1);
        return mux;
    }

    private void OnData(object? sender, WaveInEventArgs e)
    {
        var ring = _ring;
        var fmt = _capture?.WaveFormat;
        if (ring == null || fmt == null || e.BytesRecorded == 0) return;

        int bytesPer = fmt.BitsPerSample / 8;
        int samples = e.BytesRecorded / bytesPer;
        if (_convert.Length < samples) _convert = new float[samples];

        var buf = e.Buffer;
        bool isFloat = fmt.Encoding == WaveFormatEncoding.IeeeFloat ||
                       (fmt is WaveFormatExtensible ext && ext.SubFormat == new Guid("00000003-0000-0010-8000-00aa00389b71"));
        if (isFloat && fmt.BitsPerSample == 32)
        {
            Buffer.BlockCopy(buf, 0, _convert, 0, samples * 4);
        }
        else if (fmt.BitsPerSample == 16)
        {
            for (int i = 0; i < samples; i++) _convert[i] = BitConverter.ToInt16(buf, i * 2) / 32768f;
        }
        else if (fmt.BitsPerSample == 24)
        {
            for (int i = 0; i < samples; i++)
            {
                int o = i * 3;
                int v = (buf[o] << 8) | (buf[o + 1] << 16) | (buf[o + 2] << 24);
                _convert[i] = (v >> 8) / 8388608f;
            }
        }
        else if (fmt.BitsPerSample == 32)
        {
            for (int i = 0; i < samples; i++) _convert[i] = BitConverter.ToInt32(buf, i * 4) / 2147483648f;
        }
        else return;

        float peak = 0;
        for (int i = 0; i < samples; i++)
        {
            float a = Math.Abs(_convert[i]);
            if (a > peak) peak = a;
        }
        InputPeak = peak;

        ring.Write(_convert, samples);
    }

    private void OnCaptureStopped(object? sender, StoppedEventArgs e)
    {
        if (_stopping) return;
        if (e.Exception != null) Log.Write("Capture stopped: " + e.Exception);
        RaiseFault(e.Exception?.Message ?? "Input device stopped.");
    }

    private void OnPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        if (_stopping) return;
        if (e.Exception != null) Log.Write("Playback stopped: " + e.Exception);
        RaiseFault(e.Exception?.Message ?? "Output device stopped.");
    }

    private void RaiseFault(string message)
    {
        Log.Write("Engine fault: " + message);
        IsRunning = false;
        _stopping = true;
        Faulted?.Invoke(message);
    }

    private void Teardown()
    {
        lock (_hearLock) StopSelfHearLocked();
        _tap = null;
        _amp = null;
        var girl = _girl; _girl = null;
        _nc = null;
        _echo = null;
        _destroy = null;
        var capture = _capture; var output = _output;
        _capture = null; _output = null;
        if (capture != null)
        {
            capture.DataAvailable -= OnData;
            capture.RecordingStopped -= OnCaptureStopped;
            try { capture.StopRecording(); } catch { }
            capture.Dispose();
        }
        if (output != null)
        {
            output.PlaybackStopped -= OnPlaybackStopped;
            try { output.Stop(); } catch { }
            output.Dispose();
        }
        girl?.Dispose();   // after the render thread has stopped: it owns the native shifter
        LoopRecorder.OnEngineStopped();   // a running recording is kept; loops stop
        _ring = null;
    }

    public void Dispose() => Stop();
}
