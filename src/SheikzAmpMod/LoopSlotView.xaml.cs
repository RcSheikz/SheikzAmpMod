using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SheikzAmpMod.Audio.Loops;

namespace SheikzAmpMod;

/// <summary>One loop module card: name, waveform + trimmer, REC / LOOP / DELETE, speed and volume, and a button to remove the module.</summary>
public partial class LoopSlotView : UserControl
{
    private LoopManager _m = null!;
    private LoopSlot _s = null!;
    private bool _suppress;
    private float[]? _drawn;
    private DateTime _deleteArmedUntil = DateTime.MinValue;
    private DateTime _removeArmedUntil = DateTime.MinValue;
    private bool _editingName;

    /// <summary>The module this card shows.</summary>
    public LoopSlot Slot => _s;
    /// <summary>Raised when the owner confirmed removing the whole module (the window then removes it from the list).</summary>
    public event Action<LoopSlotView>? RemoveRequested;

    public LoopSlotView() => InitializeComponent();

    public void Init(LoopManager manager, LoopSlot slot)
    {
        _m = manager; _s = slot;
        int id = slot.Id;
        TitleText.Text = slot.DisplayName;
        AutomationProperties.SetAutomationId(TitleText, $"Slot{id}Title");
        AutomationProperties.SetAutomationId(RenameButton, $"Slot{id}Rename");
        AutomationProperties.SetAutomationId(NameBox, $"Slot{id}NameBox");
        AutomationProperties.SetAutomationId(NameOkButton, $"Slot{id}NameOk");
        AutomationProperties.SetAutomationId(RemoveButton, $"Slot{id}Remove");
        AutomationProperties.SetAutomationId(RecButton, $"Slot{id}Rec");
        AutomationProperties.SetAutomationId(LoopButton, $"Slot{id}Loop");
        AutomationProperties.SetAutomationId(DeleteButton, $"Slot{id}Delete");
        AutomationProperties.SetAutomationId(SpeedSlider, $"Slot{id}Speed");
        AutomationProperties.SetAutomationId(VolumeSlider, $"Slot{id}Volume");
        AutomationProperties.SetAutomationId(DestroySwitch, $"Slot{id}Destroy");
        AutomationProperties.SetAutomationId(StatusText, $"Slot{id}Status");

        _suppress = true;
        SpeedSlider.Value = slot.Speed;
        VolumeSlider.Value = slot.VolumePct;
        DestroySwitch.IsChecked = slot.Destroy;
        _suppress = false;
        UpdateLabels();

        // naming
        TitleText.MouseLeftButtonDown += (_, e) => { if (e.ClickCount == 2) StartRename(); };
        RenameButton.Click += (_, _) => StartRename();
        NameOkButton.Click += (_, _) => CommitRename();
        NameBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { CommitRename(); e.Handled = true; }
            else if (e.Key == Key.Escape) { CancelRename(); e.Handled = true; }
        };
        NameBox.LostKeyboardFocus += (_, e) =>
        {   // clicking somewhere else keeps what was typed (nothing typed is ever thrown away); the ✓ button commits itself
            if (_editingName && !NameOkButton.IsMouseOver && !NameOkButton.IsKeyboardFocusWithin) CommitRename();
        };

        // remove the whole module
        RemoveButton.Click += (_, _) =>
        {
            bool hasContent = _s.State != SlotState.Empty;
            if (!hasContent || DateTime.UtcNow < _removeArmedUntil) { RemoveRequested?.Invoke(this); return; }
            _removeArmedUntil = DateTime.UtcNow.AddSeconds(3);   // first click arms it ("SURE?")
            Refresh();
        };

        RecButton.Checked += (_, _) => OnRecToggled();
        RecButton.Unchecked += (_, _) => OnRecToggled();
        LoopButton.Checked += (_, _) => OnLoopToggled();
        LoopButton.Unchecked += (_, _) => OnLoopToggled();
        DeleteButton.Click += (_, _) =>
        {
            if (_s.State == SlotState.Empty) { PickAndImport(); return; }   // empty module: this button is UPLOAD
            // two clicks: the first arms it ("SURE?"), the second clears the recording
            if (DateTime.UtcNow < _deleteArmedUntil) { _deleteArmedUntil = DateTime.MinValue; _m.Delete(_s); }
            else _deleteArmedUntil = DateTime.UtcNow.AddSeconds(3);
            Refresh();
        };
        // trimmer: drag the two white edges on the waveform; double-click the waveform to reset
        HandleL.MouseLeftButtonDown += (_, e) => BeginDrag(HandleL, e);
        HandleR.MouseLeftButtonDown += (_, e) => BeginDrag(HandleR, e);
        HandleL.MouseMove += (_, _) => DragTo(HandleL);
        HandleR.MouseMove += (_, _) => DragTo(HandleR);
        HandleL.MouseLeftButtonUp += (_, e) => EndDrag(HandleL, e);
        HandleR.MouseLeftButtonUp += (_, e) => EndDrag(HandleR, e);
        HandleL.LostMouseCapture += (_, _) => _dragging = null;
        HandleR.LostMouseCapture += (_, _) => _dragging = null;
        TrimCanvas.MouseLeftButtonDown += (_, e) => { if (e.ClickCount == 2) { _m.ResetTrim(_s); UpdateTrimVisuals(); } };
        TrimCanvas.SizeChanged += (_, _) => UpdateTrimVisuals();
        SpeedSlider.ValueChanged += (_, _) => { if (_suppress) return; UpdateLabels(); _m.SetSpeed(_s, SpeedSlider.Value); };
        SpeedSlider.MouseDoubleClick += (_, _) => SpeedSlider.Value = 1.0;
        VolumeSlider.ValueChanged += (_, _) => { if (_suppress) return; UpdateLabels(); _m.SetVolume(_s, VolumeSlider.Value); };
        VolumeSlider.MouseDoubleClick += (_, _) => VolumeSlider.Value = 100;
        DestroySwitch.Checked += (_, _) => { if (!_suppress) _m.SetSlotDestroy(_s, true); };
        DestroySwitch.Unchecked += (_, _) => { if (!_suppress) _m.SetSlotDestroy(_s, false); };
    }

    // ---------------------------------------------------------------- naming

    private void StartRename()
    {
        if (_editingName) return;
        _editingName = true;
        NameBox.Text = _s.DisplayName;
        TitleText.Visibility = Visibility.Collapsed; RenameButton.Visibility = Visibility.Collapsed;
        NameBox.Visibility = Visibility.Visible; NameOkButton.Visibility = Visibility.Visible;
        NameBox.Focus(); NameBox.SelectAll();
    }

    private void CommitRename()
    {
        if (!_editingName) return;
        _editingName = false;
        _m.Rename(_s, NameBox.Text);
        EndEditUi();
    }

    private void CancelRename()
    {
        if (!_editingName) return;
        _editingName = false;
        EndEditUi();
    }

    private void EndEditUi()
    {
        NameBox.Visibility = Visibility.Collapsed; NameOkButton.Visibility = Visibility.Collapsed;
        TitleText.Visibility = Visibility.Visible; RenameButton.Visibility = Visibility.Visible;
        TitleText.Text = _s.DisplayName;
    }

    // ---------------------------------------------------------------- trimmer

    private FrameworkElement? _dragging;

    private void BeginDrag(FrameworkElement handle, MouseButtonEventArgs e)
    {
        _dragging = handle;
        handle.CaptureMouse();
        e.Handled = true;
    }

    private void DragTo(FrameworkElement handle)
    {
        if (!ReferenceEquals(_dragging, handle) || !handle.IsMouseCaptured) return;
        double w = TrimCanvas.ActualWidth;
        if (w <= 1) return;
        double f = Math.Clamp(Mouse.GetPosition(TrimCanvas).X / w, 0, 1);
        if (ReferenceEquals(handle, HandleL)) _m.SetTrimStart(_s, f); else _m.SetTrimEnd(_s, f);
        UpdateTrimVisuals();
    }

    private void EndDrag(FrameworkElement handle, MouseButtonEventArgs e)
    {
        if (handle.IsMouseCaptured) handle.ReleaseMouseCapture();
        _dragging = null;
        e.Handled = true;
    }

    /// <summary>Places the two edges and the dimmed outside parts from the module's trim values.</summary>
    private void UpdateTrimVisuals()
    {
        double w = TrimCanvas.ActualWidth, h = TrimCanvas.ActualHeight;
        if (w <= 1 || h <= 1) return;
        double xl = _s.TrimStart * w, xr = _s.TrimEnd * w;
        Canvas.SetLeft(DimLeft, 0); DimLeft.Width = Math.Max(0, xl); DimLeft.Height = h;
        Canvas.SetLeft(DimRight, xr); DimRight.Width = Math.Max(0, w - xr); DimRight.Height = h;
        HandleL.Height = h; HandleR.Height = h;
        Canvas.SetLeft(HandleL, xl - HandleL.Width / 2);
        Canvas.SetLeft(HandleR, xr - HandleR.Width / 2);
    }

    private void PickAndImport()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Filter = LoopManager.ImportFilter, Title = "Load audio into this loop" };
        if (dlg.ShowDialog() != true) return;
        _ = ImportAsync(dlg.FileName);
    }

    private async Task ImportAsync(string path)
    {
        bool ok = await _m.ImportFile(_s, path);
        if (!ok) MessageBox.Show("Could not load this file (unsupported, empty or shorter than 0.1 s).", "SheikzAmpMod", MessageBoxButton.OK, MessageBoxImage.Warning);
        Refresh();
    }

    private void OnRecToggled()
    {
        if (_suppress) return;
        if (RecButton.IsChecked == true) _m.StartRecording(_s); else _m.StopRecording();
        Refresh();
    }

    private void OnLoopToggled()
    {
        if (_suppress) return;
        _m.SetPlaying(_s, LoopButton.IsChecked == true);
        Refresh();
    }

    private void UpdateLabels()
    {
        SpeedText.Text = $"{SpeedSlider.Value:0.00}x";
        VolumeText.Text = $"{VolumeSlider.Value:0}%";
    }

    /// <summary>Syncs the card with the module's real state. Called ~10 times a second.</summary>
    public void Refresh()
    {
        var s = _s;
        bool running = _m.EngineRunning;
        var state = s.State;
        var red = (Brush)FindResource("RecBrush");
        var cyan = (Brush)FindResource("CyanBrush");
        var muted = (Brush)FindResource("MutedBrush");

        if (!_editingName && TitleText.Text != s.DisplayName) TitleText.Text = s.DisplayName;

        _suppress = true;
        RecButton.IsChecked = state == SlotState.Recording;
        RecButton.IsEnabled = state == SlotState.Recording || (state == SlotState.Empty && running);
        LoopButton.IsChecked = s.Playing;
        _suppress = false;
        LoopButton.IsEnabled = state == SlotState.Ready && (running || s.Playing);
        bool armed = DateTime.UtcNow < _deleteArmedUntil;
        DeleteButton.IsEnabled = state == SlotState.Ready || state == SlotState.Recording || state == SlotState.Empty;
        DeleteButton.Content = state == SlotState.Empty ? "UPLOAD" : armed ? "SURE?" : (state == SlotState.Recording ? "CANCEL" : "DELETE");
        DeleteButton.ToolTip = state == SlotState.Empty ? "Load an audio file from this PC into this loop" : "Clear the recording but keep this module";
        DeleteButton.Foreground = armed ? red : muted;
        bool removeArmed = DateTime.UtcNow < _removeArmedUntil && state != SlotState.Empty;
        RemoveButton.Content = removeArmed ? "REMOVE?" : "✕";
        RemoveButton.Foreground = removeArmed ? red : muted;
        RemoveButton.ToolTip = state == SlotState.Empty ? "Remove this loop module" : "Remove this whole loop module AND its recording (asks twice)";

        // when trimmed, show the length of the part that loops (marked with a scissors sign)
        string time = FormatTime(state == SlotState.Ready ? s.RegionSeconds : s.Seconds) + (state == SlotState.Ready && s.IsTrimmed ? " ✂" : "");
        switch (state)
        {
            case SlotState.Empty:
                StatusText.Text = "EMPTY"; StatusText.Foreground = muted;
                break;
            case SlotState.Recording:
                StatusText.Text = $"● REC  {time}  /  5:00"; StatusText.Foreground = red;
                break;
            case SlotState.Saving:
                StatusText.Text = "SAVING..."; StatusText.Foreground = muted; break;
            default:
                string extra = s.Rendering ? "  ·  PREPARING..." : "";
                StatusText.Text = s.Playing ? $"{time}  ·  LOOPING{extra}" : $"{time}  ·  READY{extra}";
                StatusText.Foreground = s.Playing ? cyan : muted;
                break;
        }

        // waveform (redrawn only when the clip changes)
        var wf = state == SlotState.Ready ? s.Waveform : null;
        if (!ReferenceEquals(wf, _drawn)) { _drawn = wf; WavePath.Data = wf == null || wf.Length == 0 ? null : BuildWave(wf); }

        // trimmer edges (only while a recording exists)
        bool ready = state == SlotState.Ready;
        TrimCanvas.Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
        if (ready && _dragging == null) UpdateTrimVisuals();

        // playhead: the loop covers only the kept part, so map its position into that part of the waveform
        if (ready && s.Playing)
        {
            double w = Math.Max(0, WaveBox.ActualWidth - 4);
            double frac = s.TrimStart + s.PlayFraction * (s.TrimEnd - s.TrimStart);
            Playhead.Margin = new Thickness(2 + frac * w, 0, 0, 0);
            Playhead.Visibility = Visibility.Visible;
        }
        else Playhead.Visibility = Visibility.Collapsed;
    }

    /// <summary>Under a minute: seconds with one decimal (a trimmed 1.98 s part reads "2.0 s", not "0:01"); otherwise m:ss.</summary>
    private static string FormatTime(double seconds) =>
        seconds < 60 ? $"{seconds:0.0} s" : TimeSpan.FromSeconds(Math.Round(seconds)).ToString(@"m\:ss");

    private static Geometry BuildWave(float[] peaks)
    {
        var g = new StreamGeometry();
        using (var c = g.Open())
        {
            c.BeginFigure(new Point(0, 50 - Math.Max(1.0, peaks[0] * 48)), true, true);
            for (int i = 1; i < peaks.Length; i++) c.LineTo(new Point(i, 50 - Math.Max(1.0, peaks[i] * 48)), true, false);
            for (int i = peaks.Length - 1; i >= 0; i--) c.LineTo(new Point(i, 50 + Math.Max(1.0, peaks[i] * 48)), true, false);
        }
        g.Freeze();
        return g;
    }
}
