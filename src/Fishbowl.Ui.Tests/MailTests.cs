using Microsoft.Playwright;

namespace Fishbowl.Ui.Tests;

// The Mail app (spec 2026-10-07-mail-design, phase 1) against the fixture's
// sample mail server (Fishbowl.Host.Testing.SampleMailboxConnector: hosts
// ending in ".test", password "test-password"). Each test adds the account to
// a fresh space with its own address, so the sample store isn't shared.
[Collection(UiCollection.Name)]
public class MailTests
{
    private readonly PlaywrightFixture _fixture;

    public MailTests(PlaywrightFixture fixture) => _fixture = fixture;

    private static string Shot(string name) => Path.Combine(Path.GetTempPath(), $"mail-{name}.png");

    private async Task<(IBrowserContext Context, IPage Page, string Slug, string Api)> SpaceWithMailAsync(int width = 1400, int height = 900, IBrowser? browser = null)
    {
        var context = await (browser ?? _fixture.Browser!).NewContextAsync(new BrowserNewContextOptions
        {
            IgnoreHTTPSErrors = true,
            BypassCSP = true,
            ViewportSize = new ViewportSize { Width = width, Height = height },
        });
        var page = await context.NewPageAsync();
        var res = await page.APIRequest.PostAsync($"{_fixture.BaseUrl}/api/v1/spaces", new() { DataObject = new { name = "Mail " + Guid.NewGuid().ToString("N")[..6] } });
        var slug = (await res.JsonAsync())!.Value.GetProperty("slug").GetString()!;
        var api = $"{_fixture.BaseUrl}/api/v1/spaces/{slug}/mail";
        var add = await page.APIRequest.PostAsync($"{api}/accounts", new()
        {
            DataObject = new
            {
                provider = "custom",
                name = "Sample",
                address = $"pw-{Guid.NewGuid():N}@fishbowl.test",
                password = "test-password",
                imapHost = "imap.fishbowl.test",
                smtpHost = "smtp.fishbowl.test",
            },
        });
        Assert.True(add.Ok, await add.TextAsync());
        // The sync starts at once (the account asks for it); the sample is one pass.
        var deadline = DateTime.UtcNow.AddSeconds(45);
        while (true)
        {
            var accounts = (await (await page.APIRequest.GetAsync($"{api}/accounts")).JsonAsync())!.Value;
            var a = accounts[0];
            if (a.GetProperty("state").GetString() == "ok" && a.GetProperty("backfillDone").GetBoolean()) break;
            Assert.True(DateTime.UtcNow < deadline, "the sample account never synced: " + accounts);
            await page.WaitForTimeoutAsync(250);
        }
        return (context, page, slug, api);
    }

    [Fact]
    public async Task Mail_OneList_ThreadsBothWays_SafeHtml_Test()
    {
        var (context, page, slug, api) = await SpaceWithMailAsync();
        var errors = new List<string>();
        page.PageError += (_, e) => errors.Add(e);
        try
        {
            await page.GotoAsync($"{_fixture.BaseUrl}/#/space/{slug}/mail");
            var rows = page.Locator("fb-mail-view .mv-item");
            // The list: the engine thread (3 messages, in and out), the newsletter
            // and the invoice — not what is only archived.
            await Assertions.Expect(rows).ToHaveCountAsync(3, new() { Timeout = 15000 });
            var engine = rows.Filter(new() { HasText = "Analytical engine notes" });
            await Assertions.Expect(engine.Locator(".mv-count")).ToHaveTextAsync("3");
            await Assertions.Expect(engine).ToHaveClassAsync(new System.Text.RegularExpressions.Regex(@"\bunread\b"));
            await Assertions.Expect(page.Locator("fb-mail-view .mv-item", new() { HasText = "Old project" })).ToHaveCountAsync(0);
            await page.ScreenshotAsync(new() { Path = Shot("list") });

            // A thread holds both directions, oldest first; opening it reads it.
            await engine.ClickAsync();
            var msgs = page.Locator("fb-mail-view .mv-msg");
            await Assertions.Expect(msgs).ToHaveCountAsync(3);
            await Assertions.Expect(msgs.Nth(1).Locator(".mv-dir")).ToHaveAttributeAsync("name", "fb-mail-out");
            await Assertions.Expect(msgs.Nth(2)).ToHaveClassAsync(new System.Text.RegularExpressions.Regex(@"\bopen\b"));
            await Assertions.Expect(msgs.Nth(2).Locator(".mv-text").First).ToContainTextAsync("column by column");
            // The photo sent with it stands where it stood in the text, and opens large.
            var picture = msgs.Nth(2).Locator(".mv-picture img");
            await Assertions.Expect(picture).ToBeVisibleAsync();
            Assert.Equal(new[] { "mv-text", "mv-pictures", "mv-text" },
                await msgs.Nth(2).Locator(".mv-msg-body > *").EvaluateAllAsync<string[]>("els => els.map(e => e.classList[0])"));
            await Assertions.Expect(msgs.Nth(2).Locator(".mv-text").Last).ToHaveTextAsync("The mill works on them.");
            await page.WaitForFunctionAsync("() => document.querySelector('fb-mail-view .mv-picture img')?.naturalWidth > 0");
            await Assertions.Expect(msgs.Nth(2).Locator(".mv-att")).ToHaveCountAsync(0);
            await msgs.Nth(2).Locator(".mv-picture").ClickAsync();
            var viewer = page.Locator("sac-window.fb-file-viewer[title='store.png']");
            await Assertions.Expect(viewer.Locator("sac-quick-look")).ToBeVisibleAsync();
            await page.Keyboard.PressAsync("Escape");
            await Assertions.Expect(viewer).ToHaveCountAsync(0);
            await Assertions.Expect(engine).Not.ToHaveClassAsync(new System.Text.RegularExpressions.Regex(@"\bunread\b"));
            await page.ScreenshotAsync(new() { Path = Shot("thread") });

            // HTML is its own sandboxed page; remote images wait to be asked for.
            await rows.Filter(new() { HasText = "This week in engines" }).ClickAsync();
            await Assertions.Expect(page.Locator("fb-mail-view .mv-images")).ToBeVisibleAsync();
            var frame = page.Locator("fb-mail-view iframe.mv-html");
            await Assertions.Expect(frame).ToHaveAttributeAsync("sandbox", "allow-same-origin allow-popups allow-popups-to-escape-sandbox");
            await Assertions.Expect(page.FrameLocator("fb-mail-view iframe.mv-html").Locator("h1")).ToHaveTextAsync("This week");
            // The frame is as tall as the page in it: nothing cut off.
            await page.WaitForFunctionAsync(@"() => {
                const f = document.querySelector('fb-mail-view iframe.mv-html');
                const d = f && f.contentDocument;
                // …and as wide: a 100vw block doesn't push the page sideways.
                return d && d.body && d.body.scrollHeight > 40 && d.documentElement.scrollHeight <= f.clientHeight + 1
                    && d.documentElement.scrollWidth <= d.documentElement.clientWidth;
            }");
            // Text the mail gives no font of its own is set like the app: the kit's Inter.
            Assert.Equal("Inter|loaded", await frame.EvaluateAsync<string>(@"async f => {
                const d = f.contentDocument, faces = await d.fonts.load('14px Inter');
                return getComputedStyle(d.querySelector('h1')).fontFamily.split(',')[0] + '|' + (faces[0]?.status ?? 'none');
            }"));
            var src = await frame.GetAttributeAsync("src");
            var html = await page.APIRequest.GetAsync(src!.StartsWith("http") ? src : _fixture.BaseUrl + src);
            var csp = html.Headers["content-security-policy"];
            Assert.Contains("sandbox", csp);
            Assert.Contains("img-src data: 'self';", csp);   // its own embedded parts, nothing remote
            Assert.DoesNotContain("allow-scripts", csp);
            await page.ScreenshotAsync(new() { Path = Shot("html") });
            await page.Locator("fb-mail-view .mv-images [data-images='once']").ClickAsync();
            await Assertions.Expect(frame).ToHaveAttributeAsync("src", new System.Text.RegularExpressions.Regex("images=true"));

            // An attachment comes from the server on demand.
            await rows.Filter(new() { HasText = "Your invoice" }).ClickAsync();
            var link = page.Locator("fb-mail-view .mv-att");
            await Assertions.Expect(link).ToContainTextAsync("invoice.pdf");
            var href = await link.GetAttributeAsync("href");
            var file = await page.APIRequest.GetAsync(_fixture.BaseUrl + href);
            Assert.True(file.Ok);
            Assert.StartsWith("%PDF", System.Text.Encoding.ASCII.GetString(await file.BodyAsync()));
            // A plain mail (no backgrounds) is in the app's colours, without paper;
            // its embedded logo (cid:) comes from the mail server.
            var plain = page.Locator("fb-mail-view iframe.mv-html");
            await Assertions.Expect(plain).ToHaveClassAsync(new System.Text.RegularExpressions.Regex(@"\bplain\b"));
            await page.WaitForFunctionAsync(@"() => {
                const img = document.querySelector('fb-mail-view iframe.mv-html')?.contentDocument?.querySelector('img');
                return img && img.complete && img.naturalWidth === 8;
            }");
            await page.ScreenshotAsync(new() { Path = Shot("plain") });

            // Archived and search.
            await page.Locator("fb-mail-view #mv-tabs sac-tab[name='archived']").ClickAsync();
            await Assertions.Expect(page.Locator("fb-mail-view .mv-item", new() { HasText = "Old project" })).ToHaveCountAsync(1);
            await page.Locator("fb-mail-view #mv-tabs sac-tab[name='list']").ClickAsync();
            await page.Locator("#mv-search").FillAsync("variables");
            await Assertions.Expect(rows).ToHaveCountAsync(1);
            await Assertions.Expect(rows.First).ToContainTextAsync("Analytical engine notes");

            // Tags are the workspace's.
            await page.Locator("#mv-search").FillAsync("");
            await Assertions.Expect(rows).ToHaveCountAsync(3);
            var put = await page.APIRequest.GetAsync($"{api}/threads?q=invoice");
            var threadId = (await put.JsonAsync())!.Value[0].GetProperty("threadId").GetString();
            var tagged = await page.APIRequest.PutAsync($"{api}/threads/{threadId}/tags", new() { DataObject = new { tags = new[] { "Bills" } } });
            Assert.True(tagged.Ok, await tagged.TextAsync());
            Assert.Equal("bills", (await tagged.JsonAsync())!.Value.GetProperty("tags")[0].GetString());
            Assert.Empty(errors);
        }
        finally
        {
            await page.APIRequest.DeleteAsync($"{_fixture.BaseUrl}/api/v1/spaces/{slug}?archive=false");
            await context.CloseAsync();
        }
    }

    [Fact]
    public async Task Mail_WrongPassword_IsAnswered_AndTheContactShowsItsMail_Test()
    {
        var (context, page, slug, api) = await SpaceWithMailAsync();
        try
        {
            var refused = await page.APIRequest.PostAsync($"{api}/accounts", new()
            {
                DataObject = new { provider = "custom", address = "x@fishbowl.test", password = "wrong", imapHost = "imap.fishbowl.test", smtpHost = "smtp.fishbowl.test" },
            });
            Assert.Equal(400, refused.Status);
            Assert.Equal("mail_auth_failed", (await refused.JsonAsync())!.Value.GetProperty("error").GetString());

            var contact = await page.APIRequest.PostAsync($"{_fixture.BaseUrl}/api/v1/spaces/{slug}/contacts", new()
            {
                DataObject = new { kind = "person", firstName = "Ada", lastName = "Lovelace", emails = new[] { new { label = "work", value = "ada@example.org" } } },
            });
            var id = (await contact.JsonAsync())!.Value.GetProperty("id").GetString();
            await page.GotoAsync($"{_fixture.BaseUrl}/#/space/{slug}/contacts");
            await page.Locator("fb-contacts-view .cv-item", new() { HasText = "Ada Lovelace" }).ClickAsync();
            var mailRow = page.Locator("fb-contacts-view .cv-link-row", new() { HasText = "Analytical engine notes" });
            await Assertions.Expect(mailRow).ToBeVisibleAsync(new() { Timeout = 10000 });
            await page.ScreenshotAsync(new() { Path = Shot("contact") });
            await mailRow.ClickAsync();
            await Assertions.Expect(page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex($"#/space/{slug}/mail$"));
            await Assertions.Expect(page.Locator("fb-mail-view .mv-msg")).ToHaveCountAsync(3, new() { Timeout = 10000 });
            await Assertions.Expect(page.Locator("fb-mail-view .mv-msg-from .mv-contact").First).ToBeVisibleAsync();
            Assert.NotNull(id);
        }
        finally
        {
            await page.APIRequest.DeleteAsync($"{_fixture.BaseUrl}/api/v1/spaces/{slug}?archive=false");
            await context.CloseAsync();
        }
    }

    // Tags as in Notes: a strip of chips under the search (all picked must
    // match), the account's source tag — its name, no prefix — always in it
    // and fixed in a conversation's tag bar; given tags in the chip input.
    [Fact]
    public async Task Mail_TagStrip_FiltersLikeNotes_SourceTagIsFixed_Test()
    {
        var (context, page, slug, api) = await SpaceWithMailAsync();
        try
        {
            var invoice = (await (await page.APIRequest.GetAsync($"{api}/threads?q=invoice")).JsonAsync())!.Value[0].GetProperty("threadId").GetString();
            Assert.True((await page.APIRequest.PutAsync($"{api}/threads/{invoice}/tags", new() { DataObject = new { tags = new[] { "bills" } } })).Ok);

            await page.GotoAsync($"{_fixture.BaseUrl}/#/space/{slug}/mail");
            var rows = page.Locator("fb-mail-view .mv-item");
            await Assertions.Expect(rows).ToHaveCountAsync(3, new() { Timeout = 15000 });
            var strip = page.Locator("fb-mail-view #mv-tag-filter sac-chip");
            await Assertions.Expect(strip.First).ToHaveAttributeAsync("label", "sample");   // the account "Sample"
            await Assertions.Expect(page.Locator("fb-mail-view #mv-tag-filter sac-chip[label='bills']")).ToHaveCountAsync(1);
            await page.ScreenshotAsync(new() { Path = Shot("tags") });

            await page.Locator("fb-mail-view #mv-tag-filter sac-chip[label='bills']").ClickAsync();
            await Assertions.Expect(rows).ToHaveCountAsync(1);
            await Assertions.Expect(rows.First).ToContainTextAsync("Your invoice");
            await page.Locator("fb-mail-view #mv-tag-filter sac-chip[label='bills']").ClickAsync();
            await Assertions.Expect(rows).ToHaveCountAsync(3);

            // The conversation: the source fixed before the input, the given tags in it.
            await rows.Filter(new() { HasText = "Your invoice" }).ClickAsync();
            await Assertions.Expect(page.Locator("fb-mail-view .mv-tagbar > sac-chip[label='sample']")).ToHaveCountAsync(1);
            var given = await page.Locator("fb-mail-view .mv-tagbar sac-chip-input").EvaluateAsync<string[]>("el => el.value");
            Assert.Equal(new[] { "bills" }, given);
            // A tag made here in a colour of its own wears it in the list and
            // the strip at once — not its hash colour (grey for this name),
            // which the list painted while the colour was still on its way.
            var input = page.Locator("fb-mail-view .mv-tagbar sac-chip-input");
            await input.Locator("input.entry").FillAsync("aftermatch");   // a chip is there: the entry shows
            await input.Locator(".opt.create").ClickAsync();
            await input.Locator(".swatch-btn[data-color='blue']").ClickAsync();
            await Assertions.Expect(rows.Filter(new() { HasText = "Your invoice" }).Locator("sac-chip[label='aftermatch']"))
                .ToHaveAttributeAsync("color", "blue");
            await Assertions.Expect(page.Locator("fb-mail-view #mv-tag-filter sac-chip[label='aftermatch']")).ToHaveAttributeAsync("color", "blue");
            Assert.Equal("blue", (await (await page.APIRequest.GetAsync($"{_fixture.BaseUrl}/api/v1/spaces/{slug}/tags")).JsonAsync())!.Value.EnumerateArray()
                .Single(t => t.GetProperty("name").GetString() == "aftermatch").GetProperty("color").GetString());
            // A plain mail's frame says the same colour scheme as its page: no white canvas under it.
            Assert.Equal("light", await page.Locator("fb-mail-view iframe.mv-html").EvaluateAsync<string>("el => getComputedStyle(el).colorScheme"));
        }
        finally
        {
            await page.APIRequest.DeleteAsync($"{_fixture.BaseUrl}/api/v1/spaces/{slug}?archive=false");
            await context.CloseAsync();
        }
    }

    // A mail made for light and dark (Revolut) shows its own dark design in the
    // dark theme — never white text on white paper, whatever the system
    // prefers (emulated the other way round each time); a light-only
    // newsletter stays on paper.
    [Fact]
    public async Task Mail_MadeForDark_ShowsItsDarkDesign_PaperStaysLight_Test()
    {
        var (context, page, slug, api) = await SpaceWithMailAsync();
        try
        {
            const string inFrame = @"(el, sel) => {
                const d = el.contentDocument, t = d.querySelector(sel);
                return [t ? getComputedStyle(t).color : '', getComputedStyle(d.documentElement).backgroundColor].join('|');
            }";
            await page.EmulateMediaAsync(new() { ColorScheme = ColorScheme.Light });
            await page.GotoAsync($"{_fixture.BaseUrl}/#/space/{slug}/mail");
            var rows = page.Locator("fb-mail-view .mv-item");
            await Assertions.Expect(rows).ToHaveCountAsync(3, new() { Timeout = 15000 });

            // The newsletter (paper) in the dark theme: on white.
            await rows.Filter(new() { HasText = "This week in engines" }).ClickAsync();
            var frame = page.Locator("fb-mail-view iframe.mv-html");
            await Assertions.Expect(frame).Not.ToHaveClassAsync(new System.Text.RegularExpressions.Regex(@"\b(plain|own-dark)\b"));
            await page.WaitForFunctionAsync("() => document.querySelector('fb-mail-view iframe.mv-html')?.contentDocument?.querySelector('h1')");
            Assert.EndsWith("|rgb(255, 255, 255)", await frame.EvaluateAsync<string>(inFrame, "h1"));

            // The adaptive one: its dark rules apply, on the app's ground.
            await page.Locator("fb-mail-view #mv-tabs sac-tab[name='archived']").ClickAsync();
            await rows.Filter(new() { HasText = "Old project" }).ClickAsync();
            await Assertions.Expect(frame).ToHaveClassAsync(new System.Text.RegularExpressions.Regex(@"\bown-dark\b"));
            await page.WaitForFunctionAsync("() => document.querySelector('fb-mail-view iframe.mv-html')?.contentDocument?.querySelector('.t')");
            Assert.Equal("rgb(255, 255, 255)|rgba(0, 0, 0, 0)", await frame.EvaluateAsync<string>(inFrame, ".t"));
            await page.ScreenshotAsync(new() { Path = Shot("own-dark") });

            // The light theme on a dark system: the same mail on paper, its light design.
            await page.EmulateMediaAsync(new() { ColorScheme = ColorScheme.Dark });
            await page.EvaluateAsync("() => localStorage.setItem('sac-theme', 'light')");
            await page.ReloadAsync();
            await page.Locator("fb-mail-view #mv-tabs sac-tab[name='archived']").ClickAsync();
            await rows.Filter(new() { HasText = "Old project" }).ClickAsync();
            await page.WaitForFunctionAsync("() => document.querySelector('fb-mail-view iframe.mv-html')?.contentDocument?.querySelector('.t')");
            await Assertions.Expect(frame).Not.ToHaveClassAsync(new System.Text.RegularExpressions.Regex(@"\bown-dark\b"));
            Assert.Equal("rgb(25, 28, 31)|rgb(255, 255, 255)", await frame.EvaluateAsync<string>(inFrame, ".t"));
        }
        finally
        {
            await page.APIRequest.DeleteAsync($"{_fixture.BaseUrl}/api/v1/spaces/{slug}?archive=false");
            await context.CloseAsync();
        }
    }

    // Unread shows as a dot; a conversation is deleted from its head — the
    // dialog asks only here or everywhere.
    [Fact]
    public async Task Mail_UnreadDot_DeleteOnlyInFishbowl_Test()
    {
        var (context, page, slug, api) = await SpaceWithMailAsync();
        try
        {
            await page.GotoAsync($"{_fixture.BaseUrl}/#/space/{slug}/mail");
            var rows = page.Locator("fb-mail-view .mv-item");
            await Assertions.Expect(rows).ToHaveCountAsync(3, new() { Timeout = 15000 });
            var news = rows.Filter(new() { HasText = "This week in engines" });
            await Assertions.Expect(news).ToHaveClassAsync(new System.Text.RegularExpressions.Regex(@"\bunread\b"));
            Assert.Equal("8px", await news.EvaluateAsync<string>("el => getComputedStyle(el, '::before').width"));
            Assert.Equal("none", await rows.Filter(new() { HasText = "Your invoice" }).EvaluateAsync<string>("el => getComputedStyle(el, '::before').content"));

            // A row's own menu (kit 2.29): marked read from there, the dot goes.
            var menu = page.Locator("sac-menu.sac-context-menu[open]");
            await news.ClickAsync(new() { Button = MouseButton.Right });
            await Assertions.Expect(menu.Locator("button[data-action]", new() { HasText = "Delete…" })).ToBeVisibleAsync();
            await page.WaitForTimeoutAsync(250);
            await menu.Locator("button[data-action]", new() { HasText = "Mark read" }).ClickAsync();
            await Assertions.Expect(news).Not.ToHaveClassAsync(new System.Text.RegularExpressions.Regex(@"\bunread\b"));

            await rows.Filter(new() { HasText = "Your invoice" }).ClickAsync();
            await page.Locator("fb-mail-view #mv-delete").ClickAsync();
            var dialog = page.Locator("sac-dialog[title='Delete this conversation?']");
            await dialog.GetByRole(AriaRole.Button, new() { Name = "Only in Fishbowl", Exact = true }).ClickAsync();
            await Assertions.Expect(rows).ToHaveCountAsync(2);
            await Assertions.Expect(rows.Filter(new() { HasText = "Your invoice" })).ToHaveCountAsync(0);
            // The last one went: the one above it is open now.
            await Assertions.Expect(news).ToHaveClassAsync(new System.Text.RegularExpressions.Regex(@"\bselected\b"));
            await Assertions.Expect(page.Locator("fb-mail-view .mv-thread")).ToBeVisibleAsync();
            await page.ScreenshotAsync(new() { Path = Shot("deleted") });
        }
        finally
        {
            await page.APIRequest.DeleteAsync($"{_fixture.BaseUrl}/api/v1/spaces/{slug}?archive=false");
            await context.CloseAsync();
        }
    }

    // A PDF attachment opens in Fishbowl's file viewer — the browser's own
    // viewer in a window, never a tab (full Chromium: the headless shell has
    // no PDF viewer and would get a tab).
    [Fact]
    public async Task Mail_PdfAttachment_OpensInTheViewer_InChromium_Test()
    {
        await using var browser = await _fixture.Playwright!.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Headless = true, Channel = "chromium" });
        var (context, page, slug, _) = await SpaceWithMailAsync(browser: browser);
        try
        {
            await page.GotoAsync($"{_fixture.BaseUrl}/#/space/{slug}/mail");
            await page.Locator("fb-mail-view .mv-item", new() { HasText = "Your invoice" }).ClickAsync(new() { Timeout = 15000 });
            await page.Locator("fb-mail-view .mv-att", new() { HasText = "invoice.pdf" }).ClickAsync();
            var win = page.Locator("sac-window.fb-file-viewer.pdf");
            await Assertions.Expect(win).ToHaveAttributeAsync("title", "invoice.pdf", new() { Timeout = 10000 });
            // The URL ends in the file's name: Chrome's viewer titles itself from it.
            await Assertions.Expect(win.Locator("iframe")).ToHaveAttributeAsync("src",
                new System.Text.RegularExpressions.Regex("/mail/messages/[^/]+/attachments/0/invoice\\.pdf\\?inline=true$"));
            await Assertions.Expect(page.FrameLocator("sac-window.fb-file-viewer iframe")
                .Locator("embed[type='application/pdf'], embed[type='application/x-google-chrome-pdf']").First)
                .ToBeAttachedAsync(new() { Timeout = 10000 });
            Assert.Single(context.Pages);
            await page.WaitForTimeoutAsync(500);   // the window's opening animation
            await page.ScreenshotAsync(new() { Path = Shot("pdf") });
        }
        finally
        {
            await page.APIRequest.DeleteAsync($"{_fixture.BaseUrl}/api/v1/spaces/{slug}?archive=false");
            await context.CloseAsync();
        }
    }

    // An attachment goes into the space's Files straight from the mail
    // server, never through the device: the chip's folder button opens the
    // kit's save dialog over the space's Files — a new folder and a name of
    // one's own there —, the next save starts in that folder and asks before
    // it replaces; the menu and a picture's viewer offer the same, and the
    // toast's Show opens Files at the folder.
    [Fact]
    public async Task Mail_Attachment_SavesToFiles_InAFolderOfYourChoice_Test()
    {
        var (context, page, slug, _) = await SpaceWithMailAsync();
        var errors = new List<string>();
        page.PageError += (_, e) => errors.Add(e);
        try
        {
            var files = $"{_fixture.BaseUrl}/api/v1/spaces/{slug}/files";
            await page.GotoAsync($"{_fixture.BaseUrl}/#/space/{slug}/mail");
            var rows = page.Locator("fb-mail-view .mv-item");
            await rows.Filter(new() { HasText = "Your invoice" }).ClickAsync(new() { Timeout = 15000 });
            var chip = page.Locator("fb-mail-view .mv-att-item", new() { HasText = "invoice.pdf" });
            await chip.Locator(".mv-att-save").HoverAsync();
            await page.ScreenshotAsync(new() { Path = Shot("save-chip") });
            await chip.Locator(".mv-att-save").ClickAsync();

            var dialog = page.Locator("sac-dialog.sac-files-dialog");
            await Assertions.Expect(dialog).ToHaveAttributeAsync("title", "Save to Files");
            var name = dialog.Locator("#sac-files-name");
            await Assertions.Expect(name).ToHaveValueAsync("invoice.pdf");
            await Assertions.Expect(dialog.Locator(".sac-files-device")).ToHaveCountAsync(0);   // Download is that
            // A new folder (the dialog goes into it), then a name of one's own — the type stays.
            await dialog.Locator("sac-file-browser button.mk").ClickAsync();
            var folderName = dialog.Locator("sac-file-browser .new-folder input");
            await folderName.FillAsync("Bills");
            await folderName.PressAsync("Enter");
            await Assertions.Expect(dialog.Locator("sac-file-browser")).ToHaveJSPropertyAsync("path", "Bills");
            await name.FillAsync("Invoice March");
            await page.ScreenshotAsync(new() { Path = Shot("save-files") });
            await dialog.GetByRole(AriaRole.Button, new() { Name = "Save", Exact = true }).ClickAsync();
            var toast = page.Locator("#sac-toast-stack .toast").Filter(new() { HasText = "Saved to Files: Bills/Invoice March.pdf" });
            await Assertions.Expect(toast).ToBeVisibleAsync(new() { Timeout = 10000 });
            var saved = await page.APIRequest.GetAsync($"{files}/content?path=" + Uri.EscapeDataString("Bills/Invoice March.pdf"));
            Assert.True(saved.Ok, await saved.TextAsync());
            Assert.StartsWith("%PDF", System.Text.Encoding.ASCII.GetString(await saved.BodyAsync()));

            // Again, from the chip's menu: it starts in Bills and asks before it replaces.
            await chip.Locator(".mv-att").ClickAsync(new() { Button = MouseButton.Right });
            var menu = page.Locator("sac-menu.sac-context-menu[open]");
            await Assertions.Expect(menu.Locator("button[data-action]", new() { HasText = "Download" })).ToBeVisibleAsync();
            await menu.Locator("button[data-action]", new() { HasText = "Save to Files…" }).ClickAsync();
            await Assertions.Expect(dialog.Locator("sac-file-browser")).ToHaveJSPropertyAsync("path", "Bills");
            await name.FillAsync("Invoice March.pdf");
            await dialog.GetByRole(AriaRole.Button, new() { Name = "Save", Exact = true }).ClickAsync();
            var replace = page.Locator("sac-dialog[title='Replace this file?']");
            await Assertions.Expect(replace).ToBeVisibleAsync();
            await replace.GetByRole(AriaRole.Button, new() { Name = "Cancel", Exact = true }).ClickAsync();
            await Assertions.Expect(replace).ToHaveCountAsync(0);   // back in the save dialog, nothing replaced
            await Assertions.Expect(name).ToHaveValueAsync("Invoice March.pdf");
            await dialog.GetByRole(AriaRole.Button, new() { Name = "Cancel", Exact = true }).ClickAsync();
            await Assertions.Expect(dialog).ToHaveCountAsync(0);

            // A picture: its viewer has Save to Files beside Download.
            await rows.Filter(new() { HasText = "Analytical engine notes" }).ClickAsync();
            await page.Locator("fb-mail-view .mv-picture").First.ClickAsync();
            var viewer = page.Locator("sac-window.fb-file-viewer");
            var viewerSave = viewer.GetByRole(AriaRole.Button, new() { Name = "Save to Files…" });
            await Assertions.Expect(viewerSave).ToBeVisibleAsync();
            await page.WaitForTimeoutAsync(400);   // the window's opening animation
            await page.ScreenshotAsync(new() { Path = Shot("save-viewer") });
            await viewerSave.ClickAsync();
            await Assertions.Expect(name).ToHaveValueAsync("store.png");
            await dialog.GetByRole(AriaRole.Button, new() { Name = "Save", Exact = true }).ClickAsync();
            toast = page.Locator("#sac-toast-stack .toast").Filter(new() { HasText = "Saved to Files: Bills/store.png" });
            await Assertions.Expect(toast).ToBeVisibleAsync(new() { Timeout = 10000 });
            Assert.True((await page.APIRequest.GetAsync($"{files}/stat?path=" + Uri.EscapeDataString("Bills/store.png"))).Ok);

            // Show: Files, at that folder of this space.
            await viewer.Locator("#window-close-btn").ClickAsync();
            await Assertions.Expect(viewer).ToHaveCountAsync(0);
            await toast.Locator("button.action").ClickAsync();
            await Assertions.Expect(page.Locator("fb-files-view")).ToBeVisibleAsync(new() { Timeout = 10000 });
            Assert.EndsWith($"#/space/{slug}/files/Bills", page.Url);
            Assert.Empty(errors);
        }
        finally
        {
            await page.APIRequest.DeleteAsync($"{_fixture.BaseUrl}/api/v1/spaces/{slug}?archive=false");
            await context.CloseAsync();
        }
    }

    // An invitation's .ics first says what it would put into the calendar —
    // nothing goes in before the question, which also sets the reminder (the
    // file's 15 minutes to start with) —, then in it; asked again, it is
    // there already. The toast's Show opens the event in the Calendar, its
    // reminder as picked.
    [Fact]
    public async Task Mail_IcsAttachment_AsksThenAddsToTheCalendar_Test()
    {
        var (context, page, slug, _) = await SpaceWithMailAsync();
        try
        {
            var events = $"{_fixture.BaseUrl}/api/v1/spaces/{slug}/events";
            await page.GotoAsync($"{_fixture.BaseUrl}/#/space/{slug}/mail");
            await Assertions.Expect(page.Locator("fb-mail-view .mv-item").First).ToBeVisibleAsync(new() { Timeout = 15000 });
            await page.Locator("fb-mail-view #mv-tabs sac-tab[name='archived']").ClickAsync();
            await page.Locator("fb-mail-view .mv-item", new() { HasText = "Invitation: Board meeting" }).ClickAsync();
            var ics = page.Locator("fb-mail-view .mv-att", new() { HasText = "invite.ics" });
            await ics.ClickAsync();

            var ask = page.Locator("sac-dialog[title='Add this event to the calendar?']");
            await Assertions.Expect(ask).ToBeVisibleAsync(new() { Timeout = 10000 });
            await Assertions.Expect(ask).ToContainTextAsync("Into this space's calendar:");
            await Assertions.Expect(ask).ToContainTextAsync("Board meeting · Room 4");
            var reminder = ask.Locator("sac-select#mv-ics-reminder");
            await Assertions.Expect(reminder.Locator("input")).ToHaveValueAsync("15 minutes before");
            await reminder.Locator("input").ClickAsync();
            await reminder.Locator("[role='option']", new() { HasText = "1 day before" }).ClickAsync();
            await Assertions.Expect(reminder.Locator("input")).ToHaveValueAsync("1 day before");
            await page.ScreenshotAsync(new() { Path = Shot("ics-ask") });
            Assert.DoesNotContain("Board meeting", await (await page.APIRequest.GetAsync(events)).TextAsync());
            await ask.GetByRole(AriaRole.Button, new() { Name = "Add to calendar", Exact = true }).ClickAsync();
            var toast = page.Locator("#sac-toast-stack .toast").Filter(new() { HasText = "Added to the calendar." });
            await Assertions.Expect(toast).ToBeVisibleAsync();
            Assert.Contains("Board meeting", await (await page.APIRequest.GetAsync(events)).TextAsync());

            // Show: the event, open in the Calendar of this space.
            await toast.Locator("button.action").ClickAsync();
            await Assertions.Expect(page.Locator("fb-calendar-view #cv-title")).ToHaveValueAsync("Board meeting", new() { Timeout = 10000 });
            await Assertions.Expect(page.Locator("fb-calendar-view #cv-reminder")).ToHaveValueAsync("1440");
            Assert.Contains($"#/space/{slug}/calendar", page.Url);

            // Again: it is there already — nothing to add, nothing added twice.
            await page.GotoAsync($"{_fixture.BaseUrl}/#/space/{slug}/mail");
            await page.Locator("fb-mail-view #mv-tabs sac-tab[name='archived']").ClickAsync();
            await page.Locator("fb-mail-view .mv-item", new() { HasText = "Invitation: Board meeting" }).ClickAsync(new() { Timeout = 15000 });
            await ics.ClickAsync();
            var there = page.Locator("sac-dialog[title='Already in the calendar']");
            await Assertions.Expect(there).ToContainTextAsync("already in the calendar", new() { Timeout = 10000 });
            await there.GetByRole(AriaRole.Button, new() { Name = "OK", Exact = true }).ClickAsync();
            var all = (await (await page.APIRequest.GetAsync(events)).JsonAsync())!.Value.EnumerateArray()
                .Count(e => e.GetProperty("title").GetString() == "Board meeting");
            Assert.Equal(1, all);
        }
        finally
        {
            await page.APIRequest.DeleteAsync($"{_fixture.BaseUrl}/api/v1/spaces/{slug}?archive=false");
            await context.CloseAsync();
        }
    }

    // A row deletes like a note's, a todo's or an agenda entry's: a trash on
    // hover (always shown on touch) that asks first and never opens the
    // conversation; a draft's discards after a question.
    [Fact]
    public async Task Mail_Row_HasItsOwnTrash_OnHoverAndOnTouch_Test()
    {
        var (context, page, slug, api) = await SpaceWithMailAsync();
        try
        {
            var errors = new List<string>();
            page.PageError += (_, e) => errors.Add(e);
            var draft = (await (await page.APIRequest.PostAsync($"{api}/drafts", new() { DataObject = new { kind = "new" } })).JsonAsync())!.Value;
            var draftId = draft.GetProperty("id").GetString()!;
            Assert.True((await page.APIRequest.PatchAsync($"{api}/drafts/{draftId}", new() { DataObject = new { subject = "Row trash draft", body = "Some text" } })).Ok);

            await page.GotoAsync($"{_fixture.BaseUrl}/#/space/{slug}/mail");
            var rows = page.Locator("fb-mail-view .mv-item");
            await Assertions.Expect(rows).ToHaveCountAsync(3, new() { Timeout = 15000 });
            var invoice = rows.Filter(new() { HasText = "Your invoice" });

            // Mouse: nothing at rest, the trash on hover over the date.
            await page.Mouse.MoveAsync(0, 0);
            await Assertions.Expect(invoice.Locator(".mv-item-actions")).ToBeHiddenAsync();
            await invoice.HoverAsync();
            var trash = invoice.Locator(".mv-item-action.delete");
            await Assertions.Expect(trash).ToBeVisibleAsync();
            await page.ScreenshotAsync(new() { Path = Shot("row-trash") });
            await trash.ClickAsync();
            var dialog = page.Locator("sac-dialog[title='Delete this conversation?']");
            await Assertions.Expect(dialog).ToBeVisibleAsync();
            await Assertions.Expect(page.Locator("fb-mail-view .mv-thread")).ToHaveCountAsync(0);
            await dialog.GetByRole(AriaRole.Button, new() { Name = "Only in Fishbowl", Exact = true }).ClickAsync();
            await Assertions.Expect(invoice).ToHaveCountAsync(0);
            await Assertions.Expect(rows).ToHaveCountAsync(2);

            // A draft's trash discards it, after a question.
            await page.Locator("fb-mail-view #mv-tabs sac-tab[name='drafts']").ClickAsync();
            var draftRow = rows.Filter(new() { HasText = "Row trash draft" });
            await Assertions.Expect(draftRow).ToBeVisibleAsync();
            await draftRow.HoverAsync();
            await draftRow.Locator(".mv-item-action.delete").ClickAsync();
            await page.Locator("sac-dialog[title='Discard this draft?']").GetByRole(AriaRole.Button, new() { Name = "Discard", Exact = true }).ClickAsync();
            await Assertions.Expect(draftRow).ToHaveCountAsync(0);

            // Touch: no hover — the trash is always there, the first line keeps room for it.
            var phone = await _fixture.Browser!.NewContextAsync(new BrowserNewContextOptions
            {
                IgnoreHTTPSErrors = true,
                BypassCSP = true,
                ViewportSize = new ViewportSize { Width = 390, Height = 844 },
                IsMobile = true,
                HasTouch = true,
            });
            try
            {
                var pp = await phone.NewPageAsync();
                await pp.GotoAsync($"{_fixture.BaseUrl}/#/space/{slug}/mail");
                var prow = pp.Locator("fb-mail-view .mv-item", new() { HasText = "Analytical engine notes" });
                await Assertions.Expect(prow).ToBeVisibleAsync(new() { Timeout = 15000 });
                var ptrash = prow.Locator(".mv-item-action.delete");
                await Assertions.Expect(ptrash).ToBeVisibleAsync();
                Assert.Equal("1", await ptrash.EvaluateAsync<string>("e => getComputedStyle(e).opacity"));
                var whenEnd = await prow.Locator(".mv-when").EvaluateAsync<double>("e => e.getBoundingClientRect().right");
                var trashStart = (await ptrash.BoundingBoxAsync())!.X;
                Assert.True(whenEnd <= trashStart + 0.5, $"phone: the date ends at {whenEnd}, the trash starts at {trashStart}");
                await pp.ScreenshotAsync(new() { Path = Shot("row-trash-phone") });
            }
            finally { await phone.CloseAsync(); }

            Assert.Empty(errors);
        }
        finally
        {
            await page.APIRequest.DeleteAsync($"{_fixture.BaseUrl}/api/v1/spaces/{slug}?archive=false");
            await context.CloseAsync();
        }
    }

    // The list's keys (kit 2.30): ↓ opens the next conversation, Shift+↓
    // marks, Delete asks once for the marked ones — only here or everywhere.
    [Fact]
    public async Task Mail_Keys_OpenTheNext_MarkAndDelete_Test()
    {
        var (context, page, slug, _) = await SpaceWithMailAsync();
        try
        {
            await page.GotoAsync($"{_fixture.BaseUrl}/#/space/{slug}/mail");
            var rows = page.Locator("fb-mail-view .mv-item");
            var selected = new System.Text.RegularExpressions.Regex(@"\bselected\b");
            await Assertions.Expect(rows).ToHaveCountAsync(3, new() { Timeout = 15000 });
            await rows.Nth(0).ClickAsync();
            await Assertions.Expect(rows.Nth(0)).ToHaveClassAsync(selected);

            await page.Keyboard.PressAsync("ArrowDown");
            await Assertions.Expect(rows.Nth(1)).ToHaveClassAsync(selected, new() { Timeout = 5000 });
            await Assertions.Expect(page.Locator("fb-mail-view .mv-thread")).ToBeVisibleAsync();

            var head = page.Locator("fb-mail-view #mv-head-title");
            await page.Keyboard.PressAsync("Shift+ArrowUp");
            await Assertions.Expect(head).ToHaveTextAsync("2 selected");

            // The first two go; the one below them is open at once, the list stays where it is.
            await page.Keyboard.PressAsync("Delete");
            await page.Locator("sac-dialog[title='Delete 2 conversations?']")
                .GetByRole(AriaRole.Button, new() { Name = "Only in Fishbowl", Exact = true }).ClickAsync();
            await Assertions.Expect(rows).ToHaveCountAsync(1, new() { Timeout = 5000 });
            await Assertions.Expect(head).ToHaveTextAsync("Inbox");
            await Assertions.Expect(rows.Nth(0)).ToContainTextAsync("Your invoice");
            await Assertions.Expect(rows.Nth(0)).ToHaveClassAsync(selected);
            await Assertions.Expect(page.Locator("fb-mail-view .mv-thread")).ToBeVisibleAsync();
        }
        finally
        {
            await page.APIRequest.DeleteAsync($"{_fixture.BaseUrl}/api/v1/spaces/{slug}?archive=false");
            await context.CloseAsync();
        }
    }

    // An unread conversation marked with Shift+↑ — never opened, so still
    // unread — and deleted with the others: the Inbox's count goes with it.
    [Fact]
    public async Task Mail_DeleteMarked_UnreadCountFollows_Test()
    {
        var (context, page, slug, _) = await SpaceWithMailAsync();
        try
        {
            await page.GotoAsync($"{_fixture.BaseUrl}/#/space/{slug}/mail");
            var rows = page.Locator("fb-mail-view .mv-item");
            var count = page.Locator("fb-mail-view #mv-tabs sac-tab[name='list'] .mv-tab-count");
            await Assertions.Expect(rows).ToHaveCountAsync(3, new() { Timeout = 15000 });
            await Assertions.Expect(count).ToHaveTextAsync("2");

            // The engine notes read from their menu: only the news is unread.
            var menu = page.Locator("sac-menu.sac-context-menu[open]");
            await rows.Filter(new() { HasText = "Analytical engine notes" }).ClickAsync(new() { Button = MouseButton.Right });
            await page.WaitForTimeoutAsync(250);
            await menu.Locator("button[data-action]", new() { HasText = "Mark read" }).ClickAsync();
            await Assertions.Expect(count).ToHaveTextAsync("1");

            await rows.Filter(new() { HasText = "Your invoice" }).ClickAsync();
            await page.Keyboard.PressAsync("Shift+ArrowUp");
            await Assertions.Expect(page.Locator("fb-mail-view #mv-head-title")).ToHaveTextAsync("2 selected");
            await Assertions.Expect(rows.Filter(new() { HasText = "This week in engines" }))
                .ToHaveClassAsync(new System.Text.RegularExpressions.Regex(@"\bunread\b"));
            await page.Keyboard.PressAsync("Delete");
            await page.Locator("sac-dialog[title='Delete 2 conversations?']")
                .GetByRole(AriaRole.Button, new() { Name = "Only in Fishbowl", Exact = true }).ClickAsync();
            await Assertions.Expect(rows).ToHaveCountAsync(1, new() { Timeout = 5000 });
            await Assertions.Expect(count).ToBeHiddenAsync(new() { Timeout = 5000 });
        }
        finally
        {
            await page.APIRequest.DeleteAsync($"{_fixture.BaseUrl}/api/v1/spaces/{slug}?archive=false");
            await context.CloseAsync();
        }
    }

    // A right-click on the Inbox tab reads the whole tab: the dots and the
    // count go; with nothing unread left the tab has no menu.
    [Fact]
    public async Task Mail_TabMenu_MarksAllRead_Test()
    {
        var (context, page, slug, _) = await SpaceWithMailAsync();
        try
        {
            await page.GotoAsync($"{_fixture.BaseUrl}/#/space/{slug}/mail");
            var rows = page.Locator("fb-mail-view .mv-item");
            var unread = page.Locator("fb-mail-view .mv-item.unread");
            await Assertions.Expect(rows).ToHaveCountAsync(3, new() { Timeout = 15000 });
            await Assertions.Expect(unread).Not.ToHaveCountAsync(0);
            var inbox = page.Locator("fb-mail-view #mv-tabs sac-tab[name='list']");
            var count = inbox.Locator(".mv-tab-count");
            await Assertions.Expect(count).ToBeVisibleAsync();

            var menu = page.Locator("sac-menu.sac-context-menu[open]");
            await inbox.ClickAsync(new() { Button = MouseButton.Right });
            await page.WaitForTimeoutAsync(250);
            await menu.Locator("button[data-action]", new() { HasText = "Mark all as read" }).ClickAsync();
            await Assertions.Expect(unread).ToHaveCountAsync(0, new() { Timeout = 5000 });
            await Assertions.Expect(count).ToBeHiddenAsync();
            await Assertions.Expect(page.Locator("#sac-toast-stack").GetByText("conversations marked read").First).ToBeVisibleAsync();

            await inbox.ClickAsync(new() { Button = MouseButton.Right });
            await page.WaitForTimeoutAsync(250);
            await Assertions.Expect(menu).ToHaveCountAsync(0);

            // Spam has no unread: "Mark all as seen" only lets its count go.
            var spam = page.Locator("fb-mail-view #mv-tabs sac-tab[name='spam']");
            await Assertions.Expect(spam.Locator(".mv-tab-count")).ToBeVisibleAsync(new() { Timeout = 15000 });
            await spam.ClickAsync(new() { Button = MouseButton.Right });
            await page.WaitForTimeoutAsync(250);
            await Assertions.Expect(menu.Locator("button[data-action]", new() { HasText = "Mark all as read" })).ToHaveCountAsync(0);
            await menu.Locator("button[data-action]", new() { HasText = "Mark all as seen" }).ClickAsync();
            await Assertions.Expect(spam.Locator(".mv-tab-count")).ToBeHiddenAsync();
            await spam.ClickAsync(new() { Button = MouseButton.Right });
            await page.WaitForTimeoutAsync(250);
            await Assertions.Expect(menu).ToHaveCountAsync(0);
        }
        finally
        {
            await page.APIRequest.DeleteAsync($"{_fixture.BaseUrl}/api/v1/spaces/{slug}?archive=false");
            await context.CloseAsync();
        }
    }

    // A search (decision 15) shows its best matches first, then every match
    // by date, each conversation once; the arrows walk both. The palette
    // finds mail too — the archive's as well — and opens it in Mail.
    [Fact]
    public async Task Mail_Search_BestMatchesFirst_AndThePaletteOpensMail_Test()
    {
        var (context, page, slug, api) = await SpaceWithMailAsync();
        try
        {
            await page.GotoAsync($"{_fixture.BaseUrl}/#/space/{slug}/mail");
            var view = page.Locator("fb-mail-view");
            var rows = view.Locator(".mv-item");
            await Assertions.Expect(rows).ToHaveCountAsync(3, new() { Timeout = 15000 });
            await view.Locator("#mv-tabs sac-tab[name='archived']").ClickAsync();
            await view.Locator("#mv-search").FillAsync("digest");

            var groups = view.Locator(".mv-group");
            await Assertions.Expect(groups).ToHaveTextAsync(["Best matches", "By date"], new() { Timeout = 5000 });
            await Assertions.Expect(rows).ToHaveCountAsync(30);
            var ids = await rows.EvaluateAllAsync<string[]>("(rs) => rs.map((r) => r.dataset.id)");
            Assert.Equal(30, ids.Distinct().Count());
            // The best five come before the "By date" label.
            Assert.Equal(5, await view.Locator("#mv-items").EvaluateAsync<int>(@"(box) => {
                const kids = [...box.children];
                const second = kids.findIndex((k, i) => i > 0 && k.classList.contains('mv-group'));
                return kids.slice(0, second).filter((k) => k.classList.contains('mv-item')).length;
            }"));

            // ↓ from the search field opens the first best match, then the next.
            var selected = new System.Text.RegularExpressions.Regex(@"\bselected\b");
            await view.Locator("#mv-search").PressAsync("ArrowDown");
            await Assertions.Expect(rows.Nth(0)).ToHaveClassAsync(selected, new() { Timeout = 5000 });
            await page.Keyboard.PressAsync("ArrowDown");
            await Assertions.Expect(rows.Nth(1)).ToHaveClassAsync(selected, new() { Timeout = 5000 });
            await page.ScreenshotAsync(new PageScreenshotOptions { Path = Path.Combine(Path.GetTempPath(), "fishbowl_ui_mail_best_matches.png") });

            // The palette, from the desktop: an archived conversation, said so, opened in Mail.
            await page.GotoAsync($"{_fixture.BaseUrl}/#/space/{slug}/");
            await Assertions.Expect(page.Locator("fb-hub-view a.tile[data-key='builtin:mail']")).ToBeVisibleAsync(new() { Timeout = 10000 });
            await page.Keyboard.PressAsync("Control+k");
            var palette = page.Locator("sac-command-palette");
            await palette.Locator("input").FillAsync("old project");
            var hit = palette.Locator("[role='option']").Filter(new() { HasText = "Old project" });
            await Assertions.Expect(hit).ToHaveCountAsync(1, new() { Timeout = 8000 });
            await Assertions.Expect(hit).ToContainTextAsync("Archive");
            await hit.ClickAsync();
            await page.WaitForURLAsync(u => u.EndsWith($"#/space/{slug}/mail"));
            await Assertions.Expect(view.Locator("#mv-pane h2")).ToHaveTextAsync("Old project", new() { Timeout = 10000 });
        }
        finally
        {
            await page.APIRequest.DeleteAsync($"{_fixture.BaseUrl}/api/v1/spaces/{slug}?archive=false");
            await context.CloseAsync();
        }
    }

    // The page never scrolls in Mail either: the list, an open conversation,
    // Spam, Drafts and a new mail keep to the viewport.
    [Fact]
    public async Task Mail_NeverScrollsThePage_Test()
    {
        const int width = 1400;
        var (context, page, slug, _) = await SpaceWithMailAsync(width, 900);
        try
        {
            await page.GotoAsync($"{_fixture.BaseUrl}/#/space/{slug}/mail");
            var rows = page.Locator("fb-mail-view .mv-item");
            await Assertions.Expect(rows).ToHaveCountAsync(3, new() { Timeout = 15000 });
            var problems = new List<string>();
            async Task Measure(string what)
            {
                await page.WaitForTimeoutAsync(800);
                var o = await page.EvaluateAsync<System.Text.Json.JsonElement>(PageScrollTests.Overflow);
                if (o.GetProperty("h").GetInt32() > 0 || o.GetProperty("w").GetInt32() > 0)
                    problems.Add($"{what}: page scrolls {o.GetProperty("h")}px down, {o.GetProperty("w")}px across — {o.GetProperty("over")}");
            }
            await Measure("list");
            for (var i = 0; i < 3; i++)
            {
                await Assertions.Expect(rows).ToHaveCountAsync(3, new() { Timeout = 15000 });
                var subject = await rows.Nth(i).Locator(".mv-subject").InnerTextAsync();
                await rows.Nth(i).ClickAsync();
                await Measure($"open '{subject}'");
            }
            await page.Locator("fb-mail-view #mv-tabs sac-tab[name='spam']").ClickAsync();
            await Measure("spam");
            await page.Locator("fb-mail-view #mv-tabs sac-tab[name='drafts']").ClickAsync();
            await Measure("drafts");
            Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
            await page.ScreenshotAsync(new() { Path = Shot("page") });
        }
        finally
        {
            await page.APIRequest.DeleteAsync($"{_fixture.BaseUrl}/api/v1/spaces/{slug}?archive=false");
            await context.CloseAsync();
        }
    }

    // A tag is the workspace's: Mail manages it too, and the window says
    // where each one is used.
    [Fact]
    public async Task Mail_ManageTags_SaysWhereATagIsUsed_Test()
    {
        var (context, page, slug, api) = await SpaceWithMailAsync();
        try
        {
            var invoice = (await (await page.APIRequest.GetAsync($"{api}/threads?q=invoice")).JsonAsync())!.Value[0].GetProperty("threadId").GetString();
            Assert.True((await page.APIRequest.PutAsync($"{api}/threads/{invoice}/tags", new() { DataObject = new { tags = new[] { "bills" } } })).Ok);
            // Its own colour, not the one its name would give.
            Assert.True((await page.APIRequest.PutAsync($"{_fixture.BaseUrl}/api/v1/spaces/{slug}/tags/bills", new() { DataObject = new { color = "teal" } })).Ok);

            await page.GotoAsync($"{_fixture.BaseUrl}/#/space/{slug}/mail");
            await Assertions.Expect(page.Locator("fb-mail-view .mv-item")).ToHaveCountAsync(3, new() { Timeout = 15000 });
            // From the first paint on: in the row and in the filter strip.
            await Assertions.Expect(page.Locator("fb-mail-view .mv-item sac-chip[label='bills']")).ToHaveAttributeAsync("color", "teal");
            await Assertions.Expect(page.Locator("fb-mail-view #mv-tag-filter sac-chip[label='bills']")).ToHaveAttributeAsync("color", "teal");
            await page.Locator("#fb-nav [title='Manage tags']").ClickAsync();
            var win = page.Locator("sac-window#fb-tag-manager[open]");
            await Assertions.Expect(win.Locator(".fb-tags-count [aria-label='1 conversation']")).ToHaveCountAsync(1);
            await page.ScreenshotAsync(new() { Path = Shot("manage-tags") });
        }
        finally
        {
            await page.APIRequest.DeleteAsync($"{_fixture.BaseUrl}/api/v1/spaces/{slug}?archive=false");
            await context.CloseAsync();
        }
    }

    // A filter or a search that still shows the open conversation keeps it the
    // list's: its row stays highlighted and the arrows go on from it.
    [Fact]
    public async Task Mail_FilterOrSearch_KeepsTheOpenOneSelected_Test()
    {
        var (context, page, slug, api) = await SpaceWithMailAsync();
        try
        {
            var invoice = (await (await page.APIRequest.GetAsync($"{api}/threads?q=invoice")).JsonAsync())!.Value[0].GetProperty("threadId").GetString();
            Assert.True((await page.APIRequest.PutAsync($"{api}/threads/{invoice}/tags", new() { DataObject = new { tags = new[] { "bills" } } })).Ok);

            await page.GotoAsync($"{_fixture.BaseUrl}/#/space/{slug}/mail");
            var rows = page.Locator("fb-mail-view .mv-item");
            var selected = new System.Text.RegularExpressions.Regex(@"\bselected\b");
            await Assertions.Expect(rows).ToHaveCountAsync(3, new() { Timeout = 15000 });
            var open = rows.Filter(new() { HasText = "Your invoice" });
            await open.ClickAsync();
            await Assertions.Expect(open).ToHaveClassAsync(selected);

            var bills = page.Locator("fb-mail-view #mv-tag-filter sac-chip[label='bills']");
            await bills.ClickAsync();
            await Assertions.Expect(rows).ToHaveCountAsync(1);
            await Assertions.Expect(open).ToHaveClassAsync(selected);
            await bills.ClickAsync();
            await Assertions.Expect(rows).ToHaveCountAsync(3);
            await Assertions.Expect(open).ToHaveClassAsync(selected);

            // The arrows go on from the open one, wherever the filter left the focus.
            var at = await rows.EvaluateAllAsync<int>("(rs) => rs.findIndex((r) => r.classList.contains('selected'))");
            var step = at == 0 ? "ArrowDown" : "ArrowUp";
            var next = at == 0 ? 1 : at - 1;
            await page.Keyboard.PressAsync(step);
            await Assertions.Expect(rows.Nth(next)).ToHaveClassAsync(selected, new() { Timeout = 5000 });
            await Assertions.Expect(open).Not.ToHaveClassAsync(selected);

            // A search that still finds the open one: the same.
            await rows.Filter(new() { HasText = "Your invoice" }).ClickAsync();
            await page.Locator("fb-mail-view #mv-search").FillAsync("invoice");
            await Assertions.Expect(rows).ToHaveCountAsync(1, new() { Timeout = 5000 });
            await Assertions.Expect(open).ToHaveClassAsync(selected);
            await page.Locator("fb-mail-view #mv-search").FillAsync("");
            await Assertions.Expect(rows).ToHaveCountAsync(3, new() { Timeout = 5000 });
            await Assertions.Expect(open).ToHaveClassAsync(selected);
            await page.Keyboard.PressAsync(step);
            await Assertions.Expect(rows.Nth(next)).ToHaveClassAsync(selected, new() { Timeout = 5000 });
        }
        finally
        {
            await page.APIRequest.DeleteAsync($"{_fixture.BaseUrl}/api/v1/spaces/{slug}?archive=false");
            await context.CloseAsync();
        }
    }

    // Phase 2: a conversation is flagged from its head (the star stays on) and
    // archived from its row's menu — it leaves the list, waits under Archived,
    // and the toast's Undo brings it back.
    [Fact]
    public async Task Mail_Flag_Archive_AndUndo_Test()
    {
        var (context, page, slug, _) = await SpaceWithMailAsync();
        try
        {
            await page.GotoAsync($"{_fixture.BaseUrl}/#/space/{slug}/mail");
            var rows = page.Locator("fb-mail-view .mv-item");
            await Assertions.Expect(rows).ToHaveCountAsync(3, new() { Timeout = 15000 });
            var engine = rows.Filter(new() { HasText = "Analytical engine notes" });

            await engine.ClickAsync();
            var flag = page.Locator("fb-mail-view #mv-flag");
            await Assertions.Expect(flag).ToHaveAttributeAsync("aria-pressed", "false");
            await flag.ClickAsync();
            await Assertions.Expect(page.Locator("fb-mail-view #mv-flag")).ToHaveAttributeAsync("aria-pressed", "true");
            await Assertions.Expect(engine.Locator("sac-icon[name='star']")).ToHaveCountAsync(1);
            await Assertions.Expect(page.Locator("fb-mail-view #mv-archive")).ToHaveAttributeAsync("title", "Archive");
            await page.ScreenshotAsync(new() { Path = Shot("flagged") });

            var menu = page.Locator("sac-menu.sac-context-menu[open]");
            await engine.ClickAsync(new() { Button = MouseButton.Right });
            await Assertions.Expect(menu.Locator("button[data-action]", new() { HasText = "Remove flag" })).ToBeVisibleAsync();
            await page.WaitForTimeoutAsync(250);
            await menu.Locator("button[data-action]", new() { HasText = "Archive" }).ClickAsync();
            await Assertions.Expect(rows).ToHaveCountAsync(2);
            await Assertions.Expect(page.Locator("fb-mail-view .mv-empty")).ToBeVisibleAsync();

            // Under Archived, with "Move to inbox" in its head.
            await page.Locator("fb-mail-view #mv-tabs sac-tab[name='archived']").ClickAsync();
            await Assertions.Expect(engine).ToBeVisibleAsync();
            await engine.ClickAsync();
            await Assertions.Expect(page.Locator("fb-mail-view #mv-archive")).ToHaveAttributeAsync("title", "Move to inbox");

            // Moved back from its menu; the toast's Undo archives it again.
            await engine.ClickAsync(new() { Button = MouseButton.Right });
            var back = menu.Locator("button[data-action]", new() { HasText = "Move to inbox" });
            await Assertions.Expect(back).ToBeVisibleAsync();
            await page.WaitForTimeoutAsync(250);
            await back.ClickAsync();
            await Assertions.Expect(engine).ToHaveCountAsync(0);
            await page.Locator("#sac-toast-stack .toast").Filter(new() { HasText = "Moved to the inbox." }).Locator("button.action").ClickAsync();
            await Assertions.Expect(engine).ToBeVisibleAsync();
            await page.Locator("fb-mail-view #mv-tabs sac-tab[name='list']").ClickAsync();   // the inbox again: not in it
            await Assertions.Expect(rows).ToHaveCountAsync(2);
            await page.ScreenshotAsync(new() { Path = Shot("archived") });
        }
        finally
        {
            await page.APIRequest.DeleteAsync($"{_fixture.BaseUrl}/api/v1/spaces/{slug}?archive=false");
            await context.CloseAsync();
        }
    }

    // A pinned conversation stands on top of the list, a thin line under the
    // pinned, until it is unpinned — from its menu or its head; it stays
    // pinned when the page comes again.
    [Fact]
    public async Task Mail_Pin_KeepsAConversationOnTop_UnderALine_Test()
    {
        var (context, page, slug, _) = await SpaceWithMailAsync();
        try
        {
            await page.GotoAsync($"{_fixture.BaseUrl}/#/space/{slug}/mail");
            var rows = page.Locator("fb-mail-view .mv-item");
            await Assertions.Expect(rows).ToHaveCountAsync(3, new() { Timeout = 15000 });
            var line = page.Locator("fb-mail-view .mv-sep");
            await Assertions.Expect(line).ToHaveCountAsync(0);
            // The oldest of the three, so pinning moves it.
            var last = await rows.Last.Locator(".mv-subject").TextContentAsync();
            var pinnedRow = rows.Filter(new() { HasText = last! });

            var menu = page.Locator("sac-menu.sac-context-menu[open]");
            await pinnedRow.ClickAsync(new() { Button = MouseButton.Right });
            await page.WaitForTimeoutAsync(250);
            await menu.Locator("button[data-action]", new() { HasText = "Pin to top" }).ClickAsync();
            var children = page.Locator("fb-mail-view #mv-items > *");
            await Assertions.Expect(children.First.Locator(".mv-subject")).ToHaveTextAsync(last!);
            await Assertions.Expect(children.Nth(1)).ToHaveClassAsync("mv-sep");
            await Assertions.Expect(pinnedRow.Locator("sac-icon[name='pin']")).ToHaveCountAsync(1);
            await Assertions.Expect(rows).ToHaveCountAsync(3);
            await page.ScreenshotAsync(new() { Path = Shot("pinned") });

            // Kept: the page comes again with it on top; its head says so.
            await page.ReloadAsync();
            await Assertions.Expect(children.First.Locator(".mv-subject")).ToHaveTextAsync(last!, new() { Timeout = 15000 });
            await Assertions.Expect(children.Nth(1)).ToHaveClassAsync("mv-sep");
            await pinnedRow.ClickAsync();
            var pin = page.Locator("fb-mail-view #mv-pin");
            await Assertions.Expect(pin).ToHaveAttributeAsync("aria-pressed", "true");
            await pin.ClickAsync();
            await Assertions.Expect(page.Locator("fb-mail-view #mv-pin")).ToHaveAttributeAsync("aria-pressed", "false");
            await Assertions.Expect(line).ToHaveCountAsync(0);
            await Assertions.Expect(rows.Last.Locator(".mv-subject")).ToHaveTextAsync(last!);
        }
        finally
        {
            await page.APIRequest.DeleteAsync($"{_fixture.BaseUrl}/api/v1/spaces/{slug}?archive=false");
            await context.CloseAsync();
        }
    }

    // Phase 2, writing: a reply is filled from its message and shows the
    // original under the text; sent, it stands in its conversation. A new mail
    // left half-written waits under Drafts, opens again and can be discarded.
    [Fact]
    public async Task Mail_Reply_Send_AndADraftWaits_Test()
    {
        var (context, page, slug, _) = await SpaceWithMailAsync();
        try
        {
            await page.GotoAsync($"{_fixture.BaseUrl}/#/space/{slug}/mail");
            var rows = page.Locator("fb-mail-view .mv-item");
            await Assertions.Expect(rows).ToHaveCountAsync(3, new() { Timeout = 15000 });
            await rows.Filter(new() { HasText = "Analytical engine notes" }).ClickAsync();
            await Assertions.Expect(page.Locator("fb-mail-view .mv-msg")).ToHaveCountAsync(3);

            // Reply: to Ada, "Re:", the original quoted under the text.
            await page.Locator("fb-mail-view #mv-reply").ClickAsync();
            var compose = page.Locator("fb-mail-view .mc");
            await Assertions.Expect(compose.Locator("h2")).ToHaveTextAsync("Reply");
            await Assertions.Expect(compose.Locator("#mc-to")).ToHaveValueAsync(new System.Text.RegularExpressions.Regex("ada@example\\.org"));
            await Assertions.Expect(compose.Locator("#mc-subject")).ToHaveValueAsync("Re: Analytical engine notes");
            await Assertions.Expect(compose.Locator("#mc-quote")).ToContainTextAsync("The variables live in the store");
            await compose.Locator("#mc-text").ClickAsync();
            await page.Keyboard.TypeAsync("Thanks, Ada.");
            await Assertions.Expect(compose.Locator("#mc-state")).ToHaveTextAsync("Draft saved", new() { Timeout = 5000 });
            await page.ScreenshotAsync(new() { Path = Shot("compose") });

            await compose.Locator("#mc-send").ClickAsync();
            await Assertions.Expect(page.Locator("#sac-toast-stack .toast").Filter(new() { HasText = "Sent." })).ToBeVisibleAsync();
            await Assertions.Expect(page.Locator("fb-mail-view .mv-msg")).ToHaveCountAsync(4);
            await Assertions.Expect(page.Locator("fb-mail-view .mv-msg").Last.Locator(".mv-dir")).ToHaveAttributeAsync("name", "fb-mail-out");

            // A new mail, half-written, left for another conversation: it waits under Drafts.
            await page.Locator("fb-mail-view #mv-new").ClickAsync();
            await Assertions.Expect(compose.Locator("h2")).ToHaveTextAsync("New mail");
            await compose.Locator("#mc-to").FillAsync("Grace <grace@example.org>");
            await compose.Locator("#mc-subject").FillAsync("Hello Grace");
            await Assertions.Expect(compose.Locator("#mc-state")).ToHaveTextAsync("Draft saved", new() { Timeout = 5000 });
            await rows.Filter(new() { HasText = "Your invoice" }).ClickAsync();
            await Assertions.Expect(compose).ToHaveCountAsync(0);

            var drafts = page.Locator("fb-mail-view #mv-tabs sac-tab[name='drafts']");
            await Assertions.Expect(drafts.Locator(".mv-tab-count")).ToHaveTextAsync("1");
            await drafts.ClickAsync();
            var draft = rows.Filter(new() { HasText = "Hello Grace" });
            await Assertions.Expect(draft).ToContainTextAsync("Grace");
            await Assertions.Expect(rows).ToHaveCountAsync(1);   // the sent reply's draft is gone
            await draft.ClickAsync();
            await Assertions.Expect(compose.Locator("#mc-subject")).ToHaveValueAsync("Hello Grace");

            // Discarded from its menu, after a question: gone.
            await draft.ClickAsync(new() { Button = MouseButton.Right });
            var menu = page.Locator("sac-menu.sac-context-menu[open]");
            await Assertions.Expect(menu.Locator("button[data-action]", new() { HasText = "Discard" })).ToBeVisibleAsync();
            await page.WaitForTimeoutAsync(250);
            await menu.Locator("button[data-action]", new() { HasText = "Discard" }).ClickAsync();
            await page.Locator("sac-dialog[title='Discard this draft?']").GetByRole(AriaRole.Button, new() { Name = "Discard", Exact = true }).ClickAsync();
            await Assertions.Expect(page.Locator("fb-mail-view .mv-none")).ToHaveTextAsync("No drafts");
            await Assertions.Expect(compose).ToHaveCountAsync(0);
        }
        finally
        {
            await page.APIRequest.DeleteAsync($"{_fixture.BaseUrl}/api/v1/spaces/{slug}?archive=false");
            await context.CloseAsync();
        }
    }

    // To, Cc and Bcc suggest as an address is typed — the contacts and the
    // people in the mail, the archive too — and the book beside To searches
    // them, several at once. The field stays text; Enter never sends.
    [Fact]
    public async Task Mail_Recipients_AreSuggested_AndPicked_Test()
    {
        var (context, page, slug, _) = await SpaceWithMailAsync();
        var errors = new List<string>();
        page.PageError += (_, e) => errors.Add(e);
        try
        {
            var contact = await page.APIRequest.PostAsync($"{_fixture.BaseUrl}/api/v1/spaces/{slug}/contacts", new()
            {
                DataObject = new { kind = "person", firstName = "Katherine", lastName = "Johnson", emails = new[] { new { label = "work", value = "kj@nasa.example" } } },
            });
            Assert.True(contact.Ok);
            await page.GotoAsync($"{_fixture.BaseUrl}/#/space/{slug}/mail");
            await Assertions.Expect(page.Locator("fb-mail-view .mv-item")).ToHaveCountAsync(3, new() { Timeout = 15000 });
            await page.Locator("fb-mail-view #mv-new").ClickAsync();
            var compose = page.Locator("fb-mail-view .mc");
            var to = compose.Locator("#mc-to");
            var suggestions = page.Locator(".fb-suggest:popover-open .fb-suggest-row");

            // A contact, by a word of the name; Enter takes the first.
            await to.ClickAsync();
            await page.Keyboard.TypeAsync("john");
            await Assertions.Expect(suggestions.First).ToContainTextAsync("Katherine Johnson");
            await Assertions.Expect(suggestions.First).ToContainTextAsync("work");
            await page.ScreenshotAsync(new() { Path = Shot("recipients-suggest") });
            await page.Keyboard.PressAsync("Enter");
            await Assertions.Expect(to).ToHaveValueAsync("Katherine Johnson <kj@nasa.example>, ");
            await Assertions.Expect(suggestions).ToHaveCountAsync(0);

            // Someone only the mail knows (an archived mail from them); Tab takes it.
            await page.Keyboard.TypeAsync("hopp");
            await Assertions.Expect(suggestions.First).ToContainTextAsync("Grace Hopper");
            await page.Keyboard.PressAsync("Tab");
            await Assertions.Expect(to).ToHaveValueAsync("Katherine Johnson <kj@nasa.example>, Grace Hopper <grace@example.org>, ");

            // Enter with nothing to take doesn't send.
            await to.FocusAsync();
            await page.Keyboard.PressAsync("Enter");
            await Assertions.Expect(compose).ToHaveCountAsync(1);
            await Assertions.Expect(compose.Locator("#mc-state")).ToHaveTextAsync("Draft saved", new() { Timeout = 5000 });

            // The book: search, tick, into Cc.
            await compose.Locator("#mc-book").ClickAsync();
            var dialog = page.Locator("sac-dialog[title='Add recipients']");
            await dialog.Locator(".mc-pick-search").FillAsync("ada");
            var ada = dialog.Locator(".mc-pick-row", new() { HasText = "Ada Lovelace" });
            await ada.Locator("input").CheckAsync();
            await dialog.Locator("sac-segmented-control button[data-value='cc']").ClickAsync();
            await page.ScreenshotAsync(new() { Path = Shot("recipients-pick") });
            await dialog.GetByRole(AriaRole.Button, new() { Name = "Add", Exact = true }).ClickAsync();
            await Assertions.Expect(compose.Locator("#mc-cc")).ToBeVisibleAsync();
            await Assertions.Expect(compose.Locator("#mc-cc")).ToHaveValueAsync("Ada Lovelace <ada@example.org>, ");
            Assert.Empty(errors);
        }
        finally
        {
            await page.APIRequest.DeleteAsync($"{_fixture.BaseUrl}/api/v1/spaces/{slug}?archive=false");
            await context.CloseAsync();
        }
    }

    // Spam, read live: the Spam button counts what came since the last look;
    // the view shows each as text, and "Not spam" brings one into the list.
    [Fact]
    public async Task Mail_Spam_CountsNew_ShowsText_NotSpamBringsItIn_Test()
    {
        var (context, page, slug, _) = await SpaceWithMailAsync();
        try
        {
            await page.GotoAsync($"{_fixture.BaseUrl}/#/space/{slug}/mail");
            var rows = page.Locator("fb-mail-view .mv-item");
            await Assertions.Expect(rows).ToHaveCountAsync(3, new() { Timeout = 15000 });
            await Assertions.Expect(rows.Filter(new() { HasText = "Contract renewal" })).ToHaveCountAsync(0);
            var spam = page.Locator("fb-mail-view #mv-tabs sac-tab[name='spam']");
            await Assertions.Expect(spam.Locator(".mv-tab-count")).ToHaveTextAsync("2", new() { Timeout = 15000 });

            await spam.ClickAsync();
            await Assertions.Expect(rows).ToHaveCountAsync(2);
            await Assertions.Expect(spam.Locator(".mv-tab-count")).ToBeHiddenAsync();
            // Search and the account's chip stay, and narrow the spam here.
            var search = page.Locator("fb-mail-view #mv-search");
            await search.FillAsync("prize");
            await Assertions.Expect(rows).ToHaveCountAsync(1);
            await search.FillAsync("");
            await Assertions.Expect(rows).ToHaveCountAsync(2);
            await Assertions.Expect(page.Locator("fb-mail-view #mv-tag-filter sac-chip")).ToHaveCountAsync(1);
            await rows.Filter(new() { HasText = "Contract renewal" }).ClickAsync();
            await Assertions.Expect(page.Locator("fb-mail-view #mv-pane h2")).ToHaveTextAsync("Contract renewal");
            await Assertions.Expect(page.Locator("fb-mail-view #mv-pane .mv-text")).ToContainTextAsync("renewal by Friday");
            await Assertions.Expect(page.Locator("fb-mail-view #mv-pane iframe")).ToHaveCountAsync(0);   // never its HTML
            // Its address is a link — the bracket after it isn't — and from spam it warns first.
            var link = page.Locator("fb-mail-view #mv-pane .mv-text a");
            await Assertions.Expect(link).ToHaveAttributeAsync("href", "https://example.org/sign");
            await link.ClickAsync();
            var warning = page.Locator("sac-dialog[title='Open a link from spam?']");
            await Assertions.Expect(warning.GetByText("It goes to example.org:")).ToBeVisibleAsync();
            await warning.GetByRole(AriaRole.Button, new() { Name = "Cancel", Exact = true }).ClickAsync();
            await Assertions.Expect(warning).ToHaveCountAsync(0);
            await page.ScreenshotAsync(new() { Path = Shot("spam") });

            await page.Locator("fb-mail-view #mv-not-spam").ClickAsync();
            await Assertions.Expect(page.Locator("#sac-toast-stack .toast").Filter(new() { HasText = "Moved to the inbox." })).ToBeVisibleAsync();
            await Assertions.Expect(rows).ToHaveCountAsync(1);

            // The sync brings it in like any mail.
            await page.Locator("fb-mail-view #mv-tabs sac-tab[name='list']").ClickAsync();
            var renewal = rows.Filter(new() { HasText = "Contract renewal" });
            for (var i = 0; i < 20 && await renewal.CountAsync() == 0; i++)
            {
                await page.WaitForTimeoutAsync(1000);
                await page.Locator("fb-mail-view #mv-search").FillAsync(i % 2 == 0 ? " " : "");
            }
            await Assertions.Expect(renewal).ToBeVisibleAsync(new() { Timeout = 5000 });
        }
        finally
        {
            await page.APIRequest.DeleteAsync($"{_fixture.BaseUrl}/api/v1/spaces/{slug}?archive=false");
            await context.CloseAsync();
        }
    }

    // Spam has no unread: what came since the last look stands above a thin
    // line while the view is open; the next look starts from there.
    [Fact]
    public async Task Mail_Spam_NewSinceTheLastLook_StandsAboveALine_Test()
    {
        var (context, page, slug, _) = await SpaceWithMailAsync();
        try
        {
            await page.GotoAsync($"{_fixture.BaseUrl}/#/space/{slug}/mail");
            var rows = page.Locator("fb-mail-view .mv-item");
            await Assertions.Expect(rows).ToHaveCountAsync(3, new() { Timeout = 15000 });
            // The last look between the sample's two spam mails (1 h and 2 h old).
            var lastLook = DateTime.UtcNow.AddMinutes(-90).ToString("yyyy-MM-ddTHH:mm:ss") + "Z";
            await page.EvaluateAsync("([key, value]) => localStorage.setItem(key, value)", new[] { $"fb.mail.spam-seen.space:{slug}", lastLook });
            await page.ReloadAsync();
            var spam = page.Locator("fb-mail-view #mv-tabs sac-tab[name='spam']");
            await Assertions.Expect(spam.Locator(".mv-tab-count")).ToHaveTextAsync("1", new() { Timeout = 15000 });

            await spam.ClickAsync();
            await Assertions.Expect(rows).ToHaveCountAsync(2);
            var children = page.Locator("fb-mail-view #mv-items > *");
            await Assertions.Expect(children).ToHaveCountAsync(3);
            await Assertions.Expect(children.First).ToContainTextAsync("Contract renewal");
            await Assertions.Expect(children.Nth(1)).ToHaveClassAsync("mv-sep");
            await Assertions.Expect(children.Nth(2)).ToContainTextAsync("You have won!!!");
            await Assertions.Expect(page.Locator("fb-mail-view .mv-item.unread")).ToHaveCountAsync(0);
            await Assertions.Expect(spam.Locator(".mv-tab-count")).ToBeHiddenAsync();
            await page.ScreenshotAsync(new() { Path = Shot("spam-line") });

            // Looked at: the next visit has nothing new, so no line.
            await page.Locator("fb-mail-view #mv-tabs sac-tab[name='list']").ClickAsync();
            await Assertions.Expect(rows).ToHaveCountAsync(3);
            await spam.ClickAsync();
            await Assertions.Expect(rows).ToHaveCountAsync(2);
            await Assertions.Expect(page.Locator("fb-mail-view .mv-sep")).ToHaveCountAsync(0);
        }
        finally
        {
            await page.APIRequest.DeleteAsync($"{_fixture.BaseUrl}/api/v1/spaces/{slug}?archive=false");
            await context.CloseAsync();
        }
    }

    // A phone: one pane at a time — the list, then the conversation with the split's back bar.
    [Fact]
    public async Task Mail_Phone_ListThenThread_Test()
    {
        var (context, page, slug, _) = await SpaceWithMailAsync(390, 844);
        try
        {
            await page.GotoAsync($"{_fixture.BaseUrl}/#/space/{slug}/mail");
            var engine = page.Locator("fb-mail-view .mv-item", new() { HasText = "Analytical engine notes" });
            await Assertions.Expect(engine).ToBeVisibleAsync(new() { Timeout = 15000 });
            await page.ScreenshotAsync(new() { Path = Shot("phone-list") });
            await engine.ClickAsync();
            await Assertions.Expect(page.Locator("fb-mail-view .mv-msg")).ToHaveCountAsync(3);
            await Assertions.Expect(page.Locator("fb-mail-view .mv-msg").Nth(2)).ToBeInViewportAsync();
            await page.ScreenshotAsync(new() { Path = Shot("phone-thread") });
            var overflow = await page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth > window.innerWidth");
            Assert.False(overflow, "the page scrolls sideways on a phone");
        }
        finally
        {
            await page.APIRequest.DeleteAsync($"{_fixture.BaseUrl}/api/v1/spaces/{slug}?archive=false");
            await context.CloseAsync();
        }
    }

    [Fact]
    public async Task Mail_AccountsWindow_ShowsTheAccount_AndAddsOne_Test()
    {
        var (context, page, slug, _) = await SpaceWithMailAsync();
        try
        {
            await page.GotoAsync($"{_fixture.BaseUrl}/#/space/{slug}/mail");
            await Assertions.Expect(page.Locator("fb-mail-view .mv-item").First).ToBeVisibleAsync(new() { Timeout = 15000 });
            await page.Locator("#mv-accounts").ClickAsync();
            var win = page.Locator("#fb-mail-accounts");
            await Assertions.Expect(win.Locator(".fb-mail-account")).ToHaveCountAsync(1);
            await Assertions.Expect(win.Locator(".fb-mail-account .fb-row-name")).ToHaveTextAsync("Sample");
            await Assertions.Expect(win.Locator(".fb-mail-account-state")).ToContainTextAsync("37 messages");
            await page.ScreenshotAsync(new() { Path = Shot("accounts") });

            await win.Locator(".wa-bar button").ClickAsync();
            var dlg = page.Locator("sac-dialog .fb-mail-form");
            await Assertions.Expect(dlg).ToBeVisibleAsync();
            await Assertions.Expect(dlg.Locator("[data-hint]")).ToContainTextAsync("app-specific password");
            await page.ScreenshotAsync(new() { Path = Shot("add") });
        }
        finally
        {
            await page.APIRequest.DeleteAsync($"{_fixture.BaseUrl}/api/v1/spaces/{slug}?archive=false");
            await context.CloseAsync();
        }
    }

    [Fact]
    public async Task Mail_Rules_ANewRuleTagsTheMailAlreadyHere_Test()
    {
        var (context, page, slug, _) = await SpaceWithMailAsync();
        try
        {
            await page.GotoAsync($"{_fixture.BaseUrl}/#/space/{slug}/mail");
            var engine = page.Locator("fb-mail-view .mv-item", new() { HasText = "Analytical engine notes" });
            await Assertions.Expect(engine).ToBeVisibleAsync(new() { Timeout = 15000 });
            await page.Locator("#mv-rules").ClickAsync();
            var win = page.Locator("#fb-mail-rules");
            await Assertions.Expect(win.Locator(".empty-state")).ToBeVisibleAsync();

            await win.Locator(".wa-bar button").ClickAsync();
            var form = page.Locator("sac-dialog .fb-mail-form");
            await Assertions.Expect(form).ToBeVisibleAsync();
            // The condition's text has the focus: "From or to" contains …
            await Assertions.Expect(form.Locator(".fb-rule-cond input[data-value]")).ToBeFocusedAsync();
            await page.Keyboard.TypeAsync("Lovelace");
            // "all / any" only shows with a second condition.
            var match = form.Locator("sac-select[name='match']");
            await Assertions.Expect(match).ToBeHiddenAsync();
            await form.Locator("[data-add-cond]").ClickAsync();
            await Assertions.Expect(form.Locator(".fb-rule-cond")).ToHaveCountAsync(2);
            await Assertions.Expect(form.Locator(".fb-rule-cond").Nth(1).Locator("input[data-value]")).ToBeFocusedAsync();
            await Assertions.Expect(match).ToBeVisibleAsync();
            await page.ScreenshotAsync(new() { Path = Shot("rule-two") });
            await form.Locator(".fb-rule-cond").Nth(1).Locator("[data-remove]").ClickAsync();
            await Assertions.Expect(match).ToBeHiddenAsync();
            var tags = form.Locator("sac-chip-input[name='tags']");
            // "Add tag" turns into the text entry without the field — and the
            // dialog — growing (kit 2.32.1, SACRVM/sacrvm-appkit#44).
            const string height = "el => el.getBoundingClientRect().height";
            var ghost = await tags.EvaluateAsync<double>(height);
            await tags.Locator(".add-btn").ClickAsync();
            Assert.Equal(ghost, await tags.EvaluateAsync<double>(height));
            await tags.Locator("input.entry").FillAsync("helvetia");
            await tags.Locator(".opt.create").ClickAsync();
            await tags.Locator(".swatch-btn[data-color='teal']").ClickAsync();
            // The tags field sits inside its caption, but takes none of the
            // caption's capitals: a tag reads as everywhere else.
            Assert.Equal("none", await tags.EvaluateAsync<string>("el => getComputedStyle(el).textTransform"));
            // A new rule also runs over what is already here.
            await Assertions.Expect(form.Locator("input[name='applyNow']")).ToBeCheckedAsync();
            await page.ScreenshotAsync(new() { Path = Shot("rule") });
            await page.GetByRole(AriaRole.Button, new() { Name = "Create", Exact = true }).ClickAsync();

            await Assertions.Expect(win.Locator(".fb-mail-rule")).ToHaveCountAsync(1);
            await Assertions.Expect(win.Locator(".fb-mail-rule .fb-row-name")).ToHaveTextAsync("Lovelace");
            await Assertions.Expect(win.Locator(".fb-mail-rule .fb-row-meta")).ToContainTextAsync("From or to: Lovelace");
            await Assertions.Expect(engine.Locator("sac-chip[label='helvetia']")).ToHaveCountAsync(1);
            await Assertions.Expect(page.Locator("fb-mail-view .mv-item", new() { HasText = "Your invoice" }).Locator("sac-chip[label='helvetia']")).ToHaveCountAsync(0);
            await page.ScreenshotAsync(new() { Path = Shot("rules") });

            // Escape closes the window.
            await page.Keyboard.PressAsync("Escape");
            await Assertions.Expect(win).ToBeHiddenAsync();

            // The rules stand alphabetically, as a person reads them: any
            // case, Ä with A, 2 before 10 — not the server's ASCII order.
            foreach (var name in new[] { "Rechnung 10", "babbage", "Ärzte", "Rechnung 2" })
            {
                var res = await page.APIRequest.PostAsync($"{_fixture.BaseUrl}/api/v1/spaces/{slug}/mail/rules", new()
                {
                    DataObject = new { name, conditions = new[] { new { field = "subject", value = name } }, markRead = true },
                });
                Assert.True(res.Ok, $"rule {name}: {res.Status}");
            }
            await page.Locator("#mv-rules").ClickAsync();
            await Assertions.Expect(win.Locator(".fb-mail-rule .fb-row-name"))
                .ToHaveTextAsync(new[] { "Ärzte", "babbage", "Lovelace", "Rechnung 2", "Rechnung 10" });
        }
        finally
        {
            await page.APIRequest.DeleteAsync($"{_fixture.BaseUrl}/api/v1/spaces/{slug}?archive=false");
            await context.CloseAsync();
        }
    }
}
