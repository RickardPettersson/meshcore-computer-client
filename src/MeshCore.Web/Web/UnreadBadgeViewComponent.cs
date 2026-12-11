using Microsoft.AspNetCore.Mvc;

namespace MeshCore.Web;

/// <param name="Total">Unread messages in chats that aren't muted.</param>
/// <param name="MutedKeys">Comma-separated keys of the muted chats, so live.js shows no pop-ups for them.</param>
public sealed record UnreadBadgeModel(int Total, string MutedKeys);

/// <summary>Total unread messages for the signed-in user, next to "Chats" in the navigation. Kept live by live.js.</summary>
public sealed class UnreadBadgeViewComponent(MeshApiClient api) : ViewComponent
{
    public async Task<IViewComponentResult> InvokeAsync()
    {
        // Shown in both the sidebar and the tab bar: ask the API once per request.
        const string key = "UnreadTotal";
        if (!HttpContext.Items.TryGetValue(key, out var cached))
        {
            try
            {
                var chats = await api.ConversationsAsync(HttpContext.RequestAborted);
                cached = new UnreadBadgeModel(chats.Sum(c => c.Muted ? 0 : c.Unread), string.Join(',', chats.Where(c => c.Muted).Select(c => c.Key)));
            }
            catch (Exception ex) when (ex is ApiException or ApiUnreachableException)
            {
                cached = new UnreadBadgeModel(0, "");
            }
            HttpContext.Items[key] = cached;
        }
        return View((UnreadBadgeModel)cached!);
    }
}
