namespace SheikzAmpMod.Audio.Dsp;

/// <summary>
/// Real-time fundamental-frequency tracker (YIN) for speech at 48 kHz. Feed mono blocks with <see cref="Push"/>;
/// <see cref="F0"/> is the latest estimate in Hz (0 = unvoiced / silence). Runs on a 12 kHz decimated copy, ~70-420 Hz.
/// </summary>
public sealed class PitchTracker
{
    private const int Decim = 4;                 // 48 kHz -> 12 kHz
    private const double Fs = 48000.0 / Decim;
    private const int W = 256;                   // integration window (21 ms)
    private const int MinLag = 28;               // 12000 / 28  ~ 430 Hz
    private const int MaxLag = 171;              // 12000 / 171 ~ 70 Hz
    private const int Hist = W + MaxLag + 8;
    private const double Threshold = 0.18;

    private readonly float[] _hist = new float[Hist];
    private readonly float[] _d = new float[MaxLag + 2];
    private readonly Biquad _lp = Biquad.LowPass(48000, 2400);
    private int _phase;
    private double _lastF0;
    private readonly double[] _med = new double[3];

    /// <summary>Latest median-filtered pitch in Hz, or 0 when the sound is unvoiced / too quiet.</summary>
    public double F0 { get; private set; }
    /// <summary>0..1: how periodic the last frame was (1 - YIN aperiodicity).</summary>
    public double Confidence { get; private set; }

    /// <summary>Consume one block of mono input (any length) and update <see cref="F0"/> once at the end.</summary>
    public void Push(float[] block, int count)
    {
        for (int i = 0; i < count; i++)
        {
            float v = _lp.Process(block[i]);
            if (++_phase == Decim)
            {
                _phase = 0;
                Array.Copy(_hist, 1, _hist, 0, Hist - 1);
                _hist[Hist - 1] = v;
            }
        }
        Estimate();
    }

    private void Estimate()
    {
        // level gate: silence / very quiet = unvoiced
        double e = 0;
        for (int i = Hist - W; i < Hist; i++) e += _hist[i] * _hist[i];
        double rms = Math.Sqrt(e / W);
        if (rms < 0.0015) { Set(0, 0); return; }

        int start = Hist - W - MaxLag - 1;
        // difference function
        for (int tau = 1; tau <= MaxLag; tau++)
        {
            double s = 0;
            for (int j = 0; j < W; j++)
            {
                double diff = _hist[start + MaxLag + 1 + j] - _hist[start + MaxLag + 1 + j - tau];
                s += diff * diff;
            }
            _d[tau] = (float)s;
        }
        // cumulative mean normalised difference
        double running = 0; var cmnd = new double[MaxLag + 2]; cmnd[0] = 1;
        for (int tau = 1; tau <= MaxLag; tau++) { running += _d[tau]; cmnd[tau] = running > 0 ? _d[tau] * tau / running : 1; }

        int best = -1;
        for (int tau = MinLag; tau < MaxLag; tau++)
        {
            if (cmnd[tau] < Threshold)
            {
                while (tau + 1 < MaxLag && cmnd[tau + 1] < cmnd[tau]) tau++;
                best = tau; break;
            }
        }
        if (best < 0) { Set(0, 0); return; }

        // parabolic interpolation around the minimum
        double a = cmnd[best - 1], b = cmnd[best], c = cmnd[best + 1];
        double denom = a - 2 * b + c;
        double shift = Math.Abs(denom) > 1e-9 ? 0.5 * (a - c) / denom : 0;
        double f0 = Fs / (best + shift);
        Set(f0, 1 - b);
    }

    private void Set(double f0, double conf)
    {
        Confidence = conf;
        // 3-point median across frames removes single-frame octave glitches; unvoiced passes through immediately
        if (f0 <= 0) { F0 = 0; _med[0] = _med[1] = _med[2] = 0; _lastF0 = 0; return; }
        if (_med[0] <= 0) { _med[0] = _med[1] = _med[2] = f0; }
        else { _med[0] = _med[1]; _med[1] = _med[2]; _med[2] = f0; }
        var s = new[] { _med[0], _med[1], _med[2] }; Array.Sort(s);
        F0 = s[1];
        _lastF0 = F0;
    }
}
