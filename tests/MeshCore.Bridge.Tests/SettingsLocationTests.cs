using MeshCore.Hosting;

namespace MeshCore.Bridge.Tests;

/// <summary>
/// Which folder's appsettings.json a program uses (all three programs share <see cref="SettingsLocation"/>). Found in B-10:
/// run from inside the release's api folder, the bridge and the website wrote their passwords into the API's settings.
/// </summary>
public sealed class SettingsLocationTests : IDisposable
{
    private const string ApiSettings = """
        {
          // the API: the radio, the endpoints
          "MeshCore": { "Connection": "bridge" },
          "Kestrel": { "Endpoints": { "Bridge": { "Url": "http://127.0.0.1:5083" } } },
          "Api": { "Bridge": { "Password": null } },
        }
        """;

    private const string WebSettings = """{ "Kestrel": { }, "Web": { "ApiBaseUrl": "http://127.0.0.1:5082" } }""";

    private const string BridgeSettings = """{ "Bridge": { "Radio": { "Connection": "auto" } }, "Logging": { } }""";

    private readonly string _root = Directory.CreateTempSubdirectory("meshcore-settings-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Folder(string name, string? settings)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, name)).FullName;
        if (settings is not null)
        {
            File.WriteAllText(Path.Combine(folder, SettingsLocation.FileName), settings);
        }
        return folder;
    }

    [Fact]
    public void Each_program_recognises_its_own_settings()
    {
        Assert.Equal(SettingsLocation.Api, SettingsLocation.Owner(Path.Combine(Folder("api", ApiSettings), "appsettings.json")));
        Assert.Equal(SettingsLocation.Web, SettingsLocation.Owner(Path.Combine(Folder("web", WebSettings), "appsettings.json")));
        Assert.Equal(SettingsLocation.Bridge, SettingsLocation.Owner(Path.Combine(Folder("bridge", BridgeSettings), "appsettings.json")));
    }

    [Fact]
    public void The_API_settings_stay_the_API_s_after_another_program_wrote_into_them()
    {
        // As the B-10 mistake left it: the bridge's and the website's sections added to the API's file.
        var api = Folder("api", """{ "MeshCore": { }, "Bridge": { "Api": { } }, "Web": { "Api": { } } }""");
        Assert.Equal(SettingsLocation.Api, SettingsLocation.Owner(Path.Combine(api, "appsettings.json")));
    }

    [Theory]
    [InlineData("{ }")]
    [InlineData("""{ "Serilog": { } }""")]
    [InlineData("[ 1, 2 ]")]
    [InlineData("{ broken")]
    [InlineData("﻿{ \"Other\": 1 }")]
    public void A_file_of_no_known_program_has_no_owner(string settings) =>
        Assert.Null(SettingsLocation.Owner(Path.Combine(Folder("x", settings), "appsettings.json")));

    [Fact]
    public void A_settings_file_with_a_byte_order_mark_is_read()
    {
        var folder = Folder("bom", "﻿" + BridgeSettings);
        Assert.Equal(SettingsLocation.Bridge, SettingsLocation.Owner(Path.Combine(folder, "appsettings.json")));
    }

    [Theory]
    [InlineData(SettingsLocation.Bridge, "bridge")]
    [InlineData(SettingsLocation.Web, "web")]
    public void Run_from_the_API_s_folder_another_program_uses_its_own_folder(string program, string own)
    {
        var api = Folder("api", ApiSettings);
        var programFolder = Folder(own, program == SettingsLocation.Bridge ? BridgeSettings : WebSettings);

        Assert.Equal(programFolder, SettingsLocation.Choose(api, programFolder, program, isWindowsService: false));
        Assert.Equal(api, SettingsLocation.Choose(api, Folder("api-bin", ApiSettings), SettingsLocation.Api, isWindowsService: false));
    }

    [Fact]
    public void Another_program_s_file_is_never_used_even_with_none_in_the_program_s_folder()
    {
        var api = Folder("api", ApiSettings);
        var bare = Folder("bridge", settings: null);
        Assert.Equal(bare, SettingsLocation.Choose(api, bare, SettingsLocation.Bridge, isWindowsService: false));
    }

    [Fact]
    public void The_current_folder_wins_when_its_file_is_the_program_s_or_unknown()
    {
        // A Linux service runs in /etc/meshcore-computer-client/bridge, with the program in /opt.
        var etc = Folder("etc", BridgeSettings);
        var opt = Folder("opt", BridgeSettings);
        Assert.Equal(etc, SettingsLocation.Choose(etc, opt, SettingsLocation.Bridge, isWindowsService: false));

        var minimal = Folder("minimal", """{ "Logging": { } }""");
        Assert.Equal(minimal, SettingsLocation.Choose(minimal, opt, SettingsLocation.Bridge, isWindowsService: false));
    }

    [Fact]
    public void Without_a_file_here_the_program_s_folder_or_nothing()
    {
        var empty = Folder("empty", settings: null);
        var program = Folder("program", WebSettings);
        Assert.Equal(program, SettingsLocation.Choose(empty, program, SettingsLocation.Web, isWindowsService: false));
        Assert.Null(SettingsLocation.Choose(empty, Folder("bare", settings: null), SettingsLocation.Web, isWindowsService: false));
    }

    [Fact]
    public void A_Windows_service_always_uses_the_program_s_folder()
    {
        var bridge = Folder("bridge", BridgeSettings);
        var program = Folder("program", settings: null);
        Assert.Equal(program, SettingsLocation.Choose(bridge, program, SettingsLocation.Bridge, isWindowsService: true));
    }
}
