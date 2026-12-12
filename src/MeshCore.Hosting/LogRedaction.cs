using System.Text.RegularExpressions;
using Serilog.Core;
using Serilog.Events;

namespace MeshCore.Hosting;

/// <summary>
/// Masks tokens in addresses before anything is written: <c>access_token=…</c> becomes <c>access_token=***</c> in every
/// value of every log event. Live updates from a browser or a script carry the token in the query string (browsers can't
/// set headers on WebSockets), and ASP.NET logs whole request addresses when its logging is turned up to Information,
/// as people do when troubleshooting (S-16).
/// </summary>
public sealed partial class LogRedaction : ILogEventEnricher
{
    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        ArgumentNullException.ThrowIfNull(logEvent);
        List<LogEventProperty>? changed = null;
        foreach (var (name, value) in logEvent.Properties)
        {
            if (value is ScalarValue { Value: string text } && Redact(text) is var masked && !ReferenceEquals(masked, text))
            {
                (changed ??= []).Add(new LogEventProperty(name, new ScalarValue(masked)));
            }
        }
        foreach (var property in changed ?? [])
        {
            logEvent.AddOrUpdateProperty(property);
        }
    }

    /// <summary><paramref name="text"/> with the value of every <c>access_token</c> parameter masked (the same instance when there is none).</summary>
    public static string Redact(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return text.Contains("access_token", StringComparison.OrdinalIgnoreCase) ? TokenRegex().Replace(text, "$1***") : text;
    }

    [GeneratedRegex("(access_token=)[^&\\s\"']+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TokenRegex();
}
