using MeshCore.Protocol.Frames;

namespace MeshCore.Host.Radio;

/// <summary>Snapshot of the radio link, for the UI and API.</summary>
public sealed record RadioStatus(
    RadioState State,
    string Endpoint,
    SelfInfo? Self = null,
    DeviceInfo? Device = null,
    DateTimeOffset? Since = null,
    string? LastError = null,
    DateTimeOffset? NextAttempt = null)
{
    public bool IsConnected => State == RadioState.Connected;
}
