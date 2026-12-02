using NAudio.Dsp;
using NAudio.Wave;

namespace SheikzAmpMod.Audio.Dsp;

/// <summary>
/// Steady-noise cleaner (hiss, fan, tape/static in soundboard clips) for 48 kHz stereo.
/// Short-time spectral Wiener filter (512-point frames, 75 % overlap, decision-directed a-priori SNR) with a
/// minimum-statistics noise-floor tracker. Safety design so it cannot gut a voice or a soundboard clip:
/// <list type="bullet">
/// <item>attenuation is capped (6..24 dB by <see cref="Amount"/>); bins that are clearly signal pass at ~unity;</item>
/// <item>the noise floor is smoothed across frequency (min-filtered over +/-6 bins), so narrow tonal peaks
/// (sustained notes, horns) are never mistaken for noise - only broadband steady noise is removed;</item>
/// <item>when <see cref="Enabled"/> is false audio passes through with NO delay; the analysis keeps running so the
/// noise estimate is already warm when it is switched on (crossfade ~25 ms).</item>
/// </list>
/// Adds 512 samples (10.7 ms) of delay to the processed signal.
/// </summary>
public sealed class NoiseCleaner : ISampleProvider
{
    private const int N = 512, H = 128, M = 9, Bins = N / 2 + 1;
    private const int SubFrames = 64, SubCount = 8;      // noise floor memory: 8 x 64 frames x 2.7 ms = ~1.4 s
    private const float Fs = 48000f;

    private readonly ISampleProvider _source;
    public WaveFormat WaveFormat => _source.WaveFormat;

    public volatile bool Enabled;
    private volatile float _amount = 0.5f;
    /// <summary>0..1 strength: maximum attenuation 6..24 dB and how conservative the noise estimate is.</summary>
    public float Amount { get => _amount; set => _amount = Math.Clamp(value, 0f, 1f); }

    /// <summary>
    /// Estimated steady-noise level (linear RMS, full scale = 1) AS IT LEAVES THIS STAGE: already reduced by the cleaner when
    /// it is enabled. The amplifier uses it to place its gate / leveling floor above the noise instead of boosting it.
    /// </summary>
    public volatile float NoiseRmsOut;
    private const float NoiseCalib = 5.7f;   // empirical: min-statistics reads ~7.6 dB low on white noise at every level

    private static readonly float[] Win = MakeWindow();
    private readonly Chan[] _ch;
    private float _w;                       // wet weight (crossfade)
    private readonly float _wStep = 1f / (0.025f * Fs);
    private bool _started;

    public NoiseCleaner(ISampleProvider source)
    {
        if (source.WaveFormat.Channels != 2 || source.WaveFormat.SampleRate != 48000)
            throw new ArgumentException("NoiseCleaner needs 48 kHz stereo input.");
        _source = source;
        _ch = new[] { new Chan(), new Chan() };
    }

    private static float[] MakeWindow()
    {
        var w = new float[N];
        for (int i = 0; i < N; i++) w[i] = (float)Math.Sqrt(0.5 * (1 - Math.Cos(2 * Math.PI * i / N))); // sqrt-Hann (periodic)
        return w;
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int n = _source.Read(buffer, offset, count);
        int frames = n / 2;
        float s = _amount;
        float maxAttenDb = 6f + 18f * s;
        float gMin = (float)Math.Pow(10, -maxAttenDb / 20);
        float biasFactor = 1.4f + 1.2f * s;

        bool enabled = Enabled;
        if (!_started) { _w = enabled ? 1f : 0f; _started = true; }

        for (int i = 0; i < frames; i++)
        {
            int p = offset + 2 * i;
            float dl = buffer[p], dr = buffer[p + 1];
            float wl = _ch[0].Push(dl, gMin, biasFactor);
            float wr = _ch[1].Push(dr, gMin, biasFactor);

            _w += enabled ? _wStep : -_wStep;
            if (_w < 0f) _w = 0f; else if (_w > 1f) _w = 1f;
            if (_w <= 0f) continue;                      // fully off: leave the dry sample untouched (bit-exact, no delay)
            double a = _w * Math.PI * 0.5;
            float gDry = (float)Math.Cos(a), gWet = (float)Math.Sin(a);
            buffer[p] = dl * gDry + wl * gWet;
            buffer[p + 1] = dr * gDry + wr * gWet;
        }

        // noise level for downstream stages: white-noise equivalent RMS (E|X|^2 = sigma^2 / (2N) for our window/scaling)
        double meanNoise = 0.5 * (_ch[0].MeanNoise + _ch[1].MeanNoise) / biasFactor;
        double sigma = Math.Sqrt(2.0 * N * meanNoise * NoiseCalib);
        // measured: white noise is actually reduced by about 60 % of the maximum attenuation (in dB)
        NoiseRmsOut = (float)(enabled ? sigma * Math.Pow(gMin, 0.6) : sigma);
        return n;
    }

    /// <summary>One audio channel: framing, noise tracking, gain computation, overlap-add.</summary>
    private sealed class Chan
    {
        private readonly float[] _frame = new float[N];     // last N input samples
        private readonly float[] _hop = new float[H];
        private int _hopCount;
        private readonly float[] _ola = new float[N];
        private readonly float[] _outq = new float[H * 8];  // output FIFO
        private int _qr, _qw, _qc;
        private readonly Complex[] _buf = new Complex[N];

        private readonly float[] _ps = new float[Bins];      // smoothed power
        private readonly float[][] _minRing = new float[SubCount][];
        private readonly float[] _minCur = new float[Bins];
        private int _subIdx, _subFrame, _framesSeen;
        private readonly float[] _noise = new float[Bins];
        private readonly float[] _noiseF = new float[Bins];
        private readonly float[] _gain = new float[Bins];
        private readonly float[] _gainPrev = new float[Bins];
        private readonly float[] _gammaPrev = new float[Bins];
        private readonly float[] _pow = new float[Bins];
        public float MeanNoise;   // mean of the (min-filtered) noise-floor power estimate over bins

        public Chan()
        {
            for (int i = 0; i < SubCount; i++) { _minRing[i] = new float[Bins]; Array.Fill(_minRing[i], float.MaxValue); }
            Array.Fill(_minCur, float.MaxValue);
            Array.Fill(_gainPrev, 1f);
            // prime the output FIFO with H zeros (this is the extra hop of latency: total delay = N samples)
            _qw = H; _qc = H;
        }

        public float Push(float x, float gMin, float biasFactor)
        {
            _hop[_hopCount++] = x;
            if (_hopCount == H)
            {
                _hopCount = 0;
                Array.Copy(_frame, H, _frame, 0, N - H);
                Array.Copy(_hop, 0, _frame, N - H, H);
                ProcessFrame(gMin, biasFactor);
            }
            float y = 0f;
            if (_qc > 0) { y = _outq[_qr]; _qr = (_qr + 1) % _outq.Length; _qc--; }
            return y;
        }

        private void ProcessFrame(float gMin, float biasFactor)
        {
            for (int i = 0; i < N; i++) { _buf[i].X = _frame[i] * Win[i]; _buf[i].Y = 0f; }
            FastFourierTransform.FFT(true, M, _buf);

            // ---- power spectrum + noise floor tracking (minimum statistics) ----
            bool first = _framesSeen == 0;
            for (int k = 0; k < Bins; k++)
            {
                float pw = _buf[k].X * _buf[k].X + _buf[k].Y * _buf[k].Y;
                _pow[k] = pw;
                _ps[k] = first ? pw : 0.8f * _ps[k] + 0.2f * pw;
                if (_ps[k] < _minCur[k]) _minCur[k] = _ps[k];
            }
            _framesSeen++;
            if (++_subFrame >= SubFrames)
            {
                _subFrame = 0;
                Array.Copy(_minCur, _minRing[_subIdx], Bins);
                _subIdx = (_subIdx + 1) % SubCount;
                for (int k = 0; k < Bins; k++) _minCur[k] = _ps[k];
            }
            for (int k = 0; k < Bins; k++)
            {
                float m = _minCur[k];
                for (int r = 0; r < SubCount; r++) if (_minRing[r][k] < m) m = _minRing[r][k];
                _noise[k] = m * biasFactor + 1e-12f;
            }
            // frequency min-filter (+/-6 bins) then smoothing: narrow tonal peaks are NOT noise
            for (int k = 0; k < Bins; k++)
            {
                int a = Math.Max(0, k - 6), b = Math.Min(Bins - 1, k + 6);
                float m = _noise[a];
                for (int j = a + 1; j <= b; j++) if (_noise[j] < m) m = _noise[j];
                _noiseF[k] = m;
            }

            { double sum = 0; for (int k = 0; k < Bins; k++) sum += _noiseF[k]; MeanNoise = (float)(sum / Bins); }

            // ---- decision-directed Wiener gain ----
            for (int k = 0; k < Bins; k++)
            {
                float nz = _noiseF[k];
                float gamma = _pow[k] / nz;
                float xi = 0.96f * _gainPrev[k] * _gainPrev[k] * _gammaPrev[k] + 0.04f * Math.Max(gamma - 1f, 0f);
                float g = xi / (1f + xi);
                if (g < gMin) g = gMin;
                _gain[k] = g;
                _gammaPrev[k] = gamma;
            }
            // smooth over frequency (3 taps) to avoid "musical noise"
            for (int k = 0; k < Bins; k++)
            {
                float l = _gain[Math.Max(0, k - 1)], r = _gain[Math.Min(Bins - 1, k + 1)];
                _gainPrev[k] = 0.25f * l + 0.5f * _gain[k] + 0.25f * r;
            }
            // _gainPrev now holds the smoothed gain used for this frame AND as "previous" for the next

            for (int k = 0; k < Bins; k++)
            {
                float g = _gainPrev[k];
                _buf[k].X *= g; _buf[k].Y *= g;
                if (k > 0 && k < N / 2) { _buf[N - k].X *= g; _buf[N - k].Y *= g; }
            }
            FastFourierTransform.FFT(false, M, _buf);

            // ---- overlap-add (sqrt-Hann x sqrt-Hann at 75 % overlap sums to 2) ----
            for (int i = 0; i < N; i++) _ola[i] += _buf[i].X * Win[i] * 0.5f;
            for (int i = 0; i < H; i++) { _outq[_qw] = _ola[i]; _qw = (_qw + 1) % _outq.Length; _qc++; }
            Array.Copy(_ola, H, _ola, 0, N - H);
            Array.Clear(_ola, N - H, H);
        }
    }
}
