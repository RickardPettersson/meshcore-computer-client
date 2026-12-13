using System.Globalization;
using MeshCore.Contracts;

namespace MeshCore.Web;

/// <summary>One of the routes a route page can show (a heard copy, or a contact's known route), as a link.</summary>
/// <param name="At">When it was heard; null for a contact's known route.</param>
public sealed record RouteTab(string Label, DateTimeOffset? At, string Url, bool Selected);

/// <summary>
/// A line of the hop list and a point of the map, in order: the sender, each hop, this radio.
/// </summary>
/// <param name="Number">The hop number on the map marker; null for the two ends.</param>
/// <param name="Kind">"sender", "self", or the hop's certainty: "Certain", "Probable", "Unknown".</param>
/// <param name="Others">For a probable hop, the other repeaters with the same hash.</param>
/// <param name="DistanceKm">From the last point on the map.</param>
/// <param name="Url">The node's contact page, when it's a contact.</param>
public sealed record RouteStep(
    int? Number, string Name, string Kind, string? Hash, IReadOnlyList<string> Others, double? Latitude, double? Longitude,
    double? DistanceKm, bool TooFar, string? Url)
{
    public bool OnMap => Latitude is not null && Longitude is not null;

    public string Distance => DistanceKm is { } km ? string.Create(CultureInfo.InvariantCulture, $"{km:0.0} km") : "";
}

/// <param name="Title">The page heading.</param>
/// <param name="Signal">The selected route's signal and kind, e.g. "Last hop: -9.5 dB SNR, -77 dBm · flood · matched exactly".</param>
/// <param name="Note">Explains an empty or unusual route.</param>
/// <param name="TraceKey">A contact whose route the Trace route button can measure.</param>
/// <param name="Lines">False when the route isn't known at all: the places are shown, with no line between them.</param>
/// <param name="FarEnd">What the first step is: the sender of a message, or the contact a known route leads to.</param>
public sealed record RouteViewModel(
    string Title, string Subtitle, string BackUrl, string BackLabel, IReadOnlyList<RouteTab> Tabs, IReadOnlyList<RouteStep> Steps,
    string? Signal, string? Note, string TileUrl, string Attribution, string? TraceKey = null, bool Lines = true, string FarEnd = "Sender")
{
    /// <summary>The steps as the map script reads them (data attribute; the CSP allows no inline script).</summary>
    public string MapJson => System.Text.Json.JsonSerializer.Serialize(
        Steps.Select(s => new { s.Number, s.Name, s.Kind, lat = s.Latitude, lon = s.Longitude, s.Url }), Json);

    public bool HasMap => Steps.Any(s => s.OnMap);

    private static readonly System.Text.Json.JsonSerializerOptions Json = new(System.Text.Json.JsonSerializerDefaults.Web);
}

/// <summary>Turns a route from the API into the steps of a route page.</summary>
public static class RouteSteps
{
    /// <param name="contactUrl">The contact page of a public key.</param>
    public static List<RouteStep> From(
        RouteEndResponse? sender, IReadOnlyList<RouteHopResponse> hops, RouteEndResponse self, double? lastLegKm, Func<string, string> contactUrl)
    {
        ArgumentNullException.ThrowIfNull(hops);
        ArgumentNullException.ThrowIfNull(self);
        ArgumentNullException.ThrowIfNull(contactUrl);
        var steps = new List<RouteStep>();
        if (sender is not null)
        {
            steps.Add(new RouteStep(null, sender.Name, "sender", null, [], sender.Latitude, sender.Longitude, null, false,
                sender.PublicKey is { } key ? contactUrl(key) : null));
        }
        var number = 0;
        foreach (var hop in hops)
        {
            number++;
            var node = hop.Node;
            steps.Add(new RouteStep(number, node?.Name ?? "Unknown repeater", hop.Certainty.ToString(), hop.Hash,
                [.. hop.Candidates.Where(c => c.PublicKey != node?.PublicKey).Select(c => c.Name)],
                node?.Latitude, node?.Longitude, hop.DistanceKm, hop.TooFar, node is { IsContact: true } ? contactUrl(node.PublicKey) : null));
        }
        steps.Add(new RouteStep(null, self.Name, "self", null, [], self.Latitude, self.Longitude, lastLegKm, false, null));
        return steps;
    }

    /// <summary>"Last hop: 9.0 dB SNR, -84 dBm · flood · matched exactly".</summary>
    public static string Signal(RouteCopyResponse copy)
    {
        ArgumentNullException.ThrowIfNull(copy);
        return string.Create(CultureInfo.InvariantCulture,
            $"Last hop: {copy.Snr:0.0} dB SNR, {copy.Rssi} dBm · {(copy.Flood ? "flood" : "direct route")} · {(copy.Exact ? "matched exactly" : "matched by sender and time")}");
    }

    /// <summary>The repeater this radio heard a copy from (its last hop), for a sent message's repeats.</summary>
    public static string HeardFrom(RouteCopyResponse copy)
    {
        ArgumentNullException.ThrowIfNull(copy);
        return copy.Hops.Count == 0 ? "no repeater" : copy.Hops[^1].Node?.Name ?? $"unknown repeater {copy.Hops[^1].Hash}";
    }

    /// <summary>"2 hops" etc., for a tab.</summary>
    public static string Hops(int count) => count switch { 0 => "no repeaters", 1 => "1 hop", _ => $"{count} hops" };
}
