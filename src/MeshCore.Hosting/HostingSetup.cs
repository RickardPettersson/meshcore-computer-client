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
    public const string DataProtectionApplicationName = SettingsKeyRing.ApplicationName;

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
    /// project). When started from elsewhere (a Windows service starts in System32, a shortcut may start anywhere), or
    /// from another program's folder, use the folder the app is installed in instead: see <see cref="SettingsLocation"/>.
    /// <paramref name="program"/> is <see cref="SettingsLocation.Api"/> or <see cref="SettingsLocation.Web"/>.
    /// </summary>
    public static WebApplicationOptions Options(string[] args, string program) => new()
    {
        Args = args,
        ContentRootPath = SettingsLocation.Choose(Directory.GetCurrentDirectory(), AppContext.BaseDirectory, program,
                                                  WindowsServiceHelpers.IsWindowsService()),
    };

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
    /// (default <c>data</c>, next to appsettings.json), created if needed. In container mode the image's files are
    /// read-only and nothing needs the folder (the database is MySQL, the logs go to the console), so it's only made
    /// when it can be: a volume mounted there works as on a computer.
    /// </summary>
    public static string DataDirectory(this WebApplicationBuilder builder, string key)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var folder = Path.GetFullPath(builder.Configuration[key] ?? "data", builder.Environment.ContentRootPath);
        try
        {
            Directory.CreateDirectory(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && ContainerMode.IsOn(builder.Configuration))
        {
            // A read-only file system in the pod: fine until something wants to write there, which then says so.
        }
        return folder;
    }

    /// <summary>
    /// The settings key ring in the data folder's <c>keys</c> folder: it encrypts the passwords in the settings files
    /// (<c>enc:v1:</c>) and the certificate files. It stays a folder because those are needed before the database can be
    /// reached (the database's own password is one of them). The keys behind sign-ins are in the database
    /// (<see cref="AddMeshCoreDataProtection"/>).
    /// </summary>
    public static Microsoft.AspNetCore.DataProtection.IDataProtectionProvider KeyRing(string dataDirectory) => SettingsKeyRing.Create(dataDirectory);

    /// <summary>
    /// The host's Data Protection keys (sign-in cookies and tokens, the token-signing key) in <paramref name="repository"/>:
    /// the API's database, or for the website the API (KUBERNETES-PLAN K-02). Before they are stored, the keys are encrypted
    /// with <c>MeshCore:KeyCertificate</c> when it's set, otherwise with DPAPI on Windows.
    /// </summary>
    public static IServiceCollection AddMeshCoreDataProtection(this IServiceCollection services, IConfiguration configuration,
        Func<IServiceProvider, Microsoft.AspNetCore.DataProtection.Repositories.IXmlRepository> repository)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(repository);
        var dataProtection = services.AddDataProtection().SetApplicationName(DataProtectionApplicationName);
        services.AddSingleton<Microsoft.Extensions.Options.IConfigureOptions<Microsoft.AspNetCore.DataProtection.KeyManagement.KeyManagementOptions>>(sp =>
            new Microsoft.Extensions.Options.ConfigureOptions<Microsoft.AspNetCore.DataProtection.KeyManagement.KeyManagementOptions>(o => o.XmlRepository = repository(sp)));
        if (KeyCertificate.Load(configuration) is { } certificate)
        {
            dataProtection.ProtectKeysWithCertificate(certificate).UnprotectKeysWithAnyCertificate(certificate);
        }
        else if (OperatingSystem.IsWindows())
        {
            dataProtection.ProtectKeysWithDpapi();
        }
        return services;
    }

    /// <summary>Data Protection's own service that reads the keys as the program starts (see <see cref="WithoutKeyPreload"/>).</summary>
    public const string KeyPreloadService = "Microsoft.AspNetCore.DataProtection.Internal.DataProtectionHostedService";

    /// <summary>
    /// No reading of the keys while the program starts: the database or the API is often not there yet, and that read
    /// only logs a long error. The first real use reads them (and the website's pages say so while the API can't be
    /// reached). Call last, just before <c>Build()</c>: cookies, form tokens and the rest add the service back.
    /// </summary>
    public static IServiceCollection WithoutKeyPreload(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        foreach (var preload in services.Where(s => s.ServiceType == typeof(IHostedService) && s.ImplementationType?.FullName == KeyPreloadService).ToList())
        {
            services.Remove(preload);
        }
        return services;
    }

    /// <summary>The key files of a <c>keys</c> folder from before 2.4, for the move into the database (K-02).</summary>
    public static IReadOnlyList<(string Name, string Xml)> KeyFiles(string dataDirectory)
    {
        var folder = Path.Combine(dataDirectory, "keys");
        if (!Directory.Exists(folder))
        {
            return [];
        }
        return [.. Directory.EnumerateFiles(folder, "*.xml").Order(StringComparer.Ordinal)
            .Select(f => (Path.GetFileNameWithoutExtension(f), File.ReadAllText(f)))];
    }

    /// <summary>
    /// Service support, log files, and (for the website) HTTPS on the LAN. In container mode (<see cref="ContainerMode"/>):
    /// the console only, with the audit events marked <c>AUDIT</c>, no service integration and no HTTPS.
    /// </summary>
    public static HttpsState AddMeshCoreHosting(this WebApplicationBuilder builder, string dataDirectory, bool websiteHttps = true)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var container = ContainerMode.IsOn(builder.Configuration);

        if (!container)
        {
            // Runs as a Windows service or systemd unit when started by one; does nothing otherwise.
            builder.Host.UseWindowsService(o => o.ServiceName = ServiceName);
            builder.Host.UseSystemd();
        }

        // Console as before, plus daily log files kept for two weeks. Levels come from the "Serilog" section.
        var logFolder = Path.Combine(dataDirectory, "logs");
        builder.Host.UseSerilog((context, services, logger) =>
            {
                logger.ReadFrom.Configuration(context.Configuration)
                    .Enrich.FromLogContext()
                    .Enrich.With<LogRedaction>(); // no token from a live-update address in any log (S-16)
                if (container)
                {
                    // kubectl logs reads the console. Security events get their own marker, so a log collector can keep
                    // them apart (and longer), as the audit file does on a computer.
                    logger.WriteTo.Logger(main => main
                            .Filter.ByExcluding(Serilog.Filters.Matching.FromSource(AuditFile.Category))
                            .WriteTo.Console(outputTemplate: "{Timestamp:yyyy-MM-ddTHH:mm:ss.fffzzz} {Level:u4} {SourceContext}: {Message:lj}{NewLine}{Exception}",
                                formatProvider: System.Globalization.CultureInfo.InvariantCulture))
                        .WithAuditConsole();
                    return;
                }
                logger.WriteTo.Console(outputTemplate: "{Timestamp:HH:mm:ss} {Level:u4} {SourceContext}: {Message:lj}{NewLine}{Exception}",
                        formatProvider: System.Globalization.CultureInfo.InvariantCulture)
                    .WriteTo.File(Path.Combine(logFolder, "meshcore-.log"),
                        rollingInterval: RollingInterval.Day,
                        retainedFileCountLimit: 14,
                        restrictedToMinimumLevel: LogEventLevel.Information,
                        formatProvider: System.Globalization.CultureInfo.InvariantCulture,
                        outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}")
                    .WithAuditFile(dataDirectory); // security events, also in their own file (AuditFile)
            },
            // This host's own logger, not the process-wide static one: several hosts in one process (the tests) would
            // otherwise write into each other's files.
            preserveStaticLogger: true);

        var https = builder.Configuration.GetSection(HttpsOptions.SectionName).Get<HttpsOptions>() ?? new HttpsOptions();
        HttpsCertificates? certificates = null;
        if (!websiteHttps || container)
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

    /// <summary>
    /// Container mode only: the cluster's ingress connects, not the browser or the bridge, so the address it passes on
    /// (<c>X-Forwarded-For</c>, the last one, which the ingress itself adds) and the scheme (<c>X-Forwarded-Proto</c>) are
    /// used: for the sign-in limits, blocked addresses, the audit log, and cookies marked secure. Elsewhere nothing
    /// changes, as there's no proxy in front.
    /// </summary>
    public static IApplicationBuilder UseMeshCoreForwardedHeaders(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (!ContainerMode.IsOn(app.ApplicationServices.GetRequiredService<IConfiguration>()))
        {
            return app;
        }
        var options = new ForwardedHeadersOptions
        {
            ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto,
            ForwardLimit = 1,
        };
        // The ingress's address isn't known in advance; the NetworkPolicy decides who may connect at all.
        options.KnownIPNetworks.Clear();
        options.KnownProxies.Clear();
        return app.UseForwardedHeaders(options);
    }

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
