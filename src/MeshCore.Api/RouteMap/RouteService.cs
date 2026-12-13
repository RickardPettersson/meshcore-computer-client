using MeshCore.Api.Radio;
using MeshCore.Contracts;
using MeshCore.Data;
using MeshCore.Protocol.Models;

namespace MeshCore.Api.RouteMap;

/// <summary>Builds the route answers of the REST API: stored copies, resolved to repeaters, with both ends placed.</summary>
public sealed class RouteService(MeshRadio radio, NodeDirectory directory, RouteResolver resolver)
{
    /// <summary>How many of a contact's recent routes <see cref="GetContactRouteAsync"/> returns.</summary>
    public const int HeardRoutes = 5;

    /// <summary>The routes a message took, or null when there's no such message.</summary>
    public async Task<MessageRouteResponse?> GetMessageRouteAsync(long id, CancellationToken cancellationToken = default)
    {
        if (await radio.Store.GetMessageAsync(id, cancellationToken) is not { } message)
        {
            return null;
        }
        var nodes = await directory.GetAllAsync(cancellationToken);
        var self = Self();
        var sent = message.Direction == MessageDirection.Outgoing;
        var sender = sent ? self : SenderOf(message, nodes); // a sent message's repeats go out from here and come back
        var copies = await CopiesAsync(message.Id, sender, self, cancellationToken);
        return new MessageRouteResponse(message.Id, sender, self, copies, sent);
    }

    /// <summary>A contact's known route and its recently heard ones, or null when there's no such contact.</summary>
    public async Task<ContactRouteResponse?> GetContactRouteAsync(ContactEntity contact, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(contact);
        var end = new RouteEndResponse(contact.Name, Lat(contact.Latitude, contact.Longitude), Lon(contact.Latitude, contact.Longitude), contact.PublicKey);
        var self = Self();

        // out_path is the route from us to the contact; shown from the contact's side to us, like a received message.
        var pathLength = new PathLength(contact.OutPathLength);
        var known = !pathLength.IsNone;
        IReadOnlyList<RouteHopResponse> hops = [];
        double? lastLeg = null;
        if (known)
        {
            var size = pathLength.HashSize;
            var hashes = Enumerable.Range(0, Math.Min(pathLength.HopCount, contact.OutPath.Length / Math.Max(size, 1)))
                .Select(i => Convert.ToHexStringLower(contact.OutPath.AsSpan(i * size, size))).Reverse().ToList();
            var route = await resolver.ResolveAsync(hashes, ToEnd(end), ToEnd(self), cancellationToken);
            hops = [.. route.Hops.Select(ToResponse)];
            lastLeg = route.LastLegKm;
        }

        var heard = new List<HeardRouteResponse>();
        foreach (var message in await radio.Store.GetLatestRoutedFromAsync(contact.KeyPrefix, HeardRoutes, cancellationToken))
        {
            var copies = await CopiesAsync(message.Id, end, self, cancellationToken);
            if (copies.Count > 0)
            {
                heard.Add(new HeardRouteResponse(message.Id, copies[0]));
            }
        }
        return new ContactRouteResponse(contact.PublicKey, end, self, known, hops, lastLeg, heard);
    }

    private async Task<List<RouteCopyResponse>> CopiesAsync(long messageId, RouteEndResponse? sender, RouteEndResponse self, CancellationToken cancellationToken)
    {
        var copies = new List<RouteCopyResponse>();
        foreach (var copy in await radio.Store.GetMessageRoutesAsync(messageId, cancellationToken))
        {
            var pathLength = new PathLength(copy.PathLength);
            var size = Math.Max(pathLength.HashSize, 1);
            var hashes = Enumerable.Range(0, copy.Path.Length / size).Select(i => Convert.ToHexStringLower(copy.Path.AsSpan(i * size, size))).ToList();
            var route = await resolver.ResolveAsync(hashes, sender is null ? null : ToEnd(sender), ToEnd(self), cancellationToken);
            var flood = (RouteType)copy.RouteType is RouteType.Flood or RouteType.TransportFlood;
            copies.Add(new RouteCopyResponse(copy.CopyNumber, copy.ReceivedAt, copy.Snr, copy.Rssi, flood, pathLength.HashSize, copy.Exact,
                [.. route.Hops.Select(ToResponse)], route.LastLegKm));
        }
        return copies;
    }

    /// <summary>
    /// The sender: for a direct message the contact with that key prefix; for a channel message the one known node with
    /// that name (channel messages carry only a name). Not found: the name alone, not on the map.
    /// </summary>
    private static RouteEndResponse? SenderOf(MessageEntity message, IReadOnlyList<KnownNode> nodes)
    {
        KnownNode? node = null;
        if (message.Kind == MessageKind.Direct && message.ContactKeyPrefix is { } prefix)
        {
            node = nodes.FirstOrDefault(n => n.PublicKey.StartsWith(prefix, StringComparison.Ordinal));
        }
        else if (message.SenderName is { } name)
        {
            var named = nodes.Where(n => string.Equals(n.Name, name, StringComparison.Ordinal)).ToList();
            var contacts = named.Where(n => n.IsContact).ToList();
            node = contacts.Count == 1 ? contacts[0] : contacts.Count == 0 && named.Count == 1 ? named[0] : null;
        }
        var label = node?.Name ?? message.SenderName ?? message.ContactKeyPrefix;
        return label is null ? null : new RouteEndResponse(label, node?.Latitude, node?.Longitude, node?.PublicKey);
    }

    private RouteEndResponse Self() => radio.Status.Self is { } self
        ? new RouteEndResponse(self.Name, Lat(self.Latitude, self.Longitude), Lon(self.Latitude, self.Longitude), self.PublicKey.Hex)
        : new RouteEndResponse("This radio", null, null, null);

    /// <summary>(0, 0) is MeshCore's "no location".</summary>
    private static double? Lat(double lat, double lon) => lat == 0 && lon == 0 ? null : lat;

    private static double? Lon(double lat, double lon) => lat == 0 && lon == 0 ? null : lon;

    private static RouteEnd ToEnd(RouteEndResponse end) => new(end.Name, end.Latitude, end.Longitude, end.PublicKey);

    private static RouteHopResponse ToResponse(ResolvedHop hop) => new(
        hop.Hash, hop.Certainty, hop.Node is null ? null : ToResponse(hop.Node), [.. hop.Candidates.Select(ToResponse)], hop.DistanceKm, hop.TooFar);

    private static RouteNodeResponse ToResponse(KnownNode node) =>
        new(node.PublicKey, node.Name, node.Type, node.Latitude, node.Longitude, node.LastHeard, node.IsContact);
}
