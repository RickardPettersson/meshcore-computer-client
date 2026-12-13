using MeshCore.Protocol;

namespace MeshCore.Contracts;

// ---- Route map (Phase 10) ---------------------------------------------------------

/// <summary>How sure the route map is of a hop.</summary>
public enum HopCertainty
{
    /// <summary>Only one known repeater has this hash.</summary>
    Certain,

    /// <summary>Several have it; the chosen one fits the route best (shown dashed, with the others listed).</summary>
    Probable,

    /// <summary>No known repeater has it: a gap in the line ("unknown repeater").</summary>
    Unknown,
}

/// <summary>A repeater or room server a hop may be.</summary>
/// <param name="Latitude">Null when it shares no position.</param>
/// <param name="IsContact">A contact (perhaps removed since), not only heard advertising.</param>
public sealed record RouteNodeResponse(
    string PublicKey, string Name, AdvertType Type, double? Latitude, double? Longitude, DateTimeOffset? LastHeard, bool IsContact);

/// <summary>One end of a route: the sender or this radio. Null coordinates mean it isn't on the map.</summary>
/// <param name="PublicKey">The node's key when known (a sender found among contacts, or this radio).</param>
public sealed record RouteEndResponse(string Name, double? Latitude, double? Longitude, string? PublicKey);

/// <summary>One hop: the repeater it most likely was, and every candidate.</summary>
/// <param name="Hash">The path hash as lowercase hex: the first 1–3 bytes of the repeater's public key.</param>
/// <param name="Node">The chosen repeater; null when <see cref="HopCertainty.Unknown"/>.</param>
/// <param name="Candidates">Every known repeater with this hash, the chosen one first.</param>
/// <param name="DistanceKm">From the last point on the map before this hop, when both have a position.</param>
/// <param name="TooFar">Longer than <c>RouteMap:MaxHopKm</c>: the best guess, but no candidate fitted.</param>
public sealed record RouteHopResponse(
    string Hash, HopCertainty Certainty, RouteNodeResponse? Node, IReadOnlyList<RouteNodeResponse> Candidates, double? DistanceKm, bool TooFar);

/// <summary>One heard copy of a message and the path it took.</summary>
/// <param name="CopyNumber">1 for the first copy heard.</param>
/// <param name="Snr">Signal-to-noise ratio of the last hop, in dB.</param>
/// <param name="Rssi">Signal strength of the last hop, in dBm.</param>
/// <param name="Flood">Flooded (the path lists the repeaters); false for a direct route, whose path arrives used up.</param>
/// <param name="HashSize">Bytes per path hash (1–3), chosen by the sender.</param>
/// <param name="Exact">Matched exactly (channel messages, decrypted); false when matched by sender and timing.</param>
/// <param name="Hops">From the sender's side to the repeater this radio heard.</param>
/// <param name="LastLegKm">From the last point on the map to this radio, when both have a position.</param>
public sealed record RouteCopyResponse(
    int CopyNumber, DateTimeOffset ReceivedAt, double Snr, int Rssi, bool Flood, int HashSize, bool Exact,
    IReadOnlyList<RouteHopResponse> Hops, double? LastLegKm);

/// <summary>
/// The routes a message took: one per heard copy. Empty when none was heard. For a received message, from the sender to
/// this radio. For one this radio sent (<paramref name="Sent"/>), its <i>heard repeats</i>: each copy is a repeater
/// flooding it on, heard back here, so the route goes from this radio out through the repeaters and back.
/// </summary>
/// <param name="Sender">The sender, placed on the map when it's a contact with a position; this radio for a sent message.</param>
/// <param name="Sent">This radio sent the message (a channel message): the copies are its heard repeats.</param>
public sealed record MessageRouteResponse(
    long MessageId, RouteEndResponse? Sender, RouteEndResponse Self, IReadOnlyList<RouteCopyResponse> Copies, bool Sent = false);

/// <summary>A route recently heard from a contact: the first copy of one of its messages.</summary>
public sealed record HeardRouteResponse(long MessageId, RouteCopyResponse Copy);

/// <summary>How a contact is reached, and how its messages recently reached us.</summary>
/// <param name="HasKnownRoute">The radio knows a route to it (<c>out_path</c>); without one, messages to it flood.</param>
/// <param name="KnownRoute">That route, from the contact's side to us ("known route, not measured"). Empty when it's a
/// direct neighbour or no route is known.</param>
/// <param name="Heard">Routes of its latest messages that have one, newest first.</param>
public sealed record ContactRouteResponse(
    string PublicKey, RouteEndResponse Contact, RouteEndResponse Self, bool HasKnownRoute, IReadOnlyList<RouteHopResponse> KnownRoute,
    double? KnownRouteLastLegKm, IReadOnlyList<HeardRouteResponse> Heard);
