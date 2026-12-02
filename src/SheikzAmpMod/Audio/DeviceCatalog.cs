using NAudio.CoreAudioApi;

namespace SheikzAmpMod.Audio;

public sealed record DeviceInfo(string Id, string Name, bool IsDefault)
{
    public override string ToString() => Name;
}

/// <summary>Lists Windows audio endpoints and finds the VB-Cable pair.</summary>
public static class DeviceCatalog
{
    public const string CableOutputKey = "CABLE Output"; // recording side: what Discord/games use as mic
    public const string CableInputKey = "CABLE Input";   // playback side: where we send processed audio

    public static bool IsCableOutput(DeviceInfo d) => d.Name.Contains(CableOutputKey, StringComparison.OrdinalIgnoreCase);
    public static bool IsCableInput(DeviceInfo d) => d.Name.Contains(CableInputKey, StringComparison.OrdinalIgnoreCase);

    /// <summary>Any VB-Audio virtual cable endpoint (CABLE Input, CABLE In 16ch, ...).</summary>
    public static bool IsAnyCable(DeviceInfo d) =>
        d.Name.Contains("CABLE", StringComparison.OrdinalIgnoreCase) || d.Name.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase);

    public static List<DeviceInfo> GetCaptureDevices() => List(DataFlow.Capture);
    public static List<DeviceInfo> GetRenderDevices() => List(DataFlow.Render);

    /// <summary>The playback endpoint named "CABLE Input", or null if VB-Cable isn't installed.</summary>
    public static DeviceInfo? FindCableInput() => GetRenderDevices().FirstOrDefault(IsCableInput);

    /// <summary>The recording endpoint named "CABLE Output", or null if VB-Cable isn't installed.</summary>
    public static DeviceInfo? FindCableOutput() => GetCaptureDevices().FirstOrDefault(IsCableOutput);

    private static List<DeviceInfo> List(DataFlow flow)
    {
        using var enumerator = new MMDeviceEnumerator();
        string? defaultId = null;
        try
        {
            using var def = enumerator.GetDefaultAudioEndpoint(flow, Role.Console);
            defaultId = def.ID;
        }
        catch { /* no default device */ }

        var result = new List<DeviceInfo>();
        foreach (var d in enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active))
        {
            using (d)
                result.Add(new DeviceInfo(d.ID, d.FriendlyName, d.ID == defaultId));
        }
        return result;
    }
}
