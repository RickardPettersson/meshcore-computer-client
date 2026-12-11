// Shared between MeshCore.Api and MeshCore.Web (Phase 9, task S-01): plain records, no behaviour.
// Mapping from storage and radio types (From methods) lives in the API: MeshCore.Api/Endpoints/ContractMappings.cs.

namespace MeshCore.Contracts;

/// <summary>SignalR paths and event names, for the hub and its clients (the website's live.js, API clients).</summary>
public static class MeshHubNames
{
    public const string WebPath = "/hubs/mesh";
    public const string ApiPath = "/api/v1/hub";

    /// <summary>A message was stored or changed status. Payload: <c>MessageResponse</c>.</summary>
    public const string MessageEvent = "message";

    /// <summary>The radio connection changed. Payload: <c>DeviceResponse</c>.</summary>
    public const string RadioEvent = "radio";

    /// <summary>The contact list changed (no payload; re-fetch).</summary>
    public const string ContactsEvent = "contacts";

    /// <summary>The channel list changed (no payload; re-fetch).</summary>
    public const string ChannelsEvent = "channels";

    /// <summary>
    /// Website only (S-07): whether its relay to the API's hub is connected. Payload: <c>{ live: bool }</c>. After a gap,
    /// <c>live: true</c> means events may have been missed, so pages catch up.
    /// </summary>
    public const string RelayEvent = "relay";
}
