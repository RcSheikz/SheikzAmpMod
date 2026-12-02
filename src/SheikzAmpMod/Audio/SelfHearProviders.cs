using NAudio.Wave;

namespace SheikzAmpMod.Audio;

/// <summary>
/// Passes audio through untouched while copying every block into <see cref="Ring"/> (when enabled).
/// Placed as the very last stage, so the copy is exactly the signal that goes into the cable.
/// </summary>
public sealed class TapSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private float[] _scratch = new float[4096];

    public AudioRing Ring { get; }
    public volatile bool Enabled;
    public WaveFormat WaveFormat => _source.WaveFormat;

    public TapSampleProvider(ISampleProvider source)
    {
        _source = source;
        Ring = new AudioRing(source.WaveFormat, 80);
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int n = _source.Read(buffer, offset, count);
        if (Enabled && n > 0)
        {
            if (_scratch.Length < n) _scratch = new float[n];
            // Element loop on purpose (buffer may be a byte[] reinterpreted as float[]).
            for (int i = 0; i < n; i++) _scratch[i] = buffer[offset + i];
            Ring.Write(_scratch, n);
        }
        return n;
    }
}

/// <summary>Linear gain stage (used for the self-hear volume cap).</summary>
public sealed class GainSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private volatile float _gain = 1f;

    public WaveFormat WaveFormat => _source.WaveFormat;

    public GainSampleProvider(ISampleProvider source) => _source = source;

    public void SetDb(float db) => _gain = (float)Math.Pow(10.0, db / 20.0);

    public int Read(float[] buffer, int offset, int count)
    {
        int n = _source.Read(buffer, offset, count);
        float g = _gain;
        for (int i = 0; i < n; i++) buffer[offset + i] *= g;
        return n;
    }
}
