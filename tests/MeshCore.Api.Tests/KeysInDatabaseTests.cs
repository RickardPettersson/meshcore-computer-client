using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using MeshCore.Api.Auth;
using MeshCore.Data;
using MeshCore.Hosting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace MeshCore.Api.Tests;

/// <summary>The Data Protection keys in the database, the website's through the API, and the key certificate (KUBERNETES-PLAN K-02).</summary>
public sealed class KeysInDatabaseTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "mcc-tests", "keys-" + Guid.NewGuid().ToString("N"));

    public KeysInDatabaseTests() => Directory.CreateDirectory(_dataDir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dataDir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static IConfiguration Settings(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => KeyValuePair.Create(v.Key, (string?)v.Value))).Build();

    /// <summary>A program's host key ring over <paramref name="repository"/>, as the API and the website set it up.</summary>
    private static IDataProtector Protector(IXmlRepository repository, IConfiguration? settings = null)
    {
        var services = new ServiceCollection().AddLogging();
        services.AddMeshCoreDataProtection(settings ?? Settings(), _ => repository);
        return services.BuildServiceProvider().GetRequiredService<IDataProtectionProvider>().CreateProtector("test");
    }

    [Fact]
    public void The_api_does_not_read_the_keys_while_it_starts()
    {
        // Data Protection has a service that does (so the name is still right)...
        Assert.Contains(new ServiceCollection().AddDataProtection().Services, s => s.ImplementationType?.FullName == HostingSetup.KeyPreloadService);
        // ...and the API leaves it out: the database is often not there yet at that moment.
        using var api = new ApiFactory();
        Assert.DoesNotContain(api.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>(), s => s.GetType().FullName == HostingSetup.KeyPreloadService);
    }

    [Fact]
    public async Task The_table_keeps_each_ring_apart_and_never_replaces_an_element()
    {
        await using var db = await TestDb.CreateAsync();
        var tables = new KeyRingTables(db);

        Assert.True(await tables.AddAsync(KeyRingNames.Api, new KeyRingElement("key-1", "<key id=\"1\" />")));
        Assert.True(tables.Add(KeyRingNames.Website, new KeyRingElement("key-1", "<key id=\"web\" />")));
        Assert.False(await tables.AddAsync(KeyRingNames.Api, new KeyRingElement("key-1", "<key id=\"other\" />")));

        Assert.Equal("<key id=\"1\" />", Assert.Single(await tables.ReadAsync(KeyRingNames.Api)).Xml);
        Assert.Equal("<key id=\"web\" />", Assert.Single(tables.Read(KeyRingNames.Website)).Xml);
        Assert.Throws<ArgumentException>(() => tables.Add("other", new KeyRingElement("key-2", "<key />")));
        Assert.Throws<ArgumentException>(() => tables.Add(KeyRingNames.Api, new KeyRingElement("key-2", new string('x', KeyRingTables.MaxXmlLength + 1))));
    }

    [Fact]
    public async Task A_new_start_reads_the_same_keys_from_the_database_and_writes_no_files()
    {
        await using var db = await TestDb.CreateAsync();
        var protectedText = Protector(new DatabaseKeyRepository(new KeyRingTables(db))).Protect("signed in");

        // Another start (or another computer on the same database): a new key ring that only has the database.
        Assert.Equal("signed in", Protector(new DatabaseKeyRepository(new KeyRingTables(db))).Unprotect(protectedText));
        Assert.Single(await new KeyRingTables(db).ReadAsync(KeyRingNames.Api));
        Assert.False(Directory.Exists(Path.Combine(_dataDir, "keys")));
    }

    [Fact]
    public async Task The_keys_folder_is_copied_in_once_and_what_it_protected_still_opens()
    {
        // Before 2.4: the API's keys in its data folder, protecting the token-signing key among others.
        var before = HostingSetup.KeyRing(_dataDir).CreateProtector("test").Protect("token key");
        var files = Directory.GetFiles(Path.Combine(_dataDir, "keys"), "*.xml");
        File.WriteAllText(Path.Combine(_dataDir, "keys", "notes.xml"), "not xml at all");
        await using var db = await TestDb.CreateAsync();
        var tables = new KeyRingTables(db);

        Assert.Equal(files.Length, await KeyRingFiles.MoveAsync(_dataDir, tables, NullLogger.Instance, CancellationToken.None));

        Assert.Equal("token key", Protector(new DatabaseKeyRepository(tables)).Unprotect(before));
        Assert.True(Directory.Exists(Path.Combine(_dataDir, "keys"))); // still encrypts the passwords in the settings files
        Assert.Equal(0, await KeyRingFiles.MoveAsync(_dataDir, tables, NullLogger.Instance, CancellationToken.None)); // once
        Assert.Equal(files.Length, (await tables.ReadAsync(KeyRingNames.Api)).Count);
    }

    [Fact]
    public async Task Stored_keys_are_encrypted_with_the_key_certificate_or_dpapi_on_windows()
    {
        await using var db = await TestDb.CreateAsync();
        var tables = new KeyRingTables(db);
        var pfx = Path.Combine(_dataDir, "keys.pfx");
        using (var rsa = RSA.Create(2048))
        {
            var request = new CertificateRequest("CN=MeshCore keys", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(5));
            File.WriteAllBytes(pfx, certificate.Export(X509ContentType.Pkcs12, "pfx password"));
        }
        var settings = Settings((KeyCertificate.PathKey, pfx), (KeyCertificate.PasswordKey, "pfx password"));

        var text = Protector(new DatabaseKeyRepository(tables), settings).Protect("hello");

        var xml = Assert.Single(await tables.ReadAsync(KeyRingNames.Api)).Xml;
        Assert.Contains("EncryptedData", xml, StringComparison.Ordinal); // XML encryption with the certificate
        Assert.DoesNotContain("<masterKey", xml, StringComparison.Ordinal);
        Assert.Equal("hello", Protector(new DatabaseKeyRepository(tables), settings).Unprotect(text));
        Assert.ThrowsAny<CryptographicException>(() => Protector(new DatabaseKeyRepository(tables)).Unprotect(text)); // not without it

        // Without the certificate: DPAPI on Windows, as before; elsewhere stored as the keys folder stored them.
        await using var other = await TestDb.CreateAsync();
        _ = Protector(new DatabaseKeyRepository(new KeyRingTables(other))).Protect("hello");
        var plain = Assert.Single(await new KeyRingTables(other).ReadAsync(KeyRingNames.Api)).Xml;
        Assert.Equal(OperatingSystem.IsWindows(), plain.Contains("DpapiXmlDecryptor", StringComparison.Ordinal));
    }

    [Fact]
    public void A_key_certificate_that_cannot_be_used_stops_the_start_with_its_reason()
    {
        Assert.Null(KeyCertificate.Load(Settings()));
        Assert.Contains("no such file", Assert.Throws<SettingsException>(() =>
            KeyCertificate.Load(Settings((KeyCertificate.PathKey, Path.Combine(_dataDir, "missing.pfx"))))).Message, StringComparison.Ordinal);
        Assert.Contains(KeyCertificate.PathKey, Assert.Throws<SettingsException>(() =>
            KeyCertificate.Load(Settings((KeyCertificate.KeyPathKey, "tls.key")))).Message, StringComparison.Ordinal);

        var garbage = Path.Combine(_dataDir, "garbage.pfx");
        File.WriteAllText(garbage, "not a certificate");
        Assert.Contains("couldn't be read", Assert.Throws<SettingsException>(() =>
            KeyCertificate.Load(Settings((KeyCertificate.PathKey, garbage)))).Message, StringComparison.Ordinal);

        // An ECDSA certificate can't encrypt the keys.
        var ec = Path.Combine(_dataDir, "ec.pfx");
        using (var key = ECDsa.Create(ECCurve.NamedCurves.nistP256))
        {
            using var certificate = new CertificateRequest("CN=ec", key, HashAlgorithmName.SHA256).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
            File.WriteAllBytes(ec, certificate.Export(X509ContentType.Pkcs12));
        }
        Assert.Contains("RSA", Assert.Throws<SettingsException>(() => KeyCertificate.Load(Settings((KeyCertificate.PathKey, ec)))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_pem_certificate_and_key_as_in_a_kubernetes_tls_secret_work()
    {
        var crt = Path.Combine(_dataDir, "tls.crt");
        var key = Path.Combine(_dataDir, "tls.key");
        using (var rsa = RSA.Create(2048))
        {
            using var certificate = new CertificateRequest("CN=MeshCore keys", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(5));
            File.WriteAllText(crt, certificate.ExportCertificatePem());
            File.WriteAllText(key, rsa.ExportPkcs8PrivateKeyPem());
        }
        var settings = Settings((KeyCertificate.PathKey, crt), (KeyCertificate.KeyPathKey, key));
        await using var db = await TestDb.CreateAsync();

        var text = Protector(new DatabaseKeyRepository(new KeyRingTables(db)), settings).Protect("hello");

        Assert.Equal("hello", Protector(new DatabaseKeyRepository(new KeyRingTables(db)), settings).Unprotect(text));
        Assert.Contains("EncryptedData", Assert.Single(await new KeyRingTables(db).ReadAsync(KeyRingNames.Api)).Xml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Only_the_website_reads_and_adds_its_keys()
    {
        using var api = new ApiFactory();
        using var website = api.WebsiteClient();

        Assert.Empty(await website.GetFromJsonAsync<WebsiteKeyElement[]>(WebsiteKeyRing.Path) ?? throw new InvalidOperationException());
        Assert.Equal(HttpStatusCode.NoContent, (await website.PostAsJsonAsync(WebsiteKeyRing.Path, new WebsiteKeyElement("key-1", "<key id=\"1\" />"))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await website.PostAsJsonAsync(WebsiteKeyRing.Path, new WebsiteKeyElement("key-1", "<key id=\"2\" />"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await website.PostAsJsonAsync(WebsiteKeyRing.Path, new WebsiteKeyElement("key-2", "not xml"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await website.PostAsJsonAsync(WebsiteKeyRing.Path, new WebsiteKeyElement("", "<key />"))).StatusCode);
        var stored = Assert.Single(await website.GetFromJsonAsync<WebsiteKeyElement[]>(WebsiteKeyRing.Path) ?? throw new InvalidOperationException());
        Assert.Equal(new WebsiteKeyElement("key-1", "<key id=\"1\" />"), stored);
        // In its own ring: the API's keys are another set.
        Assert.DoesNotContain(await api.Services.GetRequiredService<KeyRingTables>().ReadAsync(KeyRingNames.Api), e => e.Name == "key-1");

        // Not a signed-in user, not even an Admin, and not without the website password.
        using var admin = await api.AdminClientAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync(WebsiteKeyRing.Path)).StatusCode);
        using var nobody = api.WebsiteClient(password: null);
        Assert.Equal(HttpStatusCode.Unauthorized, (await nobody.GetAsync(WebsiteKeyRing.Path)).StatusCode);
        using var wrong = api.WebsiteClient(password: "not the website password 0123456789");
        Assert.Equal(HttpStatusCode.Unauthorized, (await wrong.GetAsync(WebsiteKeyRing.Path)).StatusCode);
    }

    [Fact]
    public async Task The_api_keeps_its_keys_in_the_database_not_in_a_folder()
    {
        using var api = new ApiFactory();
        using var admin = await api.AdminClientAsync(); // signing in needs the token-signing key, which needs a key

        Assert.NotEmpty(await api.Services.GetRequiredService<KeyRingTables>().ReadAsync(KeyRingNames.Api));
        Assert.False(Directory.Exists(Path.Combine(api.DataDirectory, "keys")));
    }
}
