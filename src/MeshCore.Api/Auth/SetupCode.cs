using System.Security.Cryptography;
using System.Text;
using MeshCore.Hosting;

namespace MeshCore.Api.Auth;

/// <summary>
/// The one-time setup code for the first Admin (KUBERNETES-PLAN K-03), <c>MeshCore:SetupCode</c>. On a computer the
/// first visitor to the website makes the Admin, as before, unless a code is set. On a public host name anyone could get
/// there first, so in container mode a code is needed: without one, setup stays closed. Wrong codes go to the audit log,
/// and the sign-in rate limit applies.
/// </summary>
public sealed partial class SetupCode
{
    public const string Key = "MeshCore:SetupCode";

    private readonly byte[]? _hash;
    private readonly ILogger _audit;

    public SetupCode(IConfiguration configuration, ILoggerFactory loggers)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(loggers);
        var code = configuration[Key]?.Trim();
        _hash = string.IsNullOrEmpty(code) || SettingsProtector.IsEncrypted(code) ? null : Hash(code);
        Closed = _hash is null && ContainerMode.IsOn(configuration);
        _audit = loggers.CreateLogger(AuditFile.Category);
    }

    /// <summary>Setup asks for the code.</summary>
    public bool Required => _hash is not null;

    /// <summary>Container mode without a code: nobody can make the first Admin.</summary>
    public bool Closed { get; }

    /// <summary>Null when setup may go ahead, otherwise why not (for a 403).</summary>
    public string? Refusal(string? given, string? from)
    {
        if (Closed)
        {
            return "Setup is closed: in container mode the first Admin needs a setup code. Set MeshCore__SetupCode (from a "
                   + "Kubernetes Secret, see docs/KUBERNETES.md) on the API and restart it.";
        }
        if (_hash is null)
        {
            return null;
        }
        if (string.IsNullOrEmpty(given) || !CryptographicOperations.FixedTimeEquals(_hash, Hash(given.Trim())))
        {
            LogWrongCode(_audit, from ?? "unknown");
            return "Wrong setup code. It's the value of MeshCore__SetupCode on the API.";
        }
        return null;
    }

    private static byte[] Hash(string code) => SHA256.HashData(Encoding.UTF8.GetBytes(code));

    [LoggerMessage(Level = LogLevel.Warning, Message = "Refused a wrong setup code from {Client}")]
    private static partial void LogWrongCode(ILogger logger, string client);
}
