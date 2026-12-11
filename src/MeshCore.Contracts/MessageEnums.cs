// Shared between MeshCore.Api and MeshCore.Web (Phase 9, task S-01): plain records, no behaviour.
// Mapping from storage and radio types (From methods) lives in the API: MeshCore.Api/Endpoints/ContractMappings.cs.

// Also used by MeshCore.Data, which stores them as integers.
namespace MeshCore.Data;

public enum MessageKind
{
    Direct = 0,
    Channel = 1,
}

public enum MessageDirection
{
    Incoming = 0,
    Outgoing = 1,
}

/// <summary>Delivery state of an outgoing message. Incoming messages are always <see cref="None"/>.</summary>
public enum DeliveryStatus
{
    None = 0,

    /// <summary>Stored, being handed to the radio.</summary>
    Sending = 1,

    /// <summary>The radio transmitted it. Final state for channel messages, which have no ACKs.</summary>
    Sent = 2,

    /// <summary>The recipient acknowledged it (direct messages only).</summary>
    Delivered = 3,

    /// <summary>No ACK before the radio's estimated timeout. It may still have arrived.</summary>
    NotConfirmed = 4,

    /// <summary>The radio rejected it or wasn't connected.</summary>
    Failed = 5,
}
