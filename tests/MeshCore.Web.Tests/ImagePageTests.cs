using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using MeshCore.Host.Images;
using SkiaSharp;

namespace MeshCore.Host.Tests;

public class ImageSwitchPageTests
{
    private static MultipartFormDataContent Form(byte[] file, string? expires, string name = "photo.jpg")
    {
        var form = new MultipartFormDataContent();
        var content = new ByteArrayContent(file);
        content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        form.Add(content, "file", name);
        if (expires is not null)
        {
            form.Add(new StringContent(expires), "expires");
        }
        return form;
    }

    [Fact]
    public async Task Turned_off_means_no_button_and_403()
    {
        using var app = new SiteFactory { Settings = [("Images:Enabled", "false")] };
        var admin = await app.AdminClientAsync();
        var browser = new Browser(app);
        await browser.LoginAsync("admin", "correct horse battery");
        await app.WaitForRadioAsync();

        var chat = await browser.PageAsync("/Messages/Channel/0");
        var upload = await admin.PostAsync("/api/v1/images", Form(TestPhotos.Jpeg(), "1h"));

        Assert.DoesNotContain("data-image-button", chat, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, upload.StatusCode);
        Assert.Empty(app.ImageHost.Uploads);
    }
}

public class ImageWebTests
{
    [Fact]
    public async Task Chat_page_uploads_through_the_website_and_gets_the_link()
    {
        using var app = new SiteFactory();
        var browser = new Browser(app);
        await browser.SetupAsync();
        await app.WaitForRadioAsync();

        var chat = await browser.PageAsync("/Messages/Channel/0");
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(TestPhotos.Jpeg(orientation: 6));
        file.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        form.Add(file, "file", "IMG_0001.jpg");
        form.Add(new StringContent("72h"), "expires");
        var response = await browser.UploadAsync("/Messages/Channel/0", "/Messages/UploadImage", form);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(ApiFactory.Json);

        Assert.Contains("data-image-button", chat, StringComparison.Ordinal);
        Assert.Contains("data-upload-url=\"/Messages/UploadImage\"", chat, StringComparison.Ordinal);
        Assert.Contains("<option value=\"72h\" selected=\"selected\">3 days</option>", chat, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("https://litter.catbox.moe/abc123.jpg", body.GetProperty("url").GetString());
        Assert.Equal("72h", Assert.Single(app.ImageHost.Uploads).Fields["time"]);
    }

    [Fact]
    public async Task Upload_errors_reach_the_page_as_json()
    {
        using var app = new SiteFactory();
        var browser = new Browser(app);
        await browser.SetupAsync();
        await app.WaitForRadioAsync();
        app.ImageHost.Respond = _ => (HttpStatusCode.ServiceUnavailable, "down");

        var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(TestPhotos.Jpeg()), "file", "a.jpg");
        var response = await browser.UploadAsync("/Messages/Channel/0", "/Messages/UploadImage", form);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(ApiFactory.Json);

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Contains("refused the upload", body.GetProperty("error").GetString(), StringComparison.Ordinal);
    }
}
