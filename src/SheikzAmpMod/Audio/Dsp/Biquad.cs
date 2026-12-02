namespace SheikzAmpMod.Audio.Dsp;

/// <summary>Second-order IIR section (transposed direct form II, double precision).</summary>
public sealed class Biquad
{
    private double _b0 = 1, _b1, _b2, _a1, _a2, _z1, _z2;

    public void Set(double b0, double b1, double b2, double a0, double a1, double a2)
    {
        _b0 = b0 / a0; _b1 = b1 / a0; _b2 = b2 / a0; _a1 = a1 / a0; _a2 = a2 / a0;
    }

    public void CopyCoefficientsFrom(Biquad other)
    {
        _b0 = other._b0; _b1 = other._b1; _b2 = other._b2; _a1 = other._a1; _a2 = other._a2;
    }

    public float Process(float x)
    {
        double y = _b0 * x + _z1;
        _z1 = _b1 * x - _a1 * y + _z2;
        _z2 = _b2 * x - _a2 * y;
        return (float)y;
    }

    public void Reset() { _z1 = _z2 = 0; }

    // ---- RBJ cookbook designs ----

    public static Biquad HighPass(double fs, double f, double q = 0.70710678)
    {
        var (cos, alpha) = Trig(fs, f, q);
        var b = new Biquad();
        b.Set((1 + cos) / 2, -(1 + cos), (1 + cos) / 2, 1 + alpha, -2 * cos, 1 - alpha);
        return b;
    }

    public static Biquad LowPass(double fs, double f, double q = 0.70710678)
    {
        var (cos, alpha) = Trig(fs, f, q);
        var b = new Biquad();
        b.Set((1 - cos) / 2, 1 - cos, (1 - cos) / 2, 1 + alpha, -2 * cos, 1 - alpha);
        return b;
    }

    public static Biquad Peaking(double fs, double f, double q, double gainDb)
    {
        var b = new Biquad();
        b.SetPeaking(fs, f, q, gainDb);
        return b;
    }

    public void SetPeaking(double fs, double f, double q, double gainDb)
    {
        var (cos, alpha) = Trig(fs, f, q);
        double A = Math.Pow(10, gainDb / 40);
        Set(1 + alpha * A, -2 * cos, 1 - alpha * A, 1 + alpha / A, -2 * cos, 1 - alpha / A);
    }

    private static (double cos, double alpha) Trig(double fs, double f, double q)
    {
        double w0 = 2 * Math.PI * f / fs;
        return (Math.Cos(w0), Math.Sin(w0) / (2 * q));
    }
}

/// <summary>Linkwitz-Riley 4th order (two cascaded Butterworth sections). LP + HP of the same frequency sum flat.</summary>
public sealed class Lr4
{
    private readonly Biquad _a, _b;

    public Lr4(bool highPass, double fs, double f)
    {
        _a = highPass ? Biquad.HighPass(fs, f) : Biquad.LowPass(fs, f);
        _b = highPass ? Biquad.HighPass(fs, f) : Biquad.LowPass(fs, f);
    }

    public float Process(float x) => _b.Process(_a.Process(x));
}
