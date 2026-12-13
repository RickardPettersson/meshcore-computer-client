using MeshCore.Protocol;

namespace MeshCore.Bridge;

/// <summary>
/// Refuses the dangerous commands (factory reset, private key export and import) before they reach the radio, unless
/// <c>Bridge:AllowCommands</c> names them (docs/BRIDGE-PLAN.md §9, decision 4). A guard at the radio's site, in case
/// the API is ever compromised; the API can't change it.
/// </summary>
public sealed class CommandGuard
{
    private static readonly Dictionary<byte, string> Dangerous = new()
    {
        [(byte)CommandCode.FactoryReset] = nameof(CommandCode.FactoryReset),
        [(byte)CommandCode.ExportPrivateKey] = nameof(CommandCode.ExportPrivateKey),
        [(byte)CommandCode.ImportPrivateKey] = nameof(CommandCode.ImportPrivateKey),
    };

    private readonly HashSet<byte> _allowed;

    public CommandGuard(IEnumerable<string>? allowCommands)
    {
        var names = (allowCommands ?? []).Select(n => n.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _allowed = [.. Dangerous.Where(d => names.Contains(d.Value)).Select(d => d.Key)];
    }

    /// <summary>The names <c>Bridge:AllowCommands</c> accepts.</summary>
    public static IReadOnlyCollection<string> Names => Dangerous.Values;

    public static bool IsKnownName(string? name) =>
        Dangerous.Values.Any(v => string.Equals(v, name?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>The allowed dangerous commands, for the start-up log.</summary>
    public IEnumerable<string> Allowed => _allowed.Select(c => Dangerous[c]);

    /// <summary>True when this frame must not reach the radio; <paramref name="name"/> is the command's name.</summary>
    public bool IsRefused(ReadOnlySpan<byte> frame, out string name)
    {
        name = "";
        if (frame.IsEmpty || !Dangerous.TryGetValue(frame[0], out var found) || _allowed.Contains(frame[0]))
        {
            return false;
        }
        name = found;
        return true;
    }
}
