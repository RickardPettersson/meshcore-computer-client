using MeshCore.Data;
using MeshCore.Api.Auth;
using MeshCore.Api.Radio;
using MeshCore.Protocol;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace MeshCore.Api.Endpoints;

/// <summary>
/// Battery history of "my devices": this radio plus the contacts marked as yours, checked once an hour.
/// A check without an answer is kept too, so you can tell a flat battery from a device that's gone for another reason.
/// </summary>
[ApiController]
[Route("api/v1")]
[Tags("Battery")]
public sealed class BatteryController(MeshStore store, MeshRadio radio, BatteryLogService logger, IOptions<BatteryLogOptions> options,
    IHostApplicationLifetime lifetime, TimeProvider time) : ControllerBase
{
    /// <summary>Marks a contact as "my device" (its battery gets logged) or not. Each check is one small packet per hour.</summary>
    [HttpPut("contacts/{key}/mine"), Authorize(AuthPolicies.Admin)]
    public async Task<ActionResult<ContactResponse>> SetMine(string key, SetMineRequest request, CancellationToken ct)
    {
        if (!await store.SetMineAsync(key, request.Mine, ct))
        {
            return NotFound();
        }
        var contacts = await store.GetContactsAsync(includeRemoved: true, ct);
        return ContactResponse.From(contacts.First(c => string.Equals(c.PublicKey, key, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>This radio and every contact marked as yours, with their latest battery check.</summary>
    [HttpGet("battery")]
    public async Task<IEnumerable<MyDeviceResponse>> Devices(CancellationToken ct)
    {
        var latest = await store.GetLatestBatteryReadingsAsync(ct);
        var contacts = await store.GetContactsAsync(includeRemoved: true, ct);
        return [Self(latest), .. contacts.Where(c => c.IsMine).Select(c => Make(c.PublicKey, c.Name, c.Type, false, latest))];
    }

    /// <summary>One device's checks over the last <paramref name="days"/> days (1–90), oldest first.</summary>
    [HttpGet("battery/{node}")]
    public async Task<ActionResult<BatteryHistoryResponse>> History(string node, [FromQuery] int days = 7, CancellationToken ct = default)
    {
        var latest = await store.GetLatestBatteryReadingsAsync(ct);
        MyDeviceResponse? device;
        if (string.Equals(node, BatteryReadingEntity.Self, StringComparison.OrdinalIgnoreCase))
        {
            device = Self(latest);
        }
        else
        {
            var key = node.ToLowerInvariant();
            var contact = (await store.GetContactsAsync(includeRemoved: true, ct)).FirstOrDefault(c => c.PublicKey == key);
            device = contact is null ? null : Make(contact.PublicKey, contact.Name, contact.Type, false, latest);
        }
        if (device is null)
        {
            return NotFound();
        }
        var since = time.GetUtcNow() - TimeSpan.FromDays(Math.Clamp(days, 1, 90));
        var readings = await store.GetBatteryReadingsAsync(device.Node, since, ct);
        return new BatteryHistoryResponse(device, since, [.. readings.Select(BatteryReadingResponse.From)], options.Value.Interval);
    }

    /// <summary>Checks every device now instead of waiting for the next hour. Runs in the background; a few seconds per device.</summary>
    [HttpPost("battery/check"), Authorize(AuthPolicies.Admin)]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    public IActionResult CheckNow()
    {
        var stopping = lifetime.ApplicationStopping;
        _ = Task.Run(() => logger.RunOnceAsync(stopping), stopping);
        return Accepted();
    }

    private MyDeviceResponse Self(IReadOnlyDictionary<string, (BatteryReadingEntity Latest, BatteryReadingEntity? LastAnswer)> latest)
    {
        var self = radio.Status.Self;
        return Make(BatteryReadingEntity.Self, self?.Name ?? "This radio", self?.Type ?? AdvertType.Chat, true, latest);
    }

    private static MyDeviceResponse Make(string node, string name, AdvertType type, bool isSelf,
        IReadOnlyDictionary<string, (BatteryReadingEntity Latest, BatteryReadingEntity? LastAnswer)> latest) =>
        latest.TryGetValue(node, out var l)
            ? new(node, name, type, isSelf, BatteryReadingResponse.From(l.Latest), l.LastAnswer is { } a ? BatteryReadingResponse.From(a) : null)
            : new(node, name, type, isSelf, null, null);
}
