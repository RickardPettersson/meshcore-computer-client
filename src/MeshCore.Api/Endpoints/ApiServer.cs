using MeshCore.Data;
using MeshCore.Api.Auth;
using MeshCore.Api.Bridge;
using MeshCore.Api.Hosting;
using MeshCore.Hosting;
using MeshCore.Api.Images;
using MeshCore.Api.Radio;
using MeshCore.Api.Realtime;
using Microsoft.EntityFrameworkCore;

namespace MeshCore.Api.Endpoints;

/// <summary>The endpoints the API maps, so the app can limit them to its own ports.</summary>
public sealed record ApiEndpoints(IEndpointConventionBuilder Controllers, IEndpointConventionBuilder Hub, IEndpointConventionBuilder Health);

/// <summary>
/// Everything the API needs: storage, the radio connection, auth, the REST controllers, images and the live-update hub.
/// <c>MeshCore.Api</c> runs it.
/// </summary>
public static class ApiServer
{
    /// <summary>The API's data folder (database, users, keys, logs): <c>MeshCore:DataDirectory</c>, created if needed.</summary>
    public static string DataDirectory(this WebApplicationBuilder builder) => builder.DataDirectory("MeshCore:DataDirectory");

    public static void AddMeshCoreApiServer(this WebApplicationBuilder builder, string dataDirectory)
    {
        ArgumentNullException.ThrowIfNull(builder);

        // ---- Configuration ----------------------------------------------------------
        builder.Services.AddOptions<RadioOptions>()
            .Bind(builder.Configuration.GetSection(RadioOptions.SectionName))
            .Validate(o => o.ReconnectDelays.Length > 0, "MeshCore:ReconnectDelays needs at least one value.")
            .ValidateOnStart();

        // ---- Storage ------------------------------------------------------------------
        builder.Services.AddMeshDatabase(builder.Configuration.DatabaseSettings(dataDirectory));
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<NodeDirectory>();
        builder.Services.AddOptions<RouteMapOptions>()
            .Bind(builder.Configuration.GetSection(RouteMapOptions.SectionName))
            .Validate(o => o.Retention >= TimeSpan.FromDays(1), "RouteMap:Retention must be at least a day.")
            .Validate(o => o.MaxHopKm is > 0 and <= 1000, "RouteMap:MaxHopKm must be between 0 and 1000.")
            .ValidateOnStart();
        builder.Services.AddSingleton<RouteMatcher>();
        builder.Services.AddSingleton<AdvertListener>();
        builder.Services.AddSingleton<MeshCore.Api.RouteMap.RouteResolver>();
        builder.Services.AddSingleton<MeshCore.Api.RouteMap.RouteService>();
        builder.Services.AddHostedService<DatabaseWatch>(); // a database lost while running: 503 and retries, never a stop
        builder.Services.AddHostedService<RouteRetentionService>();

        // ---- Radio --------------------------------------------------------------------
        builder.Services.AddSingleton(new UnsavedMessages(dataDirectory)); // messages the database refused, until it's back
        builder.Services.AddSingleton<MeshRadio>();
        builder.Services.AddSingleton<RadioConnectionService>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<RadioConnectionService>());

        // Battery history of "my devices": checked once an hour.
        builder.Services.AddOptions<BatteryLogOptions>()
            .Bind(builder.Configuration.GetSection(BatteryLogOptions.SectionName))
            .Validate(o => o.Interval >= TimeSpan.FromSeconds(10), "BatteryLog:Interval must be at least 10 seconds.")
            .ValidateOnStart();
        builder.Services.AddSingleton<BatteryLogService>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<BatteryLogService>());

        var consoleChat = builder.Configuration.GetValue<bool?>("MeshCore:ConsoleChat")
                          ?? (Environment.UserInteractive && !Console.IsInputRedirected);
        if (consoleChat)
        {
            builder.Services.AddHostedService<ConsoleChatService>();
        }

        // ---- Auth, REST API, images, live updates ---------------------------------------
        builder.Services.AddMeshCoreAuth(builder.Configuration);
        builder.Services.AddMeshCoreApi();
        builder.Services.AddMeshCoreImages(builder.Configuration);
        builder.Services.AddMeshCoreRealtime();
        builder.Services.AddMeshCoreBridgeLink(builder.Configuration);
    }

    /// <summary>
    /// The <c>Database</c> settings (docs/DATABASE-PLAN.md), with <c>Database:Password</c> already decrypted.
    /// </summary>
    /// <exception cref="DatabaseSettingsException">A setting that can't work; the message says what to change.</exception>
    public static DatabaseSettings DatabaseSettings(this IConfiguration configuration, string dataDirectory)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return Data.DatabaseSettings.Read(configuration[Data.DatabaseSettings.ProviderKey], configuration[Data.DatabaseSettings.ConnectionStringKey],
            configuration[Data.DatabaseSettings.LegacyConnectionStringKey], configuration[Data.DatabaseSettings.PasswordKey], dataDirectory, MeshDatabases.All);
    }

    /// <summary>
    /// Brings the database up to date, moves the users and keys in from their old files, and loads the token signing key. Call after <c>Build()</c>. A database that can't be
    /// reached doesn't stop the start: the attempts go on in the background (<see cref="DatabaseStartup"/>).
    /// </summary>
    public static async Task PrepareMeshCoreApiServerAsync(this WebApplication app, string dataDirectory)
    {
        ArgumentNullException.ThrowIfNull(app);
        await DatabaseStartup.StartAsync(app.Services.GetRequiredService<MeshStore>(), app.Services.GetRequiredService<DatabaseState>(),
            app.Services.GetRequiredService<DatabaseSettings>(), app.Logger, app.Lifetime.ApplicationStopping,
            whenUpToDate: async stopping =>
            {
                // The users file and the keys from before 2.4 move into the database once (K-01, K-02); the keys first, as
                // they encrypt the token-signing key that comes with the users.
                await KeyRingFiles.MoveAsync(dataDirectory, app.Services.GetRequiredService<KeyRingTables>(), app.Logger, stopping);
                await UsersFile.MoveAsync(dataDirectory, app.Services.GetRequiredService<DatabaseUserStore>(), app.Logger, stopping);
                var keys = app.Services.GetRequiredService<JwtKeyProvider>();
                await keys.InitializeAsync(stopping);
                if (keys.Replaced)
                {
                    ApiServerLog.TokenKeyReplaced(app.Logger);
                }
                if (await app.Services.GetRequiredService<UserService>().IsSetupRequiredAsync(stopping))
                {
                    var code = app.Services.GetRequiredService<SetupCode>();
                    if (code.Closed)
                    {
                        ApiServerLog.NoUsersSetupClosed(app.Logger);
                    }
                    else if (code.Required)
                    {
                        ApiServerLog.NoUsersWithCode(app.Logger);
                    }
                    else
                    {
                        ApiServerLog.NoUsers(app.Logger);
                    }
                }
            });
    }

    /// <summary>The REST controllers, the API hub (<c>/api/v1/hub</c>), the API docs when enabled, and <c>/healthz</c>.</summary>
    public static ApiEndpoints MapMeshCoreApiServer(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var controllers = app.MapControllers();
        var hub = app.MapHub<MeshHub>(MeshHub.ApiPath);
        app.MapWebsiteKeyRing(); // the website's keys (K-02): the website password only, so the internal endpoint only
        if (app.Environment.IsDevelopment() || app.Configuration.GetValue<bool>("Api:EnableDocs"))
        {
            app.MapMeshCoreApiDocs();
        }

        // Minimal, unauthenticated liveness probe; details are behind GET /api/v1/device.
        // With the radio behind a bridge, also whether the bridge is linked (no names: this is unauthenticated).
        // The database too: Ready, or Unavailable while the API keeps trying to reach it (no reason: that may name the server).
        var health = app.MapGet("/healthz", (MeshRadio radio, Microsoft.Extensions.Options.IOptions<RadioOptions> options, BridgeLinkHost bridges, DatabaseState database) =>
                options.Value.IsBridge
                    ? Results.Ok(new { radio.Status.State, Database = database.Status.ToString(), Bridge = bridges.Current is null ? "NotLinked" : "Linked" })
                    : Results.Ok(new { radio.Status.State, Database = database.Status.ToString() }))
            .AllowAnonymous()
            .ExcludeFromDescription();
        return new ApiEndpoints(controllers, hub, health);
    }
}

internal static partial class ApiServerLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "No users yet. Create the first Admin on the website, or with POST /api/v1/auth/setup.")]
    public static partial void NoUsers(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "No users yet. Create the first Admin on the website with the setup code (MeshCore__SetupCode).")]
    public static partial void NoUsersWithCode(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "No users yet, and setup is closed: container mode needs a setup code for the first Admin. Set MeshCore__SetupCode (from a Kubernetes Secret) and restart.")]
    public static partial void NoUsersSetupClosed(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The stored token-signing key was made with other encryption keys (a database copied from another computer) and was replaced: everyone signs in again.")]
    public static partial void TokenKeyReplaced(ILogger logger);
}
