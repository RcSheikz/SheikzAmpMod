using System.Windows;
using System.Windows.Threading;
using SheikzAmpMod.Audio;

namespace SheikzAmpMod;

public partial class App : Application
{
    public static DefaultMicManager Mic { get; } = new();

    protected override void OnStartup(StartupEventArgs e)
    {
        // Repair first: if a previous run crashed/was killed while the default mic was switched, undo it
        // before anything else happens.
        try { Mic.RecoverIfNeeded(); } catch (Exception ex) { Log.Write("Recovery failed: " + ex); }

        // Last-chance restore if we crash.
        DispatcherUnhandledException += (_, args) =>
        {
            Log.Write("Unhandled UI exception: " + args.Exception);
            SafeRestore();
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            Log.Write("Unhandled exception: " + args.ExceptionObject);
            SafeRestore();
        };
        SessionEnding += (_, _) => SafeRestore();

        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        SafeRestore();
        base.OnExit(e);
    }

    private static void SafeRestore()
    {
        try { Mic.Restore(); } catch (Exception ex) { Log.Write("Restore failed: " + ex); }
    }
}
