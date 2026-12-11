using MeshCore.Host.Api;
using MeshCore.Host.Hosting;
using MeshCore.Host.Realtime;
using MeshCore.Host.Web;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.JwtBearer;

// Until S-09 this is the combined app: the API (MeshCore.Api) and the website (MeshCore.Web) in one program, as in 1.x.
// Each also runs on its own; see docs/RUN-LOCAL.md.
HostingSetup.UseInvariantCulture(); // times are rendered in UTC and shown in each viewer's own time zone by site.js

if (args.Contains(SelfCheck.Argument))
{
    Environment.Exit(SelfCheck.Run()); // used by the release build: do the native libraries load on this platform?
}

var builder = WebApplication.CreateBuilder(HostingSetup.Options(args));
var dataDirectory = builder.DataDirectory();

// ---- Hosting: service support, log files, HTTPS ---------------------------------
var https = builder.AddMeshCoreHosting(dataDirectory);

// ---- The API: storage, radio, auth, REST, images, live updates ------------------
builder.AddMeshCoreApiServer(dataDirectory);

// ---- Website (MVC Backend-for-Frontend over the API) -------------------------
builder.Services.AddMeshCoreWeb(builder.Configuration);

// Two front doors in one program: /api/* accepts ONLY bearer tokens (never the cookie, so a signed-in browser can't be
// tricked into calling the API from another site), everything else uses the website's cookie. The API's sign-in rate
// limit covers the website's pages here, in its own bucket.
const string bearerOrCookie = "BearerOrCookie";
builder.Services.AddAuthentication(o =>
    {
        o.DefaultScheme = bearerOrCookie;
        o.DefaultChallengeScheme = bearerOrCookie;
    })
    .AddPolicyScheme(bearerOrCookie, "Bearer for /api, cookie for the website", o =>
        o.ForwardDefaultSelector = http => http.Request.Path.StartsWithSegments("/api")
            ? JwtBearerDefaults.AuthenticationScheme
            : CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie();

var app = builder.Build();

await app.PrepareMeshCoreApiServerAsync();
app.LogHttps(https);

// The API listens on loopback (5081) and the website on the LAN (5080 for HTTP, 5443 for HTTPS). With SeparatePorts
// each is only served on its own ports, so the API can't be reached through the website.
var webOptions = app.Configuration.GetSection(WebOptions.SectionName).Get<WebOptions>() ?? new WebOptions();
var apiPort = WebSetup.PortOf(app.Configuration["Kestrel:Endpoints:Api:Url"]);
var webPort = WebSetup.PortOf(app.Configuration["Kestrel:Endpoints:Web:Url"]);
var separatePorts = webOptions.SeparatePorts && apiPort is not null && webPort is not null && apiPort != webPort;
string[] webHosts = https.Enabled ? [$"*:{webPort}", $"*:{https.Options.Port}"] : [$"*:{webPort}"];

static bool IsApi(HttpContext http) => http.Request.Path.StartsWithSegments("/api");

// API: problem+json errors. Website: friendly error pages.
app.UseWhen(IsApi, api => api.UseExceptionHandler().UseStatusCodePages());
app.UseWhen(http => !IsApi(http), web =>
{
    if (!app.Environment.IsDevelopment())
    {
        web.UseExceptionHandler("/Account/Error");
    }
    web.UseStatusCodePagesWithReExecute("/Account/Status/{0}");
});
app.UseMeshCoreSecurityHeaders();
app.UseMeshCoreHttpsRedirect(https, separatePorts ? webPort : null);
app.UseStaticFiles();
if (separatePorts)
{
    // The API isn't served on the website's ports. Say so, instead of the 401 the fallback auth policy would give.
    app.UseWhen(http => IsApi(http) && http.Connection.LocalPort != apiPort, notHere => notHere.Run(http =>
        Results.Problem(
            statusCode: StatusCodes.Status404NotFound,
            title: "The REST API isn't on this port",
            detail: $"The website doesn't serve /api. Use the API port ({apiPort}, this computer only) with a bearer token, "
                  + "or the website's own pages, e.g. Device → Flood advert.").ExecuteAsync(http)));
}
app.UseRouting(); // Explicit, after the status-code pages, so re-executed error pages are routed.
app.UseMeshCoreSetupGate();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

var api = app.MapMeshCoreApiServer(); // also maps the website's controllers: MapControllers maps them all
var webEndpoints = app.MapControllerRoute("default", "{controller=Home}/{action=Index}/{id?}");
var webHub = app.MapHub<MeshHub>(MeshHub.WebPath);

if (separatePorts)
{
    api.Controllers.RequireHost($"*:{apiPort}");
    api.Health.RequireHost($"*:{apiPort}");
    api.Hub.RequireHost($"*:{apiPort}");
    webEndpoints.RequireHost(webHosts);
    webHub.RequireHost(webHosts);
}

await app.WarnIfNoUsersAsync();
await app.RunAsync();

/// <summary>Entry point; public so integration tests can host the app with WebApplicationFactory.</summary>
public partial class Program;
