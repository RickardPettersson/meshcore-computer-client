namespace MeshCore.Web.Tests;

/// <summary>Phase 12, task D-06: the Device page tells Admins which database the API uses; users don't see it.</summary>
public sealed class DatabasePageTests
{
    [Fact]
    public async Task The_device_page_shows_the_database_to_admins_only()
    {
        using var app = new SiteFactory();
        var admin = new Browser(app);
        await admin.SetupAsync();
        await admin.SubmitAsync("/Settings/CreateUser", "/Settings/CreateUser", ("Username", "guest"), ("TemporaryPassword", "temporary pass 1"), ("Role", "User"));
        var guest = new Browser(app);
        await guest.LoginAsync("guest", "temporary pass 1");
        await guest.SubmitAsync("/Account/ChangePassword", "/Account/ChangePassword",
            ("CurrentPassword", "temporary pass 1"), ("NewPassword", "a different secret"), ("ConfirmPassword", "a different secret"));

        var forAdmin = await admin.PageAsync("/Device");
        var forGuest = await guest.PageAsync("/Device");

        Assert.Matches("<dd class=\"col-7\" data-database=\"(SQLite|MySQL)\">(SQLite 3|MySQL 8)\\.", forAdmin);
        Assert.DoesNotContain("data-database=", forGuest, StringComparison.Ordinal);
        Assert.Contains("<h1 class=\"h3 mb-0\">Device</h1>", forGuest, StringComparison.Ordinal); // the page itself works for users
    }
}
