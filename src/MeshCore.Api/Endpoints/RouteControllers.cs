using MeshCore.Api.Radio;
using MeshCore.Api.RouteMap;
using MeshCore.Contracts;
using Microsoft.AspNetCore.Mvc;

namespace MeshCore.Api.Endpoints;

/// <summary>The route map: which repeaters a message went through, and how a contact is reached.</summary>
[ApiController]
[Tags("Routes")]
public sealed class RoutesController(MeshRadio radio, RouteService routes) : ControllerBase
{
    /// <summary>
    /// The routes a message took: one per heard copy, each hop resolved to a repeater where possible. For a channel
    /// message this radio sent, its heard repeats (sent is true): repeaters flooding it on, heard back here. Copies is
    /// empty when none was heard (messages from before the route map, direct messages sent, or ones received while the
    /// app was disconnected).
    /// </summary>
    [HttpGet("api/v1/messages/{id:long}/route")]
    [ProducesResponseType<MessageRouteResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<MessageRouteResponse>> MessageRoute(long id, CancellationToken ct) =>
        await routes.GetMessageRouteAsync(id, ct) is { } route ? route : NotFound();

    /// <summary>
    /// How a contact is reached: the route the radio knows to it (shown from the contact's side, not measured), and the
    /// routes of its latest messages.
    /// </summary>
    /// <param name="key">Full public key, or a unique prefix of at least 12 hex characters.</param>
    [HttpGet("api/v1/contacts/{key}/route")]
    [ProducesResponseType<ContactRouteResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ContactRouteResponse>> ContactRoute(string key, CancellationToken ct)
    {
        if (key.Length < 12 || !key.All(Uri.IsHexDigit))
        {
            return NotFound();
        }
        var matches = (await radio.Store.GetContactsAsync(includeRemoved: true, ct))
            .Where(c => c.PublicKey.StartsWith(key.ToLowerInvariant(), StringComparison.Ordinal)).ToList();
        return matches.Count == 1 && await routes.GetContactRouteAsync(matches[0], ct) is { } route ? route : NotFound();
    }
}
