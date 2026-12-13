using MeshCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MeshCore.Bridge;

/// <summary>
/// <c>MeshCore.Bridge</c>, the radio bridge (docs/BRIDGE-PLAN.md): holds the radio connection and dials out to the API.
/// <c>--status</c> prints what a running bridge is doing; <c>--self-check</c> checks a published build;
/// <c>api-password</c> stores the bridge password (<see cref="ApiPasswordCommand"/>).
/// </summary>
public static class BridgeProgram
{
    public const string StatusArgument = "--status";
    public const string LocalSettingsFile = "appsettings.Local.json";

    /// <summary>The bridge's settings: appsettings.json and appsettings.Local.json next to the program, then the usual sources.</summary>
    public static HostApplicationBuilder CreateBuilder(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            Args = args,
            ContentRootPath = AppContext.BaseDirectory,
        });
        builder.Configuration.AddJsonFile(LocalSettingsFile, optional: true, reloadOnChange: false);
        return builder;
    }

    /// <summary>The data folder (status file, the key ring for encrypted settings), relative to the program's folder.</summary>
    public static string DataDirectory(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return Path.GetFullPath(configuration[BridgeOptions.DataDirectoryKey] is { Length: > 0 } d ? d : "data", AppContext.BaseDirectory);
    }

    public static async Task<int> Main(string[] args)
    {
        if (args.Contains(BridgeSelfCheck.Argument))
        {
            return await BridgeSelfCheck.RunAsync(Console.Out);
        }

        if (args.Length > 0 && args[0] == ApiPasswordCommand.Name)
        {
            return await ApiPasswordCommand.RunAsync(args);
        }

        var builder = CreateBuilder(args.Where(a => a != StatusArgument).ToArray());
        var dataDirectory = DataDirectory(builder.Configuration);
        var statusFile = Path.Combine(dataDirectory, "status.json");

        if (args.Contains(StatusArgument))
        {
            return BridgeStatus.PrintStatusFile(statusFile, Console.Out, TimeProvider.System);
        }

        try
        {
            // A plain password in appsettings.json is encrypted there now; an enc:v1: one is decrypted for use.
            builder.UseEncryptedSettings(dataDirectory, BridgeOptions.PasswordKey);
        }
        catch (SettingsException ex)
        {
            await Console.Error.WriteLineAsync($"The radio bridge can't start: {ex.Message}");
            return 2;
        }
        var options = builder.Configuration.GetSection(BridgeOptions.Section).Get<BridgeOptions>() ?? new BridgeOptions();

        var errors = options.Validate();
        if (errors.Count > 0)
        {
            Console.Error.WriteLine("The radio bridge can't start:");
            foreach (var error in errors)
            {
                Console.Error.WriteLine($"  - {error}");
            }
            Console.Error.WriteLine($"Settings: {Path.Combine(AppContext.BaseDirectory, "appsettings.json")}");
            return 2;
        }

        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(new CommandGuard(options.AllowCommands));
        builder.Services.AddSingleton<RadioConnector>();
        builder.Services.AddSingleton(sp => new BridgeStatus(statusFile, options.LinkUri().ToString(),
            sp.GetRequiredService<RadioConnector>().Description, TimeProvider.System));
        builder.Services.AddHostedService<BridgeService>();
        builder.Logging.AddSimpleConsole(o =>
        {
            o.SingleLine = true;
            o.TimestampFormat = "HH:mm:ss ";
        });

        using var host = builder.Build();
        EncryptedSettings.LogEncryptedSettings(host.Services);
        await host.RunAsync();
        return 0;
    }
}
