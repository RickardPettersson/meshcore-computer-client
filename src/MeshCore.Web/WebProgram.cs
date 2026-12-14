using MeshCore.Hosting;
using MeshCore.Web;

namespace MeshCore.Web;

/// <summary>
/// <c>MeshCore.Web</c>: the website. It has no radio and no database; it reaches everything through the API program
/// (<c>Web:ApiBaseUrl</c>, by default the API's internal endpoint <c>http://127.0.0.1:5082</c>). It listens on the LAN on
/// 5080 (HTTP) and 5443 (HTTPS). Public so integration tests can host it with WebApplicationFactory.
/// </summary>
public sealed class WebProgram
{
    private WebProgram()
    {
    }

    public static async Task<int> Main(string[] args)
    {
        HostingSetup.UseInvariantCulture(); // times are rendered in UTC and shown in each viewer's own time zone by site.js
        if (args.Contains(WebSelfCheck.Argument))
        {
            return WebSelfCheck.Run(); // used by the release build
        }
        if (args.Length > 0 && args[0] == ApiPasswordCommand.Name)
        {
            return await ApiPasswordCommand.RunAsync(args); // stores the website password (docs/WEBSITE-PASSWORD.md)
        }

        var builder = WebApplication.CreateBuilder(HostingSetup.Options(args, SettingsLocation.Web)).AddLocalSettingsFile();
        if (ContainerMode.IsOn(builder.Configuration))
        {
            // In a pod (K-03): plain HTTP on the pod's network; the ingress has the certificate. HTTPS on the LAN is off.
            ContainerMode.AddDefaults(builder.Configuration, new Dictionary<string, string?>
            {
                ["Kestrel:Endpoints:Web:Url"] = $"http://0.0.0.0:{ContainerMode.Port}",
                ["Web:Https:Enabled"] = "false",
            });
        }
        var dataDirectory = builder.DataDirectory("Web:DataDirectory");
        try
        {
            // Secrets in appsettings.json are kept encrypted (enc:v1:...); a plain one is encrypted there on start.
            builder.UseEncryptedSettings(dataDirectory, WebApiOptions.PasswordKey, "Web:Https:CertificatePassword", KeyCertificate.PasswordKey);
            KeyCertificate.Load(builder.Configuration)?.Dispose(); // a key certificate that can't be used stops the start (K-02)
            if (WebSetup.ApiLinkProblem(builder.Configuration) is { } link)
            {
                throw new SettingsException(link);
            }
        }
        catch (SettingsException ex)
        {
            await Console.Error.WriteLineAsync($"MeshCore.Web can't start: {ex.Message}");
            return 1;
        }
        var https = builder.AddMeshCoreHosting(dataDirectory); // service support, log files, HTTPS on the LAN
        builder.Services.AddMeshCoreWeb(builder.Configuration);
        builder.Services.AddMeshCoreWebAuth(builder.Configuration, dataDirectory);
        builder.Services.AddMeshCoreLiveUpdates(builder.Configuration); // /hubs/mesh, fed by the relay from the API's hub
        builder.Services.WithoutKeyPreload(); // the keys are read from the API when first needed, not while it may be starting (K-02)

        var app = builder.Build();
        app.LogEncryptedSettings();
        app.LogHttps(https);

        if (!app.Environment.IsDevelopment())
        {
            app.UseExceptionHandler("/Account/Error");
        }
        app.UseMeshCoreForwardedHeaders(); // container mode: the browser's address and https from the ingress
        app.UseStatusCodePagesWithReExecute("/Account/Status/{0}");
        app.UseMeshCoreSecurityHeaders();
        app.UseMeshCoreApiUnreachablePage(); // the API program is down or starting: say so and retry, don't fail
        app.UseMeshCoreHttpsRedirect(https, webHttpPort: null);
        app.UseStaticFiles();
        // The REST API is another program. Say so, instead of sending the caller to the sign-in page.
        app.UseWhen(http => http.Request.Path.StartsWithSegments("/api"), notHere => notHere.Run(http =>
            Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "The REST API isn't on this port",
                detail: "The website doesn't serve /api. Use the API program (port 5081 on its own computer) with a bearer token, "
                      + "or the website's own pages, e.g. Device → Flood advert.").ExecuteAsync(http)));
        app.UseRouting(); // Explicit, after the status-code pages, so re-executed error pages are routed.
        app.UseMeshCoreSetupGate();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter();

        // For the cluster's probes (K-03): the website runs. Not whether the API answers: a pod restart wouldn't fix that.
        app.MapGet("/healthz", () => Results.Ok(new { State = "Running" })).AllowAnonymous();
        app.MapControllers();
        app.MapControllerRoute("default", "{controller=Home}/{action=Index}/{id?}");
        app.MapHub<LiveHub>(MeshHubNames.WebPath);

        await app.RunAsync();
        return 0;
    }
}
