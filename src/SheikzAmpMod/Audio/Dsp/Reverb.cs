namespace SheikzAmpMod.Audio.Dsp;

/// <summary>Small Freeverb-style room reverb (8 combs + 4 all-passes per side). Mono in, stereo wet out, 48 kHz.</summary>
public sealed class Reverb
{
    private static readonly int[] CombTunings = { 1116, 1188, 1277, 1356, 1422, 1491, 1557, 1617 };
    private static readonly int[] AllpassTunings = { 556, 441, 341, 225 };
    private const int StereoSpread = 23;
    private const double RateScale = 48000.0 / 44100.0;

    private sealed class Comb
    {
        private readonly float[] _buf; private int _i; private float _store;
        public Comb(int size) { _buf = new float[size]; }
        public float Process(float x, float feedback, float damp)
        {
            float o = _buf[_i];
            _store = o * (1 - damp) + _store * damp;
            _buf[_i] = x + _store * feedback;
            if (++_i == _buf.Length) _i = 0;
            return o;
        }
    }
    private sealed class Allpass
    {
        private readonly float[] _buf; private int _i;
        public Allpass(int size) { _buf = new float[size]; }
        public float Process(float x)
        {
            float b = _buf[_i];
            float o = -x + b;
            _buf[_i] = x + b * 0.5f;
            if (++_i == _buf.Length) _i = 0;
            return o;
        }
    }

    private readonly Comb[] _combL = new Comb[8], _combR = new Comb[8];
    private readonly Allpass[] _apL = new Allpass[4], _apR = new Allpass[4];
    private float _feedback = 0.84f, _damp = 0.4f;

    public Reverb()
    {
        for (int i = 0; i < 8; i++)
        {
            _combL[i] = new Comb((int)(CombTunings[i] * RateScale));
            _combR[i] = new Comb((int)((CombTunings[i] + StereoSpread) * RateScale));
        }
        for (int i = 0; i < 4; i++)
        {
            _apL[i] = new Allpass((int)(AllpassTunings[i] * RateScale));
            _apR[i] = new Allpass((int)((AllpassTunings[i] + StereoSpread) * RateScale));
        }
    }

    /// <summary>room 0..1 (tail length), damp 0..1 (high-frequency absorption).</summary>
    public void Configure(double room, double damp)
    {
        _feedback = (float)(0.7 + 0.28 * Math.Clamp(room, 0, 1));
        _damp = (float)Math.Clamp(damp, 0, 0.95);
    }

    public void Process(float x, out float wetL, out float wetR)
    {
        float input = x * 0.03f;
        float l = 0, r = 0;
        for (int i = 0; i < 8; i++) { l += _combL[i].Process(input, _feedback, _damp); r += _combR[i].Process(input, _feedback, _damp); }
        for (int i = 0; i < 4; i++) { l = _apL[i].Process(l); r = _apR[i].Process(r); }
        wetL = l * WetScale; wetR = r * WetScale;
    }

    /// <summary>Makes wet level roughly equal to the dry level for the same input (calibrated offline).</summary>
    private const float WetScale = 1.0f;
}
