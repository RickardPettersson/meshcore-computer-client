using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Hosting.WindowsServices;
using Serilog;
using Serilog.Events;

namespace MeshCore.Hosting;

/// <summary>What the website knows about its HTTPS setup (null certificates when HTTPS is off).</summary>
public sealed record HttpsState(HttpsOptions Options, HttpsCertificates? Certificates)
{
    public bool Enabled => Certificates is not null;
}

public static class HostingSetup
{
    public const string ServiceName = "MeshCoreComputerClient";

    /// <summary>Data Protection application name: the same in both programs, each with its own key folder.</summary>
    public const string DataProtectionApplicationName = "MeshCoreComputerClient";

    /// <summary>Optional settings next to appsettings.json, ignored by git: where commands write secrets when run from source.</summary>
    public const string LocalSettingsFile = "appsettings.Local.json";

    /// <summary>
    /// Loads <see cref="LocalSettingsFile"/> right after appsettings.json and appsettings.{Environment}.json, so it overrides
    /// them, while the environment and the command line still override it.
    /// </summary>
    public static WebApplicationBuilder AddLocalSettingsFile(this WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var sources = ((IConfigurationBuilder)builder.Configuration).Sources;
        var lastJson = -1;
        for (var i = 0; i < sources.Count; i++)
        {
            if (sources[i] is Microsoft.Extensions.Configuration.Json.JsonConfigurationSource { Path: { } path }
                && path.StartsWith("appsettings", StringComparison.OrdinalIgnoreCase))
            {
                lastJson = i;
            }
        }
        var local = new Microsoft.Extensions.Configuration.Json.JsonConfigurationSource
        {
            Path = LocalSettingsFile,
            Optional = true,
            ReloadOnChange = true,
            FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(builder.Environment.ContentRootPath),
        };
        sources.Insert(lastJson + 1, local);
        return builder;
    }

    /// <summary>
    /// Where appsettings.json and the data folder live. Normally the current folder (e.g. <c>dotnet run</c> in the
    /// project). When started from elsewhere (a Windows service starts in System32, a shortcut may start anywhere),
    /// use the folder the app is installed in instead.
    /// </summary>
    public static WebApplicationOptions Options(string[] args)
    {
        var cwd = Directory.GetCurrentDirectory();
        var appFolder = AppContext.BaseDirectory;
        var useAppFolder = WindowsServiceHelpers.IsWindowsService()
                           || (!File.Exists(Path.Combine(cwd, "appsettings.json")) && File.Exists(Path.Combine(appFolder, "appsettings.json")));
        return new WebApplicationOptions { Args = args, ContentRootPath = useAppFolder ? appFolder : null };
    }

    /// <summary>
    /// Sets one number format everywhere (pages, logs, JSON): "4.05 V", not "4,05 V" depending on the server's Windows
    /// locale. Times are sent in UTC.
    /// </summary>
    public static void UseInvariantCulture()
    {
        System.Globalization.CultureInfo.DefaultThreadCurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
        System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = System.Globalization.CultureInfo.InvariantCulture;
    }

    /// <summary>
    /// The program's data folder (keys, logs, and for the API the database and users), from <paramref name="key"/>
    /// (default <c>data</c>, next to appsettings.json), created if needed.
    /// </summary>
    public static string DataDirectory(this WebApplicationBuilder builder, string key)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var folder = Path.GetFullPath(builder.Configuration[key] ?? "data", builder.Environment.ContentRootPath);
        Directory.CreateDirectory(folder);
        return folder;
    }

    /// <summary>
    /// The program's key ring outside the host (commands, startup): the same keys and application name as
    /// <see cref="AddMeshCoreDataProtection"/>, so values protected here can be read there and the other way round.
    /// </summary>
    public static Microsoft.AspNetCore.DataProtection.IDataProtectionProvider KeyRing(string dataDirectory) =>
        Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(dataDirectory, "keys")), o =>
        {
            o.SetApplicationName(DataProtectionApplicationName);
            if (OperatingSystem.IsWindows())
            {
                o.ProtectKeysWithDpapi();
            }
        });

    /// <summary>Data Protection keys in the data folder (encrypted with DPAPI on Windows).</summary>
    public static IServiceCollection AddMeshCoreDataProtection(this IServiceCollection services, string dataDirectory)
    {
        var dataProtection = services.AddDataProtection()
            .SetApplicationName(DataProtectionApplicationName)
            .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(dataDirectory, "keys")));
        if (OperatingSystem.IsWindows())
        {
            dataProtection.ProtectKeysWithDpapi();
        }
        return services;
    }

    /// <summary>Service support, log files, and (for the website) HTTPS on the LAN.</summary>
    public static HttpsState AddMeshCoreHosting(this WebApplicationBuilder builder, string dataDirectory, bool websiteHttps = true)
    {
        ArgumentNullException.ThrowIfNull(builder);

        // Runs as a Windows service or systemd unit when started by one; does nothing otherwise.
        builder.Host.UseWindowsService(o => o.ServiceName = ServiceName);
        builder.Host.UseSystemd();

        // Console as before, plus daily log files kept for two weeks. Levels come from the "Serilog" section.
        var logFolder = Path.Combine(dataDirectory, "logs");
        builder.Host.UseSerilog((context, services, logger) => logger
            .ReadFrom.Configuration(context.Configuration)
            .Enrich.FromLogContext()
            .Enrich.With<LogRedaction>() // no token from a live-update address in any log (S-16)
            .WriteTo.Console(outputTemplate: "{Timestamp:HH:mm:ss} {Level:u4} {SourceContext}: {Message:lj}{NewLine}{Exception}",
                formatProvider: System.Globalization.CultureInfo.InvariantCulture)
            .WriteTo.File(Path.Combine(logFolder, "meshcore-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 14,
                restrictedToMinimumLevel: LogEventLevel.Information,
                formatProvider: System.Globalization.CultureInfo.InvariantCulture,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}")
            .WithAuditFile(dataDirectory), // security events, also in their own file (AuditFile)
            // This host's own logger, not the process-wide static one: several hosts in one process (the tests) would
            // otherwise write into each other's files.
            preserveStaticLogger: true);

        var https = builder.Configuration.GetSection(HttpsOptions.SectionName).Get<HttpsOptions>() ?? new HttpsOptions();
        HttpsCertificates? certificates = null;
        if (!websiteHttps)
        {
            https = new HttpsOptions { Enabled = false };
        }
        if (https.Enabled)
        {
            // Same key folder and application name as the app's own Data Protection setup, so both share one key ring.
            var protection = DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(dataDirectory, "keys")), o =>
            {
                o.SetApplicationName(DataProtectionApplicationName);
                if (OperatingSystem.IsWindows())
                {
                    o.ProtectKeysWithDpapi();
                }
            });
            certificates = HttpsCertificates.Load(https, Path.Combine(dataDirectory, "https"), protection, TimeProvider.System);

            builder.Configuration.AddInMemoryCollection([new("Kestrel:Endpoints:WebHttps:Url", $"https://0.0.0.0:{https.Port}")]);
            var site = certificates.SiteCertificate;
            builder.WebHost.ConfigureKestrel(k => k.ConfigureHttpsDefaults(h => h.ServerCertificate = site));
        }

        var state = new HttpsState(https, certificates);
        builder.Services.AddSingleton(state);
        return state;
    }

    /// <summary>
    /// Sends website visitors on plain HTTP to HTTPS. The API (loopback) and the certificate help pages are left alone,
    /// so a phone can fetch the certificate before it trusts the site.
    /// </summary>
    public static IApplicationBuilder UseMeshCoreHttpsRedirect(this IApplicationBuilder app, HttpsState https, int? webHttpPort) => app.Use(async (http, next) =>
    {
        var path = http.Request.Path;
        var redirect = https.Enabled && https.Options.RedirectHttp && !http.Request.IsHttps
                       && (webHttpPort is null || http.Connection.LocalPort == webHttpPort)
                       && !path.StartsWithSegments("/api") && !path.StartsWithSegments("/healthz")
                       && !path.StartsWithSegments("/Account/Certificate") && !path.StartsWithSegments("/Account/CertificateFile");
        if (redirect)
        {
            var target = $"https://{http.Request.Host.Host}:{https.Options.Port}{http.Request.PathBase}{path}{http.Request.QueryString}";
            http.Response.Redirect(target, permanent: false, preserveMethod: true);
            return;
        }
        await next();
    });

    public static void LogHttps(this WebApplication app, HttpsState https)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (https.Certificates is { } c)
        {
            var which = c.Authority is null ? "your own certificate"
                : c.ImportedAuthority ? "a new site certificate from the 1.x certificate authority (imported; phones keep trusting it)"
                : c.Created ? "a new site certificate" : "the saved site certificate";
            var names = string.Join(", ", HttpsCertificates.HostNames());
            HostingLog.Https(app.Logger, https.Options.Port, which, names);
        }
    }
}

internal static partial class HostingLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "Website HTTPS on port {Port} with {Certificate}, valid for: {Names}")]
    public static partial void Https(Microsoft.Extensions.Logging.ILogger logger, int port, string certificate, string names);
}
