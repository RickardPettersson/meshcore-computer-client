using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MeshCore.Security.Tests;

/// <summary>
/// One of the real programs, started as its own process: <c>dotnet MeshCore.Api.dll</c> or <c>dotnet MeshCore.Web.dll</c>
/// from this project's output folder, in a folder of its own that holds its <c>appsettings.json</c> (so the program reads
/// and rewrites that file, as an installed copy does) and its data folder (keys, database, logs).
/// </summary>
public sealed class RunningProgram : IAsyncDisposable
{
    // Every program still running when the test run ends is stopped, whatever happened to the test that started it.
    private static readonly List<Process> Started = [];

    private readonly Process process;
    private readonly StringBuilder output = new();

    static RunningProgram() => AppDomain.CurrentDomain.ProcessExit += (_, _) =>
    {
        lock (Started)
        {
            foreach (var p in Started)
            {
                try
                {
                    if (!p.HasExited)
                    {
                        p.Kill(entireProcessTree: true);
                    }
                }
                catch (InvalidOperationException)
                {
                }
            }
        }
    };

    private RunningProgram(Process process, string folder)
    {
        this.process = process;
        Folder = folder;
    }

    /// <summary>The program's folder: <c>appsettings.json</c> and <c>data/</c>.</summary>
    public string Folder { get; }

    public string SettingsFile => Path.Combine(Folder, "appsettings.json");

    public string LogFolder => Path.Combine(Folder, "data", "logs");

    /// <summary>Everything the program wrote to the console so far (stdout and stderr).</summary>
    public string Output
    {
        get
        {
            lock (output)
            {
                return output.ToString();
            }
        }
    }

    public bool HasExited => process.HasExited;

    /// <summary>
    /// This project's output folder, except for the bridge: it runs from its own build folder, as the API and website
    /// have ASP.NET Core and the bridge doesn't, so this folder may lack packages only the bridge brings.
    /// </summary>
    private static string ProgramFolder(string program)
    {
        if (program != "MeshCore.Bridge")
        {
            return AppContext.BaseDirectory;
        }
        var folder = typeof(RunningProgram).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
            .Cast<System.Reflection.AssemblyMetadataAttribute>().Single(a => a.Key == "BridgeFolder").Value!;
        return Path.GetFullPath(folder.Replace('\\', Path.DirectorySeparatorChar));
    }

    public int ExitCode => process.ExitCode;

    /// <summary>Writes <paramref name="settings"/> as the program's appsettings.json and starts it.</summary>
    public static RunningProgram Start(string program, string folder, JsonObject settings, params string[] args)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "appsettings.json"), settings.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = folder, // the program uses the appsettings.json in its current folder
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add(Path.Combine(ProgramFolder(program), program + ".dll"));
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        start.Environment["DOTNET_ENVIRONMENT"] = "Production";
        start.Environment.Remove("ASPNETCORE_URLS");
        var process = new Process { StartInfo = start };
        var running = new RunningProgram(process, folder);
        process.OutputDataReceived += (_, e) => running.Append(e.Data);
        process.ErrorDataReceived += (_, e) => running.Append(e.Data);
        process.Start();
        lock (Started)
        {
            Started.Add(process);
        }
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return running;
    }

    /// <summary>Waits until <paramref name="url"/> answers at all, or fails with the program's output.</summary>
    public async Task WaitUntilListeningAsync(Uri url)
    {
        using var http = new HttpClient(new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator, // only waiting for it to listen
        }) { Timeout = TimeSpan.FromSeconds(5) };
        var until = DateTime.UtcNow.AddSeconds(60);
        while (true)
        {
            if (process.HasExited)
            {
                Assert.Fail($"{Path.GetFileName(Folder)} exited ({process.ExitCode}):\n{Output}");
            }
            try
            {
                using var _ = await http.GetAsync(url);
                return;
            }
            catch (HttpRequestException)
            {
            }
            catch (TaskCanceledException)
            {
            }
            Assert.True(DateTime.UtcNow < until, $"{Path.GetFileName(Folder)} never answered on {url}:\n{Output}");
            await Task.Delay(100);
        }
    }

    /// <summary>For a program that should refuse to start: waits for it to exit.</summary>
    public async Task<int> WaitForExitAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            Assert.Fail($"{Path.GetFileName(Folder)} kept running:\n{Output}");
        }
        process.WaitForExit(); // the rest of its output
        return process.ExitCode;
    }

    /// <summary>Stops the program (and so closes its log files).</summary>
    public async Task StopAsync()
    {
        if (!process.HasExited)
        {
            process.Kill(entireProcessTree: true);
        }
        await process.WaitForExitAsync();
    }

    /// <summary>The text of every file in the program's log folder.</summary>
    public IEnumerable<(string File, string Text)> LogFiles() =>
        Directory.Exists(LogFolder)
            ? Directory.EnumerateFiles(LogFolder, "*", SearchOption.AllDirectories).Select(f => (f, ReadShared(f)))
            : [];

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        process.Dispose();
    }

    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private void Append(string? line)
    {
        if (line is null)
        {
            return;
        }
        lock (output)
        {
            output.AppendLine(line);
        }
    }
}

/// <summary>Ports, folders, settings and clients for the tests.</summary>
public static class Lab
{
    public const string WebsitePassword = "security-suite-website-password-0123456789";
    public const string Admin = "admin";
    public const string AdminPassword = "correct horse battery staple";

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string NewFolder() =>
        Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "mcc-security", Guid.NewGuid().ToString("N"))).FullName;

    private static readonly HashSet<int> GivenPorts = [];

    /// <summary>
    /// A free port for a program to listen on, from 20000–31999: below the ephemeral ranges (Linux 32768+, Windows 49152+)
    /// that outgoing connections use, so the test's own clients can't take it between this check and the program binding
    /// it. Never the same port twice in a run.
    /// </summary>
    public static int FreePort()
    {
        lock (GivenPorts)
        {
            for (var attempt = 0; attempt < 1000; attempt++)
            {
                var port = Random.Shared.Next(20000, 32000);
                if (!GivenPorts.Add(port))
                {
                    continue;
                }
                try
                {
                    using var listener = new TcpListener(IPAddress.Loopback, port);
                    listener.Start();
                    return port;
                }
                catch (SocketException)
                {
                    // In use; try another.
                }
            }
        }
        throw new InvalidOperationException("No free port found in 20000-31999.");
    }

    /// <summary>The API's appsettings.json: the simulator, its two endpoints, and the website password (plain: it is encrypted on start).</summary>
    public static JsonObject ApiSettings(string local, string @internal, string? websitePassword = WebsitePassword) => new()
    {
        ["MeshCore"] = new JsonObject
        {
            ["Connection"] = "simulator",
            ["DataDirectory"] = "data",
            ["ConsoleChat"] = false,
            ["SimulatorMessageInterval"] = "01:00:00",
        },
        ["Kestrel"] = new JsonObject
        {
            ["Endpoints"] = new JsonObject
            {
                ["Local"] = new JsonObject { ["Url"] = local },
                ["Internal"] = new JsonObject { ["Url"] = @internal },
            },
        },
        ["BatteryLog"] = new JsonObject { ["Enabled"] = false },
        ["Images"] = new JsonObject { ["Enabled"] = false },
        ["Api"] = new JsonObject { ["Website"] = new JsonObject { ["Username"] = "website", ["Password"] = websitePassword } },
        // A short account lockout, so a test can see it end.
        ["Auth"] = new JsonObject { ["LockoutAttempts"] = 5, ["LockoutDuration"] = "00:00:03" },
        ["Serilog"] = new JsonObject
        {
            ["MinimumLevel"] = new JsonObject
            {
                ["Default"] = "Information",
                ["Override"] = new JsonObject { ["Microsoft"] = "Warning", ["Microsoft.Hosting.Lifetime"] = "Information", ["MeshCore"] = "Debug" },
            },
        },
    };

    /// <summary>The website's appsettings.json: one loopback port, no HTTPS of its own, the API's address and password.</summary>
    public static JsonObject WebSettings(int port, string apiBaseUrl, string? password = WebsitePassword, string? thumbprint = null) => new()
    {
        ["Kestrel"] = new JsonObject { ["Endpoints"] = new JsonObject { ["Web"] = new JsonObject { ["Url"] = $"http://127.0.0.1:{port}" } } },
        ["Web"] = new JsonObject
        {
            ["ApiBaseUrl"] = apiBaseUrl,
            ["DataDirectory"] = "data",
            ["Api"] = new JsonObject { ["Username"] = "website", ["Password"] = password, ["CertificateThumbprint"] = thumbprint },
            ["Https"] = new JsonObject { ["Enabled"] = false },
        },
        ["Serilog"] = new JsonObject
        {
            ["MinimumLevel"] = new JsonObject
            {
                ["Default"] = "Information",
                ["Override"] = new JsonObject { ["Microsoft"] = "Warning", ["Microsoft.Hosting.Lifetime"] = "Information", ["MeshCore"] = "Debug" },
            },
        },
    };

    /// <summary>
    /// A client whose connections come from <paramref name="from"/> (any 127.x.y.z address is this computer), so the API
    /// sees another caller than the website on 127.0.0.1.
    /// </summary>
    public static HttpClient From(string from, Uri baseAddress) => new(Handler(from)) { BaseAddress = baseAddress };

    /// <summary>A handler whose connections come from <paramref name="from"/>, also for WebSockets (<c>ClientWebSocket.ConnectAsync</c>).</summary>
    public static SocketsHttpHandler Handler(string from) => new()
    {
        ConnectCallback = async (context, ct) =>
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                socket.Bind(new IPEndPoint(IPAddress.Parse(from), 0));
                await socket.ConnectAsync(context.DnsEndPoint, ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        },
        UseCookies = false,
        AllowAutoRedirect = false,
    };

    public static AuthenticationHeaderValue Basic(string username, string password) =>
        new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}")));

    public static async Task<string> TokenAsync(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Json)).GetProperty("accessToken").GetString()!;
    }

    /// <summary>Fails with the answer's body unless it is a success.</summary>
    public static async Task OkAsync(Task<HttpResponseMessage> request)
    {
        var response = await request;
        Assert.True(response.IsSuccessStatusCode, $"{response.RequestMessage?.RequestUri}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
    }

    public static Task<HttpResponseMessage> SignInAsync(HttpClient client, string username, string password) =>
        client.PostAsJsonAsync("/api/v1/auth/token", new { username, password });

    public static void DeleteFolder(string folder)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                Directory.Delete(folder, recursive: true);
                return;
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(200); // a process that just stopped may hold a file for a moment on Windows
            }
        }
    }
}

/// <summary>
/// Both programs, running: the API (simulator radio) and the website pointed at the API's internal endpoint, plus the
/// Admin made by a script on the API's local endpoint.
/// </summary>
public sealed class Platform : IAsyncLifetime
{
    private readonly string folder = Lab.NewFolder();

    /// <summary>Log ASP.NET's own events at Information too (whole request addresses), as people do when troubleshooting.</summary>
    public bool FrameworkLogging { get; init; }

    public RunningProgram Api { get; private set; } = null!;

    public RunningProgram Web { get; private set; } = null!;

    /// <summary>The API's local endpoint (scripts, bearer tokens).</summary>
    public Uri Local { get; private set; } = null!;

    /// <summary>The API's internal endpoint (the website, its password).</summary>
    public Uri Internal { get; private set; } = null!;

    public Uri Website { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        try
        {
            await StartAsync();
        }
        catch
        {
            await DisposeAsync(); // xUnit doesn't dispose a fixture that failed to start
            throw;
        }
    }

    private async Task StartAsync()
    {
        var (local, @internal, web) = (Lab.FreePort(), Lab.FreePort(), Lab.FreePort());
        Local = new Uri($"http://127.0.0.1:{local}");
        Internal = new Uri($"http://127.0.0.1:{@internal}");
        Website = new Uri($"http://127.0.0.1:{web}");
        var (apiSettings, webSettings) = (Lab.ApiSettings(Local.ToString(), Internal.ToString()), Lab.WebSettings(web, Internal.ToString()));
        if (FrameworkLogging)
        {
            apiSettings["Serilog"]!["MinimumLevel"]!["Override"]!["Microsoft"] = "Information";
            webSettings["Serilog"]!["MinimumLevel"]!["Override"]!["Microsoft"] = "Information";
        }
        Api = RunningProgram.Start("MeshCore.Api", Path.Combine(folder, "api"), apiSettings);
        await Api.WaitUntilListeningAsync(new Uri(Local, "/healthz"));
        Web = RunningProgram.Start("MeshCore.Web", Path.Combine(folder, "web"), webSettings);
        await Web.WaitUntilListeningAsync(new Uri(Website, "/healthz"));
        using var script = new HttpClient { BaseAddress = Local };
        (await script.PostAsJsonAsync("/api/v1/auth/setup", new { username = Lab.Admin, password = Lab.AdminPassword })).EnsureSuccessStatusCode();
    }

    public async Task DisposeAsync()
    {
        if (Web is not null)
        {
            await Web.DisposeAsync();
        }
        if (Api is not null)
        {
            await Api.DisposeAsync();
        }
        Lab.DeleteFolder(folder);
    }

    /// <summary>A client on the internal endpoint from <paramref name="from"/>, with the website password unless told otherwise.</summary>
    public HttpClient WebsiteClient(string from = "127.0.0.1", string? password = Lab.WebsitePassword)
    {
        var client = Lab.From(from, Internal);
        if (password is not null)
        {
            client.DefaultRequestHeaders.Authorization = Lab.Basic("website", password);
        }
        return client;
    }
}
