using MeshCore.Data;
using MeshCore.Host.Auth;
using MeshCore.Host.Images;
using MeshCore.Host.Radio;
using MeshCore.Host.Realtime;
using Microsoft.EntityFrameworkCore;

namespace MeshCore.Host.Api;

/// <summary>The endpoints the API maps, so the app can limit them to its own ports.</summary>
public sealed record ApiEndpoints(IEndpointConventionBuilder Controllers, IEndpointConventionBuilder Hub, IEndpointConventionBuilder Health);

/// <summary>
/// Everything the API needs: storage, the radio connection, auth, the REST controllers, images and the live-update hub.
/// <c>MeshCore.Api</c> runs it on its own. Until S-09 the combined <c>MeshCore.Host</c> also runs it, next to the website.
/// </summary>
public static class ApiServer
{
    /// <summary>
    /// Sets one number format everywhere (pages, logs, JSON): "4.05 V", not "4,05 V" depending on the server's Windows
    /// locale. Times are sent in UTC.
    /// </summary>
    public static void UseInvariantCulture()
    {
        System.Globalization.CultureInfo.DefaultThreadCurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
        System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = System.Globalization.CultureInfo.InvariantCulture;
    }

    /// <summary>The data folder (database, users, keys, logs), created if needed.</summary>
    public static string DataDirectory(this WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var radioOptions = builder.Configuration.GetSection(RadioOptions.SectionName).Get<RadioOptions>() ?? new RadioOptions();
        var dataDirectory = Path.GetFullPath(radioOptions.DataDirectory, builder.Environment.ContentRootPath);
        Directory.CreateDirectory(dataDirectory);
        return dataDirectory;
    }

    public static void AddMeshCoreApiServer(this WebApplicationBuilder builder, string dataDirectory)
    {
        ArgumentNullException.ThrowIfNull(builder);

        // ---- Configuration ----------------------------------------------------------
        builder.Services.AddOptions<RadioOptions>()
            .Bind(builder.Configuration.GetSection(RadioOptions.SectionName))
            .Validate(o => o.ReconnectDelays.Length > 0, "MeshCore:ReconnectDelays needs at least one value.")
            .ValidateOnStart();

        // ---- Storage ------------------------------------------------------------------
        var connectionString = builder.Configuration.GetConnectionString("Mesh")
                               ?? $"Data Source={Path.Combine(dataDirectory, "meshcore.db")}";
        builder.Services.AddDbContextFactory<MeshDbContext>(o => o.UseSqlite(connectionString));
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<MeshStore>();

        // ---- Radio --------------------------------------------------------------------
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
        builder.Services.AddMeshCoreAuth(builder.Configuration, dataDirectory);
        builder.Services.AddMeshCoreApi();
        builder.Services.AddMeshCoreImages(builder.Configuration);
        builder.Services.AddMeshCoreRealtime();
    }

    /// <summary>Brings the database up to date and loads the token signing key. Call after <c>Build()</c>.</summary>
    public static async Task PrepareMeshCoreApiServerAsync(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        await app.Services.GetRequiredService<MeshStore>().MigrateAsync();
        await app.Services.GetRequiredService<JwtKeyProvider>().InitializeAsync();
    }

    /// <summary>The REST controllers, the API hub (<c>/api/v1/hub</c>), the API docs when enabled, and <c>/healthz</c>.</summary>
    public static ApiEndpoints MapMeshCoreApiServer(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var controllers = app.MapControllers();
        var hub = app.MapHub<MeshHub>(MeshHub.ApiPath);
        if (app.Environment.IsDevelopment() || app.Configuration.GetValue<bool>("Api:EnableDocs"))
        {
            app.MapMeshCoreApiDocs();
        }

        // Minimal, unauthenticated liveness probe; details are behind GET /api/v1/device.
        var health = app.MapGet("/healthz", (MeshRadio radio) => Results.Ok(new { radio.Status.State }))
            .AllowAnonymous()
            .ExcludeFromDescription();
        return new ApiEndpoints(controllers, hub, health);
    }

    /// <summary>Logs how to create the first Admin when there are no users yet.</summary>
    public static async Task WarnIfNoUsersAsync(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (await app.Services.GetRequiredService<UserService>().IsSetupRequiredAsync())
        {
            ApiServerLog.NoUsers(app.Logger);
        }
    }
}

internal static partial class ApiServerLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "No users yet. Create the first Admin on the website, or with POST /api/v1/auth/setup.")]
    public static partial void NoUsers(ILogger logger);
}
