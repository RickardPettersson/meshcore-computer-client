using Serilog;
using Serilog.Events;
using Serilog.Filters;

namespace MeshCore.Hosting;

/// <summary>
/// The audit log: <c>logs/audit-YYYYMMDD.log</c> in the data folder, kept 90 days, apart from the ordinary log. It holds
/// security events only (refused passwords and tokens, blocked addresses, sign-ins, password and user changes), and
/// never a secret. The running program writes to it through loggers of the category <see cref="Category"/>; the
/// password commands, which run without the host, through <see cref="Write"/>. The file is shared, so both can write at once.
/// </summary>
public static class AuditFile
{
    public const string Category = "MeshCore.Audit";

    private const string Template = "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}";

    public static string PathPattern(string dataDirectory) => Path.Combine(dataDirectory, "logs", "audit-.log");

    /// <summary>Adds the audit file to a program's logging: events of <see cref="Category"/> go there as well.</summary>
    public static LoggerConfiguration WithAuditFile(this LoggerConfiguration logger, string dataDirectory)
    {
        ArgumentNullException.ThrowIfNull(logger);
        return logger.WriteTo.Logger(audit => audit
            .Filter.ByIncludingOnly(Matching.FromSource(Category))
            .WriteTo.File(PathPattern(dataDirectory), rollingInterval: RollingInterval.Day, retainedFileCountLimit: 90,
                shared: true, restrictedToMinimumLevel: LogEventLevel.Information,
                formatProvider: System.Globalization.CultureInfo.InvariantCulture, outputTemplate: Template));
    }

    /// <summary>
    /// Container mode: the audit events on the console, each line marked <c>AUDIT</c> where the ordinary lines have
    /// their level, so <c>kubectl logs … | grep AUDIT</c> or a log collector finds them.
    /// </summary>
    public static LoggerConfiguration WithAuditConsole(this LoggerConfiguration logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        return logger.WriteTo.Logger(audit => audit
            .Filter.ByIncludingOnly(Matching.FromSource(Category))
            .WriteTo.Console(restrictedToMinimumLevel: LogEventLevel.Information,
                formatProvider: System.Globalization.CultureInfo.InvariantCulture,
                outputTemplate: "{Timestamp:yyyy-MM-ddTHH:mm:ss.fffzzz} AUDIT {Message:lj}{NewLine}"));
    }

    /// <summary>One event, from a command that runs without the host.</summary>
    public static void Write(string dataDirectory, string messageTemplate, params object?[] values)
    {
        using var logger = new LoggerConfiguration()
            .WriteTo.File(PathPattern(dataDirectory), rollingInterval: RollingInterval.Day, retainedFileCountLimit: 90,
                shared: true, formatProvider: System.Globalization.CultureInfo.InvariantCulture, outputTemplate: Template)
            .CreateLogger();
        logger.Information(messageTemplate, values);
    }
}
