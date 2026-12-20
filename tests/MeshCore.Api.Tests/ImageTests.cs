using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using MeshCore.Api.Images;
using SkiaSharp;

namespace MeshCore.Api.Tests;

public class ImageProcessorTests
{
    [Fact]
    public void Photos_come_out_upright_smaller_and_without_any_metadata()
    {
        var photo = TestPhotos.Jpeg(400, 200, orientation: 6); // stored sideways: "rotate 90° clockwise to view"
        Assert.Contains(TestPhotos.Secret, Encoding.ASCII.GetString(photo), StringComparison.Ordinal);

        var result = ImageProcessor.Process(photo, maxDimension: 160, jpegQuality: 80);
        var text = Encoding.ASCII.GetString(result.Jpeg);
        using var output = SKBitmap.Decode(result.Jpeg);

        Assert.Equal((80, 160), (result.Width, result.Height));            // upright (portrait) and shrunk to 160
        Assert.Equal((80, 160), (output.Width, output.Height));
        Assert.DoesNotContain(TestPhotos.Secret, text, StringComparison.Ordinal);
        Assert.DoesNotContain("Exif", text, StringComparison.Ordinal);
        // Rotating clockwise puts the stored left (red) half on top.
        Assert.True(output.GetPixel(40, 20).Red > 200 && output.GetPixel(40, 20).Blue < 80, $"top is {output.GetPixel(40, 20)}");
        Assert.True(output.GetPixel(40, 140).Blue > 200 && output.GetPixel(40, 140).Red < 80, $"bottom is {output.GetPixel(40, 140)}");
    }

    [Theory]
    [InlineData((ushort)1, 400, 200)]
    [InlineData((ushort)3, 400, 200)]
    [InlineData((ushort)8, 200, 400)]
    public void Every_orientation_gives_the_right_shape(ushort orientation, int width, int height)
    {
        var result = ImageProcessor.Process(TestPhotos.Jpeg(400, 200, orientation), maxDimension: 1600, jpegQuality: 80);

        Assert.Equal((width, height), (result.Width, result.Height)); // small photos aren't enlarged
    }

    [Fact]
    public void Transparent_pngs_become_jpegs_on_white()
    {
        var result = ImageProcessor.Process(TestPhotos.Png(50, 30), 1600, 80);
        using var output = SKBitmap.Decode(result.Jpeg);

        Assert.Equal(0xFF, result.Jpeg[0]);
        Assert.Equal(0xD8, result.Jpeg[1]);
        Assert.True(output.GetPixel(10, 10).Red > 240 && output.GetPixel(10, 10).Blue > 240);
    }

    [Fact]
    public void Files_that_arent_images_are_refused()
    {
        var ex = Assert.Throws<ArgumentException>(() => ImageProcessor.Process("MZ this is an exe"u8.ToArray(), 1600, 80));
        Assert.Contains("isn't an image", ex.Message, StringComparison.Ordinal);
    }
}

public class ImageApiTests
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
    public async Task Upload_strips_the_photo_and_returns_a_short_expiring_link()
    {
        using var app = new ApiFactory();
        var admin = await app.AdminClientAsync();

        var response = await admin.PostAsync("/api/v1/images", Form(TestPhotos.Jpeg(orientation: 6), "24h"));
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(ApiFactory.Json);
        var upload = Assert.Single(app.ImageHost.Uploads);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal("https://litter.catbox.moe/abc123.jpg", body.GetProperty("url").GetString());
        Assert.Equal("24h", body.GetProperty("expiry").GetString());
        Assert.True(body.GetProperty("expiresAt").GetDateTimeOffset() > DateTimeOffset.UtcNow.AddHours(23));
        Assert.Equal("litterbox.catbox.moe", upload.Endpoint.Host);
        Assert.Equal("fileupload", upload.Fields["reqtype"]);
        Assert.Equal("24h", upload.Fields["time"]);
        Assert.DoesNotContain(TestPhotos.Secret, Encoding.ASCII.GetString(upload.File), StringComparison.Ordinal); // what left this computer
        Assert.Equal(200, body.GetProperty("width").GetInt32());                                               // upright: 200 × 400
    }

    [Fact]
    public async Task Keep_goes_to_catbox_without_a_time_limit()
    {
        using var app = new ApiFactory();
        var admin = await app.AdminClientAsync();

        var body = await (await admin.PostAsync("/api/v1/images", Form(TestPhotos.Jpeg(), "keep"))).Content.ReadFromJsonAsync<JsonElement>(ApiFactory.Json);
        var upload = Assert.Single(app.ImageHost.Uploads);

        Assert.Equal("https://files.catbox.moe/xyz789.jpg", body.GetProperty("url").GetString());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("expiresAt").ValueKind);
        Assert.Equal("catbox.moe", upload.Endpoint.Host);
        Assert.False(upload.Fields.ContainsKey("time"));
    }

    [Fact]
    public async Task How_long_photos_stay_online_is_one_setting_for_the_platform_that_an_admin_changes()
    {
        using var app = new ApiFactory();
        var admin = await app.AdminClientAsync();
        await admin.PostAsJsonAsync("/api/v1/users", new { username = "viewer", temporaryPassword = "temporary pass 1" });
        var user = await app.SignInAsync("viewer", "temporary pass 1");
        await ApiFactory.AuthorizeAsync(user, await user.PostAsJsonAsync("/api/v1/auth/change-password",
            new { currentPassword = "temporary pass 1", newPassword = "a different secret" }));

        // Until an Admin chooses: Images:DefaultExpiry.
        Assert.Equal("72h", (await user.GetFromJsonAsync<ImageSettingsResponse>("/api/v1/images/settings", ApiFactory.Json))!.DefaultExpiry);

        Assert.Equal(HttpStatusCode.Forbidden, (await user.PutAsJsonAsync("/api/v1/images/settings", new { defaultExpiry = "1h" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync("/api/v1/images/settings", new { defaultExpiry = "forever" })).StatusCode);
        var set = await admin.PutAsJsonAsync("/api/v1/images/settings", new { defaultExpiry = "12h" });
        Assert.Equal(HttpStatusCode.OK, set.StatusCode);
        Assert.Equal("12h", (await set.Content.ReadFromJsonAsync<ImageSettingsResponse>(ApiFactory.Json))!.DefaultExpiry);

        // Everyone sees it, it's in the database, and an upload without its own time uses it.
        Assert.Equal("12h", (await user.GetFromJsonAsync<ImageSettingsResponse>("/api/v1/images/settings", ApiFactory.Json))!.DefaultExpiry);
        Assert.Equal("12h", await Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<MeshCore.Data.MeshStore>(app.Services)
            .GetPlatformSettingAsync(MeshCore.Data.PlatformSettingNames.ImageExpiry));
        var upload = await user.PostAsync("/api/v1/images", Form(TestPhotos.Jpeg(), expires: null));
        Assert.Equal(HttpStatusCode.Created, upload.StatusCode);
        Assert.Equal("12h", (await upload.Content.ReadFromJsonAsync<ImageUploadResponse>(ApiFactory.Json))!.Expiry);
        Assert.Equal("12h", Assert.Single(app.ImageHost.Uploads).Fields["time"]);
    }

    [Fact]
    public async Task Bad_uploads_and_host_errors_come_back_as_clear_problems()
    {
        using var app = new ApiFactory();
        var admin = await app.AdminClientAsync();

        var notImage = await admin.PostAsync("/api/v1/images", Form("hello"u8.ToArray(), "1h", "notes.txt"));
        var badExpiry = await admin.PostAsync("/api/v1/images", Form(TestPhotos.Jpeg(), "forever"));
        app.ImageHost.Respond = _ => (HttpStatusCode.InternalServerError, "oops");
        var hostDown = await admin.PostAsync("/api/v1/images", Form(TestPhotos.Jpeg(), "1h"));
        app.ImageHost.Respond = _ => (HttpStatusCode.OK, "Error: file type not allowed");
        var noLink = await admin.PostAsync("/api/v1/images", Form(TestPhotos.Jpeg(), "1h"));
        var anonymous = await app.CreateClient().PostAsync("/api/v1/images", Form(TestPhotos.Jpeg(), "1h"));

        Assert.Equal(HttpStatusCode.BadRequest, notImage.StatusCode);
        Assert.Contains("isn't an image", await notImage.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.BadRequest, badExpiry.StatusCode);
        Assert.Equal(HttpStatusCode.BadGateway, hostDown.StatusCode);
        Assert.Equal(HttpStatusCode.BadGateway, noLink.StatusCode);
        Assert.Contains("didn't return a link", await noLink.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
    }
}
