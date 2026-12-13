using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Channels;
using MeshCore.Link;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace MeshCore.Bridge.Tests;

/// <summary>A stand-in for the API's bridge endpoint on 127.0.0.1: checks the password and hands each link to the test.</summary>
public sealed class TestApi : IAsyncDisposable
{
    public const string Password = "test-bridge-password-0123456789abcdef";

    private readonly WebApplication _app;
    private readonly Channel<TestLink> _links = Channel.CreateUnbounded<TestLink>();

    private TestApi(WebApplication app) => _app = app;

    public string Url { get; private set; } = "";

    private int _refusals, _requests;

    public int Refusals => Volatile.Read(ref _refusals);

    /// <summary>Requests that reached the endpoint at all (over HTTPS: after the TLS handshake).</summary>
    public int Requests => Volatile.Read(ref _requests);

    /// <summary>With HTTPS: the endpoint's self-signed certificate (like the API's own) and its thumbprint.</summary>
    public X509Certificate2? Certificate { get; private set; }

    public string? Thumbprint => Certificate is null ? null : MeshCore.Hosting.CertificateThumbprint.Of(Certificate);

    public static async Task<TestApi> StartAsync(bool https = false)
    {
        var builder = WebApplication.CreateSlimBuilder();
        var certificate = https ? SelfSigned() : null;
        if (certificate is null)
        {
            builder.WebHost.UseUrls("http://127.0.0.1:0");
        }
        else
        {
            builder.WebHost.UseKestrelHttpsConfiguration();
            builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, l => l.UseHttps(certificate)));
        }
        builder.Logging.ClearProviders();
        var app = builder.Build();
        var api = new TestApi(app) { Certificate = certificate };
        app.Use((http, next) =>
        {
            Interlocked.Increment(ref api._requests);
            return next(http);
        });
        app.UseWebSockets();
        app.Map("/bridge/v1/link", async http =>
        {
            var expected = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"bridge:{Password}"));
            if (http.Request.Headers.Authorization != expected)
            {
                Interlocked.Increment(ref api._refusals);
                http.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
            if (!http.WebSockets.IsWebSocketRequest)
            {
                http.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            using var socket = await http.WebSockets.AcceptWebSocketAsync();
            var link = new TestLink(socket);
            await api._links.Writer.WriteAsync(link);
            await link.Done.Task;
        });
        await app.StartAsync();
        api.Url = app.Urls.First().Replace("https://", "wss://", StringComparison.Ordinal).Replace("http://", "ws://", StringComparison.Ordinal) + "/bridge/v1/link";
        return api;
    }

    /// <summary>A self-signed certificate for 127.0.0.1, which no computer trusts: only pinning accepts it.</summary>
    public static X509Certificate2 SelfSigned()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=MeshCore test API", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        // Through PFX, so the key can be used by the TLS server on Windows too.
        return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), null);
    }

    public async Task<TestLink> NextLinkAsync(TimeSpan? timeout = null)
    {
        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(10));
        return await _links.Reader.ReadAsync(cts.Token);
    }

    public async ValueTask DisposeAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await _app.StopAsync(timeout.Token);
        await _app.DisposeAsync();
        Certificate?.Dispose();
    }
}

/// <summary>The API's end of one link.</summary>
public sealed class TestLink(WebSocket socket)
{
    public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public WebSocket Socket => socket;

    public Task SendAsync(LinkMessage message) =>
        socket.SendAsync(LinkCodec.Encode(message), WebSocketMessageType.Binary, true, CancellationToken.None);

    public Task SendRawAsync(byte[] bytes) => socket.SendAsync(bytes, WebSocketMessageType.Binary, true, CancellationToken.None);

    /// <summary>The next message, or null when the bridge closed the link.</summary>
    public async Task<LinkMessage?> ReceiveAsync(TimeSpan? timeout = null)
    {
        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(10));
        var buffer = new byte[LinkCodec.MaxMessageBytes];
        var count = 0;
        ValueWebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(buffer.AsMemory(count), cts.Token);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }
            count += result.Count;
        }
        while (!result.EndOfMessage);
        Assert.True(LinkCodec.TryDecode(buffer.AsSpan(0, count), out var message, out _, out var detail), detail);
        return message;
    }

    /// <summary>The next message of this type, skipping pings (answered), frames and states in between.</summary>
    public async Task<T> ExpectAsync<T>(TimeSpan? timeout = null) where T : LinkMessage
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
        while (true)
        {
            var left = deadline - DateTime.UtcNow;
            Assert.True(left > TimeSpan.Zero, $"No {typeof(T).Name} in time.");
            var message = await ReceiveAsync(left);
            Assert.True(message is not null, $"The bridge closed the link while the test waited for {typeof(T).Name}.");
            if (message is T wanted)
            {
                return wanted;
            }
            if (message is PingMessage ping)
            {
                await SendAsync(new PongMessage(ping.Id));
            }
        }
    }
}
