using System.Net;
using System.Net.Http.Json;
using System.Xml.Linq;
using MeshCore.Hosting;
using Microsoft.AspNetCore.DataProtection.Repositories;

namespace MeshCore.Web;

/// <summary>The API answered the key ring calls in a way the website can't use (an older API, a refused element).</summary>
public sealed class ApiKeyRingException(string message, Exception? inner = null) : ApiLinkException(message, inner);

/// <summary>
/// The website's Data Protection keys (sign-in and form cookies), kept by the API in its database (KUBERNETES-PLAN K-02):
/// the website keeps no key files, and its replicas share one key ring. The keys are encrypted here before they leave the
/// website, with <c>MeshCore:KeyCertificate</c> or DPAPI on Windows. Data Protection reads them when it first needs a
/// key and then every day or so; while the API can't be reached that throws <see cref="ApiUnreachableException"/>, and
/// pages say so and retry. The first time the API has none, the keys from the website's <c>keys</c> folder (before 2.4)
/// are sent to it, so sign-ins carry on.
/// </summary>
public sealed partial class ApiKeyRepository(IHttpClientFactory clients, string dataDirectory, ILogger<ApiKeyRepository> logger) : IXmlRepository
{
    public const string HttpClientName = "MeshCore.KeyRing";
    private const string Path = "website/keys";

    private int _moveTried;
    private volatile bool _moveIncomplete;

    public IReadOnlyCollection<XElement> GetAllElements() => Task.Run(GetAllElementsAsync).GetAwaiter().GetResult();

    public void StoreElement(XElement element, string friendlyName)
    {
        ArgumentNullException.ThrowIfNull(element);
        var name = !string.IsNullOrWhiteSpace(friendlyName) && friendlyName.Length <= 128 && !friendlyName.Any(char.IsControl)
            ? friendlyName
            : "element-" + Guid.NewGuid().ToString("N");
        Task.Run(() => StoreAsync(name, element.ToString(SaveOptions.DisableFormatting))).GetAwaiter().GetResult();
    }

    private async Task<IReadOnlyCollection<XElement>> GetAllElementsAsync()
    {
        var elements = await ReadAsync();
        if ((elements.Count == 0 || _moveIncomplete) && Interlocked.Exchange(ref _moveTried, 1) == 0)
        {
            var moved = 0;
            try
            {
                foreach (var (name, xml) in HostingSetup.KeyFiles(dataDirectory))
                {
                    try
                    {
                        _ = XElement.Parse(xml);
                    }
                    catch (System.Xml.XmlException)
                    {
                        continue;
                    }
                    if (await StoreAsync(name, xml.Trim()))
                    {
                        moved++;
                    }
                }
            }
            catch
            {
                _moveIncomplete = true; // the API went away part way: the rest goes next time
                _moveTried = 0;
                throw;
            }
            _moveIncomplete = false;
            if (moved > 0)
            {
                LogMoved(logger, moved);
                elements = await ReadAsync();
            }
        }
        return [.. elements.Select(e => XElement.Parse(e.Xml))];
    }

    private async Task<IReadOnlyList<Element>> ReadAsync()
    {
        using var response = await SendAsync(new HttpRequestMessage(HttpMethod.Get, Path));
        ThrowUnless(response, HttpStatusCode.OK);
        return await response.Content.ReadFromJsonAsync<List<Element>>(MeshApiClient.Json) ?? [];
    }

    /// <summary>False when the API already has an element by that name (another replica stored it first).</summary>
    private async Task<bool> StoreAsync(string name, string xml)
    {
        using var response = await SendAsync(new HttpRequestMessage(HttpMethod.Post, Path) { Content = JsonContent.Create(new Element(name, xml), options: MeshApiClient.Json) });
        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            return false;
        }
        ThrowUnless(response, HttpStatusCode.NoContent);
        return true;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request)
    {
        using (request)
        {
            var http = clients.CreateClient(HttpClientName);
            try
            {
                return await http.SendAsync(request);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                throw new ApiUnreachableException(http.BaseAddress, ex);
            }
        }
    }

    private static void ThrowUnless(HttpResponseMessage response, HttpStatusCode expected)
    {
        if (response.StatusCode == expected)
        {
            return;
        }
        if (response.StatusCode == HttpStatusCode.ServiceUnavailable)
        {
            // The API is up but its database isn't yet (D-04): the same to the website as an API still starting.
            throw new ApiUnreachableException(response.RequestMessage?.RequestUri, new HttpRequestException("the API's database isn't ready yet"));
        }
        throw new ApiKeyRingException(response.StatusCode == HttpStatusCode.NotFound
            ? "The API doesn't keep the website's keys: it's older than the website. Update MeshCore.Api to the website's version."
            : $"The API refused the website's keys ({(int)response.StatusCode}). See the API's log.");
    }

    private sealed record Element(string Name, string Xml);

    [LoggerMessage(Level = LogLevel.Information, Message = "Sent the encryption keys from the keys folder to the API (keys: {Count}); the folder stays for the passwords in the settings files")]
    private static partial void LogMoved(ILogger logger, int count);
}
