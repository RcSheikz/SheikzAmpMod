using NAudio.Wave;

namespace SheikzAmpMod.Audio.Dsp;

/// <summary>
/// Girl Voice: pitch + formant shift (Rubber Band live shifter) with tone shaping, optionally in "Singer" mode.
/// Expects 48 kHz stereo; processes the mono mix and outputs stereo.
/// <para>
/// Pitch control: the incoming pitch is tracked live (YIN). The shift ratio follows the preset's <c>IntonationExpand</c>:
/// f0_out = average * ratio * (f0 / average)^expand, so your pitch movements are exaggerated (less monotone, less "robotic").
/// </para>
/// <para>
/// Singer mode (<see cref="Singer"/>): stronger pitch expansion, vibrato on held sounds, extra layered voices
/// (double-tracked detuned copies panned left/right and a backing voice) and a little reverb. Layers fade in/out over ~100 ms.
/// </para>
/// <para>
/// While <see cref="Enabled"/> is false nothing is processed and audio passes straight through with NO added delay.
/// Switching on starts the shifter, plays the dry signal until the shifter's output is valid, then crossfades.
/// </para>
/// </summary>
public sealed class GirlVoiceProcessor : ISampleProvider, IDisposable
{
    private const int Fs = 48000;

    private readonly ISampleProvider _source;
    private readonly GirlVoiceConfig _cfg;
    private readonly int _block;

    public WaveFormat WaveFormat => _source.WaveFormat;

    public volatile bool Enabled;
    private volatile float _amount = 0.5f;
    public float Amount { get => _amount; set => _amount = Math.Clamp(value, 0f, 1f); }
    /// <summary>Singer mode on/off (layers, vibrato, stronger pitch movement, reverb). Fades in/out smoothly.</summary>
    public volatile bool Singer;

    /// <summary>Delay in frames that Girl Voice adds while active (shifter delay + block alignment) for the main voice.</summary>
    public int LatencyFrames => _block + _voices[0].Rb.StartDelay;

    // ---------------- voices ----------------
    private sealed class Voice
    {
        public RubberBandLive Rb = null!;
        public float[] Out = null!;
        public bool IsMain, Active;
        public double Cents;               // pitch offset from the main voice
        public double GainLin;             // linear gain before normalisation / singer fade
        public double Pan;                 // -1..+1
        public float[] Delay = Array.Empty<float>();
        public int DelayPos;
        public float PrevL, PrevR;         // gains applied at the end of the previous block
    }
    private readonly List<Voice> _voices = new();

    private enum State { Off, On }
    private State _state = State.Off;
    private int _primeLeft;
    private float _w;
    private readonly float _wStep;

    private readonly float[] _inBlock;
    private int _inCount;
    private readonly float[] _fifoL, _fifoR;
    private readonly float[] _mixL, _mixR;
    private int _fRead, _fCount;

    // parameters (smoothed once per block)
    private double _pitch = 1, _formant = 1;
    private GirlPreset _p = new();
    private double _eqLow = double.NaN, _eqChest = double.NaN, _eqPres = double.NaN, _eqAir = double.NaN;

    // pitch following / vibrato
    private readonly PitchTracker _trk = new();
    private double _medLog;
    private bool _medInit;
    private int _voicedCount, _runBlocks;
    private double _logDyn, _vibPhase;
    private float _singerAmt;
    private readonly double _blockMs;

    // tone shaping, one chain per output channel
    private readonly Biquad[] _hp = { new(), new() }, _chest = { new(), new() }, _presence = { new(), new() }, _air = { new(), new() };
    private readonly Biquad[] _noiseHp1 = { Biquad.HighPass(Fs, 3000), Biquad.HighPass(Fs, 3000) },
                              _noiseHp2 = { Biquad.HighPass(Fs, 3000), Biquad.HighPass(Fs, 3000) },
                              _hfA = { Biquad.HighPass(Fs, 3000), Biquad.HighPass(Fs, 3000) },
                              _hfB = { Biquad.HighPass(Fs, 3000), Biquad.HighPass(Fs, 3000) };
    private readonly float[] _envHf = new float[2];
    private uint _rng = 12345;
    private Reverb _reverb = new();

    public GirlVoiceProcessor(ISampleProvider source, GirlVoiceConfig cfg)
    {
        if (source.WaveFormat.Channels != 2 || source.WaveFormat.SampleRate != Fs)
            throw new ArgumentException("GirlVoiceProcessor needs 48 kHz stereo input.");
        _source = source;
        _cfg = cfg;

        var main = new Voice { IsMain = true, GainLin = 1, Pan = 0, Active = true, Rb = new RubberBandLive(Fs, cfg.WindowMedium) };
        _block = main.Rb.BlockSize;
        main.Out = new float[_block];
        _voices.Add(main);
        foreach (var sv in cfg.Singer.Voices.Where(v => v.Enabled))
        {
            var rb = new RubberBandLive(Fs, cfg.WindowMedium);
            int delay = Math.Max(0, (int)(sv.DelayMs * 0.001 * Fs));
            _voices.Add(new Voice
            {
                Rb = rb, Out = new float[_block], Cents = sv.Semitones * 100 + sv.Cents, GainLin = Math.Pow(10, sv.GainDb / 20),
                Pan = Math.Clamp(sv.Pan, -1, 1), Delay = new float[Math.Max(1, delay)], Active = false,
            });
        }

        _inBlock = new float[_block];
        _fifoL = new float[_block * 4]; _fifoR = new float[_block * 4];
        _mixL = new float[_block]; _mixR = new float[_block];
        _wStep = 1f / (0.025f * Fs);
        _blockMs = _block * 1000.0 / Fs;
        foreach (var v in _voices) v.Rb.SetScales(1, 1);
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int n = _source.Read(buffer, offset, count);
        int frames = n / 2;

        if (Enabled && _state == State.Off) StartUp();
        if (_state == State.Off) return n; // true passthrough

        for (int i = 0; i < frames; i++)
        {
            int p = offset + 2 * i;
            float dl = buffer[p], dr = buffer[p + 1];

            _inBlock[_inCount++] = 0.5f * (dl + dr);
            if (_inCount == _block) { ProcessBlock(); _inCount = 0; }

            float wl = 0f, wr = 0f;
            if (_fCount > 0)
            {
                wl = _fifoL[_fRead]; wr = _fifoR[_fRead];
                _fRead = (_fRead + 1) % _fifoL.Length;
                _fCount--;
            }

            if (_primeLeft > 0) _primeLeft--;
            bool wantWet = Enabled && _primeLeft == 0;
            _w += wantWet ? _wStep : -_wStep;
            if (_w < 0) _w = 0; else if (_w > 1) _w = 1;

            double a = _w * Math.PI * 0.5;               // equal-power crossfade
            float gDry = (float)Math.Cos(a), gWet = (float)Math.Sin(a);
            buffer[p] = dl * gDry + wl * gWet;
            buffer[p + 1] = dr * gDry + wr * gWet;

            if (!Enabled && _w <= 0f) { ShutDown(); break; }
        }
        return n;
    }

    private void StartUp()
    {
        foreach (var v in _voices)
        {
            v.Rb.Reset(); Array.Clear(v.Delay); v.DelayPos = 0; v.PrevL = v.PrevR = 0; v.Active = v.IsMain;
        }
        Array.Clear(_inBlock); _inCount = 0;
        _fRead = 0; _fCount = 0;
        _w = 0f;
        _envHf[0] = _envHf[1] = 0f;
        foreach (var bq in _hp.Concat(_chest).Concat(_presence).Concat(_air).Concat(_noiseHp1).Concat(_noiseHp2).Concat(_hfA).Concat(_hfB)) bq.Reset();
        _eqLow = _eqChest = _eqPres = _eqAir = double.NaN;
        _p = _cfg.Evaluate(_amount);
        _pitch = _p.PitchRatio; _formant = _p.FormantScale;     // start at the target: no glide from 1.0
        foreach (var v in _voices) v.Rb.SetScales(_pitch * Math.Pow(2, v.Cents / 1200), _formant);
        UpdateEq();

        _reverb = new Reverb(); _reverb.Configure(_cfg.Singer.ReverbRoom, _cfg.Singer.ReverbDamp);
        _medInit = false; _voicedCount = 0; _runBlocks = 0; _logDyn = 0; _vibPhase = 0;
        _singerAmt = Singer ? 1f : 0f;
        _primeLeft = _block + _voices[0].Rb.StartDelay + 64;
        _state = State.On;
    }

    private void ShutDown()
    {
        _state = State.Off;
        _inCount = 0; _fCount = 0; _fRead = 0;
    }

    private void ProcessBlock()
    {
        // ---- parameters follow the slider smoothly (about 60 ms) ----
        _p = _cfg.Evaluate(_amount);
        const double k = 0.15;
        _pitch = Math.Exp(Math.Log(_pitch) + (Math.Log(_p.PitchRatio) - Math.Log(_pitch)) * k);
        _formant += (_p.FormantScale - _formant) * k;
        UpdateEq();

        var sg = _cfg.Singer;
        _singerAmt += Math.Clamp((Singer ? 1f : 0f) - _singerAmt, -0.1f, 0.1f);   // ~100 ms fade of singer features

        // ---- follow the speaker's pitch: expand intonation (f0_out = avg * ratio * (f0/avg)^expand) ----
        _trk.Push(_inBlock, _block);
        double f0 = _trk.F0;
        bool voiced = f0 > 0;
        double expand = 1 + (_p.IntonationExpand - 1) * (1 + (sg.ExpandBoost - 1) * _singerAmt);
        double targetLog = 0;
        if (voiced)
        {
            double lf = Math.Log(f0);
            if (!_medInit) { _medLog = lf; _medInit = true; }
            else { _voicedCount = Math.Min(_voicedCount + 1, 2000); _medLog += (lf - _medLog) * Math.Max(0.0035, 1.0 / (_voicedCount + 1)); }
            double dev = Math.Clamp(lf - _medLog, Math.Log(0.6), Math.Log(1.7));
            targetLog = (expand - 1) * dev;
            _runBlocks = Math.Min(_runBlocks + 1, 100000);
        }
        else
        {
            _runBlocks = Math.Max(0, _runBlocks - 3);            // short consonant gaps don't restart the vibrato
        }
        _logDyn += (targetLog - _logDyn) * (voiced ? 0.35 : 0.10);

        // ---- vibrato: only on held sounds, fades in after VibratoOnsetMs ----
        _vibPhase += 2 * Math.PI * sg.VibratoHz * _blockMs / 1000.0;
        if (_vibPhase > 2 * Math.PI) _vibPhase -= 2 * Math.PI;
        double sustain = Math.Clamp((_runBlocks * _blockMs - sg.VibratoOnsetMs) / Math.Max(1.0, sg.VibratoRampMs), 0, 1);
        double vibCents = sg.VibratoCents * sustain * _singerAmt * Math.Sin(_vibPhase);

        double ratioMain = _pitch * Math.Exp(_logDyn) * Math.Pow(2, vibCents / 1200);

        // ---- gains of the voices (singer layers fade with _singerAmt; power-normalised so the sum doesn't get louder) ----
        bool extrasOn = _singerAmt > 0.001f;
        double sumSq = 0;
        foreach (var v in _voices) { double g = v.IsMain ? 1 : v.GainLin * _singerAmt; sumSq += g * g; }
        double norm = 1.0 / Math.Sqrt(Math.Max(1.0, sumSq));

        // ---- run the shifters ----
        foreach (var v in _voices)
        {
            if (!v.IsMain)
            {
                if (!extrasOn) { v.Active = false; continue; }
                if (!v.Active) { v.Rb.Reset(); Array.Clear(v.Delay); v.DelayPos = 0; v.PrevL = v.PrevR = 0; v.Active = true; }
            }
            v.Rb.SetScales(ratioMain * Math.Pow(2, v.Cents / 1200), _formant);
            v.Rb.Shift(_inBlock, v.Out);
        }

        // ---- mix to stereo (constant-power pan, per-sample gain ramp, per-voice delay) ----
        var mixL = _mixL; var mixR = _mixR;
        Array.Clear(mixL); Array.Clear(mixR);
        foreach (var v in _voices)
        {
            if (!v.Active) { v.PrevL = v.PrevR = 0; continue; }
            double g = (v.IsMain ? 1.0 : v.GainLin * _singerAmt) * norm;
            double th = (v.Pan + 1) * Math.PI / 4;
            float tl = (float)(g * Math.Cos(th) * Math.Sqrt(2)), tr = (float)(g * Math.Sin(th) * Math.Sqrt(2));
            for (int i = 0; i < _block; i++)
            {
                float s = v.Out[i];
                if (v.Delay.Length > 1) { float d = v.Delay[v.DelayPos]; v.Delay[v.DelayPos] = s; v.DelayPos = (v.DelayPos + 1) % v.Delay.Length; s = d; }
                float t = (i + 1) / (float)_block;
                mixL[i] += s * (v.PrevL + (tl - v.PrevL) * t);
                mixR[i] += s * (v.PrevR + (tr - v.PrevR) * t);
            }
            v.PrevL = tl; v.PrevR = tr;
        }

        // ---- tone shaping + breathiness (per channel), reverb ----
        double breath = _p.Breathiness;
        float revMix = (float)(sg.ReverbMix * _singerAmt);
        for (int i = 0; i < _block; i++)
        {
            float l = Shape(0, mixL[i], breath);
            float r = Shape(1, mixR[i], breath);
            if (revMix > 0.0005f)
            {
                _reverb.Process(0.5f * (l + r), out float wl, out float wr);
                l += wl * revMix; r += wr * revMix;
            }
            if (_fCount < _fifoL.Length)
            {
                int w = (_fRead + _fCount) % _fifoL.Length;
                _fifoL[w] = l; _fifoR[w] = r;
                _fCount++;
            }
        }
    }

    private float Shape(int c, float x, double breath)
    {
        x = _hp[c].Process(x);
        x = _chest[c].Process(x);
        x = _presence[c].Process(x);
        x = _air[c].Process(x);

        // Breathiness = aperiodic (noise) energy in the high band, like the offline "aperiodicity" values: the added noise
        // has `breath` x the POWER of the voice's own >3 kHz band (0.05 -> -13 dB, 0.20 -> -7 dB), follows that band's
        // envelope and is silent when the voice is silent. (Calibrated offline: +0.21 / +0.42 / +0.80 dB at 0.05 / 0.10 / 0.20.)
        float hf = _hfB[c].Process(_hfA[c].Process(x));
        float ah = Math.Abs(hf);
        _envHf[c] += (ah - _envHf[c]) * (ah > _envHf[c] ? 0.02f : 0.002f);
        if (breath > 0.0001)
        {
            _rng = _rng * 1664525u + 1013904223u;
            float noise = ((_rng >> 8) * (1f / 8388608f)) - 1f;
            noise = _noiseHp2[c].Process(_noiseHp1[c].Process(noise));
            x += noise * _envHf[c] * (float)(Math.Sqrt(breath) * 1.4);
        }
        return x;
    }

    private void UpdateEq()
    {
        if (double.IsNaN(_eqLow) || Math.Abs(_p.LowCutHz - _eqLow) > 1)
        {
            _eqLow = _p.LowCutHz;
            var t = Biquad.HighPass(Fs, Math.Max(20, _p.LowCutHz));
            for (int c = 0; c < 2; c++) _hp[c].CopyCoefficientsFrom(t);
        }
        if (double.IsNaN(_eqChest) || Math.Abs(_p.ChestCutDb - _eqChest) > 0.05)
        {
            _eqChest = _p.ChestCutDb;
            for (int c = 0; c < 2; c++) _chest[c].SetPeaking(Fs, 350, 1.0, _p.ChestCutDb);
        }
        if (double.IsNaN(_eqPres) || Math.Abs(_p.PresenceDb - _eqPres) > 0.05)
        {
            _eqPres = _p.PresenceDb;
            for (int c = 0; c < 2; c++) _presence[c].SetPeaking(Fs, 3500, 0.6, _p.PresenceDb);
        }
        if (double.IsNaN(_eqAir) || Math.Abs(_p.AirDb - _eqAir) > 0.05)
        {
            _eqAir = _p.AirDb;
            for (int c = 0; c < 2; c++) _air[c].SetPeaking(Fs, 9000, 0.5, _p.AirDb);
        }
    }

    public void Dispose()
    {
        foreach (var v in _voices) v.Rb.Dispose();
    }
}
