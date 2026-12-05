namespace SheikzAmpMod.Audio.Loops;

/// <summary>A loop-ready clip the audio thread plays straight through (stereo interleaved 16-bit, 48 kHz).</summary>
public sealed class PlayBuffer
{
    public short[] Data = Array.Empty<short>();
    public int Frames;
}

/// <summary>
/// Turns a recording into a seamless loop and (optionally) plays it faster WITHOUT changing the voice pitch (no chipmunk):
/// the clip is resampled to the new speed (pitch rises with it), then the pitch is moved back with the same Rubber Band
/// shifter Girl Voice uses (formants held at their original place), and the loudness is matched to the original.
/// </summary>
public static class ClipRenderer
{
    public const int SampleRate = 48000;
    /// <summary>Speed can only be increased: 1.00x (normal) up to MaxSpeed.</summary>
    public const double MinSpeed = 1.00, MaxSpeed = 1.50;

    /// <summary>Returns a stereo clip of about frames/speed length with the original pitch. Speed 1.0 returns a copy.</summary>
    public static short[] ChangeSpeed(short[] src, int frames, double speed, CancellationToken ct = default)
    {
        speed = Math.Clamp(speed, MinSpeed, MaxSpeed);
        if (Math.Abs(speed - 1.0) < 0.005) { var copy = new short[frames * 2]; Array.Copy(src, copy, frames * 2); return copy; }

        int m = (int)(frames / speed);
        var result = new float[2][];
        Parallel.For(0, 2, new ParallelOptions { CancellationToken = ct }, ch =>
        {
            // 1) resample: reading faster than real time (also raises the pitch by `speed`)
            var res = new float[m];
            for (int k = 0; k < m; k++) res[k] = Cubic(src, frames, ch, k * speed);

            // 2) move the pitch back by 1/speed; formants stay where the original voice had them (net formant ratio 1.0)
            using var rb = new Dsp.RubberBandLive(SampleRate, false);
            rb.SetScales(1.0 / speed, 1.0);
            int d = rb.StartDelay, b = rb.BlockSize;
            var inB = new float[b]; var outB = new float[b];
            var outAll = new float[m];
            long fed = 0, produced = 0;
            while (produced < d + m)
            {
                ct.ThrowIfCancellationRequested();
                for (int j = 0; j < b; j++) { long idx = fed + j; inB[j] = idx < m ? res[idx] : 0f; }
                rb.Shift(inB, outB);
                for (int j = 0; j < b; j++) { long idx = produced + j - d; if (idx >= 0 && idx < m) outAll[idx] = outB[j]; }
                fed += b; produced += b;
            }
            result[ch] = outAll;
        });

        // keep the loudness of the original (the pitch shifter can change the level a little): match the RMS, within -6 / +12 dB
        double eIn = 0, eOut = 0;
        for (int i = 0; i < frames; i++) { double a = src[2 * i] / 32768.0, b = src[2 * i + 1] / 32768.0; eIn += a * a + b * b; }
        for (int i = 0; i < m; i++) { double a = result[0][i], b = result[1][i]; eOut += a * a + b * b; }
        double gain = eOut > 1e-12 && eIn > 1e-12 ? Math.Sqrt((eIn / frames) / (eOut / m)) : 1.0;
        gain = Math.Clamp(gain, 0.5, 4.0);

        var outShort = new short[m * 2];
        for (int i = 0; i < m; i++)
        {
            outShort[2 * i] = ToShort((float)(result[0][i] * gain));
            outShort[2 * i + 1] = ToShort((float)(result[1][i] * gain));
        }
        return outShort;
    }

    /// <summary>Makes the clip loop without a click: the tail past the loop point is cross-faded into the head.</summary>
    public static PlayBuffer BakeLoop(short[] src, int frames)
    {
        int f = Math.Min(720, frames / 4);          // 15 ms cross-fade
        if (frames < 4800 || f < 16)                 // very short clips: plain loop
        {
            var plain = new short[frames * 2]; Array.Copy(src, plain, frames * 2);
            return new PlayBuffer { Data = plain, Frames = frames };
        }
        int loopLen = frames - f;
        var data = new short[loopLen * 2];
        Array.Copy(src, data, loopLen * 2);
        for (int i = 0; i < f; i++)
        {
            float w = i / (float)f;                  // head fades in while the overhanging tail fades out
            for (int c = 0; c < 2; c++)
                data[2 * i + c] = ToShort((src[2 * i + c] * w + src[2 * (loopLen + i) + c] * (1f - w)) * (1f / 32768f));   // normalise: ToShort expects -1..1
        }
        return new PlayBuffer { Data = data, Frames = loopLen };
    }

    public static short ToShort(float v)
    {
        v *= 32767f;
        return v > 32767f ? (short)32767 : v < -32768f ? (short)-32768 : (short)v;
    }

    private static float Cubic(short[] x, int frames, int ch, double pos)
    {
        int i = (int)pos; float t = (float)(pos - i);
        float y0 = At(x, frames, ch, i - 1), y1 = At(x, frames, ch, i), y2 = At(x, frames, ch, i + 1), y3 = At(x, frames, ch, i + 2);
        return y1 + 0.5f * t * (y2 - y0 + t * (2f * y0 - 5f * y1 + 4f * y2 - y3 + t * (3f * (y1 - y2) + y3 - y0)));
    }

    private static float At(short[] x, int frames, int ch, int i)
    {
        if (i < 0) i = 0; else if (i >= frames) i = frames - 1;
        return x[2 * i + ch] * (1f / 32768f);
    }
}
