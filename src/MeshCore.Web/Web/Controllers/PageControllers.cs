using System.Net;
using MeshCore.Protocol;
using MeshCore.Protocol.Binary;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace MeshCore.Web.Controllers;

public sealed class HomeController(MeshApiClient api) : WebController
{
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var device = await api.DeviceAsync(ct);
        var battery = device.State == RadioState.Connected ? await TryAsync(() => api.BatteryAsync(ct)) : null;
        var contacts = await api.ContactsAsync(ct: ct);
        var channels = await api.ChannelsAsync(ct);
        var recent = (await api.ConversationsAsync(ct)).Where(c => c.LastMessage is not null).Take(5).ToList();
        return View(new DashboardViewModel(device, battery, contacts.Length, channels.Length, recent));
    }

    internal static async Task<T?> TryAsync<T>(Func<Task<T>> call) where T : class
    {
        try
        {
            return await call();
        }
        catch (ApiException ex) when (ex.Status is HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout)
        {
            return null; // Radio offline or slow: show the page without live figures.
        }
    }
}

public sealed partial class DeviceController(MeshApiClient api) : WebController
{
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var device = await api.DeviceAsync(ct);
        var online = device.State == RadioState.Connected;
        return View(new DevicePageViewModel(
            device,
            online ? await HomeController.TryAsync(() => api.BatteryAsync(ct)) : null,
            online ? await HomeController.TryAsync(() => api.DeviceTimeAsync(ct)) : null));
    }

    [HttpPost]
    public async Task<IActionResult> Advert(bool flood, string? returnUrl, CancellationToken ct)
    {
        await api.SendAdvertAsync(flood, ct);
        Flash(flood ? "Flood advert sent through the mesh." : "Advert sent to nearby nodes.");
        return Url.IsLocalUrl(returnUrl) ? LocalRedirect(returnUrl) : RedirectToAction(nameof(Index));
    }

    [HttpPost, Authorize(AuthPolicies.Admin)]
    public async Task<IActionResult> SyncTime(CancellationToken ct)
    {
        try
        {
            var time = await api.SyncDeviceTimeAsync(ct);
            Flash($"Radio clock set. Drift is now {time.DriftSeconds:0.0} s.");
        }
        catch (ApiException ex) when (ex.Status == HttpStatusCode.Conflict)
        {
            FlashError("The radio's clock is ahead of this computer, and it won't set its clock backwards.");
        }
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, Authorize(AuthPolicies.Admin)]
    public async Task<IActionResult> Reboot(CancellationToken ct)
    {
        await api.RebootAsync(ct);
        Flash("Reboot sent. The radio will be back in a few seconds and the app reconnects by itself.");
        return RedirectToAction(nameof(Index));
    }
}

public sealed partial class ContactsController(MeshApiClient api, Microsoft.Extensions.Options.IOptions<WebOptions> web) : WebController
{
    /// <summary>
    /// The contacts ticked in the list (<paramref name="id"/>, public keys) on a map, or all of them when none are
    /// ticked. Contacts that don't share a location (0, 0) are counted but can't be shown.
    /// </summary>
    public async Task<IActionResult> Map(string[]? id, CancellationToken ct)
    {
        var contacts = await api.ContactsAsync(ct: ct);
        var picked = id is { Length: > 0 } ? id.ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
        var chosen = picked is null ? contacts : contacts.Where(c => picked.Contains(c.PublicKey)).ToArray();
        var located = chosen.Where(c => MapViewModel.HasLocation(c.Latitude, c.Longitude)).ToList();
        var self = (await HomeController.TryAsync(() => api.DeviceAsync(ct)))?.Node;
        var points = located.Select(c => new MapPoint(c.Name, c.Type.ToString(), c.Latitude, c.Longitude,
                Url.Action(nameof(Details), new { id = c.PublicKey })!, (c.LastHeard ?? c.LastAdvert).ToString("o"), false))
            .ToList();
        if (self is not null && MapViewModel.HasLocation(self.Latitude, self.Longitude))
        {
            points.Add(new MapPoint(self.Name, "This radio", self.Latitude, self.Longitude, Url.Action("Index", "Device")!, null, true));
        }
        return View(new MapViewModel(points, chosen.Length, chosen.Length - located.Count, picked is not null, web.Value.MapTileUrl, web.Value.MapAttribution));
    }

    /// <summary>
    /// How a contact is reached: the route the radio knows to it (<paramref name="route"/> 0), or the route one of its
    /// latest messages came by (1 and up, newest first).
    /// </summary>
    public async Task<IActionResult> Route(string id, int route, CancellationToken ct)
    {
        var r = await api.ContactRouteAsync(id, ct);
        var detailsUrl = Url.Action(nameof(Details), new { id = r.PublicKey })!;
        string ContactUrl(string key) => Url.Action(nameof(Details), new { id = key })!;
        var selected = route is > 0 && route <= r.Heard.Count ? route : 0;
        var tabs = new List<RouteTab> { new("Known route", null, Url.Action(nameof(Route), new { id = r.PublicKey, route = 0 })!, selected == 0) };
        tabs.AddRange(r.Heard.Select((h, i) => new RouteTab($"Message · {RouteSteps.Hops(h.Copy.Hops.Count)}", h.Copy.ReceivedAt,
            Url.Action(nameof(Route), new { id = r.PublicKey, route = i + 1 })!, selected == i + 1)));

        List<RouteStep> steps;
        string? signal = null, note;
        if (selected == 0)
        {
            steps = RouteSteps.From(r.Contact, r.KnownRoute, r.Self, r.KnownRouteLastLegKm, ContactUrl);
            note = !r.HasKnownRoute
                ? $"The radio knows no route to {r.Contact.Name}, so messages to it flood. Its latest messages show how they reached you."
                : r.KnownRoute.Count == 0
                    ? $"{r.Contact.Name} is in direct range: messages to it go straight there."
                    : $"The route the radio uses to reach {r.Contact.Name}, drawn from {r.Contact.Name}'s side. It's known, not measured: Trace route measures each hop now.";
        }
        else
        {
            var copy = r.Heard[selected - 1].Copy;
            steps = RouteSteps.From(r.Contact, copy.Hops, r.Self, copy.LastLegKm, ContactUrl);
            signal = RouteSteps.Signal(copy);
            note = copy.Flood ? null : "It came by a direct route. A direct packet's path is used up on the way, so the repeaters aren't known.";
        }
        return View("Route", new RouteViewModel($"Route to {r.Contact.Name}", r.HasKnownRoute ? $"Known route: {RouteSteps.Hops(r.KnownRoute.Count)}" : "No known route (floods)",
            detailsUrl, $"Back to {r.Contact.Name}", tabs, steps, signal, note, web.Value.MapTileUrl, web.Value.MapAttribution, r.PublicKey,
            Lines: selected > 0 || r.HasKnownRoute, FarEnd: selected == 0 ? "Contact" : "Sender"));
    }

    public async Task<IActionResult> Index(bool removed, CancellationToken ct)
    {
        ViewData["ShowRemoved"] = removed;
        ViewData["Discovered"] = await api.DiscoveredAsync(ct);
        return View(await api.ContactsAsync(removed, ct));
    }

    [HttpPost]
    public async Task<IActionResult> Refresh(CancellationToken ct)
    {
        var contacts = await api.RefreshContactsAsync(ct);
        Flash($"Contact list refreshed from the radio: {contacts.Length} contact(s).");
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, Authorize(AuthPolicies.Admin)]
    public async Task<IActionResult> ResetPath(string key, CancellationToken ct)
    {
        await api.ResetPathAsync(key, ct);
        Flash("Route forgotten. The next message, login or request to this contact will flood to find a new one.");
        return RedirectBack(Url.Action(nameof(Index))!); // back to the list or the contact page, wherever it was pressed
    }

    [HttpPost, Authorize(AuthPolicies.Admin)]
    public async Task<IActionResult> Remove(string key, string name, CancellationToken ct)
    {
        await api.RemoveContactAsync(key, ct);
        Flash($"{name} was removed from the radio. Its message history is kept.");
        return RedirectToAction(nameof(Index));
    }
}

public sealed class ChannelsController(MeshApiClient api) : WebController
{
    public async Task<IActionResult> Index(CancellationToken ct) =>
        View(new ChannelsPageViewModel(await api.ChannelsAsync(ct), (await api.DeviceAsync(ct)).Hardware?.MaxChannels, null));

    /// <summary>Shows a channel's key so it can be shared. Admin only, and only on request.</summary>
    [HttpPost, Authorize(AuthPolicies.Admin)]
    public async Task<IActionResult> Reveal(byte index, CancellationToken ct) =>
        View(nameof(Index), new ChannelsPageViewModel(await api.ChannelsAsync(ct), (await api.DeviceAsync(ct)).Hardware?.MaxChannels, await api.ChannelSecretAsync(index, ct)));

    [HttpGet, Authorize(AuthPolicies.Admin)]
    public async Task<IActionResult> Edit(byte? index, CancellationToken ct)
    {
        var channels = await api.ChannelsAsync(ct);
        if (index is { } i && channels.FirstOrDefault(c => c.Index == i) is { } existing)
        {
            return View(new ChannelEditViewModel { Index = existing.Index, Name = existing.Name });
        }

        var max = (await api.DeviceAsync(ct)).Hardware?.MaxChannels ?? 8;
        var free = Enumerable.Range(0, max).Select(n => (byte)n).Where(n => channels.All(c => c.Index != n)).Cast<byte?>().FirstOrDefault();
        if (free is null)
        {
            FlashError($"All {max} channel slots are in use. Delete one first.");
            return RedirectToAction(nameof(Index));
        }
        return View(new ChannelEditViewModel { Index = free.Value, IsNew = true });
    }

    [HttpPost, Authorize(AuthPolicies.Admin)]
    public async Task<IActionResult> Edit(ChannelEditViewModel model, CancellationToken ct)
    {
        if (!ModelState.IsValid)
        {
            return View(model);
        }
        try
        {
            var secret = string.IsNullOrWhiteSpace(model.SecretHex) ? null : model.SecretHex.Trim();
            if (secret is null && !model.IsNew)
            {
                // Renaming only: keep the existing key, or everyone else in the channel would be cut off.
                secret = (await api.ChannelSecretAsync(model.Index, ct)).SecretHex;
            }
            await api.SetChannelAsync(model.Index, model.Name, secret, ct);
        }
        catch (ApiException ex) when (ex.Status is HttpStatusCode.BadRequest or HttpStatusCode.Conflict)
        {
            ModelState.AddModelError("", ex.Message);
            return View(model);
        }
        Flash(model.IsNew ? $"Channel '{model.Name}' added in slot {model.Index}." : $"Channel '{model.Name}' saved.");
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, Authorize(AuthPolicies.Admin)]
    public async Task<IActionResult> Delete(byte index, string name, CancellationToken ct)
    {
        await api.DeleteChannelAsync(index, ct);
        Flash($"Channel '{name}' deleted from the radio.");
        return RedirectToAction(nameof(Index));
    }
}

/// <summary>
/// Chats. Server-rendered for now: the list, a thread, and a send form (post/redirect/get).
/// Phase 6 makes this live with SignalR.
/// </summary>
public sealed class MessagesController(MeshApiClient api, Microsoft.Extensions.Options.IOptions<WebOptions> web) : WebController
{
    public async Task<IActionResult> Index(CancellationToken ct) => View(await api.ConversationsAsync(ct));

    /// <summary>
    /// The routes a message took: a map and a list of the hops, one heard copy at a time (<paramref name="copy"/>, from 1).
    /// For a channel message this radio sent, its heard repeats. <paramref name="back"/> is the chat it was opened from.
    /// </summary>
    public async Task<IActionResult> Route(long id, int? copy, string? back, CancellationToken ct)
    {
        var route = await api.MessageRouteAsync(id, ct);
        var backUrl = back is not null && Url.IsLocalUrl(back) ? back : Url.Action(nameof(Index))!;
        if (route.Sent)
        {
            return HeardRepeats(route, copy, backUrl);
        }
        var selected = route.Copies.FirstOrDefault(c => c.CopyNumber == copy) ?? (route.Copies.Count > 0 ? route.Copies[0] : null);
        var tabs = route.Copies.Select(c => new RouteTab($"Copy {c.CopyNumber} · {RouteSteps.Hops(c.Hops.Count)}", c.ReceivedAt,
            Url.Action(nameof(Route), new { id, copy = c.CopyNumber, back = backUrl })!, c == selected)).ToList();
        var steps = RouteSteps.From(route.Sender, selected?.Hops ?? [], route.Self, selected?.LastLegKm, ContactUrl);
        string? note = selected switch
        {
            null => "No copy of this message was heard, so its route isn't known. Routes are recorded for messages received " +
                    "while the website's radio is connected, from this version on.",
            { Flood: false } => "It came by a direct route. A direct packet's path is used up on the way, so the repeaters aren't known.",
            _ when route.Sender is { Latitude: null } => $"{route.Sender.Name} shares no location, so the line starts at the first repeater.",
            _ => null,
        };
        var from = route.Sender?.Name ?? "a message";
        var subtitle = route.Copies.Count switch { 0 => "Not heard", 1 => "Heard once", var n => $"Heard {n} times" };
        return View("Route", new RouteViewModel($"Route of {(route.Sender is null ? "a message" : $"a message from {from}")}", subtitle,
            backUrl, "Back to the chat", tabs, steps, selected is null ? null : RouteSteps.Signal(selected), note, web.Value.MapTileUrl, web.Value.MapAttribution));
    }

    /// <summary>
    /// A sent message's heard repeats: each copy is a repeater flooding it on, heard back here, so the route goes from
    /// this radio through the repeaters and back. Tabs name the repeater we heard.
    /// </summary>
    private ViewResult HeardRepeats(MessageRouteResponse route, int? copy, string backUrl)
    {
        var selected = route.Copies.FirstOrDefault(c => c.CopyNumber == copy) ?? (route.Copies.Count > 0 ? route.Copies[0] : null);
        var tabs = route.Copies.Select(c => new RouteTab($"Repeat {c.CopyNumber} · {RouteSteps.HeardFrom(c)}", c.ReceivedAt,
            Url.Action(nameof(Route), new { id = route.MessageId, copy = c.CopyNumber, back = backUrl })!, c == selected)).ToList();
        // Out from this radio (not a contact, so no link) and back to it.
        var steps = RouteSteps.From(route.Self with { PublicKey = null }, selected?.Hops ?? [], route.Self, selected?.LastLegKm, ContactUrl);
        var by = route.Copies.Select(RouteSteps.HeardFrom).Distinct().ToList();
        var subtitle = route.Copies.Count switch
        {
            0 => "No repeat heard",
            1 => $"Heard repeated once, by {by[0]}",
            var n => $"Heard repeated {n} times, by {string.Join(", ", by)}",
        };
        var note = selected is null
            ? "No repeater was heard passing this message on. Repeats are recorded for channel messages sent while the website's radio is " +
              "connected; your radio hears only the repeaters within its own range, so others may still have carried it."
            : "Your message went out from this radio; a repeater flooded it on, and this radio heard that copy. The repeaters " +
              "before the last one passed it on in turn. It shows how far it got, not everyone who received it.";
        return View("Route", new RouteViewModel("Heard repeats of your message", subtitle, backUrl, "Back to the chat", tabs, steps,
            selected is null ? null : RouteSteps.Signal(selected), note, web.Value.MapTileUrl, web.Value.MapAttribution, FarEnd: "You sent it"));
    }

    private string ContactUrl(string key) => Url.Action("Details", "Contacts", new { id = key })!;

    public async Task<IActionResult> Channel(byte id, long? before, CancellationToken ct)
    {
        var channel = (await api.ChannelsAsync(ct)).FirstOrDefault(c => c.Index == id);
        if (channel is null)
        {
            return NotFound();
        }
        var device = await api.DeviceAsync(ct);
        var messages = await api.MessagesAsync(channel: id, before: before, ct: ct);
        var key = Data.ConversationKey.Channel(id);
        var (muted, firstUnread) = await ReadStateAsync(key, messages, before, ct);
        await MarkNewestReadAsync(key, messages, before, ct);
        var limit = ProtocolLimits.MaxChannelTextBytes(device.Node?.Name ?? "");
        var senders = ChatViewModel.SendersFrom(await api.ContactsAsync(ct: ct));
        return View("Chat", new ChatViewModel(key, channel.Name, $"Channel {id}", null, id, messages.Reverse().ToList(), await UserNamesAsync(ct), limit,
            TempData["Draft"] as string, SenderContacts: senders, Images: await api.ImageSettingsAsync(ct), Muted: muted, FirstUnreadId: firstUnread));
    }

    /// <summary>
    /// Where a channel sender's name leads: their private chat when exactly one contact has that name, otherwise a page
    /// explaining how to get them into the contacts (or picking between contacts with the same name).
    /// </summary>
    public async Task<IActionResult> Sender(string? name, byte? channel, CancellationToken ct)
    {
        name = name?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            return RedirectToAction(nameof(Index));
        }
        var sameName = (await api.ContactsAsync(ct: ct)).Where(c => string.Equals(c.Name.Trim(), name, StringComparison.Ordinal)).ToList();
        if (sameName.Count == 1)
        {
            return RedirectToAction(nameof(Direct), new { id = sameName[0].PublicKey });
        }
        var device = await api.DeviceAsync(ct);
        var connected = device.State == RadioState.Connected;
        var heard = connected ? await HomeController.TryAsync(() => api.DiscoveredAsync(ct)) ?? [] : [];
        return View(new SenderHelpViewModel(name, channel, sameName,
            [.. heard.Where(h => string.Equals(h.Name.Trim(), name, StringComparison.Ordinal))],
            device.Node?.Preferences.ManualAddContacts, connected, IsAdmin));
    }

    public async Task<IActionResult> Direct(string id, long? before, CancellationToken ct)
    {
        var contact = await api.ContactAsync(id, ct);
        var messages = await api.MessagesAsync(contact: contact.KeyPrefix, before: before, ct: ct);
        var key = Data.ConversationKey.Direct(contact.KeyPrefix);
        var (muted, firstUnread) = await ReadStateAsync(key, messages, before, ct);
        await MarkNewestReadAsync(key, messages, before, ct);
        var subtitle = contact.Hops is { } h ? $"{h} hop(s)" : "route unknown (floods)";
        var cli = IsAdmin && contact.Type is AdvertType.Repeater or AdvertType.Room;
        return View("Chat", new ChatViewModel(key, contact.Name, subtitle, contact.PublicKey, null, messages.Reverse().ToList(), await UserNamesAsync(ct),
            ProtocolLimits.MaxTextBytes, TempData["Draft"] as string, cli, Images: await api.ImageSettingsAsync(ct), Muted: muted, FirstUnreadId: firstUnread));
    }

    /// <summary>
    /// Sends a message. With JavaScript (<c>X-Requested-With: fetch</c>) it answers with JSON and the page updates live;
    /// without, it's a classic post/redirect/get.
    /// A message longer than the limit goes out as several, split between words (<see cref="TextSplitter"/>), a second apart:
    /// each part then has its own send time, so every app shows them in order. The JSON answer is then a list.
    /// If a part fails, what wasn't sent comes back (<c>remaining</c>, or the draft) to send again.
    /// </summary>
    [HttpPost]
    public async Task<IActionResult> Send(string? contact, byte? channel, string text, bool cli, CancellationToken ct)
    {
        var ajax = Request.Headers.XRequestedWith == "fetch";
        text ??= "";
        var commands = contact is not null && cli; // a CLI command is never split
        var parts = commands ? [text] : TextSplitter.Split(text, await TextLimitAsync(contact, text, ct));
        if (parts.Count > TextSplitter.MaxParts)
        {
            return SendFailed($"The message is too long: it would take {parts.Count} messages, and the most is {TextSplitter.MaxParts}.",
                HttpStatusCode.BadRequest, text);
        }

        var sent = new List<MessageResponse>();
        try
        {
            foreach (var part in parts)
            {
                if (sent.Count > 0)
                {
                    await Task.Delay(PartPause, ct);
                }
                sent.Add(commands
                    ? await api.CliAsync(contact!, part, ct)
                    : contact is not null
                    ? await api.SendDirectAsync(contact, part, ct)
                    : await api.SendChannelAsync(channel ?? 0, part, ct));
            }
            if (ajax)
            {
                return sent.Count == 1 ? Json(sent[0], MeshApiClient.Json) : Json(sent, MeshApiClient.Json);
            }
            return BackToChat();
        }
        catch (ApiException ex) when (ex.Status is HttpStatusCode.BadRequest or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout or HttpStatusCode.Conflict)
        {
            return sent.Count == 0
                ? SendFailed(ex.Message, ex.Status, text)
                : SendFailed($"Sent {sent.Count} of {parts.Count} parts; the rest wasn't sent: {ex.Message}", ex.Status, string.Join(' ', parts.Skip(sent.Count)));
        }

        IActionResult SendFailed(string error, HttpStatusCode status, string remaining)
        {
            if (ajax)
            {
                return StatusCode((int)status, new { error, remaining });
            }
            FlashError(error);
            TempData["Draft"] = remaining; // Don't lose what they typed.
            return BackToChat();
        }

        IActionResult BackToChat() =>
            contact is not null ? RedirectToAction(nameof(Direct), new { id = contact }) : RedirectToAction(nameof(Channel), new { id = channel ?? 0 });
    }

    /// <summary>The pause between the parts of a split message: their send times are whole seconds.</summary>
    private static readonly TimeSpan PartPause = TimeSpan.FromSeconds(1);

    /// <summary>The byte budget of one message: the radio puts our node name and ": " in front of a channel message.</summary>
    private async Task<int> TextLimitAsync(string? contact, string text, CancellationToken ct)
    {
        const int shortestChannelLimit = ProtocolLimits.MaxTextBytes - (ProtocolLimits.NameSize - 1) - 2;
        if (contact is not null || Utf8.ByteCount(text) <= shortestChannelLimit)
        {
            return ProtocolLimits.MaxTextBytes; // short enough for any node name: no need to ask the radio for ours
        }
        var device = await api.DeviceAsync(ct);
        return Math.Max(ProtocolLimits.MaxChannelTextBytes(device.Node?.Name ?? ""), 4);
    }

    /// <summary>
    /// Called by the chat page's image button: uploads the photo through the API and answers with its short link,
    /// which the page puts into the message box. Always JSON (the button needs JavaScript).
    /// </summary>
    [HttpPost]
    [RequestSizeLimit(ImageLimits.MaxRequestBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = ImageLimits.MaxRequestBytes)]
    public async Task<IActionResult> UploadImage(IFormFile? file, CancellationToken ct)
    {
        if (file is null || file.Length == 0)
        {
            return BadRequest(new { error = "Choose an image first." });
        }
        try
        {
            await using var stream = file.OpenReadStream();
            // How long it stays online is the platform's setting (Settings → Photos), not the page's.
            var uploaded = await api.UploadImageAsync(stream, file.FileName, file.ContentType, expires: null, ct);
            return Json(uploaded, MeshApiClient.Json);
        }
        catch (ApiException ex) when ((int)ex.Status is >= 400 and < 600)
        {
            var message = ex.Status == HttpStatusCode.TooManyRequests ? "Too many uploads. Wait a few minutes and try again." : ex.Message;
            return StatusCode((int)ex.Status, new { error = message });
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return StatusCode(StatusCodes.Status504GatewayTimeout, new { error = "The upload took too long. Try a smaller image or try again." });
        }
    }

    /// <summary>Called by the chat page when new messages are seen while it's open.</summary>
    [HttpPost]
    public async Task<IActionResult> MarkRead(string key, long messageId, CancellationToken ct)
    {
        if (!Data.ConversationKey.TryParse(key, out _, out _, out _))
        {
            return BadRequest();
        }
        await api.MarkReadAsync(key, messageId, ct);
        return NoContent();
    }

    /// <summary>Mutes or unmutes a chat for the signed-in user: muted chats stay out of the unread badge and show no pop-ups.</summary>
    [HttpPost]
    public async Task<IActionResult> Mute(string key, bool muted, CancellationToken ct)
    {
        if (!Data.ConversationKey.TryParse(key, out _, out _, out _))
        {
            return BadRequest();
        }
        await api.MuteAsync(key, muted, ct);
        Flash(muted
            ? "Chat muted. New messages here no longer show in the unread count or as pop-ups; open the chat to see what's new."
            : "Chat unmuted. New messages here count as unread again.");
        return RedirectBack(Url.Action(nameof(Index))!);
    }

    /// <summary>Messages newer than <paramref name="after"/>, for catching up after the live connection drops.</summary>
    [HttpGet]
    public async Task<IActionResult> Updates(string key, long after, CancellationToken ct)
    {
        if (!Data.ConversationKey.TryParse(key, out _, out var prefix, out var channel))
        {
            return BadRequest();
        }
        return Json(await api.MessagesAfterAsync(prefix, channel, after, ct), MeshApiClient.Json);
    }

    /// <summary>Total unread for the signed-in user (keeps the navigation badge exact).</summary>
    [HttpGet]
    public async Task<IActionResult> UnreadCount(CancellationToken ct) =>
        Json(new { total = (await api.ConversationsAsync(ct)).Sum(c => c.Muted ? 0 : c.Unread) });

    /// <summary>The chat list, without the page around it (the live script swaps it in when something changes).</summary>
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct) => PartialView("_ConversationList", await api.ConversationsAsync(ct));

    /// <summary>Whether the chat is muted, and where its unread messages start, as it was before this visit marks it read.</summary>
    private async Task<(bool Muted, long? FirstUnreadId)> ReadStateAsync(string key, MessageResponse[] newestFirst, long? before, CancellationToken ct)
    {
        var chat = (await api.ConversationsAsync(ct)).FirstOrDefault(c => c.Key == key);
        return (chat?.Muted ?? false, before is null ? ChatViewModel.FirstUnread(newestFirst, chat?.Unread ?? 0) : null);
    }

    private async Task MarkNewestReadAsync(string key, MessageResponse[] newestFirst, long? before, CancellationToken ct)
    {
        // Only when looking at the latest page; paging back through history doesn't change what's unread.
        if (before is null && newestFirst.Length > 0)
        {
            await api.MarkReadAsync(key, newestFirst[0].Id, ct);
        }
    }

    /// <summary>Who sent our outgoing messages. Only Admins may list users, so others see "you" / "another user".</summary>
    private async Task<IReadOnlyDictionary<string, string>> UserNamesAsync(CancellationToken ct)
    {
        if (IsAdmin)
        {
            return (await api.UsersAsync(ct)).ToDictionary(u => u.Id, u => u.Username);
        }
        var me = User.FindFirst(MeshClaims.UserId)?.Value;
        return me is null ? new Dictionary<string, string>() : new Dictionary<string, string> { [me] = User.Identity!.Name! };
    }
}

/// <summary>Account settings for everyone, user management for Admins.</summary>
public sealed class SettingsController(MeshApiClient api) : WebController
{
    public async Task<IActionResult> Index(CancellationToken ct) => View(await api.MeAsync(ct));

    [Authorize(AuthPolicies.Admin)]
    public async Task<IActionResult> Users(CancellationToken ct) => View(await api.UsersAsync(ct));

    /// <summary>How long shared photos stay online, for everyone: shown to all, changed by an Admin.</summary>
    [HttpGet]
    public async Task<IActionResult> Photos(CancellationToken ct) => View(await api.ImageSettingsAsync(ct));

    [HttpPost, Authorize(AuthPolicies.Admin)]
    public async Task<IActionResult> Photos(string defaultExpiry, CancellationToken ct)
    {
        try
        {
            var settings = await api.SetImageSettingsAsync(defaultExpiry, ct);
            Flash($"Shared photos are now {ImageExpiries.Describe(settings.DefaultExpiry)}. Photos already shared keep their time.");
        }
        catch (ApiException ex) when (ex.Status == HttpStatusCode.BadRequest)
        {
            FlashError(ex.Message);
        }
        return RedirectToAction(nameof(Photos));
    }

    [HttpGet, Authorize(AuthPolicies.Admin)]
    public IActionResult CreateUser() => View(new CreateUserViewModel());

    [HttpPost, Authorize(AuthPolicies.Admin)]
    public async Task<IActionResult> CreateUser(CreateUserViewModel model, CancellationToken ct)
    {
        if (!ModelState.IsValid)
        {
            return View(model);
        }
        try
        {
            var user = await api.CreateUserAsync(model.Username, model.TemporaryPassword, model.Role, ct);
            Flash($"User '{user.Username}' added. Give them the temporary password; they'll choose their own at first sign-in.");
            return RedirectToAction(nameof(Users));
        }
        catch (ApiException ex) when (ex.Status is HttpStatusCode.BadRequest or HttpStatusCode.Conflict)
        {
            ModelState.AddModelError("", ex.Message);
            return View(model);
        }
    }

    [HttpPost, Authorize(AuthPolicies.Admin)]
    public async Task<IActionResult> UpdateUser(string id, UserRole? role, bool? enabled, CancellationToken ct)
    {
        var user = await api.UpdateUserAsync(id, role, enabled, ct);
        Flash($"'{user.Username}' is now {(user.Enabled ? "enabled" : "disabled")} ({user.Role}).");
        return RedirectToAction(nameof(Users));
    }

    [HttpPost, Authorize(AuthPolicies.Admin)]
    public async Task<IActionResult> ResetPassword(string id, string temporaryPassword, CancellationToken ct)
    {
        var user = await api.ResetPasswordAsync(id, temporaryPassword, ct);
        Flash($"Temporary password set for '{user.Username}'. They've been signed out and must choose a new one.");
        return RedirectToAction(nameof(Users));
    }

    [HttpPost, Authorize(AuthPolicies.Admin)]
    public async Task<IActionResult> DeleteUser(string id, string username, CancellationToken ct)
    {
        await api.DeleteUserAsync(id, ct);
        Flash($"User '{username}' deleted.");
        return RedirectToAction(nameof(Users));
    }
}
