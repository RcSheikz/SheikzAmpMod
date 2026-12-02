using System.IO;
using System.Text.Json;
using NAudio.CoreAudioApi;

namespace SheikzAmpMod.Audio;

/// <summary>
/// Makes CABLE Output the Windows default recording device while the app runs, and puts the user's
/// previous defaults back afterwards. A small state file is written BEFORE anything is changed, so a crash
/// or kill can be repaired the next time the app starts (<see cref="RecoverIfNeeded"/>).
/// </summary>
public sealed class DefaultMicManager
{
    private sealed class SavedState
    {
        public string? ConsoleId { get; set; }
        public string? CommunicationsId { get; set; }
        public string? CableId { get; set; }
        public DateTime SavedAt { get; set; }
    }

    public static readonly string StatePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SheikzAmpMod", "mic-state.json");

    private readonly object _gate = new();

    /// <summary>True while the default mic is switched to the cable (state file present).</summary>
    public bool IsSwitched => File.Exists(StatePath);

    /// <summary>Name of the current Windows default recording device (Console role), or null.</summary>
    public static string? CurrentDefaultName()
    {
        try
        {
            using var en = new MMDeviceEnumerator();
            using var d = en.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console);
            return d.FriendlyName;
        }
        catch { return null; }
    }

    /// <summary>Call once at startup: if a previous run died without restoring, restore now.</summary>
    public void RecoverIfNeeded()
    {
        lock (_gate)
        {
            if (!File.Exists(StatePath)) return;
            Log.Write("Found leftover mic-state.json from a previous run; restoring default microphone.");
            RestoreLocked();
        }
    }

    /// <summary>Saves the current defaults, then makes <paramref name="cableOutput"/> the default for both roles.</summary>
    public string Apply(DeviceInfo cableOutput)
    {
        lock (_gate)
        {
            if (File.Exists(StatePath))
            {
                // Already switched (e.g. restore failed earlier). Keep the ORIGINAL saved state.
                Log.Write("Apply: state file already present, keeping the original saved devices.");
            }
            else
            {
                var state = new SavedState
                {
                    ConsoleId = GetDefaultId(Role.Console),
                    CommunicationsId = GetDefaultId(Role.Communications),
                    CableId = cableOutput.Id,
                    SavedAt = DateTime.Now,
                };
                // Never record the cable itself as "the user's original mic".
                if (state.ConsoleId == cableOutput.Id) state.ConsoleId = FallbackId(cableOutput.Id);
                if (state.CommunicationsId == cableOutput.Id) state.CommunicationsId = state.ConsoleId;

                Directory.CreateDirectory(Path.GetDirectoryName(StatePath)!);
                File.WriteAllText(StatePath, JsonSerializer.Serialize(state));
                Log.Write($"Saved defaults: console={state.ConsoleId} comms={state.CommunicationsId}");
            }

            try
            {
                PolicyConfig.SetDefault(cableOutput.Id, PolicyConfig.Console);
                PolicyConfig.SetDefault(cableOutput.Id, PolicyConfig.Multimedia);
                PolicyConfig.SetDefault(cableOutput.Id, PolicyConfig.Communications);
            }
            catch
            {
                RestoreLocked(); // don't leave a half-switched system behind
                throw;
            }

            var now = GetDefaultId(Role.Console);
            if (now != cableOutput.Id)
            {
                RestoreLocked();
                throw new InvalidOperationException("Windows did not accept the default-mic change");
            }
            return CurrentDefaultName() ?? cableOutput.Name;
        }
    }

    /// <summary>Puts the saved default microphones back. Safe to call repeatedly or when nothing was switched.</summary>
    public void Restore()
    {
        lock (_gate) RestoreLocked();
    }

    private void RestoreLocked()
    {
        if (!File.Exists(StatePath)) return;

        SavedState? state = null;
        try { state = JsonSerializer.Deserialize<SavedState>(File.ReadAllText(StatePath)); }
        catch (Exception ex) { Log.Write("Could not read mic-state.json: " + ex.Message); }

        if (state != null)
        {
            // Only touch a role if it still points at the cable; if the user changed it by hand meanwhile, leave it.
            RestoreRole(Role.Console, new[] { PolicyConfig.Console, PolicyConfig.Multimedia }, state.ConsoleId, state.CableId);
            RestoreRole(Role.Communications, new[] { PolicyConfig.Communications }, state.CommunicationsId, state.CableId);
        }

        try { File.Delete(StatePath); } catch (Exception ex) { Log.Write("Could not delete mic-state.json: " + ex.Message); }
    }

    private static void RestoreRole(Role readRole, int[] setRoles, string? savedId, string? cableId)
    {
        if (string.IsNullOrEmpty(savedId)) return;
        try
        {
            var current = GetDefaultId(readRole);
            if (current != null && cableId != null && current != cableId) return; // user already changed it
            if (!IsActiveCapture(savedId))
            {
                Log.Write($"Saved device {savedId} is no longer available; leaving {readRole} default alone.");
                return;
            }
            foreach (int r in setRoles) PolicyConfig.SetDefault(savedId, r);
            Log.Write($"Restored {readRole} default to {savedId}");
        }
        catch (Exception ex)
        {
            Log.Write($"Restore of {readRole} failed: {ex.Message}");
        }
    }

    private static string? GetDefaultId(Role role)
    {
        try
        {
            using var en = new MMDeviceEnumerator();
            using var d = en.GetDefaultAudioEndpoint(DataFlow.Capture, role);
            return d.ID;
        }
        catch { return null; }
    }

    private static bool IsActiveCapture(string id)
    {
        using var en = new MMDeviceEnumerator();
        foreach (var d in en.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            using (d) if (d.ID == id) return true;
        return false;
    }

    private static string? FallbackId(string cableId)
    {
        using var en = new MMDeviceEnumerator();
        foreach (var d in en.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            using (d)
                if (d.ID != cableId && !d.FriendlyName.Contains(DeviceCatalog.CableOutputKey, StringComparison.OrdinalIgnoreCase))
                    return d.ID;
        return null;
    }
}
