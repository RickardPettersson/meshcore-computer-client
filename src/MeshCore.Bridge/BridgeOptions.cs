using System.Net;
using System.Text;
using MeshCore.Client.Transport;
using MeshCore.Simulator;

namespace MeshCore.Bridge;

/// <summary>The bridge's settings, the <c>Bridge</c> section of its appsettings.json (docs/BRIDGE-PLAN.md §6).</summary>
public sealed class BridgeOptions
{
    public const string Section = "Bridge";

    /// <summary>The user name sent with the bridge password. Not a secret.</summary>
    public const string Username = "bridge";

    public const string PasswordKey = Section + ":Api:Password";
    public const string ThumbprintKey = Section + ":Api:CertificateThumbprint";
    public const string AuthorityKey = Section + ":Api:CertificateAuthority";
    public const string DataDirectoryKey = Section + ":DataDirectory";
    public const string ApiUrlKey = Section + ":ApiUrl";

    /// <summary>The API's bridge password is 256 random bits; anything shorter isn't one.</summary>
    public const int MinimumPasswordLength = 32;

    public RadioSettings Radio { get; set; } = new();

    /// <summary>The API's bridge endpoint. <c>http(s)://host:port</c> alone gets the link path added.</summary>
    public string ApiUrl { get; set; } = "ws://127.0.0.1:5083/bridge/v1/link";

    public ApiSettings Api { get; set; } = new();

    /// <summary>Shown on the API's Device page. Empty: this computer's name.</summary>
    public string Name { get; set; } = "";

    /// <summary>Dangerous commands passed to the radio anyway (<see cref="CommandGuard"/>). Empty: all refused.</summary>
    public string[] AllowCommands { get; set; } = [];

    /// <summary>Waits between attempts to reach the API; the last one repeats. Back to the first after a stable link.</summary>
    public TimeSpan[] ReconnectDelays { get; set; } =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)];

    /// <summary>A link that lasted this long counts as stable: the next attempt waits the first delay again.</summary>
    public TimeSpan StableLink { get; set; } = TimeSpan.FromMinutes(1);

    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(15);

    public TimeSpan PingInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>This many ping intervals without a pong means the link is down.</summary>
    public int MissedPings { get; set; } = 3;

    /// <summary>Where the status file (for <c>--status</c>) is kept; relative to the program's folder.</summary>
    public string DataDirectory { get; set; } = "data";

    public sealed class RadioSettings
    {
        public string Connection { get; set; } = "auto";

        /// <summary>For <c>simulator</c>: how often a pretend message arrives.</summary>
        public TimeSpan SimulatorMessageInterval { get; set; } = TimeSpan.FromSeconds(20);
    }

    public sealed class ApiSettings
    {
        /// <summary>The bridge password, decrypted at startup from its <c>enc:v1:</c> value.</summary>
        public string Password { get; set; } = "";

        /// <summary>
        /// For a <c>wss://</c> API: the SHA-256 thumbprint of the API's own certificate (from <c>MeshCore.Api
        /// bridge-password</c>). The bridge then accepts that certificate and no other, and sends nothing to any other. Not a secret.
        /// </summary>
        public string CertificateThumbprint { get; set; } = "";

        /// <summary>
        /// For a <c>wss://</c> API whose certificate comes from an authority of its own (a cluster's, K-06): a PEM file of
        /// that authority's certificate(s), trusted as well as the system's; the host name is still checked. Not needed for
        /// a public certificate (Let's Encrypt). Not with <see cref="CertificateThumbprint"/>.
        /// </summary>
        public string CertificateAuthority { get; set; } = "";
    }

    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Environment.MachineName : Name.Trim();

    public bool IsAutoDetect => string.Equals(Radio.Connection?.Trim(), "auto", StringComparison.OrdinalIgnoreCase);

    public bool IsSimulator => string.Equals(Radio.Connection?.Trim(), SimulatorEndpoint.Name, StringComparison.OrdinalIgnoreCase);

    /// <summary>The link address, with the path added and http(s) turned into ws(s). Call <see cref="Validate"/> first.</summary>
    public Uri LinkUri()
    {
        var uri = new Uri(ApiUrl.Trim(), UriKind.Absolute);
        var builder = new UriBuilder(uri)
        {
            Scheme = uri.Scheme switch { "http" => "ws", "https" => "wss", var s => s },
            Port = uri.IsDefaultPort ? -1 : uri.Port,
        };
        if (builder.Path is "" or "/")
        {
            builder.Path = "/bridge/v1/link";
        }
        return builder.Uri;
    }

    /// <summary>What's wrong with <paramref name="apiUrl"/> as <c>Bridge:ApiUrl</c>, or null when the bridge can use it.</summary>
    public static string? ApiUrlProblem(string? apiUrl)
    {
        if (!Uri.TryCreate(apiUrl?.Trim(), UriKind.Absolute, out var api) || api.Scheme is not ("ws" or "wss" or "http" or "https"))
        {
            return $"Bridge:ApiUrl '{apiUrl}' is not an address. Use e.g. wss://192.168.1.20:5083 or ws://127.0.0.1:5083.";
        }
        if (api.Scheme is "ws" or "http" && !IsLoopback(api))
        {
            return $"Bridge:ApiUrl '{apiUrl}' is plain {api.Scheme}:// to another computer, which would send the bridge password unencrypted. Use wss:// (or https://).";
        }
        return null;
    }

    /// <summary>What's wrong with these settings, for a person; empty when the bridge can start.</summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (!IsAutoDetect && !IsSimulator && !MeshCoreEndpoint.TryParse(Radio.Connection, out _))
        {
            errors.Add($"Bridge:Radio:Connection '{Radio.Connection}' is not a radio address. Use auto, COM11, /dev/ttyACM0, 192.168.1.212:5000 or simulator.");
        }

        if (ApiUrlProblem(ApiUrl) is { } apiUrlProblem)
        {
            errors.Add(apiUrlProblem);
        }

        if (string.IsNullOrEmpty(Api.Password))
        {
            errors.Add($"No API password is set ({PasswordKey}). Make one on the API's computer with MeshCore.Api bridge-password, "
                       + "then give it to the bridge with MeshCore.Bridge api-password.");
        }
        else if (!MeshCore.Hosting.PasswordSettingStatus.LooksLikePassword(Api.Password))
        {
            errors.Add($"{PasswordKey} isn't a bridge password ({MeshCore.Hosting.PasswordSettingStatus.Rule}). "
                       + "Make one with MeshCore.Api bridge-password.");
        }

        try
        {
            if (BridgeCertificatePin.From(Api) is { Expected: not null, HasAuthorities: true })
            {
                errors.Add($"Set {ThumbprintKey} (the API's own certificate) or {AuthorityKey} (a cluster's own authority), not both.");
            }
        }
        catch (FormatException ex)
        {
            errors.Add(ex.Message);
        }

        foreach (var name in AllowCommands ?? [])
        {
            if (!CommandGuard.IsKnownName(name))
            {
                errors.Add($"Bridge:AllowCommands has '{name}', which isn't one of {string.Join(", ", CommandGuard.Names)}.");
            }
        }

        if (Encoding.UTF8.GetByteCount(DisplayName) > 64)
        {
            errors.Add("Bridge:Name is longer than 64 bytes.");
        }
        if (ReconnectDelays is not { Length: > 0 } || ReconnectDelays.Any(d => d <= TimeSpan.Zero))
        {
            errors.Add("Bridge:ReconnectDelays needs at least one wait longer than zero.");
        }
        if (PingInterval <= TimeSpan.Zero || MissedPings < 1)
        {
            errors.Add("Bridge:PingInterval must be longer than zero and Bridge:MissedPings at least 1.");
        }
        return errors;
    }

    private static bool IsLoopback(Uri uri) =>
        uri.IsLoopback || IPAddress.TryParse(uri.IdnHost, out var ip) && IPAddress.IsLoopback(ip);
}
