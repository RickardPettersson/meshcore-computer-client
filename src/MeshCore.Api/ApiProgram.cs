using MeshCore.Api.Auth;
using MeshCore.Api.Endpoints;
using MeshCore.Api.Hosting;
using MeshCore.Hosting;

namespace MeshCore.Api;

/// <summary>
/// <c>MeshCore.Api</c>: the only program with the TCP connection to the companion radio. It serves the REST API and the
/// live-update hub on two endpoints: <c>Local</c> (127.0.0.1:5081) for your own scripts, and <c>Internal</c>
/// (127.0.0.1:5082) for the website. Public so integration tests can host it with WebApplicationFactory.
/// </summary>
public sealed class ApiProgram
{
    private ApiProgram()
    {
    }

    public static async Task<int> Main(string[] args)
    {
        HostingSetup.UseInvariantCulture();
        if (args.Contains(SelfCheck.Argument))
        {
            return SelfCheck.Run(); // used by the release build: do the native libraries load on this platform?
        }
        if (args.Length > 0 && args[0] == WebsitePasswordCommand.Name)
        {
            return await WebsitePasswordCommand.RunAsync(args); // makes the website password (docs/WEBSITE-PASSWORD.md)
        }

        var builder = WebApplication.CreateBuilder(HostingSetup.Options(args)).AddLocalSettingsFile();
        var dataDirectory = builder.DataDirectory();
        try
        {
            // Secrets in appsettings.json are kept encrypted (enc:v1:...); a plain one is encrypted there on start.
            builder.UseEncryptedSettings(dataDirectory, WebsiteOptions.PasswordKey);
            if (WebsitePassword.Problem(builder.Configuration) is { } problem)
            {
                throw new SettingsException(problem);
            }
        }
        catch (SettingsException ex)
        {
            await Console.Error.WriteLineAsync($"MeshCore.Api can't start: {ex.Message}");
            return 1;
        }
        builder.AddMeshCoreHosting(dataDirectory, websiteHttps: false); // service support and log files
        builder.AddMeshCoreApiServer(dataDirectory);
        builder.TagKestrelEndpoints(); // which port a request came in on: Local (scripts) or Internal (the website)
        builder.AddApiLimits(); // request size, header and timeout limits (S-14)

        var app = builder.Build();
        app.LogEncryptedSettings();
        await app.PrepareMeshCoreApiServerAsync();

        app.UseNoStoreForAuth();
        app.UseExceptionHandler();
        app.UseStatusCodePages();
        // No website here: a page address gets a plain 404, not a redirect to a sign-in page this program doesn't have.
        app.UseWhen(http => !IsApiPath(http.Request.Path), notHere => notHere.Run(http =>
            Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Not found",
                detail: "This is the MeshCore API. Its endpoints are under /api/v1; the website is a separate program.").ExecuteAsync(http)));
        app.UseMeshCoreWebsiteAuth(); // the website password on the internal endpoint, before anything else looks at the caller
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter();
        app.MapMeshCoreApiServer();

        await app.WarnIfNoUsersAsync();
        await app.RunAsync();
        return 0;
    }

    private static bool IsApiPath(PathString path) =>
        path.StartsWithSegments("/api") || path.StartsWithSegments("/healthz")
        || path.StartsWithSegments("/openapi") || path.StartsWithSegments("/scalar");
}
