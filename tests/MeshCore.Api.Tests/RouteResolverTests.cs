using MeshCore.Api.Radio;
using MeshCore.Api.RouteMap;
using MeshCore.Contracts;
using MeshCore.Client;
using MeshCore.Data;
using MeshCore.Protocol;
using Microsoft.Extensions.Options;
using MeshCore.Simulator;

namespace MeshCore.Api.Tests;

/// <summary>Turning path hashes into repeaters (R-06): certain, unknown, and shared hashes settled by geography.</summary>
public class RouteResolverTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);

    private static KnownNode Repeater(string key, string name, double? lat, double? lon, int? heardDaysAgo = 1, AdvertType type = AdvertType.Repeater) =>
        new(key.PadRight(64, '0'), name, type, lat, lon, heardDaysAgo is { } d ? Now.AddDays(-d) : null, IsContact: true);

    private static readonly RouteEnd Sender = new("Alice", 59.0, 18.0);
    private static readonly RouteEnd Self = new("Me", 59.5, 18.0);

    private static ResolvedRoute Resolve(RouteEnd? sender, RouteEnd self, params (string Hash, KnownNode[] Candidates)[] hops) =>
        RouteResolver.Resolve([.. hops.Select(h => h.Hash)], [.. hops.Select(h => (IReadOnlyList<KnownNode>)h.Candidates)], sender, self, 100, Now);

    [Fact]
    public void A_chain_of_unique_hashes_is_certain_with_the_distance_of_each_hop()
    {
        var a = Repeater("a1", "A", 59.1, 18.0);
        var b = Repeater("b2", "B", 59.3, 18.0);

        var route = Resolve(Sender, Self, ("a1", [a]), ("B2", [b]));

        Assert.Equal([HopCertainty.Certain, HopCertainty.Certain], route.Hops.Select(h => h.Certainty));
        Assert.Equal([a, b], route.Hops.Select(h => h.Node));
        Assert.Equal(["a1", "b2"], route.Hops.Select(h => h.Hash));
        Assert.Equal(11.1, route.Hops[0].DistanceKm!.Value, 1); // 0.1° of latitude
        Assert.Equal(22.2, route.Hops[1].DistanceKm!.Value, 1);
        Assert.Equal(22.2, route.LastLegKm!.Value, 1);
        Assert.All(route.Hops, h => Assert.False(h.TooFar));
    }

    [Fact]
    public void A_shared_hash_is_settled_by_the_shortest_route()
    {
        var near = Repeater("50aa", "On the way", 59.25, 18.02);
        var far = Repeater("50bb", "Far away", 61.5, 15.0);

        var route = Resolve(Sender, Self, ("50", [far, near]));

        var hop = Assert.Single(route.Hops);
        Assert.Equal(HopCertainty.Probable, hop.Certainty);
        Assert.Equal(near, hop.Node);
        Assert.Equal([near, far], hop.Candidates); // the chosen one first, then the others
    }

    [Fact]
    public void Each_hop_is_chosen_for_the_whole_chain_not_on_its_own()
    {
        // Hop 1 "x": X1 is nearer the sender, but X2 sits next to the only "y" candidate. The whole chain via X2 is shorter.
        var x1 = Repeater("01", "X1", 59.05, 18.0);
        var x2 = Repeater("01aa", "X2", 59.1, 18.6);
        var y = Repeater("02", "Y", 59.15, 18.65);

        var route = Resolve(Sender, new RouteEnd("Me", 59.2, 18.7), ("01", [x1, x2]), ("02", [y]));

        Assert.Equal([x2, y], route.Hops.Select(h => h.Node));
    }

    [Fact]
    public void A_candidate_that_needs_a_hop_over_the_limit_loses_to_a_longer_route_within_it()
    {
        // Sender and us are 155 km apart. "Short cut" is 5 km from the sender, but then 150 km from us: over 100.
        // "Middle" makes the route 2 km longer, with both hops within the limit.
        var shortCut = Repeater("50aa", "Short cut", 59.045, 18.0);
        var middle = Repeater("50bb", "Middle", 59.7, 18.25);
        var self = new RouteEnd("Me", 60.4, 18.0);

        var route = Resolve(Sender, self, ("50", [shortCut, middle]));

        Assert.Equal(middle, route.Hops[0].Node);
        Assert.False(route.Hops[0].TooFar);
    }

    [Fact]
    public void A_certain_hop_over_the_limit_is_kept_and_flagged()
    {
        var far = Repeater("77", "Mountain", 60.5, 18.0); // 167 km from the sender

        var route = Resolve(Sender, Self, ("77", [far]));

        Assert.Equal(HopCertainty.Certain, route.Hops[0].Certainty);
        Assert.Equal(far, route.Hops[0].Node);
        Assert.True(route.Hops[0].TooFar);
    }

    [Fact]
    public void An_unknown_hash_is_a_gap_and_the_next_distance_spans_it()
    {
        var b = Repeater("b2", "B", 59.3, 18.0);

        var route = Resolve(Sender, Self, ("3f", []), ("b2", [b]));

        Assert.Equal(HopCertainty.Unknown, route.Hops[0].Certainty);
        Assert.Null(route.Hops[0].Node);
        Assert.Empty(route.Hops[0].Candidates);
        Assert.Null(route.Hops[0].DistanceKm);
        Assert.Equal(33.4, route.Hops[1].DistanceKm!.Value, 1); // from the sender, across the gap
    }

    [Fact]
    public void Between_equal_choices_the_repeater_heard_more_recently_wins()
    {
        var old = Repeater("50aa", "Heard last year", 59.25, 18.0, heardDaysAgo: 300);
        var recent = Repeater("50bb", "Heard today", 59.25, 18.0, heardDaysAgo: 0);
        var never = Repeater("50cc", "Never heard", 59.25, 18.0, heardDaysAgo: null);

        Assert.Equal(recent, Resolve(Sender, Self, ("50", [old, never, recent])).Hops[0].Node);
    }

    [Fact]
    public void A_repeater_with_a_position_in_range_beats_one_without()
    {
        var unplaced = Repeater("50aa", "No position", null, null, heardDaysAgo: 0);
        var placed = Repeater("50bb", "On the map", 59.25, 18.0, heardDaysAgo: 30);

        var route = Resolve(Sender, Self, ("50", [unplaced, placed]));

        Assert.Equal(placed, route.Hops[0].Node);
    }

    [Fact]
    public void Without_any_positions_the_most_recently_heard_wins_and_there_are_no_distances()
    {
        var a = Repeater("50aa", "A", null, null, heardDaysAgo: 5);
        var b = Repeater("50bb", "B", null, null, heardDaysAgo: 1);

        var route = Resolve(null, new RouteEnd("Me", null, null), ("50", [a, b]));

        Assert.Equal(b, route.Hops[0].Node);
        Assert.Null(route.Hops[0].DistanceKm);
        Assert.Null(route.LastLegKm);
    }

    [Fact]
    public void Haversine_distance_matches_a_known_value()
    {
        // Stockholm to Gothenburg as the crow flies: 396.9 km (worked out separately with Python).
        Assert.InRange(RouteResolver.Km((59.3293, 18.0686), (57.7089, 11.9746)), 396, 398);
    }

    [Fact]
    public async Task The_simulators_routes_resolve_to_its_repeaters_with_companions_never_candidates()
    {
        // The simulator's contacts, through the real directory: Hilltop and Harbour share the 1-byte hash 50.
        await using var db = await TestDb.CreateAsync();
        var store = new MeshStore(db);
        await using (var client = new MeshCoreClient(new SimulatedRadio(TimeSpan.FromHours(1), TimeProvider.System),
            new MeshCoreClientOptions { CommandTimeout = TimeSpan.FromSeconds(2) }))
        {
            await client.ConnectAsync();
            await store.SaveContactsAsync(await client.GetContactsAsync(), fullList: true);
        }
        var resolver = new RouteResolver(new NodeDirectory(db), Options.Create(new RouteMapOptions()), TimeProvider.System);
        var alice = new RouteEnd("Alice", 59.316, 18.024);
        var bob = new RouteEnd("Bob", 59.348, 18.072);
        var self = new RouteEnd("Simulator", 59.329323, 18.068581);

        var viaRidge = await resolver.ResolveAsync(["60", "50"], alice, self);   // Alice → Ridge → Hilltop
        var viaHarbour = await resolver.ResolveAsync(["50"], alice, self);       // Alice → Harbour
        var bobs = await resolver.ResolveAsync(["50"], bob, self);               // Bob → Hilltop
        var twoByte = await resolver.ResolveAsync(["6061", "5051"], alice, self);
        var gap = await resolver.ResolveAsync(["3f", "90"], alice, self);        // a repeater we don't know, then Tower
        var island = await resolver.ResolveAsync(["90", "a0"], bob, self);       // Tower, then Island (no position)
        var companion = await resolver.ResolveAsync(["10"], bob, self);          // Alice's hash: she doesn't forward

        Assert.Equal(["Ridge RPT", "Hilltop RPT"], viaRidge.Hops.Select(h => h.Node?.Name));
        Assert.Equal([HopCertainty.Certain, HopCertainty.Probable], viaRidge.Hops.Select(h => h.Certainty));
        Assert.Equal(["Hilltop RPT", "Harbour RPT"], viaRidge.Hops[1].Candidates.Select(c => c.Name));
        Assert.Equal("Harbour RPT", viaHarbour.Hops[0].Node?.Name);
        Assert.Equal("Hilltop RPT", bobs.Hops[0].Node?.Name);
        Assert.Equal([HopCertainty.Certain, HopCertainty.Certain], twoByte.Hops.Select(h => h.Certainty)); // 2-byte hashes don't collide
        Assert.Equal([HopCertainty.Unknown, HopCertainty.Certain], gap.Hops.Select(h => h.Certainty));
        Assert.Equal("Island RPT", island.Hops[1].Node?.Name);
        Assert.False(island.Hops[1].Node!.HasPosition);
        Assert.NotNull(island.LastLegKm); // from Tower, the last point on the map
        Assert.Equal(HopCertainty.Unknown, companion.Hops[0].Certainty);
    }
}
