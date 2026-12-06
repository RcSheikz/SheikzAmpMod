using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using SheikzAmpMod.Audio.Loops;

namespace SheikzAmpMod;

/// <summary>Pop-out window with the loop modules. Closing it only hides it, so recordings and loops keep going.</summary>
public partial class LoopRecorderWindow : Window
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    private readonly LoopManager _m;
    private readonly List<LoopSlotView> _views = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private bool _allowClose;

    public LoopRecorderWindow(LoopManager manager)
    {
        InitializeComponent();
        _m = manager;
        foreach (var slot in _m.Slots) AddView(slot);

        AddButton.Click += (_, _) =>
        {
            var slot = _m.AddSlot();
            AddView(slot);
            ListScroll.UpdateLayout();
            ListScroll.ScrollToEnd();            // show the new module
        };
        UploadButton.Click += (_, _) =>
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Filter = LoopManager.ImportFilter, Title = "Load audio files as new loops", Multiselect = true };
            if (dlg.ShowDialog() != true) return;
            foreach (var path in dlg.FileNames)
            {
                var slot = _m.AddSlot();
                AddView(slot);
                _ = ImportInto(slot, path);
            }
            ListScroll.UpdateLayout();
            ListScroll.ScrollToEnd();
        };
        StopAllButton.Click += (_, _) => _m.StopAll();
        TopSwitch.Checked += (_, _) => Topmost = true;
        TopSwitch.Unchecked += (_, _) => Topmost = false;
        _timer.Tick += (_, _) => Refresh();
        IsVisibleChanged += (_, _) => { if (IsVisible) { _timer.Start(); Refresh(); } else _timer.Stop(); };
    }

    private async Task ImportInto(LoopSlot slot, string path)
    {
        if (!await _m.ImportFile(slot, path))
            MessageBox.Show(this, "Could not load \"" + System.IO.Path.GetFileName(path) + "\" (unsupported, empty or shorter than 0.1 s).", "SheikzAmpMod", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void AddView(LoopSlot slot)
    {
        var v = new LoopSlotView();
        v.Init(_m, slot);
        v.RemoveRequested += OnRemoveRequested;
        _views.Add(v);
        SlotGrid.Children.Add(v);
    }

    private void OnRemoveRequested(LoopSlotView v)
    {
        _m.RemoveSlot(v.Slot);                   // deletes the module and its saved recording (the owner asked for it)
        _views.Remove(v);
        SlotGrid.Children.Remove(v);
        Refresh();
    }

    private void Refresh()
    {
        foreach (var v in _views.ToArray()) v.Refresh();
        bool running = _m.EngineRunning;
        EngineText.Text = running ? "● AMP RUNNING" : "START THE AMP TO RECORD OR PLAY";
        EngineText.Foreground = running ? (System.Windows.Media.Brush)FindResource("CyanBrush") : (System.Windows.Media.Brush)FindResource("MutedBrush");
        int n = _m.Slots.Count, recorded = _m.Slots.Count(s => s.State == SlotState.Ready);
        CountText.Text = $"{n} LOOP{(n == 1 ? "" : "S")}  ·  {recorded} RECORDED  ·  {_m.TotalMemoryBytes / 1048576.0:0.0} MB IN MEMORY";
        StopAllButton.IsEnabled = _m.AnyPlaying;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        int on = 1; DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int));
        int caption = 0x0010 << 16 | 0x0A << 8 | 0x06; DwmSetWindowAttribute(hwnd, 35, ref caption, sizeof(int));
        int text = 0xF0 << 16 | 0xE8 << 8 | 0x00; DwmSetWindowAttribute(hwnd, 36, ref text, sizeof(int));
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowClose) { e.Cancel = true; Hide(); return; }   // keep everything running in the background
        _timer.Stop();
        base.OnClosing(e);
    }

    /// <summary>Really closes the window (used when the whole app exits).</summary>
    public void CloseForExit() { _allowClose = true; Close(); }
}
