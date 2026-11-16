using Microsoft.Playwright;

namespace Fishbowl.Ui.Tests;

// Discord in the profile: where reminders and the daily digest go while
// Fishbowl is closed. Without a bot token it says so (and, for an admin,
// where the token goes); with one it offers the bot's install link and a
// one-shot code to send the bot as /link <code>.
[Collection(UiCollection.Name)]
public class DiscordLinkTests
{
    private readonly PlaywrightFixture _fixture;

    public DiscordLinkTests(PlaywrightFixture fixture) => _fixture = fixture;

    // A token that only looks like one: its first segment is the base64 of
    // an application id; the bot never connects (the token binds at start).
    // Put together at run time so no scanner takes the source for a leaked one.
    private static readonly string FakeToken = string.Join(".",
        Convert.ToBase64String("123456789012345678"u8), "GabcDe", "abcdefghijklmnopqrstuvwxyz0123456789ABCD");

    private static async Task<ILocator> OpenProfileAsync(IPage page)
    {
        var account = page.Locator("#fb-account");
        await Assertions.Expect(account).ToBeVisibleAsync();
        await account.Locator("[slot='trigger']").ClickAsync();
        await account.Locator("button[data-action='profile']").ClickAsync();
        return page.Locator("#fb-profile-window #fb-discord");
    }

    [Fact]
    public async Task Profile_Discord_NotSetUp_ThenLinksWithACode_Test()
    {
        var context = await _fixture.Browser!.NewContextAsync(new BrowserNewContextOptions { IgnoreHTTPSErrors = true, BypassCSP = true });
        var page = await context.NewPageAsync();
        var errors = new List<string>();
        page.PageError += (_, e) => errors.Add(e);
        var config = $"{_fixture.BaseUrl}/api/v1/admin/config/Discord:BotToken";
        try
        {
            await page.APIRequest.DeleteAsync(config);
            await page.GotoAsync(_fixture.BaseUrl + "/#/");
            var discord = await OpenProfileAsync(page);
            await Assertions.Expect(discord).ToContainTextAsync("Not set up on this Fishbowl yet.");
            // The fixture's user is an admin: it says where the token goes.
            await Assertions.Expect(discord).ToContainTextAsync("System → Integrations");
            await Assertions.Expect(discord.Locator("#fb-discord-link")).ToHaveCountAsync(0);

            var set = await page.APIRequest.PutAsync(config, new() { DataObject = new { value = FakeToken } });
            Assert.True(set.Ok, await set.TextAsync());
            await page.ReloadAsync();
            discord = await OpenProfileAsync(page);
            var add = discord.GetByRole(AriaRole.Link, new() { Name = "Add the bot" });
            await Assertions.Expect(add).ToHaveAttributeAsync("href",
                "https://discord.com/oauth2/authorize?client_id=123456789012345678&integration_type=1&scope=applications.commands");
            await discord.Locator("#fb-discord-link").ClickAsync();
            var code = discord.Locator(".fb-discord-code code");
            await Assertions.Expect(code).ToHaveTextAsync(new System.Text.RegularExpressions.Regex(@"^/link \S{4,}$"));
            await Assertions.Expect(discord).ToContainTextAsync("within 10 minutes");
            await page.ScreenshotAsync(new() { Path = Path.Combine(Path.GetTempPath(), "fishbowl_ui_discord_link.png") });
            Assert.Empty(errors);
        }
        finally
        {
            await page.APIRequest.DeleteAsync(config);
            await context.CloseAsync();
        }
    }
}
