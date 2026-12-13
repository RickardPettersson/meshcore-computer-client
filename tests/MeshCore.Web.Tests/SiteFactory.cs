using MeshCore.Client.Tests;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;

namespace MeshCore.Web.Tests;

/// <summary>
/// The whole platform for page tests (S-08): <c>MeshCore.Api</c> and <c>MeshCore.Web</c> as two programs, in memory. The
/// website reaches the API through its in-memory handler, from loopback, so page tests exercise the real API. Radio,
/// image host and settings go to the API (settings to both); <see cref="Services"/> are the API's.
/// </summary>
public sealed class SiteFactory : IDisposable
{
    private ApiFactory? _api;
    private WebOnlyFactory? _web;

    internal FakeRadio? Radio { get; init; } = ApiFactory.DefaultRadio();

    internal FakeImageHost ImageHost { get; init; } = new();

    internal (string Key, string Value)[] Settings { get; init; } = [];

    internal bool UseSimulator { get; init; }

    /// <summary>How often the simulator receives a message (default: once an hour, so never during a test).</summary>
    internal TimeSpan SimulatorInterval { get; init; } = TimeSpan.FromHours(1);

    /// <summary>The radio behind a radio bridge (see <see cref="ApiFactory.ViaBridge"/>).</summary>
    internal bool ViaBridge { get; init; } = TestBridge.FromEnvironment;

    internal string[] BridgeAllowCommands { get; init; } = TestBridge.AllDangerousCommands;

    public ApiFactory Api => _api ??= new ApiFactory
    {
        Radio = Radio, ImageHost = ImageHost, Settings = Settings, UseSimulator = UseSimulator, SimulatorInterval = SimulatorInterval,
        ViaBridge = ViaBridge, BridgeAllowCommands = BridgeAllowCommands,
    };

    public WebOnlyFactory Web => _web ??= new WebOnlyFactory(Api) { Settings = Settings };

    public IServiceProvider Services => Api.Services;

    /// <summary>The website's in-memory server (browsers talk to it).</summary>
    public TestServer Server => Web.Server;

    public HttpClient CreateClient(WebApplicationFactoryClientOptions options) => Web.CreateClient(options);

    public Task WaitForRadioAsync() => Api.WaitForRadioAsync();

    public Task<HttpClient> AdminClientAsync(string username = "admin", string password = "correct horse battery") =>
        Api.AdminClientAsync(username, password);

    public Task<HttpClient> SignInAsync(string username, string password) => Api.SignInAsync(username, password);

    public void Dispose()
    {
        _web?.Dispose();
        _api?.Dispose();
    }
}
