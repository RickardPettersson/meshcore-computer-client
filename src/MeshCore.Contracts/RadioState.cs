// Shared between MeshCore.Api and MeshCore.Web (Phase 9, task S-01): plain records, no behaviour.
// Mapping from storage and radio types (From methods) lives in the API: MeshCore.Api/Endpoints/ContractMappings.cs.

namespace MeshCore.Contracts;

public enum RadioState
{
    /// <summary>Not started yet, or stopped.</summary>
    Stopped,

    Connecting,

    Connected,

    /// <summary>The WiFi radio closed our connection; another client is probably using it.</summary>
    InUseElsewhere,

    /// <summary>Connecting failed; waiting before trying again.</summary>
    WaitingToRetry,
}
