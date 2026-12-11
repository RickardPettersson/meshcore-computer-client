using MeshCore.Protocol;

// Shared between MeshCore.Api and MeshCore.Web (Phase 9, task S-01): plain records, no behaviour.
// Mapping from storage and radio types (From methods) lives in the API: MeshCore.Api/Endpoints/ContractMappings.cs.

namespace MeshCore.Contracts;

/// <param name="Millivolts">Null when the device didn't answer.</param>
/// <param name="Note">How it was read (<c>radio</c>, <c>telemetry</c>, <c>status</c>) or why not (<c>no answer</c>, …).</param>
/// <param name="TemperatureC">The temperature in the same telemetry answer, in °C; null when there was none.</param>
public sealed record BatteryReadingResponse(DateTimeOffset At, int? Millivolts, double? Volts, int? Percent, string? Note, double? TemperatureC = null);

/// <param name="Node"><c>self</c> for this radio, else the contact's public key.</param>
/// <param name="Latest">The last check, answered or not.</param>
/// <param name="LastAnswer">The last check that got a battery value.</param>
public sealed record MyDeviceResponse(
    string Node, string Name, AdvertType Type, bool IsSelf, BatteryReadingResponse? Latest, BatteryReadingResponse? LastAnswer);

public sealed record BatteryHistoryResponse(MyDeviceResponse Device, DateTimeOffset Since, IReadOnlyList<BatteryReadingResponse> Readings, TimeSpan Interval);

public sealed record SetMineRequest(bool Mine);
