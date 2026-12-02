using System.Runtime.InteropServices;

namespace SheikzAmpMod.Audio.Dsp;

/// <summary>
/// Mono real-time pitch + formant shifter: thin P/Invoke wrapper over Rubber Band's RubberBandLiveShifter
/// (native\rubberband\rbwrap.dll). Rubber Band is GPL v2+ (personal use is fine; see native\rubberband\README.md
/// before distributing the app).
/// </summary>
public sealed class RubberBandLive : IDisposable
{
    private const string Dll = "rbwrap.dll";

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr rbl_create(int sampleRate, int channels, int options);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void rbl_destroy(IntPtr p);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void rbl_reset(IntPtr p);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void rbl_set_pitch(IntPtr p, double scale);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void rbl_set_formant(IntPtr p, double scale);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int rbl_block_size(IntPtr p);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int rbl_start_delay(IntPtr p);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern unsafe void rbl_shift_mono(IntPtr p, float* input, float* output);

    private IntPtr _p;

    public int BlockSize { get; }
    public int StartDelay { get; private set; }

    private const int OptionWindowMedium = 0x00100000;
    // Without this flag Rubber Band's live shifter IGNORES setFormantScale entirely (formants then just follow the pitch = chipmunk).
    private const int OptionFormantPreserved = 0x01000000;

    public RubberBandLive(int sampleRate, bool windowMedium)
    {
        _p = rbl_create(sampleRate, 1, OptionFormantPreserved | (windowMedium ? OptionWindowMedium : 0));
        if (_p == IntPtr.Zero) throw new InvalidOperationException("Could not create the Rubber Band shifter.");
        BlockSize = rbl_block_size(_p);
        StartDelay = rbl_start_delay(_p);
    }

    /// <summary>
    /// Pitch ratio (2.0 = one octave up) and the NET formant ratio (1.0 = vocal tract unchanged, 1.3 = formants 30 % higher).
    /// Rubber Band applies its formant scale on top of the pitch shift (net = scale x pitch), so we pass formant / pitch.
    /// </summary>
    public void SetScales(double pitch, double formant)
    {
        rbl_set_pitch(_p, pitch);
        rbl_set_formant(_p, formant / pitch);
        StartDelay = rbl_start_delay(_p);
    }

    public void Reset() => rbl_reset(_p);

    /// <summary>Processes exactly <see cref="BlockSize"/> frames. Input and output must be different arrays.</summary>
    public unsafe void Shift(float[] input, float[] output)
    {
        if (input.Length < BlockSize || output.Length < BlockSize) throw new ArgumentException("Block too small.");
        fixed (float* i = input) fixed (float* o = output)
            rbl_shift_mono(_p, i, o);
    }

    public void Dispose()
    {
        if (_p != IntPtr.Zero) { rbl_destroy(_p); _p = IntPtr.Zero; }
        GC.SuppressFinalize(this);
    }

    ~RubberBandLive() { if (_p != IntPtr.Zero) rbl_destroy(_p); }
}
