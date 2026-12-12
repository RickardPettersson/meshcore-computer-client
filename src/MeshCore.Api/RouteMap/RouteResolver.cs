using MeshCore.Api.Radio;
using MeshCore.Data;
using Microsoft.Extensions.Options;

namespace MeshCore.Api.RouteMap;

/// <summary>One end of a route: the sender, or this radio. A null position means the end isn't on the map.</summary>
public sealed record RouteEnd(string Name, double? Latitude, double? Longitude, string? PublicKey = null)
{
    public bool HasPosition => Latitude is not null && Longitude is not null;
}

/// <summary>How sure the resolver is of a hop.</summary>
public enum HopCertainty
{
    /// <summary>Only one known repeater has this hash.</summary>
    Certain,

    /// <summary>Several have it; <see cref="ResolvedHop.Node"/> is the one that fits the route best.</summary>
    Probable,

    /// <summary>No known repeater has it: a gap in the line.</summary>
    Unknown,
}

/// <summary>One hop of a route, turned from a hash into a repeater where possible.</summary>
/// <param name="Hash">The path hash as lowercase hex (1–3 bytes).</param>
/// <param name="Node">The chosen repeater, or null when <see cref="HopCertainty.Unknown"/>.</param>
/// <param name="Candidates">Every known repeater with this hash, the chosen one first.</param>
/// <param name="DistanceKm">From the last point on the map before this hop (the sender or an earlier hop), when both have a position.</param>
/// <param name="TooFar">The hop is longer than <see cref="RouteMapOptions.MaxHopKm"/>: no candidate fitted, this is still the best guess.</param>
public sealed record ResolvedHop(string Hash, HopCertainty Certainty, KnownNode? Node, IReadOnlyList<KnownNode> Candidates, double? DistanceKm, bool TooFar);

/// <summary>A route from the sender through its hops to this radio.</summary>
/// <param name="LastLegKm">From the last point on the map to this radio, when both have a position.</param>
public sealed record ResolvedRoute(RouteEnd? Sender, IReadOnlyList<ResolvedHop> Hops, RouteEnd Self, double? LastLegKm);

/// <summary>
/// Turns a path (hashes in order, from the sender's side to the repeater this radio heard) into repeaters
/// (<c>docs/ROUTE-MAP-PLAN.md</c> §3):
/// <list type="number">
/// <item>The candidates for a hash are the known repeaters and room servers whose public key starts with it. Companions
/// don't forward, so they're never candidates.</item>
/// <item>One candidate: certain. None: unknown.</item>
/// <item>Several: the chain with the shortest total distance from the sender to this radio wins (a Viterbi search over
/// the candidates), hops longer than <see cref="RouteMapOptions.MaxHopKm"/> are avoided, and between equally good
/// choices the repeater heard more recently wins.</item>
/// </list>
/// </summary>
public sealed class RouteResolver(NodeDirectory directory, IOptions<RouteMapOptions> options, TimeProvider time)
{
    /// <summary>Resolves <paramref name="hopHashes"/> against the node directory.</summary>
    public async Task<ResolvedRoute> ResolveAsync(IReadOnlyList<string> hopHashes, RouteEnd? sender, RouteEnd self, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hopHashes);
        var candidates = new List<IReadOnlyList<KnownNode>>(hopHashes.Count);
        var cache = new Dictionary<string, IReadOnlyList<KnownNode>>(StringComparer.Ordinal);
        foreach (var hash in hopHashes)
        {
            var key = hash.ToLowerInvariant();
            if (!cache.TryGetValue(key, out var found))
            {
                found = [.. (await directory.FindByHashAsync(key, cancellationToken).ConfigureAwait(false)).Where(n => n.CanForward)];
                cache[key] = found;
            }
            candidates.Add(found);
        }
        return Resolve(hopHashes, candidates, sender, self, options.Value.MaxHopKm, time.GetUtcNow());
    }

    /// <summary>The resolving itself, given each hop's candidates (repeaters and room servers with that hash).</summary>
    public static ResolvedRoute Resolve(
        IReadOnlyList<string> hopHashes, IReadOnlyList<IReadOnlyList<KnownNode>> candidates, RouteEnd? sender, RouteEnd self, double maxHopKm, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(hopHashes);
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(self);
        if (hopHashes.Count != candidates.Count)
        {
            throw new ArgumentException("One list of candidates per hop is needed.", nameof(candidates));
        }

        var chosen = Choose(candidates, sender, self, maxHopKm, now);

        // Distances along the chosen chain, skipping points that aren't on the map.
        var hops = new List<ResolvedHop>(hopHashes.Count);
        (double Lat, double Lon)? last = sender is { HasPosition: true } ? (sender.Latitude!.Value, sender.Longitude!.Value) : null;
        for (var i = 0; i < hopHashes.Count; i++)
        {
            var node = chosen[i];
            double? distance = null;
            if (node is { HasPosition: true })
            {
                var here = (node.Latitude!.Value, node.Longitude!.Value);
                if (last is { } from)
                {
                    distance = Km(from, here);
                }
                last = here;
            }
            var others = candidates[i].Where(c => c != node).OrderBy(c => c.Name, StringComparer.CurrentCulture);
            var ordered = node is null ? [.. others] : new List<KnownNode> { node }.Concat(others).ToList();
            var certainty = candidates[i].Count switch
            {
                0 => HopCertainty.Unknown,
                1 => HopCertainty.Certain,
                _ => HopCertainty.Probable,
            };
            hops.Add(new ResolvedHop(hopHashes[i].ToLowerInvariant(), certainty, node, ordered, distance, distance > maxHopKm));
        }
        double? lastLeg = last is { } l && self.HasPosition ? Km(l, (self.Latitude!.Value, self.Longitude!.Value)) : null;
        return new ResolvedRoute(sender, hops, self, lastLeg);
    }

    /// <summary>
    /// Viterbi over the hops: each state is a candidate, with the last point on the map so far (an unplaced candidate
    /// carries the previous one forward). Cost is the distance travelled, plus a penalty for each hop over the limit and
    /// for each unplaced candidate, plus a tiny one for repeaters not heard lately.
    /// </summary>
    private static KnownNode?[] Choose(IReadOnlyList<IReadOnlyList<KnownNode>> candidates, RouteEnd? sender, RouteEnd self, double maxHopKm, DateTimeOffset now)
    {
        var overLimitPenalty = maxHopKm * 100; // any route within the limit beats one that breaks it
        var unplacedPenalty = maxHopKm / 2;    // a placed candidate within range beats one we can't place

        double Leg((double Lat, double Lon)? from, (double Lat, double Lon)? to)
        {
            if (from is not { } a || to is not { } b)
            {
                return 0;
            }
            var d = Km(a, b);
            return d > maxHopKm ? d + overLimitPenalty : d;
        }

        double Recency(KnownNode node) =>
            node.LastHeard is { } heard ? Math.Clamp((now - heard).TotalDays, 0, 365) * 0.001 : 0.5; // never heard ranks last

        static (double Lat, double Lon)? Place(KnownNode node) => node.HasPosition ? (node.Latitude!.Value, node.Longitude!.Value) : null;

        var start = sender is { HasPosition: true } ? (sender.Latitude!.Value, sender.Longitude!.Value) : ((double, double)?)null;
        var states = new List<(KnownNode? Node, double Cost, (double, double)? Last, int Back)[]>();
        var previous = new[] { ((KnownNode?)null, 0.0, start, -1) };

        foreach (var hop in candidates)
        {
            if (hop.Count == 0)
            {
                // Unknown hop: one empty state per previous state, keeping its cost and last point.
                var carried = previous.Select((p, i) => ((KnownNode?)null, p.Item2, p.Item3, i)).ToArray();
                states.Add(carried);
                previous = carried;
                continue;
            }

            var current = new (KnownNode?, double, (double, double)?, int)[hop.Count];
            for (var c = 0; c < hop.Count; c++)
            {
                var node = hop[c];
                var place = Place(node);
                var best = (Cost: double.PositiveInfinity, Last: ((double, double)?)null, Back: -1);
                for (var p = 0; p < previous.Length; p++)
                {
                    var (_, cost, last, _) = previous[p];
                    var step = place is null ? unplacedPenalty : Leg(last, place);
                    var total = cost + step + Recency(node);
                    if (total < best.Cost)
                    {
                        best = (total, place ?? last, p);
                    }
                }
                current[c] = (node, best.Cost, best.Last, best.Back);
            }
            states.Add(current);
            previous = current;
        }

        // The last hop is the repeater this radio heard: it should be within range of us.
        var end = self.HasPosition ? (self.Latitude!.Value, self.Longitude!.Value) : ((double, double)?)null;
        var finalIndex = 0;
        var finalCost = double.PositiveInfinity;
        for (var p = 0; p < previous.Length; p++)
        {
            var total = previous[p].Item2 + Leg(previous[p].Item3, end);
            if (total < finalCost)
            {
                (finalCost, finalIndex) = (total, p);
            }
        }

        var chosen = new KnownNode?[candidates.Count];
        var index = finalIndex;
        for (var i = candidates.Count - 1; i >= 0; i--)
        {
            var state = states[i][index];
            chosen[i] = state.Item1;
            index = state.Item4;
        }
        return chosen;
    }

    /// <summary>Great-circle distance in km (haversine, mean Earth radius).</summary>
    public static double Km((double Lat, double Lon) a, (double Lat, double Lon) b)
    {
        const double R = 6371.0088;
        static double Rad(double d) => d * Math.PI / 180;
        var dLat = Rad(b.Lat - a.Lat);
        var dLon = Rad(b.Lon - a.Lon);
        var h = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) + Math.Cos(Rad(a.Lat)) * Math.Cos(Rad(b.Lat)) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return 2 * R * Math.Asin(Math.Min(1, Math.Sqrt(h)));
    }
}
