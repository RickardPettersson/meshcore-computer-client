using System.Net;
using System.Text.Json;
using MeshCore.Host.Auth;
using MeshCore.Host.Realtime;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace MeshCore.Host.Web;

/// <summary>
/// How the website's relay signs in to the API's live-update hub. Until S-14 it uses a dedicated account: an ordinary
/// <c>User</c> account (not an Admin) whose password has been set (no pending change). After S-14 the website's
/// certificate replaces it.
/// </summary>
public sealed class RelayOptions
{
    public const string SectionName = "Web:Relay";

    public string? Username { get; set; }

    public string? Password { get; set; }

    /// <summary>Waits between attempts while the API can't be reached; the last one repeats.</summary>
    internal TimeSpan[] RetryDelays { get; set; } =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)];

    /// <summary>Tests use long polling, which works over the in-memory test server.</summary>
    internal HttpTransportType Transports { get; set; } =
        HttpTransportType.WebSockets | HttpTransportType.ServerSentEvents | HttpTransportType.LongPolling;

    internal bool IsSet => !string.IsNullOrEmpty(Username) && !string.IsNullOrEmpty(Password);
}

/// <summary>Whether the relay is connected to the API's hub right now.</summary>
public sealed class RelayState
{
    private volatile bool _live;

    public bool Live
    {
        get => _live;
        internal set => _live = value;
    }
}

/// <summary>
/// The browsers' live updates (<c>/hubs/mesh</c>, cookie sign-in). Server-to-client only: <see cref="ApiHubRelay"/> passes
/// on every event from the API's hub. A browser that connects is told straight away whether the relay is live.
/// </summary>
[Authorize(AuthPolicies.User)]
public sealed class LiveHub(RelayState relay) : Hub
{
    public override async Task OnConnectedAsync()
    {
        await Clients.Caller.SendAsync(MeshHubNames.RelayEvent, new { live = relay.Live });
        await base.OnConnectedAsync();
    }
}

/// <summary>
/// Keeps one SignalR connection from the website to the API's hub (<c>/api/v1/hub</c>) and forwards its events to the
/// browsers on <see cref="LiveHub"/>. Events are the same for every user, so one connection is enough. When the API goes
/// away it tells the browsers (live updates paused), retries with backoff, and after reconnecting tells them to catch up.
/// </summary>
public sealed partial class ApiHubRelay(
    IOptions<RelayOptions> options,
    IConfiguration configuration,
    IServiceScopeFactory scopes,
    IHttpMessageHandlerFactory handlers,
    IHubContext<LiveHub> browsers,
    RelayState state,
    TimeProvider time,
    ILogger<ApiHubRelay> logger) : BackgroundService
{
    /// <summary>The named HttpClient whose handler the hub connection uses (replaced in tests).</summary>
    public const string HttpClientName = "MeshCore.ApiHub";

    private static readonly string[] PayloadEvents = [MeshHubNames.MessageEvent, MeshHubNames.RadioEvent];
    private static readonly string[] SignalEvents = [MeshHubNames.ContactsEvent, MeshHubNames.ChannelsEvent];

    private string? _token;
    private DateTimeOffset _tokenExpires;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var o = options.Value;
        if (!o.IsSet)
        {
            LogNoAccount(logger, RelayOptions.SectionName);
            return;
        }

        var hubUrl = new Uri(WebSetup.ApiBaseUrl(configuration).TrimEnd('/') + MeshHubNames.ApiPath);
        var failures = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var connection = await ConnectAsync(hubUrl, o, stoppingToken);
                var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                connection.Closed += _ =>
                {
                    closed.TrySetResult();
                    return Task.CompletedTask;
                };
                failures = 0;
                LogConnected(logger, hubUrl);
                await SetLiveAsync(true); // also after a gap: the browsers catch up on what they missed

                using (stoppingToken.Register(() => closed.TrySetResult()))
                {
                    await closed.Task;
                }
                if (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                LogLost(logger);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
            {
                _token = null; // expired or revoked (e.g. the account's password changed): sign in again
                LogFailed(logger, "the API refused the relay's token");
            }
            catch (ApiException ex)
            {
                _token = null;
                LogSignInFailed(logger, o.Username!, ex.Message);
            }
#pragma warning disable CA1031 // any failure to reach the API means: wait, then try again
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogFailed(logger, ex.Message);
            }

            await SetLiveAsync(false);
            var delay = o.RetryDelays[Math.Min(failures, o.RetryDelays.Length - 1)];
            failures++;
            try
            {
                await Task.Delay(delay, time, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task<HubConnection> ConnectAsync(Uri hubUrl, RelayOptions o, CancellationToken ct)
    {
        if (_token is null || _tokenExpires - time.GetUtcNow() < TimeSpan.FromMinutes(5))
        {
            using var scope = scopes.CreateScope();
            var signIn = await scope.ServiceProvider.GetRequiredService<MeshApiClient>().SignInAsync(o.Username!, o.Password!, ct);
            (_token, _tokenExpires) = (signIn.AccessToken, signIn.ExpiresAt);
        }

        var token = _token;
        var connection = new HubConnectionBuilder()
            .WithUrl(hubUrl, c =>
            {
                c.Transports = o.Transports;
                c.HttpMessageHandlerFactory = _ => handlers.CreateHandler(HttpClientName);
                c.AccessTokenProvider = () => Task.FromResult<string?>(token);
            })
            .Build();
        foreach (var name in PayloadEvents)
        {
            connection.On<JsonElement>(name, payload => browsers.Clients.All.SendAsync(name, payload));
        }
        foreach (var name in SignalEvents)
        {
            connection.On(name, () => browsers.Clients.All.SendAsync(name));
        }

        try
        {
            await connection.StartAsync(ct);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private async Task SetLiveAsync(bool live)
    {
        if (!live && !state.Live)
        {
            return; // already paused: nothing new to tell
        }
        state.Live = live;
        try
        {
            await browsers.Clients.All.SendAsync(MeshHubNames.RelayEvent, new { live });
        }
#pragma warning disable CA1031 // telling the browsers is best effort
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogFailed(logger, ex.Message);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Live updates are off: set {Section}:Username and {Section}:Password to an account for the website's relay (a User, not an Admin). Pages still work and update on reload.")]
    private static partial void LogNoAccount(ILogger logger, string section);

    [LoggerMessage(Level = LogLevel.Information, Message = "Live updates: connected to the API's hub at {Url}")]
    private static partial void LogConnected(ILogger logger, Uri url);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Live updates: lost the connection to the API's hub; reconnecting")]
    private static partial void LogLost(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Live updates: can't connect to the API's hub ({Reason}); retrying")]
    private static partial void LogFailed(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Live updates: the relay account '{Username}' can't sign in to the API ({Reason}); retrying")]
    private static partial void LogSignInFailed(ILogger logger, string username, string reason);
}

public static class LiveUpdatesSetup
{
    /// <summary>The browsers' hub and the relay from the API's hub (the website on its own; S-07).</summary>
    public static IServiceCollection AddMeshCoreLiveUpdates(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSignalR(o => o.EnableDetailedErrors = false);
        services.Configure<RelayOptions>(configuration.GetSection(RelayOptions.SectionName));
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<RelayState>();
        services.AddHttpClient(ApiHubRelay.HttpClientName);
        services.AddHostedService<ApiHubRelay>();
        return services;
    }
}
