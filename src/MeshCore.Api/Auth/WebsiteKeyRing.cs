using System.Xml.Linq;
using MeshCore.Data;

namespace MeshCore.Api.Auth;

/// <summary>One key ring element as the website sends and gets it.</summary>
public sealed record WebsiteKeyElement(string Name, string Xml);

/// <summary>
/// The website's Data Protection keys, kept by the API in its own key ring in the database (KUBERNETES-PLAN K-02), so
/// the website keeps no files and its replicas share one ring. Only the website itself (the website password, on the
/// internal endpoint) may read or add them; the keys arrive already encrypted when the website has a key certificate,
/// or DPAPI on Windows.
/// </summary>
public static class WebsiteKeyRing
{
    public const string Path = "/api/v1/website/keys";

    public static IEndpointConventionBuilder MapWebsiteKeyRing(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var group = app.MapGroup(Path)
            .RequireAuthorization(p => p.RequireAuthenticatedUser().RequireClaim(MeshClaims.Role, MeshRoles.Website))
            .ExcludeFromDescription();

        group.MapGet("", async (KeyRingTables tables, CancellationToken ct) =>
            Results.Ok((await tables.ReadAsync(KeyRingNames.Website, ct)).Select(e => new WebsiteKeyElement(e.Name, e.Xml))));

        group.MapPost("", async (WebsiteKeyElement element, KeyRingTables tables, CancellationToken ct) =>
        {
            var stored = new KeyRingElement(element?.Name ?? "", element?.Xml ?? "");
            try
            {
                KeyRingTables.CheckElement(stored);
                _ = XElement.Parse(stored.Xml);
            }
            catch (Exception ex) when (ex is ArgumentException or System.Xml.XmlException)
            {
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Not a key ring element",
                    detail: $"Send a name of 1 to {KeyRingTables.MaxNameLength} characters and XML of at most {KeyRingTables.MaxXmlLength} characters.");
            }
            return await tables.AddAsync(KeyRingNames.Website, stored, ct)
                ? Results.NoContent()
                : Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Already stored",
                    detail: "The website's key ring already has an element by that name; elements are never replaced.");
        });
        return group;
    }
}
