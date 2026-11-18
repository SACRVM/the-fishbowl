using ImageMagick;
using ImageMagick.Drawing;
using Microsoft.Playwright;

namespace Fishbowl.Ui.Tests;

// The Photos app, finished (spec 2026-10-30-photos-design, 2026-11-18): the
// years rail, albums with covers, places by name, the search, On this day,
// the duplicates review, the slideshow and several photos as one ZIP — on a
// library of a few dozen pictures over seven years.
[Collection(UiCollection.Name)]
public class PhotosBrowseTests
{
    private readonly PlaywrightFixture _fixture;

    public PhotosBrowseTests(PlaywrightFixture fixture) => _fixture = fixture;

    private static string Shot(string name) => Path.Combine(Path.GetTempPath(), $"photos-{name}.png");

    // A picture with something in it (a flat one has no fingerprint), taken
    // at `taken` (EXIF wall clock, +01:00), at a place when given.
    private static byte[] Picture(DateTime taken, string from, string to, int x, (double Lat, double Lon)? at = null, int width = 640, int height = 480)
    {
        using var image = new MagickImage($"gradient:{from}-{to}", (uint)width, (uint)height);
        new Drawables().FillColor(MagickColors.White).Circle(x * width / 640.0, height / 2.0, x * width / 640.0 + width / 9.0, height / 2.0).Draw(image);
        // Bars of their own for every picture, so no two look alike.
        var r = new Random(x * 7919 + from.Length * 31 + to.Length);
        for (var i = 0; i < 6; i++)
        {
            var bx = r.NextDouble() * 0.85;
            var by = r.NextDouble() * 0.85;
            new Drawables().FillColor(i % 2 == 0 ? MagickColors.Black : MagickColors.White)
                .Rectangle(width * bx, height * by, width * (bx + 0.08 + r.NextDouble() * 0.1), height * (by + 0.08 + r.NextDouble() * 0.1)).Draw(image);
        }
        var exif = new ExifProfile();
        exif.SetValue(ExifTag.DateTimeOriginal, taken.ToString("yyyy:MM:dd HH:mm:ss"));
        exif.SetValue(ExifTag.OffsetTimeOriginal, "+01:00");
        exif.SetValue(ExifTag.Make, "Canon");
        exif.SetValue(ExifTag.Model, "EOS R6");
        if (at is { } p)
        {
            static Rational[] Dms(double v)
            {
                v = Math.Abs(v);
                var d = Math.Floor(v);
                var m = Math.Floor((v - d) * 60);
                return [new Rational((uint)d, 1), new Rational((uint)m, 1), new Rational((uint)Math.Round(((v - d) * 60 - m) * 6000), 100)];
            }
            exif.SetValue(ExifTag.GPSLatitudeRef, p.Lat >= 0 ? "N" : "S");
            exif.SetValue(ExifTag.GPSLatitude, Dms(p.Lat));
            exif.SetValue(ExifTag.GPSLongitudeRef, p.Lon >= 0 ? "E" : "W");
            exif.SetValue(ExifTag.GPSLongitude, Dms(p.Lon));
        }
        image.SetProfile(exif);
        return image.ToByteArray(MagickFormat.Jpeg);
    }

    private async Task<(IBrowserContext Context, IPage Page, List<string> Errors, string Slug, string Api)> LibraryAsync()
    {
        var context = await _fixture.Browser!.NewContextAsync(new BrowserNewContextOptions
        {
            IgnoreHTTPSErrors = true,
            BypassCSP = true,
            AcceptDownloads = true,
            ViewportSize = new ViewportSize { Width = 1280, Height = 640 },
        });
        var page = await context.NewPageAsync();
        var errors = new List<string>();
        page.PageError += (_, e) => errors.Add(e);
        var res = await page.APIRequest.PostAsync($"{_fixture.BaseUrl}/api/v1/spaces",
            new() { DataObject = new { name = "Browse " + Guid.NewGuid().ToString("N")[..6] } });
        var slug = (await res.JsonAsync())!.Value.GetProperty("slug").GetString()!;
        var api = $"{_fixture.BaseUrl}/api/v1/spaces/{slug}/photos";
        var colours = new[] { ("navy", "skyblue"), ("darkred", "orange"), ("darkgreen", "khaki"), ("purple", "pink"), ("black", "silver"), ("teal", "white") };
        var lisbon = (38.7139, -9.1334);
        var paris = (48.8530, 2.3499);
        var today = DateTime.Now;
        var shots = new List<(string Name, byte[] Bytes)>();
        for (var i = 0; i < 36; i++)
        {
            var when = new DateTime(2019 + i % 7, 1 + (i * 5) % 12, 1 + (i * 3) % 27, 9 + i % 9, (i * 7) % 60, 0);
            var (from, to) = colours[i % colours.Length];
            shots.Add(($"IMG_{1000 + i}.JPG", Picture(when, from, to, 60 + (i * 97) % 520, i % 6 == 0 ? lisbon : i % 6 == 1 ? paris : null)));
        }
        // On this day, two and three years ago.
        shots.Add(("IMG_2000.JPG", Picture(new DateTime(today.Year - 2, today.Month, today.Day, 12, 0, 0), "gold", "brown", 300)));
        shots.Add(("IMG_2001.JPG", Picture(new DateTime(today.Year - 3, today.Month, today.Day, 15, 0, 0), "steelblue", "white", 200)));
        // A picture and its smaller copy, the same moment: duplicates.
        var twin = new DateTime(2022, 6, 1, 12, 0, 0);
        shots.Add(("IMG_3000.JPG", Picture(twin, "darkorange", "yellow", 420)));
        shots.Add(("IMG_3000_small.JPG", Picture(twin, "darkorange", "yellow", 420, null, 320, 240)));
        foreach (var (name, bytes) in shots)
        {
            var up = await page.APIRequest.PostAsync($"{api}/upload?name={name}",
                new() { DataByte = bytes, Headers = new Dictionary<string, string> { ["Content-Type"] = "image/jpeg" } });
            Assert.True(up.Ok, $"upload {name}: {up.Status} {await up.TextAsync()}");
        }
        return (context, page, errors, slug, api);
    }

    [Fact]
    public async Task Photos_RailAlbumsPlacesSearchOnThisDayDuplicatesSlideshowAndZip_Test()
    {
        var (context, page, errors, slug, api) = await LibraryAsync();
        try
        {
            // An album of the first months, for the overview and its cover.
            var months = (await (await page.APIRequest.GetAsync($"{api}/months")).JsonAsync())!.Value.GetProperty("months");
            var firstMonth = months[0].GetProperty("month").GetString();
            var inFirst = (await (await page.APIRequest.GetAsync($"{api}?month={firstMonth}")).JsonAsync())!.Value.GetProperty("photos");
            var album = (await (await page.APIRequest.PostAsync($"{api}/albums", new() { DataObject = new { name = "Best of" } })).JsonAsync())!.Value.GetProperty("id").GetString();
            await page.APIRequest.PostAsync($"{api}/albums/{album}/items",
                new() { DataObject = new { ids = inFirst.EnumerateArray().Select(p => p.GetProperty("id").GetString()).ToArray() } });

            await page.GotoAsync($"{_fixture.BaseUrl}/#/space/{slug}/photos");
            var view = page.Locator("fb-photos-view");
            await Assertions.Expect(view.Locator(".pv-cell img").First).ToBeVisibleAsync(new() { Timeout = 15000 });

            // The years rail: years where they start; a click goes there.
            var rail = view.Locator("#pv-rail");
            await Assertions.Expect(rail).ToBeVisibleAsync();
            var years = await rail.Locator(".pv-rail-year").AllInnerTextsAsync();
            Assert.Contains("2019", years);
            Assert.Contains("2025", years);
            await rail.Locator(".pv-rail-year", new() { HasText = "2019" }).HoverAsync(new() { Force = true });
            var box = await rail.BoundingBoxAsync();
            var y2019 = await rail.Locator(".pv-rail-year", new() { HasText = "2019" }).EvaluateAsync<double>("e => parseFloat(e.style.top)");
            await page.Mouse.ClickAsync(box!.X + box.Width / 2, box.Y + (float)y2019);
            await Assertions.Expect(rail.Locator(".pv-rail-bubble")).ToContainTextAsync("2019");
            await page.WaitForFunctionAsync("() => [...document.querySelectorAll('fb-photos-view .pv-month')].some(m => m.textContent.includes('2019') && m.getBoundingClientRect().top < 400)");
            await page.ScreenshotAsync(new() { Path = Shot("rail") });

            // Albums: the overview's cards with their covers.
            await view.Locator("#pv-albums-link").ClickAsync();
            var card = view.Locator(".pv-card[data-album]", new() { HasText = "Best of" });
            await Assertions.Expect(card.Locator("img")).ToBeVisibleAsync();
            await Assertions.Expect(view.Locator(".pv-row[data-album] img.pv-cover")).ToHaveCountAsync(1);
            await page.ScreenshotAsync(new() { Path = Shot("albums") });
            await card.ClickAsync();
            await Assertions.Expect(view.Locator("#pv-title")).ToHaveTextAsync("Best of");

            // Places, once the service has named them: Lisbon and Paris.
            var deadline = DateTime.UtcNow.AddSeconds(90);
            while ((await (await page.APIRequest.GetAsync($"{api}/places")).JsonAsync())!.Value.GetProperty("places").GetArrayLength() < 2)
            {
                Assert.True(DateTime.UtcNow < deadline, "the places were never named");
                await page.WaitForTimeoutAsync(1000);
            }
            await view.Locator(".pv-sections [data-view='places']").ClickAsync();
            var lisbonCard = view.Locator(".pv-card[data-place]", new() { HasText = "Lisbon" });
            await Assertions.Expect(lisbonCard).ToContainTextAsync("Portugal");
            await page.ScreenshotAsync(new() { Path = Shot("places") });
            await lisbonCard.ClickAsync();
            await Assertions.Expect(view.Locator("#pv-title")).ToHaveTextAsync("Lisbon, Portugal");
            await Assertions.Expect(view.Locator("#pv-sub")).ToContainTextAsync("6 items");
            // The viewer says the place by name.
            await view.Locator(".pv-cell[data-id]").First.ClickAsync();
            var viewer = page.Locator("sac-window.fb-photo-viewer");
            await Assertions.Expect(viewer.Locator("#pvw-info")).ToContainTextAsync("Lisbon, Portugal", new() { Timeout = 10000 });
            await page.ScreenshotAsync(new() { Path = Shot("viewer") });
            await page.Keyboard.PressAsync("Escape");
            await Assertions.Expect(viewer).ToHaveCountAsync(0);

            // The search: a place, a camera with a year, nothing.
            var search = view.Locator("#pv-search");
            await search.FillAsync("paris");
            await Assertions.Expect(view.Locator("#pv-title")).ToHaveTextAsync("“paris”");
            await Assertions.Expect(view.Locator("#pv-sub")).ToContainTextAsync("6 items");
            await search.FillAsync("canon 2021");
            await Assertions.Expect(view.Locator("#pv-title")).ToHaveTextAsync("“canon 2021”");
            await search.FillAsync("nowhere-at-all");
            await Assertions.Expect(view.Locator("#pv-empty")).ToContainTextAsync("Nothing found");
            await search.FillAsync("");
            await Assertions.Expect(view.Locator("#pv-title")).ToHaveTextAsync("Library");

            // On this day: two years, each saying how long ago.
            await view.Locator(".pv-sections [data-view='onthisday']").ClickAsync();
            await Assertions.Expect(view.Locator("#pv-title")).ToHaveTextAsync("On this day");
            await Assertions.Expect(view.Locator(".pv-month")).ToHaveCountAsync(2);
            await Assertions.Expect(view.Locator(".pv-month").First).ToContainTextAsync("2 years ago");

            // Duplicates: the picture and its smaller copy; keep the larger.
            await view.Locator(".pv-sections [data-view='duplicates']").ClickAsync();
            var group = view.Locator(".pv-dupe");
            await Assertions.Expect(group).ToHaveCountAsync(1);
            await Assertions.Expect(group.Locator(".pv-twin")).ToHaveCountAsync(2);
            await Assertions.Expect(group.Locator(".pv-twin.keep")).ToContainTextAsync("640 × 480");
            await page.ScreenshotAsync(new() { Path = Shot("duplicates") });
            await group.Locator("[data-act='keep']").ClickAsync();
            await Assertions.Expect(page.Locator("#sac-toast-stack .toast", new() { HasText = "1 photo moved to the trash." })).ToBeVisibleAsync();
            await Assertions.Expect(group).ToHaveCountAsync(0);

            // Two marked photos as one ZIP, then a slideshow of them.
            await view.Locator(".pv-sections [data-view='library']").ClickAsync();
            var cells = view.Locator(".pv-cell[data-id]");
            await cells.Nth(0).ClickAsync(new() { Modifiers = [KeyboardModifier.Control] });
            await cells.Nth(1).ClickAsync(new() { Modifiers = [KeyboardModifier.Control] });
            await Assertions.Expect(view.Locator("#pv-marked-count")).ToHaveTextAsync("2 selected");
            var download = await page.RunAndWaitForDownloadAsync(() => view.Locator("#pv-mark-download").ClickAsync());
            Assert.EndsWith(".zip", download.SuggestedFilename);
            var zipPath = Path.Combine(Path.GetTempPath(), "photos-" + Guid.NewGuid().ToString("N") + ".zip");
            await download.SaveAsAsync(zipPath);
            using (var zip = System.IO.Compression.ZipFile.OpenRead(zipPath)) Assert.Equal(2, zip.Entries.Count);
            File.Delete(zipPath);

            await view.Locator("#pv-mark-show").ClickAsync();
            var show = page.Locator(".pv-show");
            await Assertions.Expect(show.Locator("img.on")).ToHaveCountAsync(1, new() { Timeout = 10000 });
            await Assertions.Expect(show.Locator(".pv-show-caption")).Not.ToBeEmptyAsync();
            await page.Keyboard.PressAsync("Escape");
            await Assertions.Expect(show).ToHaveCountAsync(0);
            Assert.Empty(errors);
        }
        finally
        {
            await page.APIRequest.DeleteAsync($"{_fixture.BaseUrl}/api/v1/spaces/{slug}?archive=false");
            await context.CloseAsync();
        }
    }
}
