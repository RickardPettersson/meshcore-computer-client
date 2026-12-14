using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MeshCore.Hosting;

/// <summary>A setting that can't be used: the program stops with <see cref="Exception.Message"/>, which never holds the value.</summary>
public sealed class SettingsException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Encrypts secret settings for <c>appsettings.json</c> as <c>enc:v1:&lt;payload&gt;</c>, with ASP.NET Data Protection and
/// the program's own key ring (<c>data/keys</c>, protected with DPAPI on Windows). A value can be read only by the program
/// that wrote it, on that computer, as that user. See docs/WEBSITE-PASSWORD.md.
/// </summary>
public sealed class SettingsProtector
{
    public const string Prefix = "enc:v1:";
    private const string Purpose = "MeshCore.Settings.v1";
    private readonly IDataProtector protector;

    public SettingsProtector(IDataProtectionProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        protector = provider.CreateProtector(Purpose);
    }

    /// <summary>The program's key ring for this data folder (<see cref="SettingsKeyRing"/>).</summary>
    public static SettingsProtector ForDataDirectory(string dataDirectory) => new(SettingsKeyRing.Create(dataDirectory));

    public static bool IsEncrypted(string? value) => value?.StartsWith(Prefix, StringComparison.Ordinal) == true;

    public string Protect(string plain)
    {
        ArgumentNullException.ThrowIfNull(plain);
        return Prefix + protector.Protect(plain);
    }

    /// <summary>The plain value. Throws <see cref="CryptographicException"/> when this key ring can't read it.</summary>
    public string Unprotect(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (!IsEncrypted(value))
        {
            throw new ArgumentException("Not an encrypted setting.", nameof(value));
        }
        return protector.Unprotect(value[Prefix.Length..]);
    }
}

/// <summary>
/// Sets one value in a JSON settings file and leaves the rest of the file exactly as it was: other keys, their order,
/// formatting and comments. Missing sections are added. The file is replaced in one step, never left half written.
/// </summary>
public static class JsonSettingsFile
{
    private static readonly JsonSerializerOptions StringOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly byte[] Bom = [0xEF, 0xBB, 0xBF];

    /// <summary>Sets <paramref name="key"/> (configuration form, e.g. <c>Web:Api:Password</c>) to a string.</summary>
    public static void SetString(string path, string key, string value)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(value);

        var bytes = File.Exists(path) ? File.ReadAllBytes(path) : Encoding.UTF8.GetBytes("{\n}\n");
        var hasBom = bytes.AsSpan().StartsWith(Bom);
        var text = Encoding.UTF8.GetString(hasBom ? bytes[3..] : bytes);
        var updated = SetString(text, key.Split(':'), value);

        var output = Encoding.UTF8.GetBytes(updated);
        var temp = path + ".tmp";
        using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            if (hasBom)
            {
                file.Write(Bom);
            }
            file.Write(output);
            file.Flush(flushToDisk: true);
        }
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>The text of a settings file with one string value set. Exposed for tests.</summary>
    internal static string SetString(string json, string[] segments, string value)
    {
        var literal = JsonSerializer.Serialize(value, StringOptions);
        var utf8 = Encoding.UTF8.GetBytes(json); // reader positions are UTF-8 byte offsets: splice bytes, not chars
        var reader = new Utf8JsonReader(utf8, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            throw new SettingsException("The settings file doesn't hold a JSON object.");
        }

        var place = Find(ref reader, segments, 0);
        var newline = json.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        string insert;
        int from, to;
        if (place.Found)
        {
            (insert, from, to) = (literal, place.ValueStart, place.ValueEnd);
        }
        else
        {
            var closingIndent = IndentOfLine(utf8, place.ObjectEnd);
            var remaining = segments[place.Level..];
            if (place.LastMemberEnd >= 0)
            {
                var memberIndent = IndentOfLine(utf8, place.LastMemberEnd - 1);
                var at = place.LastMemberEnd;
                var comma = ",";
                var next = SkipWhitespace(utf8, at);
                if (next < utf8.Length && utf8[next] == (byte)',')
                {
                    at = next + 1; // a trailing comma is already there
                    comma = "";
                }
                insert = comma + newline + memberIndent + Member(remaining, literal, memberIndent, newline);
                (from, to) = (at, at);
            }
            else
            {
                var memberIndent = closingIndent + "  ";
                insert = newline + memberIndent + Member(remaining, literal, memberIndent, newline) + newline + closingIndent;
                (from, to) = (place.ObjectStart + 1, place.ObjectEnd); // replaces the blank inside "{ }"
            }
        }

        var result = new byte[from + Encoding.UTF8.GetByteCount(insert) + (utf8.Length - to)];
        utf8.AsSpan(0, from).CopyTo(result);
        var written = Encoding.UTF8.GetBytes(insert, result.AsSpan(from));
        utf8.AsSpan(to).CopyTo(result.AsSpan(from + written));
        return Encoding.UTF8.GetString(result);
    }

    private readonly record struct Place(bool Found, int ValueStart, int ValueEnd, int Level, int ObjectStart, int ObjectEnd, int LastMemberEnd);

    /// <summary>Reader is on the StartObject of the section for <c>segments[..level]</c>.</summary>
    private static Place Find(ref Utf8JsonReader reader, string[] segments, int level)
    {
        var objectStart = (int)reader.TokenStartIndex;
        var lastMemberEnd = -1;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                return new Place(false, 0, 0, level, objectStart, (int)reader.TokenStartIndex, lastMemberEnd);
            }
            // Configuration keys are case-insensitive, so the file's own spelling of a section counts.
            var matches = string.Equals(reader.GetString(), segments[level], StringComparison.OrdinalIgnoreCase);
            reader.Read();
            if (matches && level == segments.Length - 1)
            {
                var start = (int)reader.TokenStartIndex;
                reader.Skip();
                return new Place(true, start, (int)reader.BytesConsumed, level, 0, 0, 0);
            }
            if (matches)
            {
                if (reader.TokenType != JsonTokenType.StartObject)
                {
                    throw new SettingsException($"\"{string.Join(':', segments[..(level + 1)])}\" in the settings file isn't a section.");
                }
                return Find(ref reader, segments, level + 1);
            }
            reader.Skip();
            lastMemberEnd = (int)reader.BytesConsumed;
        }
        throw new SettingsException("The settings file ends too early.");
    }

    private static string Member(string[] segments, string literal, string indent, string newline)
    {
        var name = JsonSerializer.Serialize(segments[0], StringOptions);
        if (segments.Length == 1)
        {
            return $"{name}: {literal}";
        }
        var inner = indent + "  ";
        return $"{name}: {{{newline}{inner}{Member(segments[1..], literal, inner, newline)}{newline}{indent}}}";
    }

    private static string IndentOfLine(byte[] utf8, int position)
    {
        var lineStart = position;
        while (lineStart > 0 && utf8[lineStart - 1] != (byte)'\n')
        {
            lineStart--;
        }
        var end = lineStart;
        while (end < utf8.Length && (utf8[end] == (byte)' ' || utf8[end] == (byte)'\t'))
        {
            end++;
        }
        return Encoding.UTF8.GetString(utf8, lineStart, end - lineStart);
    }

    private static int SkipWhitespace(byte[] utf8, int position)
    {
        while (position < utf8.Length && utf8[position] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
        {
            position++;
        }
        return position;
    }
}

/// <summary>What happened to the secret settings at startup, logged once the program has a logger.</summary>
public sealed class EncryptedSettingsReport
{
    internal List<(LogLevel Level, string Message)> Notes { get; } = [];
}

public static partial class EncryptedSettings
{
    /// <summary>
    /// For each of <paramref name="keys"/> that has a value: an <c>enc:v1:</c> value is decrypted for the program to use;
    /// a plain value is encrypted in the settings file it came from (or used as it is, with a note, when it came from
    /// the command line or the environment, or the file can't be written). In container mode (<see cref="ContainerMode"/>)
    /// no file is written: a plain value is used as it is, wherever it came from (a Kubernetes Secret). Call after all
    /// configuration sources are added. Throws <see cref="SettingsException"/> when a value can't be decrypted.
    /// </summary>
    public static EncryptedSettingsReport UseEncryptedSettings(this IHostApplicationBuilder builder, string dataDirectory, params string[] keys)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(keys);
        var report = new EncryptedSettingsReport();
        var configuration = (IConfigurationRoot)builder.Configuration;
        SettingsProtector? protector = null;
        SettingsProtector Protector() => protector ??= SettingsProtector.ForDataDirectory(dataDirectory);

        var plainValues = new Dictionary<string, string?>();
        foreach (var key in keys)
        {
            var value = configuration[key];
            if (string.IsNullOrEmpty(value))
            {
                continue;
            }
            if (SettingsProtector.IsEncrypted(value))
            {
                try
                {
                    plainValues[key] = Protector().Unprotect(value);
                }
                catch (CryptographicException ex)
                {
                    throw new SettingsException(
                        $"Can't decrypt {key}. It was encrypted on another computer, by another user, or with keys that are gone "
                        + $"(the folder {Path.Combine(dataDirectory, "keys")}). An encrypted value can't be moved: set it again, "
                        + "see docs/WEBSITE-PASSWORD.md.", ex);
                }
                continue;
            }

            var file = ContainerMode.IsOn(configuration) ? null : SourceFile(configuration, key);
            if (file is null)
            {
                report.Notes.Add((LogLevel.Information,
                    ContainerMode.IsOn(configuration)
                        ? $"{key} is set unencrypted (container mode: from the environment, never written to a file); it is used as it is."
                        : $"{key} is set unencrypted outside the settings files (environment or command line); it is used as it is."));
                continue;
            }
            try
            {
                JsonSettingsFile.SetString(file, key, Protector().Protect(value));
                report.Notes.Add((LogLevel.Information, $"Encrypted {key} in {Path.GetFileName(file)}."));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SettingsException)
            {
                report.Notes.Add((LogLevel.Warning,
                    $"{key} is unencrypted in {file}, and it couldn't be encrypted there ({ex.Message}). It is used as it is."));
            }
            plainValues[key] = value; // the file now holds the encrypted form; the program keeps using the plain one
        }

        if (plainValues.Count > 0)
        {
            // Added last, so it wins over every other source, also after the file reloads with its enc:v1: value.
            builder.Configuration.AddInMemoryCollection(plainValues);
        }
        builder.Services.AddSingleton(report);
        return report;
    }

    /// <summary>Logs what <see cref="UseEncryptedSettings"/> did (never a value), once the program has a logger.</summary>
    public static void LogEncryptedSettings(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        var report = services.GetService<EncryptedSettingsReport>();
        if (report is null)
        {
            return;
        }
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(EncryptedSettings).FullName!);
        foreach (var (level, message) in report.Notes)
        {
            LogNote(logger, level, message);
        }
    }

    /// <summary>The JSON file that gives <paramref name="key"/> its current value, or null when another source does.</summary>
    private static string? SourceFile(IConfigurationRoot configuration, string key)
    {
        foreach (var provider in configuration.Providers.Reverse())
        {
            if (!provider.TryGet(key, out var value) || value is null)
            {
                continue;
            }
            return provider is JsonConfigurationProvider { Source: { Path: { } path, FileProvider: { } files } }
                ? files.GetFileInfo(path).PhysicalPath
                : null;
        }
        return null;
    }

    [LoggerMessage(Message = "{Note}")]
    private static partial void LogNote(ILogger logger, LogLevel level, string note);
}
