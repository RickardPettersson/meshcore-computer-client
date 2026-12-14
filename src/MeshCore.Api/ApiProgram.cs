using MeshCore.Data;
using MeshCore.Api.Auth;
using MeshCore.Api.Bridge;
using MeshCore.Api.Endpoints;
using MeshCore.Api.Hosting;
using MeshCore.Hosting;

namespace MeshCore.Api;

/// <summary>
/// <c>MeshCore.Api</c>: the only program with the TCP connection to the companion radio. It serves the REST API and the
/// live-update hub on two endpoints: <c>Local</c> (127.0.0.1:5081) for your own scripts, and <c>Internal</c>
/// (127.0.0.1:5082) for the website. Public so integration tests can host it with WebApplicationFactory.
/// </summary>
public sealed partial class ApiProgram
{
    private ApiProgram()
    {
    }

    public static async Task<int> Main(string[] args)
    {
        HostingSetup.UseInvariantCulture();
        if (args.Contains(SelfCheck.Argument))
        {
            return await SelfCheck.RunAsync(args); // the release build and installs: do the native libraries load, can the database be reached?
        }
        if (args.Length > 0 && args[0] == WebsitePasswordCommand.Name)
        {
            return await WebsitePasswordCommand.RunAsync(args); // makes the website password (docs/WEBSITE-PASSWORD.md)
        }
        if (args.Length > 0 && args[0] == Bridge.BridgePasswordCommand.Name)
        {
            return await Bridge.BridgePasswordCommand.RunAsync(args); // makes the radio bridge's password (docs/BRIDGE-PLAN.md)
        }
        if (args.Length > 0 && args[0] == Import1xCommand.Name)
        {
            return await Import1xCommand.RunAsync(args); // brings a 1.x install's data over (docs/UPGRADE-1X.md)
        }
        if (args.Length > 0 && args[0] == MigrateDatabaseCommand.Name)
        {
            return await MigrateDatabaseCommand.RunAsync(args); // copies the data to another database (docs/DATABASE.md)
        }

        var builder = WebApplication.CreateBuilder(HostingSetup.Options(args, SettingsLocation.Api)).AddLocalSettingsFile();
        if (ContainerMode.IsOn(builder.Configuration))
        {
            // In a pod (K-03): the website's endpoint on the pod's network; the scripts' endpoint stays on loopback, for
            // kubectl port-forward. The environment can still change either.
            ContainerMode.AddDefaults(builder.Configuration, new Dictionary<string, string?>
            {
                [EndpointBinding.InternalUrlKey] = $"http://0.0.0.0:{ContainerMode.Port}",
            });
        }
        var dataDirectory = builder.DataDirectory();
        try
        {
            // Secrets in appsettings.json are kept encrypted (enc:v1:...); a plain one is encrypted there on start.
            builder.UseEncryptedSettings(dataDirectory, WebsiteOptions.PasswordKey, Bridge.BridgeLinkOptions.PasswordKey, DatabaseSettings.PasswordKey,
                KeyCertificate.PasswordKey, Auth.SetupCode.Key);
            try
            {
                var database = builder.Configuration.DatabaseSettings(dataDirectory); // checked here, so a wrong one stops the start with its message
                if (database.Provider == DatabaseProvider.Sqlite && ContainerMode.IsOn(builder.Configuration) && !CanWrite(dataDirectory))
                {
                    throw new SettingsException($"Container mode with SQLite, but the data folder {dataDirectory} can't be written. "
                        + "In a cluster use MySQL (Database__Provider=MySql, see docs/DATABASE.md), or mount a volume there.");
                }
            }
            catch (DatabaseSettingsException ex)
            {
                throw new SettingsException(ex.Message);
            }
            _ = Auth.UsersFile.Read(dataDirectory); // a users file from before 2.4 that can't be read stops the start here
            KeyCertificate.Load(builder.Configuration)?.Dispose(); // a key certificate that can't be used stops it too (K-02)
            if ((WebsitePassword.Problem(builder.Configuration) ?? Bridge.BridgePassword.Problem(builder.Configuration)) is { } problem)
            {
                throw new SettingsException(problem);
            }
            // The radio through the bridge: its endpoint is on, on this computer unless the settings say otherwise.
            if (string.Equals(builder.Configuration["MeshCore:Connection"]?.Trim(), BridgeRadioEndpoint.Name, StringComparison.OrdinalIgnoreCase)
                && !EndpointBinding.BridgeEnabled(builder.Configuration))
            {
                builder.Configuration[EndpointBinding.BridgeUrlKey] = ContainerMode.IsOn(builder.Configuration)
                    ? $"http://0.0.0.0:{ContainerMode.BridgePort}" // the ingress sends /bridge/v1/link here
                    : EndpointBinding.DefaultBridgeUrl;
            }
            // Scripts' port on this computer only; the website's port on the network only over HTTPS (S-15).
            if (EndpointBinding.Problem(builder.Configuration) is { } binding)
            {
                throw new SettingsException(binding);
            }
        }
        catch (SettingsException ex)
        {
            await Console.Error.WriteLineAsync($"MeshCore.Api can't start: {ex.Message}");
            return 1;
        }
        builder.AddMeshCoreHosting(dataDirectory, websiteHttps: false); // service support and log files
        builder.AddMeshCoreApiServer(dataDirectory);
        // Over HTTPS the website's port has the API's own certificate, which the website pins by its thumbprint.
        var internalCertificate = EndpointBinding.InternalIsHttps(builder.Configuration) || EndpointBinding.BridgeIsHttps(builder.Configuration)
            ? InternalCertificate.LoadOrCreate(dataDirectory, builder.Configuration, DateTimeOffset.UtcNow)
            : default((System.Security.Cryptography.X509Certificates.X509Certificate2, bool)?);
        builder.TagKestrelEndpoints(internalCertificate?.Item1); // which port a request came in on: Local (scripts) or Internal (the website)
        builder.AddApiLimits(); // request size, header and timeout limits (S-14)
        builder.Services.WithoutKeyPreload(); // the keys are read when first needed, once the database is there (K-02)

        var app = builder.Build();
        app.LogEncryptedSettings();
        if (internalCertificate is var (certificate, created))
        {
            var thumbprint = InternalCertificate.Thumbprint(certificate);
            LogInternalCertificate(app.Logger, thumbprint, created ? " (new: give it to the website as Web:Api:CertificateThumbprint)" : "");
        }
        await app.PrepareMeshCoreApiServerAsync(dataDirectory);

        app.UseMeshCoreForwardedHeaders(); // container mode: the bridge's and browsers' addresses from the ingress
        app.UseMeshCoreBridgeEndpoint(); // the radio bridge's port: its WebSocket only, with the bridge password
        app.UseNoStoreForAuth();
        app.UseExceptionHandler();
        app.UseStatusCodePages();
        // No website here: a page address gets a plain 404, not a redirect to a sign-in page this program doesn't have.
        app.UseWhen(http => !IsApiPath(http.Request.Path), notHere => notHere.Run(http =>
            Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Not found",
                detail: "This is the MeshCore API. Its endpoints are under /api/v1; the website is a separate program.").ExecuteAsync(http)));
        app.UseMeshCoreWebsiteAuth(); // the website password on the internal endpoint, before anything else looks at the caller
        app.UseDatabaseGate(); // 503 while the database can't be reached yet; /healthz still answers
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter();
        app.MapMeshCoreApiServer();

        await app.RunAsync();
        return 0;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The website's endpoint uses HTTPS with the API's own certificate, SHA-256 thumbprint {Thumbprint}{Note}")]
    private static partial void LogInternalCertificate(ILogger logger, string thumbprint, string note);

    private static bool CanWrite(string folder)
    {
        try
        {
            var probe = Path.Combine(folder, $".write-check-{Guid.NewGuid():N}");
            File.WriteAllBytes(probe, []);
            File.Delete(probe);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsApiPath(PathString path) =>
        path.StartsWithSegments("/api") || path.StartsWithSegments("/healthz")
        || path.StartsWithSegments("/openapi") || path.StartsWithSegments("/scalar");
}
