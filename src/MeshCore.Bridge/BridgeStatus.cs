using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MeshCore.Bridge;

public enum LinkState
{
    Starting,
    Connecting,
    Connected,
    WaitingToRetry,
    Stopped,
}

public enum RadioLinkState
{
    Closed,
    Opening,
    Open,
}

/// <summary>What the bridge is doing, as <c>--status</c> prints it. Saved to <c>data/status.json</c> on every change.</summary>
public sealed record BridgeStatusSnapshot(
    LinkState Link,
    RadioLinkState Radio,
    string ApiUrl,
    string RadioDescription,
    string? LastError,
    DateTimeOffset Since,
    DateTimeOffset? NextAttempt,
    DateTimeOffset UpdatedAt,
    int ProcessId,
    string Version);

/// <summary>The bridge's current state, shared by its parts; writes the status file whenever it changes.</summary>
public sealed class BridgeStatus(string? statusFile, string apiUrl, string radioDescription, TimeProvider time)
{
    internal static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    private readonly Lock _gate = new();
    private BridgeStatusSnapshot _current = new(LinkState.Starting, RadioLinkState.Closed, apiUrl, radioDescription, null,
        time.GetUtcNow(), null, time.GetUtcNow(), Environment.ProcessId, BridgeVersion.Current);

    public BridgeStatusSnapshot Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    public event EventHandler<BridgeStatusSnapshot>? Changed;

    public void SetLink(LinkState state, string? error = null, DateTimeOffset? nextAttempt = null) => Update(s => s with
    {
        Link = state,
        LastError = error ?? (state == LinkState.Connected ? null : s.LastError),
        Since = s.Link == state ? s.Since : time.GetUtcNow(),
        NextAttempt = nextAttempt,
    });

    public void SetRadio(RadioLinkState state, string? description = null, string? error = null) => Update(s => s with
    {
        Radio = state,
        RadioDescription = description ?? s.RadioDescription,
        LastError = error ?? s.LastError,
    });

    private void Update(Func<BridgeStatusSnapshot, BridgeStatusSnapshot> change)
    {
        BridgeStatusSnapshot next;
        lock (_gate)
        {
            next = change(_current) with { UpdatedAt = time.GetUtcNow() };
            if (next with { UpdatedAt = _current.UpdatedAt } == _current)
            {
                return;
            }
            _current = next;
            Save(next);
        }
        Changed?.Invoke(this, next);
    }

    private void Save(BridgeStatusSnapshot snapshot)
    {
        if (statusFile is null)
        {
            return;
        }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(statusFile)!);
            var temp = statusFile + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(snapshot, Json));
            File.Move(temp, statusFile, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The status file is a convenience; the bridge keeps working without it.
        }
    }

    /// <summary><c>MeshCore.Bridge --status</c>: prints the last saved state, and whether that bridge is still running.</summary>
    public static int PrintStatusFile(string statusFile, TextWriter output, TimeProvider time)
    {
        if (!File.Exists(statusFile))
        {
            output.WriteLine($"No status yet: the bridge hasn't run from this folder ({statusFile}).");
            return 1;
        }
        BridgeStatusSnapshot? s;
        try
        {
            s = JsonSerializer.Deserialize<BridgeStatusSnapshot>(File.ReadAllText(statusFile), Json);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            output.WriteLine($"The status file can't be read: {ex.Message}");
            return 1;
        }
        if (s is null)
        {
            output.WriteLine("The status file is empty.");
            return 1;
        }

        var running = s.Link != LinkState.Stopped && IsRunning(s.ProcessId);
        output.WriteLine($"MeshCore.Bridge {s.Version}: {(running ? $"running (process {s.ProcessId})" : "not running")}");
        output.WriteLine($"  Link to the API: {s.Link} since {s.Since.ToLocalTime():yyyy-MM-dd HH:mm:ss} ({s.ApiUrl})");
        output.WriteLine($"  Radio:           {s.Radio} ({s.RadioDescription})");
        if (s.NextAttempt is { } next && running)
        {
            output.WriteLine($"  Next attempt:    {next.ToLocalTime():HH:mm:ss}");
        }
        output.WriteLine($"  Last error:      {s.LastError ?? "none"}");
        output.WriteLine($"  Updated:         {s.UpdatedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss} ({Ago(time.GetUtcNow() - s.UpdatedAt)} ago)");
        return running && s.Link == LinkState.Connected ? 0 : 2;
    }

    private static bool IsRunning(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static string Ago(TimeSpan t) => t.TotalSeconds < 90 ? $"{Math.Max(0, (int)t.TotalSeconds)} s"
        : t.TotalMinutes < 90 ? $"{(int)t.TotalMinutes} min"
        : $"{(int)t.TotalHours} h";
}

/// <summary>The bridge program's version, as in the release.</summary>
public static class BridgeVersion
{
    public static string Current { get; } =
        (typeof(BridgeVersion).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion ?? "0.0.0")
        .Split('+')[0];
}
