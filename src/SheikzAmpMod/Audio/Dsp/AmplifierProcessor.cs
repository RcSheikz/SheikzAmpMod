using NAudio.Wave;

namespace SheikzAmpMod.Audio.Dsp;

/// <summary>Tunable constants of the amplifier chain (everything the slider does not control).</summary>
public sealed class AmplifierSettings
{
    // 1. low-cut
    public double LowCutHz = 70;

    // 2. gentle gate / expander (only closes in real silence; never chops fades)
    public double GateOpenDb = -56;     // open when the level rises above this
    public double GateCloseDb = -62;    // close when it stays below this
    public double GateHoldMs = 40;
    public double GateDepthDb = -50;    // how far a closed gate attenuates
    public double GateAttackMs = 1.5;
    public double GateReleaseMs = 60;   // time constant: closes within ~150-200 ms

    // 3. adaptive gain (upward leveling)
    public double MinGainDb = 0;        // loud material (soundboard) is never turned down, only limited at the end
    public double BoostTaperDb = 24;   // boost fades out over this range above the gate threshold, so fades still fade
    public double PeakCeilingDb = 6;    // base pre-saturation peak overdrive (the slider adds up to 20 dB more)
    public double AgcAttackMs = 15;     // gain going down (loud onset)
    public double AgcReleaseMs = 180;   // gain going up (quiet passage)
    public double IdleDriftMs = 1500;   // in silence the gain relaxes toward IdleFraction * max gain
    public double IdleFraction = 0.25;
    public double ClimbAboveGateDb = 10;  // gain may only rise while the level is this far above the gate threshold

    // 4. loudness focus
    public double PresenceHz = 3000;
    public double PresenceQ = 0.8;

    // 5. multiband saturation
    public double Crossover1Hz = 250;
    public double Crossover2Hz = 3000;
    public double LowDriveShare = 0.3;   // share of the drive each band receives
    public double MidDriveShare = 1.0;
    public double HighDriveShare = 0.5;  // gentle on consonants/sibilants (no crackle)

    // 6. lookahead limiter
    public double LimiterCeilingDb = -0.1;
    public double LimiterLookaheadMs = 3;
    public double LimiterReleaseMs = 50;
}

/// <summary>
/// The Amplifier: low-cut -> gentle gate -> adaptive gain -> presence -> multiband soft saturation -> lookahead limiter.
/// Expects 48 kHz stereo float. <see cref="Amount"/> (0..1) is the single intensity slider.
/// Runs continuously; <see cref="Enabled"/> crossfades between the processed signal and a delay-matched dry copy.
/// </summary>
public sealed class AmplifierProcessor : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly AmplifierSettings _s;
    private readonly double _fs;

    public WaveFormat WaveFormat => _source.WaveFormat;

    public volatile bool Enabled;
    private volatile float _amount = 0.5f;
    public float Amount { get => _amount; set => _amount = Math.Clamp(value, 0f, 1f); }

    /// <summary>Diagnostics (updated per block): current adaptive gain in dB and the last output peak.</summary>
    public float GainDb { get; private set; }
    public float OutputPeak { get; private set; }

    private volatile float _gateOpenness = 1f;
    /// <summary>0 = gate fully closed (silence / word gap), 1 = open. Later stages (Destroy) scale their drive with it.</summary>
    public float GateOpenness => _gateOpenness;

    // Per-frame trace of the LAST block (read by Destroy right after this stage ran, on the same thread): gate openness and the
    // input-side peak envelope (after low-cut + gate, BEFORE the adaptive gain), so later stages see the speech envelope the brick-walled output lacks.
    private float[] _trOpen = new float[2048], _trLvl = new float[2048];
    public float[] TraceOpen => _trOpen;
    public float[] TraceLevel => _trLvl;

    /// <summary>
    /// Optional: where the steady noise floor is (linear RMS at this stage's input). When set, the gate opens/closes
    /// above that floor and the leveling boost fades out toward it, so noisy material (soundboard hiss) is not boosted
    /// up to full scale. The static thresholds below stay as the minimum.
    /// </summary>
    public Func<float>? NoiseFloorSource { get; set; }

    // --- filters (index 0 = left, 1 = right) ---
    private readonly Biquad[] _lowCut = new Biquad[2], _lowCut2 = new Biquad[2], _mud = new Biquad[2];
    private double _lowCutApplied = double.NaN, _mudApplied = double.NaN;
    private readonly Biquad[] _presence = new Biquad[2];
    private readonly Lr4[] _lp1 = new Lr4[2], _hp1 = new Lr4[2];
    private readonly Lr4[] _lp2Mid = new Lr4[2], _hp2Mid = new Lr4[2];   // split of the "rest" into mid/high
    private readonly Lr4[] _lp2Low = new Lr4[2], _hp2Low = new Lr4[2];   // all-pass match for the low band
    private double _presenceDbApplied = double.NaN;

    // --- gate ---
    private float _gateEnv;
    private bool _gateOpen;
    private int _gateHold;
    private float _gateGain = 1f;

    // --- adaptive gain ---
    private float _ms;          // smoothed mean square (linked stereo)
    private float _peakEnv;
    private double _gainDb;

    // --- saturation drive smoothing ---
    private double _driveSm = 1.0;

    // --- limiter ---
    private readonly int _n;
    private readonly float[] _dlyL, _dlyR, _req, _minW;
    private int _idx;
    private float _limGain = 1f;

    // --- bypass crossfade (dry path delayed by the limiter lookahead so both paths line up) ---
    private readonly float[] _dryL, _dryR;
    private float _wet;
    private bool _started;

    // --- precomputed coefficients ---
    private readonly float _kGateAtk, _kGateRel, _kEnvRel, _kAgcAtk, _kAgcRel, _kIdle, _kMsAtk, _kMsRel, _kPeakRel, _kLimRel, _kWet;
    private readonly float _thrOpen, _thrClose, _gateDepth, _limCeil;
    private readonly int _holdSamples;

    private float Coef(double tauMs) => (float)(1 - Math.Exp(-1.0 / (tauMs * 0.001 * _fs)));

    public AmplifierProcessor(ISampleProvider source, AmplifierSettings? settings = null)
    {
        if (source.WaveFormat.Channels != 2 || source.WaveFormat.SampleRate != 48000)
            throw new ArgumentException("AmplifierProcessor needs 48 kHz stereo input.");
        _source = source;
        _s = settings ?? new AmplifierSettings();
        _fs = source.WaveFormat.SampleRate;

        for (int c = 0; c < 2; c++)
        {
            _lowCut[c] = Biquad.HighPass(_fs, _s.LowCutHz);
            _lowCut2[c] = Biquad.HighPass(_fs, _s.LowCutHz);
            _mud[c] = Biquad.Peaking(_fs, 230, 0.9, 0);
            _presence[c] = Biquad.Peaking(_fs, _s.PresenceHz, _s.PresenceQ, 0);
            _lp1[c] = new Lr4(false, _fs, _s.Crossover1Hz);
            _hp1[c] = new Lr4(true, _fs, _s.Crossover1Hz);
            _lp2Mid[c] = new Lr4(false, _fs, _s.Crossover2Hz);
            _hp2Mid[c] = new Lr4(true, _fs, _s.Crossover2Hz);
            _lp2Low[c] = new Lr4(false, _fs, _s.Crossover2Hz);
            _hp2Low[c] = new Lr4(true, _fs, _s.Crossover2Hz);
        }

        _thrOpen = (float)Math.Pow(10, _s.GateOpenDb / 20);
        _thrClose = (float)Math.Pow(10, _s.GateCloseDb / 20);
        _gateDepth = (float)Math.Pow(10, _s.GateDepthDb / 20);
        _holdSamples = (int)(_s.GateHoldMs * 0.001 * _fs);
        _kGateAtk = Coef(_s.GateAttackMs);
        _kGateRel = Coef(_s.GateReleaseMs);
        _kEnvRel = Coef(50);
        _kAgcAtk = Coef(_s.AgcAttackMs);
        _kAgcRel = Coef(_s.AgcReleaseMs);
        _kIdle = Coef(_s.IdleDriftMs);
        _kMsAtk = Coef(5);
        _kMsRel = Coef(60);
        _kPeakRel = (float)Math.Exp(-1.0 / (0.020 * _fs));
        _kLimRel = Coef(_s.LimiterReleaseMs);
        _kWet = Coef(15);
        _limCeil = (float)Math.Pow(10, _s.LimiterCeilingDb / 20);

        _n = Math.Max(2, (int)(_s.LimiterLookaheadMs * 0.001 * _fs));
        _dlyL = new float[_n]; _dlyR = new float[_n];
        _dryL = new float[_n]; _dryR = new float[_n];
        _req = new float[_n]; _minW = new float[_n];
        Array.Fill(_req, 1f); Array.Fill(_minW, 1f);
        _wet = 0f;
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int n = _source.Read(buffer, offset, count);
        int frames = n / 2;
        if (_trOpen.Length < frames) { _trOpen = new float[frames]; _trLvl = new float[frames]; }
        double s = Math.Pow(_amount, 0.7);              // curve: loudness arrives earlier on the slider (50 % acts like ~62 %)

        // slider -> parameters
        // "Shouting" mapping: the slider pushes the level target, the allowed peak overdrive, the saturation and
        // the presence all up together. At 100 % the output is brick-walled loud (mean level about -6 dBFS).
        double maxGainDb = 24 + 56 * s;                 // 24 .. 80 dB of upward gain available
        double targetDb = -20 + 24 * s;                 // leveling target (mean-square dB): -20 .. +4
        double peakCeilDb = _s.PeakCeilingDb + 20 * s;  // peaks may be driven this far over full scale INTO the saturator
        double idleDb = _s.IdleFraction * maxGainDb;
        double presenceDb = 2 + 6 * s;                  // +2 .. +8 dB around 3 kHz
        double driveTarget = 1.5 + 8.5 * s;             // saturation drive 1.5 .. 10
        double satFloor = 0.9 * s * s;                  // saturation always present at high settings, even on loud input
        float maxK = (float)(1 + 7 * s);                // maximizer drive 1 .. 8
        float maxMix = (float)Math.Clamp((s - 0.2) / 0.6, 0, 1);

        // tighten the low end as the slider rises: steeper (4th-order) low-cut 70 -> 170 Hz and a cut of the muddy 230 Hz area
        double lowCutHz = _s.LowCutHz + 100 * s;
        double mudDb = -(1 + 6 * s);
        if (double.IsNaN(_lowCutApplied) || Math.Abs(lowCutHz - _lowCutApplied) > 1)
        {
            _lowCutApplied = lowCutHz;
            var hp = Biquad.HighPass(_fs, lowCutHz);
            for (int c = 0; c < 2; c++) { _lowCut[c].CopyCoefficientsFrom(hp); _lowCut2[c].CopyCoefficientsFrom(hp); }
        }
        if (double.IsNaN(_mudApplied) || Math.Abs(mudDb - _mudApplied) > 0.05)
        {
            _mudApplied = mudDb;
            var m = Biquad.Peaking(_fs, 230, 0.9, mudDb);
            _mud[0].CopyCoefficientsFrom(m); _mud[1].CopyCoefficientsFrom(m);
        }

        if (Math.Abs(presenceDb - _presenceDbApplied) > 0.05 || double.IsNaN(_presenceDbApplied))
        {
            _presenceDbApplied = presenceDb;
            var tmp = Biquad.Peaking(_fs, _s.PresenceHz, _s.PresenceQ, presenceDb);
            _presence[0].CopyCoefficientsFrom(tmp);
            _presence[1].CopyCoefficientsFrom(tmp);
        }

        bool enabled = Enabled;

        float noiseRms = NoiseFloorSource?.Invoke() ?? 0f;
        float thrOpen = Math.Max(_thrOpen, Math.Min(8f * noiseRms, 0.0316f));     // cap: never gate above -30 dBFS
        float thrClose = Math.Max(_thrClose, Math.Min(5.5f * noiseRms, 0.0200f));
        double floorRefDb = 20 * Math.Log10(thrClose);                            // = GateCloseDb when there is no noise floor info
        float wetTarget = enabled ? 1f : 0f;
        if (!_started) { _wet = wetTarget; _started = true; }   // no crossfade on the very first block
        float peakOut = 0;

        for (int i = 0; i < frames; i++)
        {
            int p = offset + 2 * i;
            float inL = buffer[p], inR = buffer[p + 1];
            if (float.IsNaN(inL) || float.IsInfinity(inL)) inL = 0;
            if (float.IsNaN(inR) || float.IsInfinity(inR)) inR = 0;

            // ---- 1. low-cut ----
            float l = _mud[0].Process(_lowCut2[0].Process(_lowCut[0].Process(inL)));
            float r = _mud[1].Process(_lowCut2[1].Process(_lowCut[1].Process(inR)));

            // ---- 2. gentle gate (linked) ----
            float lvl = Math.Max(Math.Abs(l), Math.Abs(r));
            _gateEnv = lvl > _gateEnv ? lvl : _gateEnv + (lvl - _gateEnv) * _kEnvRel;
            if (!_gateOpen)
            {
                if (_gateEnv > thrOpen) { _gateOpen = true; _gateHold = _holdSamples; }
            }
            else if (_gateEnv > thrClose) _gateHold = _holdSamples;
            else if (--_gateHold <= 0) _gateOpen = false;

            float gTarget = _gateOpen ? 1f : _gateDepth;
            _gateGain += (gTarget - _gateGain) * (gTarget > _gateGain ? _kGateAtk : _kGateRel);
            l *= _gateGain; r *= _gateGain;

            // ---- 3. adaptive gain / upward leveling ----
            float msNow = 0.5f * (l * l + r * r);
            _ms += (msNow - _ms) * (msNow > _ms ? _kMsAtk : _kMsRel);
            float pk = Math.Max(Math.Abs(l), Math.Abs(r));
            _peakEnv = pk > _peakEnv ? pk : _peakEnv * _kPeakRel;

            if (_gateOpen)
            {
                double rmsDb = 10 * Math.Log10(_ms + 1e-12);
                double tgt = Math.Clamp(targetDb - rmsDb, _s.MinGainDb, maxGainDb);
                if (tgt > 0) tgt *= Math.Clamp((rmsDb - floorRefDb) / _s.BoostTaperDb, 0, 1);
                double peakLimit = peakCeilDb - 20 * Math.Log10(_peakEnv + 1e-9);
                if (peakLimit < tgt) tgt = peakLimit;
                // Gain only climbs while there is clearly real signal; in word gaps / noise-level passages it holds
                // instead of creeping up (that creeping is what made noise swell between words).
                bool clearSignal = rmsDb > floorRefDb + _s.ClimbAboveGateDb;
                if (tgt < _gainDb) _gainDb += (tgt - _gainDb) * _kAgcAtk;
                else if (clearSignal) _gainDb += (tgt - _gainDb) * _kAgcRel;
            }
            else if (_gainDb > idleDb)
            {
                _gainDb += (idleDb - _gainDb) * _kIdle;   // silence: relax slowly, never pump the noise floor
            }
            if (_gainDb > maxGainDb) _gainDb = maxGainDb;  // slider lowered: follow immediately

            float g = (float)Math.Exp(_gainDb * 0.11512925464970229); // 10^(dB/20)
            l *= g; r *= g;

            // ---- 4. presence ----
            l = _presence[0].Process(l);
            r = _presence[1].Process(r);

            // ---- 5. multiband soft saturation ----
            // Only saturate in proportion to how much we had to boost: loud material (soundboard) stays clean.
            _driveSm += (driveTarget - _driveSm) * 0.0005;
            // crunch stages stand down while the gate is closed, so pauses stay quiet instead of hissing
            float openness = Math.Clamp((_gateGain - _gateDepth) / (1f - _gateDepth), 0f, 1f);
            _gateOpenness = openness;
            _trOpen[i] = openness; _trLvl[i] = _peakEnv;
            float mix = (float)Math.Max(Math.Clamp((_gainDb - 3) / 18.0, 0, 1), satFloor) * openness;
            l = Saturate(0, l, mix);
            r = Saturate(1, r, mix);

            // ---- 5b. loudness maximizer: a second, full-band soft clipper right before the limiter ----
            // Flattens whatever peaks are left so the limiter can run the average level up to the ceiling.
            l = Maximize(l, maxK, maxMix * openness);
            r = Maximize(r, maxK, maxMix * openness);

            // ---- 6. lookahead limiter (+ delay-matched dry path for the bypass crossfade) ----
            _wet += (wetTarget - _wet) * _kWet;
            float dryL = _dryL[_idx], dryR = _dryR[_idx];
            _dryL[_idx] = inL; _dryR[_idx] = inR;

            // gain for the sample leaving the delay line = smoothed minimum over the last N requirements
            float avg = 0;
            for (int k = 0; k < _n; k++) avg += _minW[k];
            avg /= _n;
            float lg = avg < _limGain ? avg : _limGain + (avg - _limGain) * _kLimRel;
            _limGain = lg;

            float outL = _dlyL[_idx] * lg, outR = _dlyR[_idx] * lg;
            _dlyL[_idx] = l; _dlyR[_idx] = r;

            float peakIn = Math.Max(Math.Abs(l), Math.Abs(r));
            float req = peakIn > _limCeil ? _limCeil / peakIn : 1f;
            _req[_idx] = req;
            float mn = 1f;
            for (int k = 0; k < _n; k++) if (_req[k] < mn) mn = _req[k];
            _minW[_idx] = mn;
            _idx = (_idx + 1) % _n;

            outL = Math.Clamp(outL, -_limCeil, _limCeil);
            outR = Math.Clamp(outR, -_limCeil, _limCeil);

            float w = _wet;
            float fl = dryL + (outL - dryL) * w;
            float fr = dryR + (outR - dryR) * w;
            if (enabled)
            {
                fl = Math.Clamp(fl, -_limCeil, _limCeil);   // also covers the brief dry/wet overlap right after switching on
                fr = Math.Clamp(fr, -_limCeil, _limCeil);
            }
            buffer[p] = fl; buffer[p + 1] = fr;

            float a = Math.Max(Math.Abs(fl), Math.Abs(fr));
            if (a > peakOut) peakOut = a;
        }

        GainDb = (float)_gainDb;
        OutputPeak = peakOut;
        return n;
    }

    private float Saturate(int ch, float x, float mix)
    {
        // 3-way split: low | mid | high. The low band also runs through the 2nd crossover so all bands share the same phase.
        float low = _lp1[ch].Process(x);
        float rest = _hp1[ch].Process(x);
        float lowAp = _lp2Low[ch].Process(low) + _hp2Low[ch].Process(low);
        float mid = _lp2Mid[ch].Process(rest);
        float high = _hp2Mid[ch].Process(rest);

        float d = (float)_driveSm;
        return Sat(lowAp, 1 + (d - 1) * (float)_s.LowDriveShare, mix)
             + Sat(mid, 1 + (d - 1) * (float)_s.MidDriveShare, mix)
             + Sat(high, 1 + (d - 1) * (float)_s.HighDriveShare, mix);
    }

    private static float Maximize(float x, float k, float mix)
    {
        if (mix <= 0f) return x;
        return x + (KneeClip(x, k) - x) * mix;
    }

    /// <summary>
    /// Level-aware clipper with UNITY gain for noise-level signals: quiet sounds (noise, word tails) pass untouched,
    /// speech-level signal gets up to <c>q</c>x gain and is squashed toward +/-1. (The old normalised tanh had a small-signal gain of
    /// drive/tanh(drive), up to ~10x, which boosted noise just as much as speech.)
    /// </summary>
    private static float KneeClip(float x, float q)
    {
        // "Crush": gain ramps smoothly from 1x (below NoiseZone) up to q x (above SpeechZone), then tanh soft-clips.
        // Result: speech-level signal is driven into hard clipping (loud), while noise-level signal passes at unity.
        const float noiseZone = 0.02f, speechZone = 0.11f;
        float a = Math.Abs(x);
        float u = (a - noiseZone) / (speechZone - noiseZone);
        float s = u <= 0f ? 0f : u >= 1f ? 1f : u * u * (3f - 2f * u);   // smoothstep
        float y = (float)Math.Tanh(a * (1f + (q - 1f) * s));
        return x < 0 ? -y : y;
    }

    /// <summary>Normalised tanh soft-clip blended with the clean signal (mix 0 = clean, 1 = fully saturated).</summary>
    private static float Sat(float x, float drive, float mix)
    {
        if (drive <= 1.0001f || mix <= 0f) return x;
        return x + (KneeClip(x, drive) - x) * mix;
    }
}
