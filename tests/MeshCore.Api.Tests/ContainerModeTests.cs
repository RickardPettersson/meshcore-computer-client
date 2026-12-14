using System.Net;
using System.Net.Http.Json;
using MeshCore.Api.Hosting;
using MeshCore.Contracts;
using MeshCore.Hosting;
using Microsoft.Extensions.Configuration;

namespace MeshCore.Api.Tests;

/// <summary>Container mode and the setup code for the first Admin (KUBERNETES-PLAN K-03).</summary>
public sealed class ContainerModeTests
{
    private const string Code = "setup-code-for-tests-0123456789";

    private static IConfiguration Settings(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    [Fact]
    public void In_container_mode_the_websites_and_bridges_endpoints_may_use_plain_http_on_the_pods_network()
    {
        var pod = new[] { (EndpointBinding.InternalUrlKey, (string?)"http://0.0.0.0:8080"), (EndpointBinding.BridgeUrlKey, "http://0.0.0.0:8083") };

        Assert.NotNull(EndpointBinding.Problem(Settings(pod)));
        Assert.Null(EndpointBinding.Problem(Settings([.. pod, (ContainerMode.Key, "true")])));
        // The scripts' endpoint still listens only on loopback (kubectl port-forward reaches it there).
        Assert.NotNull(EndpointBinding.Problem(Settings((ContainerMode.Key, "true"), (EndpointBinding.LocalUrlKey, "http://0.0.0.0:5081"))));
    }

    [Fact]
    public void Container_settings_replace_the_files_and_the_environment_still_wins()
    {
        var folder = Directory.CreateTempSubdirectory("meshcore-container-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(folder, "appsettings.json"), """{ "Kestrel": { "Endpoints": { "Internal": { "Url": "http://127.0.0.1:5082" } } } }""");
            var configuration = new ConfigurationManager();
            configuration.SetBasePath(folder).AddJsonFile("appsettings.json").AddInMemoryCollection([new("Other", "from the environment")]);

            ContainerMode.AddDefaults(configuration, new Dictionary<string, string?> { [EndpointBinding.InternalUrlKey] = "http://0.0.0.0:8080", ["Other"] = "default" });

            Assert.Equal("http://0.0.0.0:8080", configuration[EndpointBinding.InternalUrlKey]);
            Assert.Equal("from the environment", configuration["Other"]);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task With_a_setup_code_only_that_code_makes_the_first_admin()
    {
        using var api = new ApiFactory { Settings = [("MeshCore:SetupCode", Code)] };
        using var client = api.CreateClient();

        var status = await client.GetFromJsonAsync<SetupStatusResponse>("/api/v1/auth/setup-required");
        Assert.Equal(new SetupStatusResponse(true, SetupCodeRequired: true, SetupClosed: false), status);

        var none = await client.PostAsJsonAsync("/api/v1/auth/setup", new SetupRequest("admin", "correct horse battery"));
        var wrong = await client.PostAsJsonAsync("/api/v1/auth/setup", new SetupRequest("admin", "correct horse battery", "not the code"));
        Assert.Equal(HttpStatusCode.Forbidden, none.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, wrong.StatusCode);
        Assert.Contains("Wrong setup code", await wrong.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.True((await client.GetFromJsonAsync<SetupStatusResponse>("/api/v1/auth/setup-required"))!.SetupRequired);

        var right = await client.PostAsJsonAsync("/api/v1/auth/setup", new SetupRequest("admin", "correct horse battery", Code));
        Assert.Equal(HttpStatusCode.Created, right.StatusCode);
        // Done: the code no longer matters, and setup says so as before.
        Assert.Equal(new SetupStatusResponse(false), await client.GetFromJsonAsync<SetupStatusResponse>("/api/v1/auth/setup-required"));
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/api/v1/auth/setup", new SetupRequest("other", "correct horse battery", Code))).StatusCode);
    }

    [Fact]
    public async Task In_container_mode_without_a_setup_code_setup_is_closed()
    {
        using var api = new ApiFactory { Settings = [(ContainerMode.Key, "true")] };
        using var client = api.CreateClient();

        Assert.Equal(new SetupStatusResponse(true, SetupCodeRequired: false, SetupClosed: true),
            await client.GetFromJsonAsync<SetupStatusResponse>("/api/v1/auth/setup-required"));
        var refused = await client.PostAsJsonAsync("/api/v1/auth/setup", new SetupRequest("admin", "correct horse battery"));
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains("MeshCore__SetupCode", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_setup_code_on_a_computer_setup_works_as_before()
    {
        using var api = new ApiFactory();
        using var client = api.CreateClient();

        Assert.Equal(new SetupStatusResponse(true), await client.GetFromJsonAsync<SetupStatusResponse>("/api/v1/auth/setup-required"));
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/v1/auth/setup", new CredentialsRequest("admin", "correct horse battery"))).StatusCode);
    }

    [Fact]
    public async Task In_container_mode_the_api_answers_its_probe_and_keeps_no_log_files()
    {
        using var api = new ApiFactory { Settings = [(ContainerMode.Key, "true"), ("MeshCore:SetupCode", Code)] };
        using var client = api.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/healthz")).StatusCode);
        await client.PostAsJsonAsync("/api/v1/auth/setup", new SetupRequest("admin", "correct horse battery", "not the code")); // an audit event

        Assert.False(Directory.Exists(Path.Combine(api.DataDirectory, "logs")));
    }
}
