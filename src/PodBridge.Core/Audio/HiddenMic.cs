namespace PodBridge.Core.Audio;

/// <summary>
/// The AirPods' microphone ("Headset" endpoint) can vanish from Windows while their stereo
/// "Headphones" endpoint keeps working (0.4.9 field log, 30 Nov). Re-pairing brings it back, which
/// is a chore. If Windows merely has it DISABLED (Sound settings → "Don't allow"), it can be turned
/// back on without admin rights, so we look for exactly that case.
/// </summary>
public static class HiddenMic
{
    /// <param name="endpoints">Every endpoint in every state: name, direction, state text
    /// ("active", "DISABLED", "not present", "unplugged").</param>
    /// <returns>Disabled endpoints that belong to the AirPods (mic and hands-free output).</returns>
    public static IReadOnlyList<string> DisabledAirPodsEndpoints(
        IEnumerable<(string Id, string Name, Flow Flow, string State)> endpoints, string? deviceName) =>
        string.IsNullOrWhiteSpace(deviceName)
            ? []
            : endpoints.Where(e => e.State == "DISABLED" &&
                                   EndpointResolver.BaseDeviceName(e.Name).Equals(deviceName, StringComparison.OrdinalIgnoreCase))
                       .Select(e => e.Id).ToList();
}
