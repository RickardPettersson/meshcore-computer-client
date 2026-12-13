using System.Net;
using System.Net.WebSockets;
using MeshCore.Hosting;
using MeshCore.Link;

namespace MeshCore.Api.Bridge;

/// <summary><c>Api:Bridge</c>: how the radio bridge proves itself on the bridge endpoint (docs/BRIDGE-PLAN.md §4).</summary>
public sealed class BridgeLinkOptions
{
    public const string SectionName = "Api:Bridge";
    public const string PasswordKey = SectionName + ":Password";

    /// <summary>Not a secret: it keeps the standard Basic format and makes the log readable.</summary>
    public string Username { get; set; } = "bridge";

    /// <summary>The bridge password, decrypted at startup from its <c>enc:v1:</c> value. Empty: not set up.</summary>
    public string? Password { get; set; }

    /// <summary>How long a new link has to say hello.</summary>
    public TimeSpan HelloTimeout { get; set; } = TimeSpan.FromSeconds(10);

    public TimeSpan PingInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>This many ping intervals without a pong means the link is down.</summary>
    public int MissedPings { get; set; } = 3;
}

/// <summary>The bridge password: the same rules as the website password, its own value.</summary>
public static class BridgePassword
{
    /// <summary>Why the configured password can't be used, or null when it's fine (or not set).</summary>
    public static string? Problem(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var password = configuration[BridgeLinkOptions.PasswordKey];
        if (string.IsNullOrEmpty(password))
        {
            return null;
        }
        if (password.Length < Auth.WebsitePassword.MinimumLength || string.IsNullOrWhiteSpace(password))
        {
            return $"{BridgeLinkOptions.PasswordKey} is too short: it needs at least {Auth.WebsitePassword.MinimumLength} characters. "
                   + "Make one with: MeshCore.Api bridge-password";
        }
        if (password == configuration[Auth.WebsiteOptions.PasswordKey])
        {
            return $"{BridgeLinkOptions.PasswordKey} is the same as the website password. They must differ, so one leaked "
                   + "password can't do the other's job. Make a new one with: MeshCore.Api bridge-password";
        }
        return null;
    }
}

/// <summary>A connected radio bridge: what it said in its hello, and the link itself.</summary>
public sealed class BridgeConnection(LinkChannel link, HelloMessage hello, IPAddress remoteAddress, DateTimeOffset connectedAt)
{
    public LinkChannel Link { get; } = link;

    public HelloMessage Hello { get; } = hello;

    public IPAddress RemoteAddress { get; } = remoteAddress;

    public DateTimeOffset ConnectedAt { get; } = connectedAt;
}

/// <summary>
/// Holds the one radio bridge link the API allows (docs/BRIDGE-PLAN.md §3). A second bridge is refused while one is
/// connected. <c>RemoteTransport</c> (B-05) uses <see cref="Current"/> and <see cref="Changed"/>.
/// </summary>
public sealed partial class BridgeLinkHost(Microsoft.Extensions.Options.IOptions<BridgeLinkOptions> options, TimeProvider time,
    ILogger<BridgeLinkHost> logger, ILoggerFactory loggers)
{
    private readonly ILogger _audit = loggers.CreateLogger(AuditFile.Category);
    private readonly Lock _gate = new();
    private IPAddress? _reservedBy;
    private BridgeConnection? _current;

    /// <summary>The connected bridge, after its hello; null when none.</summary>
    public BridgeConnection? Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    /// <summary>True while a bridge holds the slot (from the accepted upgrade until its link has closed).</summary>
    public bool Busy
    {
        get
        {
            lock (_gate)
            {
                return _reservedBy is not null;
            }
        }
    }

    /// <summary>A bridge connected (the argument) or left (null).</summary>
    public event EventHandler<BridgeConnection?>? Changed;

    /// <summary>Waits up to <paramref name="timeout"/> for a bridge to link; null if none did.</summary>
    public async Task<BridgeConnection?> WaitForBridgeAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var linked = new TaskCompletionSource<BridgeConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(object? sender, BridgeConnection? c)
        {
            if (c is not null)
            {
                linked.TrySetResult(c);
            }
        }
        Changed += OnChanged;
        try
        {
            if (Current is { } now)
            {
                return now;
            }
            return await linked.Task.WaitAsync(timeout, time, cancellationToken);
        }
        catch (TimeoutException)
        {
            return null;
        }
        finally
        {
            Changed -= OnChanged;
        }
    }

    /// <summary>Takes the one bridge slot; false (with who holds it) when another bridge has it.</summary>
    public bool TryReserve(IPAddress from, out IPAddress? heldBy)
    {
        lock (_gate)
        {
            heldBy = _reservedBy;
            if (_reservedBy is not null)
            {
                return false;
            }
            _reservedBy = from;
            return true;
        }
    }

    /// <summary>Frees the slot taken by <see cref="TryReserve"/> when the link never started.</summary>
    public void Release(IPAddress from)
    {
        lock (_gate)
        {
            if (Equals(_reservedBy, from) && _current is null)
            {
                _reservedBy = null;
            }
        }
    }

    /// <summary>Runs an accepted link until it ends, then frees the slot. Call only after <see cref="TryReserve"/>.</summary>
    public async Task RunAsync(WebSocket socket, IPAddress from, CancellationToken aborted)
    {
        ArgumentNullException.ThrowIfNull(socket);
        var o = options.Value;
        var link = new LinkChannel(socket, o.PingInterval, o.MissedPings, "the bridge", time);
        var run = link.RunAsync(aborted);
        BridgeConnection? connection = null;
        try
        {
            var hello = await ReadHelloAsync(link, o.HelloTimeout, aborted);
            if (hello is null)
            {
                LogNoHello(_audit, from);
                link.End("No hello from the bridge.", WebSocketCloseStatus.PolicyViolation);
                await run;
                return;
            }
            connection = new BridgeConnection(link, hello, from, time.GetUtcNow());
            lock (_gate)
            {
                _current = connection;
            }
            LogLinked(_audit, from, hello.BridgeName, hello.BridgeVersion, hello.LinkVersion, hello.Radio);
            Changed?.Invoke(this, connection);

            var reason = await run;
            LogEnded(_audit, from, hello.BridgeName, reason);
        }
        finally
        {
            lock (_gate)
            {
                _current = null;
                _reservedBy = null;
            }
            if (connection is not null)
            {
                Changed?.Invoke(this, null);
            }
        }
    }

    private async Task<HelloMessage?> ReadHelloAsync(LinkChannel link, TimeSpan timeout, CancellationToken aborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(aborted);
        cts.CancelAfter(timeout);
        try
        {
            var first = await link.Incoming.ReadAsync(cts.Token);
            if (first is HelloMessage { LinkVersion: >= 1 } hello)
            {
                return hello;
            }
            LogNotHello(logger, first.Type);
            return null;
        }
        catch (Exception ex) when (ex is OperationCanceledException or System.Threading.Channels.ChannelClosedException)
        {
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Radio bridge linked from {Address}: '{Name}' version {Version} (link version {LinkVersion}), radio {Radio}")]
    private static partial void LogLinked(ILogger logger, IPAddress address, string name, string version, ushort linkVersion, string radio);

    [LoggerMessage(Level = LogLevel.Information, Message = "Radio bridge link from {Address} ('{Name}') ended: {Reason}")]
    private static partial void LogEnded(ILogger logger, IPAddress address, string name, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A link from {Address} had the right bridge password but sent no hello; closed")]
    private static partial void LogNoHello(ILogger logger, IPAddress address);

    [LoggerMessage(Level = LogLevel.Debug, Message = "The bridge's first message was {Type}, not hello")]
    private static partial void LogNotHello(ILogger logger, LinkMessageType type);
}
