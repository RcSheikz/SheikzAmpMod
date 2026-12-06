using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using SheikzAmpMod.Audio;

namespace SheikzAmpMod;

public partial class MainWindow : Window
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    public MainWindow()
    {
        InitializeComponent();
        BuildWaveBars();
        LoadDevices();
        ApplySettings(); // before the change handlers below are attached, so restoring values doesn't fire them

        // Self-hear: toggle / device / volume all apply live (and are remembered by the engine before Start).
        SelfHearSwitch.Checked += (_, _) => PushSelfHear();
        SelfHearSwitch.Unchecked += (_, _) => PushSelfHear();
        OutputCombo.SelectionChanged += (_, _) => PushSelfHear();
        HearVolSlider.ValueChanged += (_, _) => _engine.SetSelfHearGainDb((float)HearVolSlider.Value);
        _engine.SetSelfHearGainDb((float)HearVolSlider.Value);
        PushSelfHear();
        _engine.SelfHearFailed += msg => Dispatcher.BeginInvoke(() =>
        {
            SelfHearSwitch.IsChecked = false; // fires PushSelfHear -> stays off
            ShowError("Self-hear: " + msg);
        });

        // Noise cleaner: runs first in the chain (before Girl Voice and the Amplifier).
        NoiseSwitch.Checked += (_, _) => PushNoiseCleaner();
        NoiseSwitch.Unchecked += (_, _) => PushNoiseCleaner();
        NoiseSlider.ValueChanged += (_, _) => PushNoiseCleaner();
        PushNoiseCleaner();

        // Girl Voice: independent toggle + intensity slider, live. (Audio is Girl Voice first, then Amplifier.)
        GirlSwitch.Checked += (_, _) => PushGirlVoice();
        GirlSwitch.Unchecked += (_, _) => PushGirlVoice();
        GirlSlider.ValueChanged += (_, _) => PushGirlVoice();
        SingerSwitch.Checked += (_, _) => _engine.SetGirlSinger(true);
        SingerSwitch.Unchecked += (_, _) => _engine.SetGirlSinger(false);
        _engine.SetGirlSinger(SingerSwitch.IsChecked == true);
        PushGirlVoice();
        _engine.GirlVoiceFailed += msg => Dispatcher.BeginInvoke(() =>
        {
            GirlSwitch.IsChecked = false;
            ShowError(msg);
        });

        // Amplifier: independent toggle + intensity slider, live.
        EchoSwitch.Checked += (_, _) => PushAmplifier();
        EchoSwitch.Unchecked += (_, _) => PushAmplifier();
        // Destroy: main toggle + independent HARSH / BASS layer switches + slider. Only the slider and NO GAPS are remembered; the switches always start off.
        DestroySwitch.Checked += (_, _) => PushDestroy();
        DestroySwitch.Unchecked += (_, _) => PushDestroy();
        DestroyHarshSwitch.Checked += (_, _) => PushDestroy();
        DestroyHarshSwitch.Unchecked += (_, _) => PushDestroy();
        DestroyBassSwitch.Checked += (_, _) => PushDestroy();
        DestroyBassSwitch.Unchecked += (_, _) => PushDestroy();
        Destroy1xRadio.Checked += (_, _) => PushDestroy();
        Destroy2xRadio.Checked += (_, _) => PushDestroy();
        DestroyNoGapsSwitch.Checked += (_, _) => PushDestroy();
        DestroyNoGapsSwitch.Unchecked += (_, _) => PushDestroy();
        DestroySlider.ValueChanged += (_, _) => PushDestroy();
        PushDestroy();

        AmpSwitch.Checked += (_, _) => PushAmplifier();
        AmpSwitch.Unchecked += (_, _) => PushAmplifier();
        AmpSlider.ValueChanged += (_, _) => PushAmplifier();
        EchoScaleSlider.ValueChanged += (_, _) => PushAmplifier();
        EchoScaleSlider.MouseDoubleClick += (_, _) => EchoScaleSlider.Value = 100;
        LoopOutSlider.ValueChanged += (_, _) => _engine.LoopRecorder.SetMasterGain((float)(LoopOutSlider.Value / 100.0));
        LoopOutSlider.MouseDoubleClick += (_, _) => LoopOutSlider.Value = 100;
        PushAmplifier();

        StartButton.Checked += OnStartToggled;
        StartButton.Unchecked += OnStartToggled;
        _engine.Faulted += msg => Dispatcher.BeginInvoke(() =>
        {
            StopAll();
            SetStartChecked(false);
            SetRunning(false);
            ShowError(msg);
        });
        LoopsButton.Click += (_, _) => ShowLoopRecorder();
        AmpLoopsButton.Click += (_, _) => ShowLoopRecorder();
        Closing += (_, _) =>
        {
            SaveSettings();
            _loopWindow?.CloseForExit();
            StopAll();
        };
    }

    private readonly AudioEngine _engine = new();
    private LoopRecorderWindow? _loopWindow;

    private void ShowLoopRecorder()
    {
        if (_loopWindow == null)
        {
            _loopWindow = new LoopRecorderWindow(_engine.LoopRecorder) { Owner = null };
            // open next to the main window so both stay visible
            _loopWindow.Left = Math.Min(Left + ActualWidth + 10, SystemParameters.WorkArea.Right - 300);
            _loopWindow.Top = Top;
        }
        if (!_loopWindow.IsVisible) _loopWindow.Show();
        _loopWindow.WindowState = WindowState.Normal;
        _loopWindow.Activate();
    }
    private DeviceInfo? _cable;
    private readonly AppSettings _settings = AppSettings.Load();

    private void ApplySettings()
    {
        var s = _settings;

        // devices: match by id first, then by name (ids can change after driver updates)
        static DeviceInfo? Find(IEnumerable<DeviceInfo> list, string? id, string? name) =>
            list.FirstOrDefault(d => id != null && d.Id == id) ?? list.FirstOrDefault(d => name != null && d.Name == name);
        if (Find(InputCombo.ItemsSource.Cast<DeviceInfo>(), s.InputDeviceId, s.InputDeviceName) is { } inp) InputCombo.SelectedItem = inp;
        if (Find(OutputCombo.ItemsSource.Cast<DeviceInfo>(), s.OutputDeviceId, s.OutputDeviceName) is { } outp) OutputCombo.SelectedItem = outp;

        SelfHearSwitch.IsChecked = s.SelfHear;
        HearVolSlider.Value = Math.Clamp(s.SelfHearDb, HearVolSlider.Minimum, HearVolSlider.Maximum);
        AmpSlider.Value = Math.Clamp(s.AmpValue, AmpSlider.Minimum, AmpSlider.Maximum);
        EchoScaleSlider.Value = Math.Clamp(s.EchoScalePct, EchoScaleSlider.Minimum, EchoScaleSlider.Maximum);
        LoopOutSlider.Value = Math.Clamp(s.LoopOutPct, LoopOutSlider.Minimum, LoopOutSlider.Maximum);
        GirlSlider.Value = Math.Clamp(s.GirlValue, GirlSlider.Minimum, GirlSlider.Maximum);
        SingerSwitch.IsChecked = s.GirlSinger;
        DestroySlider.Value = Math.Clamp(s.DestroyValue, DestroySlider.Minimum, DestroySlider.Maximum);
        DestroyNoGapsSwitch.IsChecked = s.DestroyNoGaps;
        if (s.DestroyPower2) Destroy2xRadio.IsChecked = true; else Destroy1xRadio.IsChecked = true;
        NoiseSwitch.IsChecked = s.NoiseClean;
        NoiseSlider.Value = Math.Clamp(s.NoiseValue, NoiseSlider.Minimum, NoiseSlider.Maximum);

        // window size / position (only if it still lands on a visible screen)
        if (s.Width is > 400 && s.Height is > 400)
        {
            Width = s.Width.Value; Height = s.Height.Value;
        }
        if (s.Left is double l && s.Top is double t &&
            l > SystemParameters.VirtualScreenLeft - 50 && l < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 100 &&
            t > SystemParameters.VirtualScreenTop - 10 && t < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 100)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = l; Top = t;
        }
        if (s.Maximized) WindowState = WindowState.Maximized;
    }

    private void SaveSettings()
    {
        var s = _settings;
        var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        s.Maximized = WindowState == WindowState.Maximized;
        if (WindowState != WindowState.Minimized || !bounds.IsEmpty)
        {
            s.Left = bounds.Left; s.Top = bounds.Top; s.Width = bounds.Width; s.Height = bounds.Height;
        }
        if (InputCombo.SelectedItem is DeviceInfo i) { s.InputDeviceId = i.Id; s.InputDeviceName = i.Name; }
        if (OutputCombo.SelectedItem is DeviceInfo o) { s.OutputDeviceId = o.Id; s.OutputDeviceName = o.Name; }
        s.SelfHear = SelfHearSwitch.IsChecked == true;
        s.SelfHearDb = HearVolSlider.Value;
        s.AmpValue = AmpSlider.Value;
        s.EchoScalePct = EchoScaleSlider.Value;
        s.LoopOutPct = LoopOutSlider.Value;
        s.GirlValue = GirlSlider.Value;
        s.GirlSinger = SingerSwitch.IsChecked == true;
        s.DestroyValue = DestroySlider.Value;
        s.DestroyNoGaps = DestroyNoGapsSwitch.IsChecked == true;
        s.DestroyPower2 = Destroy2xRadio.IsChecked == true;
        s.NoiseClean = NoiseSwitch.IsChecked == true;
        s.NoiseValue = NoiseSlider.Value;
        s.Save();
    }

    private void LoadDevices()
    {
        // Inputs: everything except CABLE Output (feeding our own output back into ourselves would loop).
        var inputs = DeviceCatalog.GetCaptureDevices().Where(d => !DeviceCatalog.IsCableOutput(d)).ToList();
        InputCombo.ItemsSource = inputs;
        InputCombo.SelectedItem =
            inputs.FirstOrDefault(d => d.Name.Contains("Voicemod", StringComparison.OrdinalIgnoreCase))
            ?? inputs.FirstOrDefault(d => d.IsDefault)
            ?? inputs.FirstOrDefault();

        // Self-hear speakers: no VB-Cable endpoint at all (never back into the cable).
        var outputs = DeviceCatalog.GetRenderDevices().Where(d => !DeviceCatalog.IsAnyCable(d)).ToList();
        OutputCombo.ItemsSource = outputs;
        OutputCombo.SelectedItem = outputs.FirstOrDefault(d => d.IsDefault) ?? outputs.FirstOrDefault();

        _cable = DeviceCatalog.FindCableInput();
        if (_cable == null) ShowError("VB-Cable not installed");
    }

    private void PushNoiseCleaner() =>
        _engine.SetNoiseCleaner(NoiseSwitch.IsChecked == true, (float)(NoiseSlider.Value / NoiseSlider.Maximum));

    private void PushDestroy() =>
        _engine.SetDestroy(DestroySwitch.IsChecked == true, (float)(DestroySlider.Value / DestroySlider.Maximum),
            DestroyHarshSwitch.IsChecked == true, DestroyBassSwitch.IsChecked == true,
            DestroyNoGapsSwitch.IsChecked == true, Destroy2xRadio.IsChecked == true);

    private void PushGirlVoice() =>
        _engine.SetGirlVoice(GirlSwitch.IsChecked == true, (float)(GirlSlider.Value / GirlSlider.Maximum));

    private void PushAmplifier()
    {
        float amount = (float)(AmpSlider.Value / AmpSlider.Maximum);
        _engine.SetAmplifier(AmpSwitch.IsChecked == true, amount);
        _engine.SetEcho(EchoSwitch.IsChecked == true, amount, (float)(EchoScaleSlider.Value / 100.0));   // echo strength follows the amplification slider, x the ECHO slider (100 % = as before)
    }

    private void PushSelfHear()
    {
        var dev = OutputCombo.SelectedItem as DeviceInfo;
        _engine.SetSelfHear(SelfHearSwitch.IsChecked == true, dev?.Id);
    }

    private bool _suppressToggle;

    private void SetStartChecked(bool value)
    {
        _suppressToggle = true;
        StartButton.IsChecked = value;
        _suppressToggle = false;
    }

    private void OnStartToggled(object sender, RoutedEventArgs e)
    {
        if (_suppressToggle) return;

        if (StartButton.IsChecked != true)
        {
            StopAll();
            SetRunning(false);
            return;
        }

        try
        {
            _cable = DeviceCatalog.FindCableInput();
            var cableMic = DeviceCatalog.FindCableOutput();
            if (_cable == null || cableMic == null) throw new InvalidOperationException("VB-Cable not installed");
            if (InputCombo.SelectedItem is not DeviceInfo input) throw new InvalidOperationException("No input microphone selected");

            // Audio first; only switch the Windows default mic once audio is really flowing.
            _engine.Start(input.Id, _cable.Id);
            string activeMic = App.Mic.Apply(cableMic);
            SetRunning(true, activeMic);
        }
        catch (Exception ex)
        {
            Log.Write("Start failed: " + ex);
            StopAll();
            SetStartChecked(false);
            SetRunning(false);
            ShowError(ex.Message);
        }
    }

    private static string ShortMicName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return "?";
        return name.Contains("CABLE", StringComparison.OrdinalIgnoreCase) ? "VB-CABLE" : name.ToUpperInvariant();
    }

    private void ShowError(string message)
    {
        StatusState.Text = "ERROR";
        StatusRight.Text = message.ToUpperInvariant();
        StatusRight.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x4D, 0x6D));
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // Dark, black title bar to match the cyan/black finish (Windows 10 20H1+ / 11).
        var hwnd = new WindowInteropHelper(this).Handle;
        int on = 1;
        DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int));          // immersive dark mode
        int caption = 0x0010 << 16 | 0x0A << 8 | 0x06;                  // COLORREF 0x00BBGGRR (near-black)
        DwmSetWindowAttribute(hwnd, 35, ref caption, sizeof(int));      // caption color (Win11)
        int text = 0xF0 << 16 | 0xE8 << 8 | 0x00;                       // cyan-ish title text
        DwmSetWindowAttribute(hwnd, 36, ref text, sizeof(int));         // caption text color (Win11)
    }

    /// <summary>Restores the user's default mic first (so nothing records a dead cable), then stops audio.</summary>
    private void StopAll()
    {
        try { App.Mic.Restore(); } catch (Exception ex) { Log.Write("Restore failed: " + ex); }
        _engine.Stop();
    }

    private void SetRunning(bool running, string? activeMic = null)
    {
        StatusState.Text = running ? "RUNNING" : "STOPPED";
        StatusDot.Fill = running ? (Brush)FindResource("CyanBrush") : new SolidColorBrush(Color.FromRgb(0x6B, 0x8A, 0x92));
        StatusDot.Effect = running ? (Effect)FindResource("CyanGlowStrong") : null;
        StatusRight.Text = running ? "MIC: " + ShortMicName(activeMic) : "READY";
        StatusRight.Foreground = (Brush)FindResource("MutedBrush");
    }

    /// <summary>Static equalizer-style artwork for the right side.</summary>
    private void BuildWaveBars()
    {
        double[] heights = { 30, 50, 80, 120, 70, 160, 220, 140, 300, 190, 360, 240, 420, 260, 330, 200, 280, 150, 210, 100, 140, 70, 90, 40 };
        var cyan = (Color)FindResource("CyanColor");
        for (int i = 0; i < heights.Length; i++)
        {
            double fade = 0.35 + 0.65 * (i / (double)(heights.Length - 1));
            WaveBars.Children.Add(new Rectangle
            {
                Width = 4,
                Height = heights[i],
                Margin = new Thickness(2.5, 0, 2.5, 0),
                RadiusX = 2,
                RadiusY = 2,
                Fill = new SolidColorBrush(cyan) { Opacity = fade },
                Effect = new DropShadowEffect { Color = cyan, BlurRadius = 10, ShadowDepth = 0, Opacity = 0.8 }
            });
        }
    }
}
