using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MeshCore.Bridge;

/// <summary>
/// <c>MeshCore.Bridge</c>, the radio bridge (docs/BRIDGE-PLAN.md): holds the radio connection and dials out to the API.
/// <c>--status</c> prints what a running bridge is doing; <c>--self-check</c> checks a published build.
/// </summary>
public static class BridgeProgram
{
    public const string StatusArgument = "--status";

    public static async Task<int> Main(string[] args)
    {
        if (args.Contains(BridgeSelfCheck.Argument))
        {
            return await BridgeSelfCheck.RunAsync(Console.Out);
        }

        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            Args = args.Where(a => a != StatusArgument).ToArray(),
            ContentRootPath = AppContext.BaseDirectory,
        });
        builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: false);
        var options = builder.Configuration.GetSection(BridgeOptions.Section).Get<BridgeOptions>() ?? new BridgeOptions();
        var statusFile = Path.Combine(Path.GetFullPath(options.DataDirectory, AppContext.BaseDirectory), "status.json");

        if (args.Contains(StatusArgument))
        {
            return BridgeStatus.PrintStatusFile(statusFile, Console.Out, TimeProvider.System);
        }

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
        await host.RunAsync();
        return 0;
    }
}
