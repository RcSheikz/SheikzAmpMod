using NAudio.Wave;

namespace SheikzAmpMod.Audio.Dsp;

/// <summary>Tunable constants of the echo effect (everything the intensity slider does not control).</summary>
public sealed class EchoSettings
{
    public double DelayMs = 280;            // ping-pong repeat time
    public double SlapMs1 = 90, SlapMs2 = 170;   // two quick early reflections for density
    public double FeedbackMin = 0.35, FeedbackMax = 0.68;   // repeat feedback at slider 0 / 100 %
    public double MixMin = 0.45, MixMax = 0.95;              // echo level relative to the dry voice
    public double WashMin = 0.10, WashMax = 0.45;            // long reverb wash level ("heard everywhere")
    public double WashRoom = 0.95, WashDamp = 0.25;
    public double DuckAmount = 0.9;         // echo is lowered by up to this much while the dry voice is at full level (keeps the voice within ~0.4 dB)
    public double FeedbackLowpassHz = 4500, FeedbackHighpassHz = 180;
    public double ScaleMax = 4.0;           // the ECHO slider: 1.0 = the preset above (exactly as before), up to this
    public double FeedbackCeiling = 0.86;   // repeat feedback never goes above this at full scale, so the tail stays finite
}

/// <summary>
/// Echo mode: a loud stereo ping-pong echo with two early slaps and a long reverb wash, added AFTER the amplifier.
/// Meant to fill the space and be hard to ignore. The dry voice is never turned down (the echo is ducked a little while
/// the voice is at full level instead), and the sum is soft-clipped so it cannot go over full scale.
/// Expects 48 kHz stereo. <see cref="Amount"/> (0..1) sets repeat feedback and level.
/// When <see cref="Enabled"/> is false the input stops feeding the echo and the tail fades out quickly.
/// </summary>
public sealed class EchoProcessor : ISampleProvider
{
    private const int Fs = 48000;
    private readonly ISampleProvider _source;
    private readonly EchoSettings _s;
    public WaveFormat WaveFormat => _source.WaveFormat;

    public volatile bool Enabled;
    private volatile float _amount = 0.5f;
    public float Amount { get => _amount; set => _amount = Math.Clamp(value, 0f, 1f); }
    private volatile float _scale = 1f;
    /// <summary>Echo strength multiplier, 1 (the preset, unchanged) .. ScaleMax. Scales the echo and wash level, pushes the feedback toward its ceiling and ducks harder so the voice itself is not lowered.</summary>
    public float Scale { get => _scale; set => _scale = Math.Clamp(value, 1f, (float)_s.ScaleMax); }

    private readonly float[] _dl, _dr;              // main ping-pong delay lines
    private readonly float[] _slapL, _slapR;        // short taps
    private int _iMain, _iSlap;
    private readonly int _nMain, _nSlap1, _nSlap2;
    private readonly Biquad _lpL, _lpR, _hpL, _hpR;
    private Reverb _wash = new();
    private bool _dirty;
    private float _feed;                            // input feed gain (ramps when toggled)
    private float _outGain;                         // echo output gain (fades after switching off)
    private float _duckEnv;
    private readonly float _kFeed = 1f / (0.025f * Fs);
    private readonly float _kOutUp = 1f / (0.025f * Fs), _kOutDown = 1f / (0.35f * Fs);
    private readonly float _kDuckRel = (float)Math.Exp(-1.0 / (0.12 * Fs));

    public EchoProcessor(ISampleProvider source, EchoSettings? settings = null)
    {
        if (source.WaveFormat.Channels != 2 || source.WaveFormat.SampleRate != Fs)
            throw new ArgumentException("EchoProcessor needs 48 kHz stereo input.");
        _source = source;
        _s = settings ?? new EchoSettings();
        _nMain = (int)(_s.DelayMs * 0.001 * Fs);
        _nSlap1 = (int)(_s.SlapMs1 * 0.001 * Fs);
        _nSlap2 = (int)(_s.SlapMs2 * 0.001 * Fs);
        _dl = new float[_nMain]; _dr = new float[_nMain];
        _slapL = new float[_nSlap2 + 1]; _slapR = new float[_nSlap2 + 1];
        _lpL = Biquad.LowPass(Fs, _s.FeedbackLowpassHz); _lpR = Biquad.LowPass(Fs, _s.FeedbackLowpassHz);
        _hpL = Biquad.HighPass(Fs, _s.FeedbackHighpassHz); _hpR = Biquad.HighPass(Fs, _s.FeedbackHighpassHz);
        _wash.Configure(_s.WashRoom, _s.WashDamp);
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int n = _source.Read(buffer, offset, count);
        int frames = n / 2;
        float a = _amount;
        float feedback = (float)(_s.FeedbackMin + (_s.FeedbackMax - _s.FeedbackMin) * a);
        float mix = (float)(_s.MixMin + (_s.MixMax - _s.MixMin) * a);
        float wash = (float)(_s.WashMin + (_s.WashMax - _s.WashMin) * a);
        float sc = _scale;
        if (sc > 1f)
        {
            float u = (sc - 1f) / (float)(_s.ScaleMax - 1.0);
            feedback = Math.Max(feedback, feedback + ((float)_s.FeedbackCeiling - feedback) * u);
            mix *= sc; wash *= sc;
        }
        bool on = Enabled;
        float duckAmt = sc > 1f ? 1f - (1f - (float)_s.DuckAmount) / sc : (float)_s.DuckAmount;   // louder echo is ducked harder: what stays under the voice is the same as at 1x

        for (int i = 0; i < frames; i++)
        {
            int p = offset + 2 * i;
            float dryL = buffer[p], dryR = buffer[p + 1];
            if (float.IsNaN(dryL) || float.IsInfinity(dryL)) dryL = 0;
            if (float.IsNaN(dryR) || float.IsInfinity(dryR)) dryR = 0;

            _feed += on ? _kFeed : -_kFeed; if (_feed < 0) _feed = 0; else if (_feed > 1) _feed = 1;
            _outGain += on ? _kOutUp : -_kOutDown; if (_outGain < 0) _outGain = 0; else if (_outGain > 1) _outGain = 1;
            if (_outGain <= 0f && _feed <= 0f)
            {
                // fully off: keep the buffers quiet and leave the signal untouched (bit-exact passthrough)
                if (_dirty) { Array.Clear(_dl); Array.Clear(_dr); Array.Clear(_slapL); Array.Clear(_slapR); _iMain = 0; _iSlap = 0; _wash = new Reverb(); _wash.Configure(_s.WashRoom, _s.WashDamp); _lpL.Reset(); _lpR.Reset(); _hpL.Reset(); _hpR.Reset(); _dirty = false; }
                buffer[p] = dryL; buffer[p + 1] = dryR;
                continue;
            }

            _dirty = true;
            float inL = dryL * _feed, inR = dryR * _feed;

            // early slaps (taps of the input)
            int s1 = (_iSlap - _nSlap1 + _slapL.Length) % _slapL.Length;
            int s2 = (_iSlap - _nSlap2 + _slapL.Length) % _slapL.Length;
            float slapL = 0.55f * _slapR[s1] + 0.35f * _slapL[s2];   // cross-fed for width
            float slapR = 0.55f * _slapL[s1] + 0.35f * _slapR[s2];
            _slapL[_iSlap] = inL; _slapR[_iSlap] = inR;
            _iSlap = (_iSlap + 1) % _slapL.Length;

            // ping-pong: each side's repeat feeds the other side
            float oL = _dl[_iMain], oR = _dr[_iMain];
            float fbL = _lpL.Process(_hpL.Process(oR)) * feedback;   // right repeat comes back on the left
            float fbR = _lpR.Process(_hpR.Process(oL)) * feedback;
            _dl[_iMain] = Soft(inL + fbL);
            _dr[_iMain] = Soft(inR + fbR);
            _iMain = (_iMain + 1) % _nMain;

            float echoL = oL + slapL, echoR = oR + slapR;

            // long wash ("heard everywhere"): reverb of the echo bus
            _wash.Process(0.5f * (echoL + echoR) + 0.5f * (inL + inR) * 0.5f, out float wl, out float wr);

            // duck the echo a little while the dry voice is hot, so the voice itself never gets quieter
            float peak = Math.Max(Math.Abs(dryL), Math.Abs(dryR));
            _duckEnv = peak > _duckEnv ? peak : _duckEnv * _kDuckRel;
            float duck = 1f - duckAmt * Math.Min(1f, _duckEnv / 0.6f);

            float outL = dryL + (echoL * mix + wl * wash) * duck * _outGain;
            float outR = dryR + (echoR * mix + wr * wash) * duck * _outGain;
            buffer[p] = Clip(outL); buffer[p + 1] = Clip(outR);
        }
        return n;
    }

    /// <summary>Gentle clipper inside the feedback loop so the repeats can never run away.</summary>
    private static float Soft(float x)
    {
        float a = Math.Abs(x);
        if (a < 0.9f) return x;
        float y = 0.9f + 0.1f * (float)Math.Tanh((a - 0.9f) / 0.1f);
        return x < 0 ? -y : y;
    }

    /// <summary>Output safety: soft clip above 0.95 (so the dry voice at the amplifier ceiling is untouched to within 0.1 dB), hard ceiling at -0.1 dBFS.</summary>
    private static float Clip(float x)
    {
        float a = Math.Abs(x);
        if (a > 0.95f) a = 0.95f + 0.05f * (float)Math.Tanh((a - 0.95f) / 0.05f);
        if (a > 0.9886f) a = 0.9886f;
        return x < 0 ? -a : a;
    }
}
