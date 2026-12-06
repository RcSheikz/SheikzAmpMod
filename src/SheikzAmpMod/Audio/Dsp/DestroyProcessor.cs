using NAudio.Wave;

namespace SheikzAmpMod.Audio.Dsp;

/// <summary>
/// Every number of the DESTROY effect that the slider does not control (v2). All of these are starting points to tune by ear.
/// v2 rule: the Amplifier output is NEVER filtered or replaced; Destroy only ADDS layers on top of it (out = amp + harsh + bass).
/// </summary>
public sealed class DestroySettings
{
    // ---- shared voice envelope (from the amplifier's INPUT side: gate openness x pre-gain level) ----
    public double EnvAttackMs = 3, EnvReleaseMs = 60;
    public double EnvRefDecaySec = 1.5;                       // slow peak follower the level is normalised against
    public double EnvRefFloor = 0.0005;
    public double EnvLo = 0.02, EnvHi = 0.25;                 // level / reference: below Lo = no layers, above Hi = full layers
    public double MakeRoomDb = 0.3;                           // the voice itself is trimmed by at most this much (at slider 100 %) while layers are active, so they have headroom
    public double LayerTailMs = 300, RefRmsTailMs = 450;     // layers ring out this long after the voice stops; level reference hold
    public double RmsMs = 30;                                 // RMS followers of the amp signal and of the layers
    public double CeilingDb = -0.1;                           // same ceiling as the Amplifier / Echo

    // ---- HARSH layer: distortion + crackle + noise that rides the voice ----
    public double FuzzGainMin = 10, FuzzGainMax = 40;         // hard-clipper drive on a copy of the amp signal
    public double RectMax = 0.40;                             // full-wave rectified (octave-up grit) blend at 100 %
    public double CrushBitsMax = 8, CrushBitsMin = 4;         // bit-crush depth
    public double CrushHoldMin = 1, CrushHoldMax = 6;         // sample-and-hold factor
    public double CrushMixMax = 0.60;                         // crush copy mixed into the fuzz
    public double NoiseDbMin = -10, NoiseDbMax = 2;          // band noise level relative to the voice
    public double NoiseHpHz = 1500, NoiseLpHz = 8000;
    public double HarshLowCutHz = 200;                        // on the layer only, the voice is untouched
    public double HarshLevelDbMin = -6, HarshLevelDbMax = 6;   // layer RMS relative to the amp signal

    // ---- BASS layer: thuds at voice level ----
    public double OnsetRiseRatio = 2.0;                       // +6 dB ...
    public double OnsetWindowMs = 15;                         // ... within this time
    public double OnsetLockoutMs = 90;
    public double OnsetMinRef = 0.10;                         // onset only counts if the level is above this fraction of the slow reference
    public double ThudF0Hz = 110, ThudF1Hz = 48, ThudSweepMs = 20;   // exponential sweep time constant (about 60 ms to settle)
    public double ThudDecayMsMin = 120, ThudDecayMsMax = 250;
    public double ClickMs = 1.5, ClickHpHz = 2000, ClickGain = 0.5;
    public double BodyLoHz = 60, BodyHiHz = 250, BodySubSmoothHz = 120;
    public double BodyMixMax = 0.50;
    public double BassDriveMin = 2, BassDriveMax = 10;
    public double BassLevelMin = 0.9, BassLevelMax = 1.8;     // layer RMS = amp RMS x this
    public double BassNormReleaseMs = 300;

    // ---- 2X mode: nastier layers (starting points; more voice level is given up) ----
    public double X2FuzzGainMin = 15, X2FuzzGainMax = 70, X2RectMax = 0.70;   // 2X NEVER costs voice level: no opposing allowance, no trim; the strength goes into headroom, tails and layer content
    public double X2CrushBitsMin = 3, X2CrushHoldMax = 10, X2CrushMixMax = 1.0;
    public double X2NoiseDbMin = -4, X2NoiseDbMax = 8, X2HarshLevelDbMin = 0, X2HarshLevelDbMax = 12;
    public double X2BassLevelMin = 1.6, X2BassLevelMax = 3.2, X2BassDriveMin = 3, X2BassDriveMax = 16, X2ThudDecayMsMax = 500, X2BodyMixMax = 0.90;
    public double X2OpposeKeepMin = 0, X2OpposeKeepMax = 0, X2MakeRoomDb = 0, X2LayerTailMs = 700, X2RefRmsTailMs = 900;

    // ---- loop bus in 2X (loop-recorder playback is already crushed, it has no headroom; owner: "no harsh or bass is seen at all" on 400 % loops) ----
    public double LoopOpposeKeepMin = 0.10, LoopOpposeKeepMax = 0.70, LoopMakeRoomDb = 1.5;

    // ---- fitting under the ceiling ----
    public double OpposeKeepMin = 0.03, OpposeKeepMax = 0.10;   // against the voice a layer sample may take this fraction of the voice sample (slider 0 -> 100 %)

    public double SoftKnee = 0.95;
    public double LimiterLookaheadMs = 1.0, LimiterReleaseMs = 30;

    // ---- NO GAPS option (v1 request, kept as an optional switch, default off): continuous bed in the band of the active layers ----
    public double BedGapDbMin = -26, BedGapDbMax = -10;
    public double BedSpeechDuck = 0.12;
    public double BedHarshHpHz = 1000, BedHarshLpHz = 5000, BedBassLpHz = 200, BedBassHpHz = 40;
}

/// <summary>
/// DESTROY v2: Amplifier + Destroyer, never Amplifier - something. The incoming (already maximised) signal passes through
/// untouched; HARSH and BASS are built as parallel layers from copies of it, follow the speech envelope (so pauses stay as quiet
/// as the Amplifier alone), are ducked (never the voice) to the headroom the voice leaves, and are summed in front of a soft clipper
/// and a -0.1 dBFS lookahead limiter. Off = bit-exact passthrough (15 ms linear crossfade). Latency about 1 ms. Expects 48 kHz stereo.
/// </summary>
public sealed class DestroyProcessor : ISampleProvider
{
    private const int Fs = 48000;
    private readonly ISampleProvider _source;
    private readonly DestroySettings _s;
    public WaveFormat WaveFormat => _source.WaveFormat;

    public volatile bool Enabled;
    public volatile bool HarshOn, BassOn;
    private volatile float _amount = 0.5f;
    /// <summary>The DESTROY slider 0..1 (shaped like the amplifier: s = d^0.7).</summary>
    public float Amount { get => _amount; set => _amount = Math.Clamp(value, 0f, 1f); }
    /// <summary>NO GAPS (optional): pauses and word gaps are filled with a continuous noise bed instead of staying quiet.</summary>
    public volatile bool NoGaps;
    /// <summary>The Amplifier directly in front of this stage: its per-frame input-side envelope drives the layers. Null = layers follow nothing (always on).</summary>
    public AmplifierProcessor? Amp { get; set; }

    private sealed class Chan
    {
        public readonly Biquad HarshHp = new(), NoiseHp = new(), NoiseLp = new();
        public readonly Biquad BedHpH = new(), BedHpH2 = new(), BedLpH = new(), BedLpH2 = new(), BedHpB = new(), BedLpB = new(), BedLpB2 = new();
        public float RectLp, Held; public int HoldCnt;
    }
    private readonly Chan[] _ch = { new(), new() };

    // envelope / followers
    private float _lvS, _lvF, _ref = 1e-3f;
    /// <summary>Diagnostic: number of thuds fired so far.</summary>
    public int OnsetCount { get; private set; }
    private readonly float[] _lvDelay; private int _lvIdx;
    private float _msA, _msH, _msB, _gH = 1f, _gB = 1f, _refRms, _layEnv;
    private float _kTail, _kTailRef;
    private bool _lastX2;
    /// <summary>false = 1X (clear voice, current layers), true = 2X (nastier HARSH and BASS, costs more voice level).</summary>
    public volatile bool Power2;
    /// <summary>Loop bus: this instance processes the loop-recorder playback (not the live voice). It has no amplifier trace, so it follows its own input level, and (in 2X) the layers may take more of the loop level, because loops are already crushed and have no headroom.</summary>
    public volatile bool LoopBus;
    private float _selfEnv; private readonly float _kSelfDecay = (float)Math.Exp(-1.0 / (0.020 * Fs));
    

    // bass state
    private readonly Biquad _bodyHp = new(), _bodyLp = new(), _subLp = new(), _clickHp = new();
    private float _subEnv, _prevBody; private bool _flip;
    private float _tPhase, _tAmp, _tTime; private int _clickLeft, _lock;

    // style / wet
    private float _wH, _wB, _wet;
    private bool _started;

    // limiter + aligned dry copy
    private readonly int _n;
    private readonly float[] _dlyL, _dlyR, _req, _minW;
    private int _idx;
    private float _limGain = 1f;

    // bed
    private uint _rng = 0x9E3779B9u;
    private float _normNoise = 1f, _normBedH = 1f, _normBedB = 1f, _bedGain, _bedLevel, _bedWH, _bedWB;

    // slider-dependent
    private double _appliedS = double.NaN;
    private float _opposeK = 0.1f, _trimGain = 1f, _fuzzG, _rectW, _crushLevels, _crushMix, _noiseDb, _harshDb, _thudDecayK, _bodyMix, _bassDrive, _bassLevel;
    private int _crushHold;

    private readonly float _kLimRel, _kEA, _kER, _kRefDecay, _kRms, _kBRel, _kWet, _kStyle, _kDc, _kBed, _kSubEnv, _kLvRel, _ceil, _knee;
    private readonly int _onsetWin, _lockoutN, _clickN;

    private static float Coef(double ms) => (float)(1 - Math.Exp(-1.0 / (ms * 0.001 * Fs)));

    public DestroyProcessor(ISampleProvider source, DestroySettings? settings = null)
    {
        if (source.WaveFormat.Channels != 2 || source.WaveFormat.SampleRate != Fs)
            throw new ArgumentException("DestroyProcessor needs 48 kHz stereo input.");
        _source = source;
        _s = settings ?? new DestroySettings();

        _kEA = Coef(_s.EnvAttackMs); _kER = Coef(_s.EnvReleaseMs);
        _kRefDecay = (float)Math.Exp(-1.0 / (_s.EnvRefDecaySec * Fs));
        _kRms = Coef(_s.RmsMs); _kBRel = Coef(_s.BassNormReleaseMs);
        
        _kTail = (float)Math.Exp(-1.0 / (_s.LayerTailMs * 0.001 * Fs)); _kTailRef = (float)Math.Exp(-1.0 / (_s.RefRmsTailMs * 0.001 * Fs));
        _kLimRel = Coef(_s.LimiterReleaseMs); _kWet = Coef(15); _kStyle = Coef(25); _kBed = Coef(60);
        _kDc = (float)(1 - Math.Exp(-2 * Math.PI * 20.0 / Fs));
        _kSubEnv = Coef(30); _kLvRel = Coef(20);
        _ceil = (float)Math.Pow(10, _s.CeilingDb / 20);
        _knee = (float)_s.SoftKnee;
        _onsetWin = Math.Max(2, (int)(_s.OnsetWindowMs * 0.001 * Fs));
        _lockoutN = (int)(_s.OnsetLockoutMs * 0.001 * Fs);
        _clickN = Math.Max(1, (int)(_s.ClickMs * 0.001 * Fs));
        _lvDelay = new float[_onsetWin];

        foreach (var c in _ch)
        {
            c.HarshHp.CopyCoefficientsFrom(Biquad.HighPass(Fs, _s.HarshLowCutHz));
            c.NoiseHp.CopyCoefficientsFrom(Biquad.HighPass(Fs, _s.NoiseHpHz)); c.NoiseLp.CopyCoefficientsFrom(Biquad.LowPass(Fs, _s.NoiseLpHz));
            var hh = Biquad.HighPass(Fs, _s.BedHarshHpHz); var lh = Biquad.LowPass(Fs, _s.BedHarshLpHz);
            c.BedHpH.CopyCoefficientsFrom(hh); c.BedHpH2.CopyCoefficientsFrom(hh); c.BedLpH.CopyCoefficientsFrom(lh); c.BedLpH2.CopyCoefficientsFrom(lh);
            var hb = Biquad.HighPass(Fs, _s.BedBassHpHz); var lb = Biquad.LowPass(Fs, _s.BedBassLpHz);
            c.BedHpB.CopyCoefficientsFrom(hb); c.BedLpB.CopyCoefficientsFrom(lb); c.BedLpB2.CopyCoefficientsFrom(lb);
        }
        _bodyHp.CopyCoefficientsFrom(Biquad.HighPass(Fs, _s.BodyLoHz)); _bodyLp.CopyCoefficientsFrom(Biquad.LowPass(Fs, _s.BodyHiHz));
        _subLp.CopyCoefficientsFrom(Biquad.LowPass(Fs, _s.BodySubSmoothHz));
        _clickHp.CopyCoefficientsFrom(Biquad.HighPass(Fs, _s.ClickHpHz));
        CalibrateNoise();

        _n = Math.Max(2, (int)(_s.LimiterLookaheadMs * 0.001 * Fs));
        _dlyL = new float[_n]; _dlyR = new float[_n];
        _req = new float[_n]; _minW = new float[_n];
        Array.Fill(_req, 1f); Array.Fill(_minW, 1f);
    }

    private float Rnd() { _rng ^= _rng << 13; _rng ^= _rng >> 17; _rng ^= _rng << 5; return (_rng >> 8) * (2f / 16777216f) - 1f; }
    private float NoiseBand(int c, float w) => _ch[c].NoiseLp.Process(_ch[c].NoiseHp.Process(w));
    private float BedH(int c, float w) { var k = _ch[c]; return k.BedLpH2.Process(k.BedLpH.Process(k.BedHpH2.Process(k.BedHpH.Process(w)))); }
    private float BedB(int c, float w) { var k = _ch[c]; return k.BedLpB2.Process(k.BedLpB.Process(k.BedHpB.Process(w))); }

    /// <summary>Measures the RMS of the filtered noise bands once so each can be set to an exact level.</summary>
    private void CalibrateNoise()
    {
        double sn = 0, sh = 0, sb = 0; int n = Fs;
        for (int i = 0; i < n; i++)
        {
            float w = Rnd(); float a = NoiseBand(0, w), h = BedH(0, w), b = BedB(0, w);
            if (i > 4800) { sn += a * a; sh += h * h; sb += b * b; }
        }
        double m = n - 4801;
        _normNoise = (float)(1.0 / Math.Sqrt(sn / m)); _normBedH = (float)(1.0 / Math.Sqrt(sh / m)); _normBedB = (float)(1.0 / Math.Sqrt(sb / m));
        foreach (var c in _ch) { c.NoiseHp.Reset(); c.NoiseLp.Reset(); c.BedHpH.Reset(); c.BedHpH2.Reset(); c.BedLpH.Reset(); c.BedLpH2.Reset(); c.BedHpB.Reset(); c.BedLpB.Reset(); c.BedLpB2.Reset(); }
    }

    private void UpdateParams(double s)
    {
        bool x2 = Power2;
        if (x2 != _lastX2) { _lastX2 = x2; _appliedS = double.NaN; }
        if (!double.IsNaN(_appliedS) && Math.Abs(s - _appliedS) < 0.002) return;
        _appliedS = s;
        double L(double a, double b) => a + (b - a) * s;
        double V(double one, double two) => x2 ? two : one;                    // 1X value or 2X value
        bool lb = LoopBus && x2;
        _trimGain = (float)Math.Pow(10, -(lb ? _s.LoopMakeRoomDb : V(_s.MakeRoomDb, _s.X2MakeRoomDb)) * s / 20);
        _opposeK = lb ? (float)L(_s.LoopOpposeKeepMin, _s.LoopOpposeKeepMax) : (float)L(V(_s.OpposeKeepMin, _s.X2OpposeKeepMin), V(_s.OpposeKeepMax, _s.X2OpposeKeepMax));
        _fuzzG = (float)L(V(_s.FuzzGainMin, _s.X2FuzzGainMin), V(_s.FuzzGainMax, _s.X2FuzzGainMax));
        _rectW = (float)(V(_s.RectMax, _s.X2RectMax) * s);
        _crushLevels = (float)Math.Pow(2, L(_s.CrushBitsMax, V(_s.CrushBitsMin, _s.X2CrushBitsMin)) - 1);
        _crushHold = Math.Max(1, (int)Math.Round(L(_s.CrushHoldMin, V(_s.CrushHoldMax, _s.X2CrushHoldMax))));
        _crushMix = (float)(V(_s.CrushMixMax, _s.X2CrushMixMax) * s);
        _noiseDb = (float)L(V(_s.NoiseDbMin, _s.X2NoiseDbMin), V(_s.NoiseDbMax, _s.X2NoiseDbMax));
        _harshDb = (float)L(V(_s.HarshLevelDbMin, _s.X2HarshLevelDbMin), V(_s.HarshLevelDbMax, _s.X2HarshLevelDbMax));
        _thudDecayK = (float)Math.Exp(-6.9078 / (L(_s.ThudDecayMsMin, V(_s.ThudDecayMsMax, _s.X2ThudDecayMsMax)) * 0.001 * Fs));
        _bodyMix = (float)(V(_s.BodyMixMax, _s.X2BodyMixMax) * s);
        _bassDrive = (float)L(V(_s.BassDriveMin, _s.X2BassDriveMin), V(_s.BassDriveMax, _s.X2BassDriveMax));
        _bassLevel = (float)L(V(_s.BassLevelMin, _s.X2BassLevelMin), V(_s.BassLevelMax, _s.X2BassLevelMax));
        _kTail = (float)Math.Exp(-1.0 / (V(_s.LayerTailMs, _s.X2LayerTailMs) * 0.001 * Fs));
        _kTailRef = (float)Math.Exp(-1.0 / (V(_s.RefRmsTailMs, _s.X2RefRmsTailMs) * 0.001 * Fs));
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int n = _source.Read(buffer, offset, count);
        int frames = n / 2;
        double s = Math.Pow(_amount, 0.7);
        UpdateParams(s);
        _bedLevel = (float)Math.Pow(10, (_s.BedGapDbMin + (_s.BedGapDbMax - _s.BedGapDbMin) * s) / 20);
        float noiseGainRel = (float)Math.Pow(10, _noiseDb / 20), harshGainRel = (float)Math.Pow(10, _harshDb / 20);

        bool enabled = Enabled, noGaps = NoGaps;
        bool harshOn = HarshOn, bassOn = BassOn;
        float wHt = harshOn ? 1f : 0f, wBt = bassOn ? 1f : 0f;
        float bedHt = (harshOn || !bassOn) ? 1f : 0f, bedBt = bassOn ? 1f : 0f;
        if (!_started) { _wet = enabled ? 1f : 0f; _started = true; }
        float wetTarget = enabled ? 1f : 0f;

        var amp = Amp;
        float[]? trOpen = amp?.TraceOpen, trLvl = amp?.TraceLevel;
        bool haveTrace = trOpen != null && trLvl != null && trOpen.Length >= frames;

        for (int i = 0; i < frames; i++)
        {
            int p = offset + 2 * i;
            float inL = buffer[p], inR = buffer[p + 1];
            if (float.IsNaN(inL) || float.IsInfinity(inL)) inL = 0;
            if (float.IsNaN(inR) || float.IsInfinity(inR)) inR = 0;

            _wet += (wetTarget - _wet) * _kWet;
            _wH += (wHt - _wH) * _kStyle; _wB += (wBt - _wB) * _kStyle;


            float sumL = inL, sumR = inR;                                      // the voice goes through (only trimmed a hair while layers are active)
            float vg = 1f;
            float envForBed = 0f;

            if (_wet > 0.0005f || (noGaps && _bedGain > 0.0005f))
            {
                // ---------- shared voice envelope (input side of the amplifier) ----------
                float open, lv;
                if (haveTrace) { open = trOpen![i]; lv = trLvl![i]; }
                else if (LoopBus)
                {   // own envelope: peak follower of the (loop) input, gate opens above about -50 dBFS
                    float pk = Math.Max(Math.Abs(inL), Math.Abs(inR)); _selfEnv = pk > _selfEnv ? pk : _selfEnv * _kSelfDecay;
                    lv = _selfEnv; open = Math.Clamp((lv - 0.002f) / 0.008f, 0f, 1f);
                }
                else { open = 1f; lv = 1f; }
                _lvS += (lv - _lvS) * (lv > _lvS ? _kEA : _kER);
                _ref = Math.Max(_lvS, _ref * _kRefDecay); if (_ref < (float)_s.EnvRefFloor) _ref = (float)_s.EnvRefFloor;
                float xr = Math.Clamp((_lvS / _ref - (float)_s.EnvLo) / (float)(_s.EnvHi - _s.EnvLo), 0f, 1f);
                float envN = xr * xr * (3f - 2f * xr);                           // mic noise / word-gap level (far below the speech reference) maps to 0
                float env = open * envN;
                envForBed = env;

                UpdateLvDelay(lv);
                float ampMs = 0.5f * (inL * inL + inR * inR);
                _msA += (ampMs - _msA) * _kRms;
                float ampRms = Math.Max((float)Math.Sqrt(_msA), 0f);
                _refRms = Math.Max(ampRms, _refRms * _kTailRef); ampRms = _refRms;     // level reference holds through word gaps so the layers keep their full size there
                _layEnv = Math.Max(env, _layEnv * _kTail);                              // layers ring out into the gap after the voice (the only place with free headroom)

                float layL = 0, layR = 0;
                if (_layEnv > 0.0005f && _wet > 0.0005f)
                {
                    // ---------- HARSH ----------
                    if (_wH > 0.0005f)
                    {
                        float cL = HarshCore(0, inL), cR = HarshCore(1, inR);
                        _msH += (0.5f * (cL * cL + cR * cR) - _msH) * _kRms;
                        float gT = Math.Clamp(ampRms * harshGainRel / Math.Max((float)Math.Sqrt(_msH), 1e-4f), 0f, 16f);
                        _gH += (gT - _gH) * _kRms;
                        float nAmp = ampRms * noiseGainRel * _normNoise;
                        float nL = NoiseBand(0, Rnd()) * nAmp, nR = NoiseBand(1, Rnd()) * nAmp;
                        layL += (cL * _gH + nL) * _wH; layR += (cR * _gH + nR) * _wH;
                    }
                    // ---------- BASS ----------
                    if (_wB > 0.0005f)
                    {
                        float b = Bass(0.5f * (inL + inR), open);
                        _msB += (b * b - _msB) * (b * b > _msB ? _kRms : _kBRel);
                        float gT = Math.Clamp(ampRms * _bassLevel / Math.Max((float)Math.Sqrt(_msB), 0.05f), 0.1f, 8f);
                        _gB += (gT - _gB) * _kRms;
                        float bb = b * _gB * _wB;
                        layL += bb; layR += bb;
                    }
                    layL *= _layEnv * _wet; layR *= _layEnv * _wet;
                }


                // ---------- fit the LAYERS under the ceiling (the voice is never filtered or ducked) ----------
                // A layer sample may add in the voice's own direction up to the headroom the voice leaves; against the voice it may only
                // take a small fraction (OpposeKeep) of the voice sample, so the voice level and its band energy are not eaten by the layers.
                float act = env * _wet * Math.Max(_wH, _wB);
                vg = 1f - act * (1f - _trimGain);
                sumL = Fit(inL * vg, SoftClip(layL)); sumR = Fit(inR * vg, SoftClip(layR));
            }

            // ---------- NO GAPS bed ----------
            _bedGain += ((noGaps && enabled ? 1f : 0f) - _bedGain) * _kBed;
            _bedWH += (bedHt - _bedWH) * _kStyle; _bedWB += (bedBt - _bedWB) * _kStyle;
            if (_bedGain > 0.0005f)
            {
                float duckB = 1f + ((float)_s.BedSpeechDuck - 1f) * Math.Clamp(envForBed, 0f, 1f);
                float amp2 = _bedGain * _bedLevel * duckB;
                float wnL = Rnd(), wnR = Rnd();
                float bL = (_bedWH * BedH(0, wnL) * _normBedH + _bedWB * BedB(0, wnL) * _normBedB) * amp2;
                float bR = (_bedWH * BedH(1, wnR) * _normBedH + _bedWB * BedB(1, wnR) * _normBedB) * amp2;
                sumL = Fit(sumL, (float)Math.Tanh(bL)); sumR = Fit(sumR, (float)Math.Tanh(bR));
            }

            if (_wet <= 0.0005f && !enabled && _bedGain <= 0.0005f)
            {
                // drain the limiter delay so the line is clean when we switch on; output is the input, bit-exact
                Limit(inL, inR, out _, out _);
                buffer[p] = inL; buffer[p + 1] = inR; continue;
            }


            Limit(sumL, sumR, out float ll, out float lr);                     // also advances the shared delay index
            float gDry = 1f - _wet, gWet = _wet;
            buffer[p] = Math.Clamp(inL * gDry + ll * gWet, -_ceil, _ceil);
            buffer[p + 1] = Math.Clamp(inR * gDry + lr * gWet, -_ceil, _ceil);
        }
        return n;
    }

    private float _lvOld;
    private void UpdateLvDelay(float lv)
    {
        _lvF += (lv - _lvF) * (lv > _lvF ? 0.3f : _kLvRel);
        _lvOld = _lvDelay[_lvIdx];
        _lvDelay[_lvIdx] = _lvF; _lvIdx = (_lvIdx + 1) % _onsetWin;
        if (_lock > 0) _lock--;
    }

    // ------------------------------------------------------------------------------------ HARSH

    /// <summary>Fuzz (hard clip + rectified grit) and bit-crush copies of the amp signal, low-cut on the layer only.</summary>
    private float HarshCore(int c, float x)
    {
        var ch = _ch[c];
        float fz = Math.Clamp(x * _fuzzG, -1f, 1f);
        float rect = Math.Abs(fz);
        ch.RectLp += (rect - ch.RectLp) * _kDc;                                // DC-blocked
        float fuzz = (1f - _rectW) * fz + _rectW * (rect - ch.RectLp) * 1.6f;

        if (--ch.HoldCnt <= 0) { ch.Held = (float)Math.Round(x * _crushLevels) / _crushLevels; ch.HoldCnt = _crushHold; }
        return ch.HarshHp.Process(fuzz + _crushMix * ch.Held);
    }

    // ------------------------------------------------------------------------------------ BASS

    /// <summary>Onset thud (sweeping sine + click) plus an octave-down body that follows the voice, then saturated. Unit-ish level; the caller level-matches it.</summary>
    private float Bass(float m, float open)
    {
        // onset detection on the input-side level (history is kept by UpdateLvDelay)
        float old = _lvOld;
        if (_lock <= 0 && open > 0.5f && _lvF > (float)_s.OnsetRiseRatio * old + 1e-6f && _lvF > (float)_s.OnsetMinRef * _ref)
        {
            OnsetCount++; _lock = _lockoutN; _tPhase = 0; _tAmp = 1f; _tTime = 0; _clickLeft = _clickN;
        }

        float thud = 0;
        if (_tAmp > 0.001f)
        {
            float f = (float)(_s.ThudF1Hz + (_s.ThudF0Hz - _s.ThudF1Hz) * Math.Exp(-_tTime / (_s.ThudSweepMs * 0.001)));
            _tPhase += 2f * MathF.PI * f / Fs; if (_tPhase > 2f * MathF.PI) _tPhase -= 2f * MathF.PI;
            thud = MathF.Sin(_tPhase) * _tAmp;
            _tAmp *= _thudDecayK; _tTime += 1f / Fs;
        }
        float click = 0;
        if (_clickLeft > 0) { click = _clickHp.Process(Rnd()) * (float)_s.ClickGain * (_clickLeft / (float)_clickN); _clickLeft--; }

        // continuous body: octave-down of the voice's low band, smoothed
        float bp = _bodyLp.Process(_bodyHp.Process(m));
        _subEnv += (Math.Abs(bp) - _subEnv) * _kSubEnv;
        if (_prevBody <= 0.002f && bp > 0.002f) _flip = !_flip;
        _prevBody = bp;
        float sub = _subLp.Process((_flip ? 1f : -1f) * _subEnv * 2f);

        float raw = thud + click + sub * _bodyMix * 2f;
        return (float)Math.Tanh(_bassDrive * raw);                             // harmonics in 100-400 Hz so phones can reproduce it
    }

    // ------------------------------------------------------------------------------------ clipper + limiter

    /// <summary>
    /// voice sample a (already trimmed) + layer sample lay, never beyond the ceiling. Where the layer would push past the ceiling it is
    /// FOLDED back against the voice (wave-folding = harsh distortion) instead of being clipped away; against the voice it may take at
    /// most _opposeK of the voice sample, which is what limits how much voice level the layers can cost.
    /// </summary>
    private float Fit(float a, float lay)
    {
        float aa = Math.Abs(a), la = Math.Abs(lay), sa = a < 0f ? -1f : 1f, sl = lay < 0f ? -1f : 1f;
        float room = Math.Max(0f, _ceil - aa), opp = _opposeK * aa;
        float delta;                                                         // signed contribution along the voice direction
        if (sl * sa >= 0f) delta = la <= room ? la : room - Math.Min(la - room, opp);
        else delta = -Math.Min(la, opp);
        return a + sa * delta;
    }

    private float SoftClip(float x)
    {
        float a = Math.Abs(x);
        if (a <= _knee) return x;
        float y = _knee + (1f - _knee) * (float)Math.Tanh((a - _knee) / (1f - _knee));
        return x < 0 ? -y : y;
    }

    /// <summary>Lookahead limiter (about 1 ms). Output never exceeds the ceiling.</summary>
    private void Limit(float inL, float inR, out float outL, out float outR)
    {
        float avg = 0; for (int k = 0; k < _n; k++) avg += _minW[k]; avg /= _n;
        float lg = avg < _limGain ? avg : _limGain + (avg - _limGain) * _kLimRel;
        _limGain = lg;

        float oL = _dlyL[_idx] * lg, oR = _dlyR[_idx] * lg;
        _dlyL[_idx] = inL; _dlyR[_idx] = inR;

        float peak = Math.Max(Math.Abs(inL), Math.Abs(inR));
        _req[_idx] = peak > _ceil ? _ceil / peak : 1f;
        float mn = 1f; for (int k = 0; k < _n; k++) if (_req[k] < mn) mn = _req[k];
        _minW[_idx] = mn;
        _idx = (_idx + 1) % _n;

        outL = Math.Clamp(oL, -_ceil, _ceil);
        outR = Math.Clamp(oR, -_ceil, _ceil);
    }
}
