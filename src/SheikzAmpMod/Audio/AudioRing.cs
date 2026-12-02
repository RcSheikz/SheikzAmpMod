using NAudio.Wave;

namespace SheikzAmpMod.Audio;

/// <summary>
/// Small thread-safe float FIFO between the capture thread and the render thread.
/// Capture and render devices run on different clocks, so the buffer is kept short:
/// if it fills up, the oldest audio is dropped (latency never grows), and if it runs dry
/// the reader gets silence (the render stream never stalls).
/// </summary>
public sealed class AudioRing : ISampleProvider
{
    private readonly float[] _buf;
    private readonly object _lock = new();
    private int _read, _count;

    public WaveFormat WaveFormat { get; }
    public long Overflows { get; private set; }
    public long Underruns { get; private set; }

    public AudioRing(WaveFormat format, int maxMilliseconds)
    {
        WaveFormat = format;
        int samples = format.SampleRate * format.Channels * maxMilliseconds / 1000;
        _buf = new float[Math.Max(samples, format.Channels * 64)];
    }

    public void Write(float[] src, int count)
    {
        lock (_lock)
        {
            if (count > _buf.Length)
            {
                src = src[(count - _buf.Length)..count];
                count = _buf.Length;
            }
            int overflow = _count + count - _buf.Length;
            if (overflow > 0)
            {
                // drop oldest, keeping whole frames so channels stay aligned
                int ch = WaveFormat.Channels;
                overflow = (overflow + ch - 1) / ch * ch;
                _read = (_read + overflow) % _buf.Length;
                _count -= overflow;
                Overflows++;
            }
            int write = (_read + _count) % _buf.Length;
            int first = Math.Min(count, _buf.Length - write);
            Array.Copy(src, 0, _buf, write, first);
            if (count > first) Array.Copy(src, first, _buf, 0, count - first);
            _count += count;
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        lock (_lock)
        {
            // Element loop on purpose: NAudio's SampleToWaveProvider passes a byte[] reinterpreted as float[]
            // (WaveBuffer), and Array.Copy/Array.Clear throw ArrayTypeMismatchException on those.
            int n = Math.Min(count, _count);
            int r = _read;
            for (int i = 0; i < n; i++)
            {
                buffer[offset + i] = _buf[r];
                if (++r == _buf.Length) r = 0;
            }
            _read = r;
            _count -= n;
            if (n < count)
            {
                for (int i = n; i < count; i++) buffer[offset + i] = 0f;
                Underruns++;
            }
        }
        return count; // always full: silence on underrun keeps the output stream alive
    }

    public void Clear()
    {
        lock (_lock) { _read = 0; _count = 0; }
    }
}
