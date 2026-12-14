using MeshCore.Data;
using MeshCore.Hosting;
using System.Reflection;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using MeshCore.Api.Images;
using Microsoft.Data.Sqlite;
using SkiaSharp;

namespace MeshCore.Api.Hosting;

/// <summary>
/// <c>MeshCore.Api --self-check</c>: loads the native libraries a published build depends on (SQLite, SkiaSharp), does a tiny
/// bit of work with each, then looks at the configured database without changing it, prints the result and exits. The
/// release build runs it on every platform it ships (no database there yet: that passes).
/// </summary>
internal static class SelfCheck
{
    public const string Argument = "--self-check";

    /// <param name="output">Where the result goes; the console when null.</param>
    public static async Task<int> RunAsync(string[] args, TextWriter? output = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        output ??= Console.Out;
        var version = AppVersion.Current;
        await output.WriteLineAsync($"{Assembly.GetEntryAssembly()?.GetName().Name ?? "MeshCore"} {version} on {RuntimeInformation.RuntimeIdentifier} ({RuntimeInformation.OSDescription})");
        var ok = await CheckAsync(output, "SQLite", () =>
        {
            using var db = new SqliteConnection("Data Source=:memory:");
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "select sqlite_version()";
            return Task.FromResult($"version {command.ExecuteScalar()}");
        });
        ok &= await CheckAsync(output, "SkiaSharp", () =>
        {
            using var bitmap = new SKBitmap(64, 48);
            bitmap.Erase(SKColors.SteelBlue);
            using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            var jpeg = ImageProcessor.Process(png.ToArray(), 32, 80);
            return jpeg.Width == 32 && jpeg.Height == 24 ? Task.FromResult("PNG → JPEG ok") : throw new CheckFailed($"resized to {jpeg.Width}×{jpeg.Height}");
        });
        ok &= await CheckAsync(output, "Database", () => Database([.. args.Where(a => a != Argument)]));
        await output.WriteLineAsync(ok ? "Self-check passed." : "Self-check FAILED.");
        await output.FlushAsync();
        return ok ? 0 : 1;
    }

    /// <summary>The API's own settings, read as on start but without changing anything: no folder made, nothing encrypted.</summary>
    private static async Task<string> Database(string[] args)
    {
        var builder = WebApplication.CreateBuilder(HostingSetup.Options(args, SettingsLocation.Api)).AddLocalSettingsFile();
        var configuration = builder.Configuration;
        var dataDirectory = Path.GetFullPath(configuration["MeshCore:DataDirectory"] ?? "data", builder.Environment.ContentRootPath);
        var password = configuration[DatabaseSettings.PasswordKey];
        if (SettingsProtector.IsEncrypted(password))
        {
            try
            {
                password = SettingsProtector.ForDataDirectory(dataDirectory).Unprotect(password!);
            }
            catch (CryptographicException)
            {
                throw new CheckFailed(
                    $"{DatabaseSettings.PasswordKey} can't be decrypted here. Run the self-check as the user the API runs as (the keys are in {Path.Combine(dataDirectory, "keys")}).");
            }
        }
        DatabaseSettings settings;
        try
        {
            settings = DatabaseSettings.Read(configuration[DatabaseSettings.ProviderKey], configuration[DatabaseSettings.ConnectionStringKey],
                configuration[DatabaseSettings.LegacyConnectionStringKey], string.IsNullOrEmpty(password) ? null : password, dataDirectory, MeshDatabases.All);
        }
        catch (DatabaseSettingsException ex)
        {
            throw new CheckFailed(ex.Message);
        }
        DatabaseReport report;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            report = await DatabaseCheck.RunAsync(settings, timeout.Token);
        }
        catch (Exception ex) when (ex is not CheckFailed)
        {
            throw new CheckFailed($"can't reach {settings.Describe()}: {ex.GetBaseException().Message}");
        }
        return report.TooNew ? throw new CheckFailed(report.ToString()) : report.ToString();
    }

    private static async Task<bool> CheckAsync(TextWriter output, string name, Func<Task<string>> check)
    {
        try
        {
            await output.WriteLineAsync($"  {name}: {await check()}");
            return true;
        }
#pragma warning disable CA1031 // report any failure, whatever it is
        catch (Exception ex)
#pragma warning restore CA1031
        {
            // Our own messages are written for people; anything else gets its type too.
            await output.WriteLineAsync(ex is CheckFailed ? $"  {name}: FAILED: {ex.Message}" : $"  {name}: FAILED: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>A failure with a message written for people.</summary>
    private sealed class CheckFailed(string message) : Exception(message);
}
