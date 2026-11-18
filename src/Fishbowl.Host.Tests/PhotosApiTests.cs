using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Dapper;
using Fishbowl.Core.Files;
using Fishbowl.Core.Models;
using Fishbowl.Data;
using Fishbowl.Data.Repositories;
using ImageMagick;
using ImageMagick.Drawing;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Fishbowl.Host.Tests;

// The Photos API (spec 2026-10-30-photos-design), both workspaces: upload,
// the timeline, a photo, its preview, favourites, albums, the trash — a
// Reader reads, a key gets nothing (cookie only).
public class PhotosApiTests : IClassFixture<WebApplicationFactory<Program>>, IDisposable
{
    private readonly WebApplicationFactory<Program> _factory;
    private readonly DatabaseFactory _db;
    private readonly string _dataDir;
    private const string Owner = "photos_owner";
    private const string Reader = "photos_reader";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public PhotosApiTests(WebApplicationFactory<Program> factory)
    {
        _dataDir = Path.Combine(Path.GetTempPath(), "fishbowl_photos_api_" + Path.GetRandomFileName());
        _db = new DatabaseFactory(_dataDir);
        using (var sys = _db.CreateSystemConnection())
        {
            var now = DateTime.UtcNow.ToString("o");
            sys.Execute("INSERT OR IGNORE INTO users(id, name, email, created_at) VALUES (@id, @n, @e, @now)",
                new[] { new { id = Owner, n = "O", e = "o@o", now }, new { id = Reader, n = "R", e = "r@r", now } });
        }
        new SystemRepository(_db).SetConfigAsync(FileLimits.MinFreeBytesKey, "0").GetAwaiter().GetResult();
        _factory = factory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureServices(services =>
            {
                var existing = services.SingleOrDefault(d => d.ServiceType == typeof(DatabaseFactory));
                if (existing != null) services.Remove(existing);
                services.AddSingleton(_db);
                services.AddAuthentication(o =>
                {
                    o.DefaultAuthenticateScheme = TestAuthHandler.AuthenticationScheme;
                    o.DefaultChallengeScheme = TestAuthHandler.AuthenticationScheme;
                    o.DefaultScheme = TestAuthHandler.AuthenticationScheme;
                }).AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.AuthenticationScheme, o =>
                {
                    o.ForwardDefaultSelector = ctx =>
                        ctx.Request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.Ordinal) ? "ApiKey" : null;
                });
            });
        });
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dataDir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private HttpClient As(string user)
    {
        var c = _factory.CreateClient();
        c.DefaultRequestHeaders.Add(TestAuthHandler.UserIdHeader, user);
        return c;
    }

    private static byte[] Jpeg(string taken, string color = "SteelBlue")
    {
        using var image = new MagickImage(new MagickColor(color), 300, 200);
        var exif = new ExifProfile();
        exif.SetValue(ExifTag.DateTimeOriginal, taken);
        image.SetProfile(exif);
        return image.ToByteArray(MagickFormat.Jpeg);
    }

    private static async Task<JsonElement> Ok(HttpResponseMessage r)
    {
        var text = await r.Content.ReadAsStringAsync(Ct);
        Assert.True(r.IsSuccessStatusCode, $"{(int)r.StatusCode}: {text}");
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement;
    }

    private static StringContent Body(object o) => new(JsonSerializer.Serialize(o), Encoding.UTF8, "application/json");

    private static Task<HttpResponseMessage> Upload(HttpClient c, string prefix, string name, byte[] bytes)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        return c.PostAsync($"{prefix}/upload?name={Uri.EscapeDataString(name)}", content, Ct);
    }

    private static byte[] Shot(string taken, double? lat = null, double? lon = null, string? make = null, string? model = null)
    {
        using var image = new MagickImage(new MagickColor("SeaGreen"), 120, 80);
        var exif = new ExifProfile();
        exif.SetValue(ExifTag.DateTimeOriginal, taken);
        exif.SetValue(ExifTag.OffsetTimeOriginal, "+01:00");
        if (make is not null) exif.SetValue(ExifTag.Make, make);
        if (model is not null) exif.SetValue(ExifTag.Model, model);
        if (lat is { } la && lon is { } lo)
        {
            static Rational[] Dms(double v)
            {
                v = Math.Abs(v);
                var d = Math.Floor(v);
                var m = Math.Floor((v - d) * 60);
                var sec = ((v - d) * 60 - m) * 60;
                return [new Rational((uint)d, 1), new Rational((uint)m, 1), new Rational((uint)Math.Round(sec * 100), 100)];
            }
            exif.SetValue(ExifTag.GPSLatitudeRef, la >= 0 ? "N" : "S");
            exif.SetValue(ExifTag.GPSLatitude, Dms(la));
            exif.SetValue(ExifTag.GPSLongitudeRef, lo >= 0 ? "E" : "W");
            exif.SetValue(ExifTag.GPSLongitude, Dms(lo));
        }
        image.SetProfile(exif);
        return image.ToByteArray(MagickFormat.Jpeg);
    }

    // Places by name (GeoNames, shipped), the photos of a place, the search
    // (years, months en/de, places and countries en/de, cameras, file names),
    // a day of the year in earlier years, and an album's chosen cover.
    [Fact]
    public async Task Places_Search_OnThisDay_AndAlbumCovers()
    {
        var c = As(Owner);
        const string P = "/api/v1/photos";
        string Id(JsonElement e) => e.GetProperty("id").GetString()!;
        var lisbon = Id(await Ok(await Upload(c, P, "IMG_0001.jpg", Shot("2024:07:01 18:30:00", 38.7139, -9.1334, "Apple", "iPhone 15"))));
        var paris = Id(await Ok(await Upload(c, P, "IMG_0002.jpg", Shot("2023:11:18 10:00:00", 48.8530, 2.3499, "Canon", "EOS R6"))));
        var hamburg = Id(await Ok(await Upload(c, P, "IMG_0003.jpg", Shot("2022:11:19 09:00:00", 53.5507, 9.9930))));
        var xmas = Id(await Ok(await Upload(c, P, "Weihnachten.jpg", Shot("2024:12:24 19:00:00"))));

        using (var scope = _factory.Services.CreateScope())
            Assert.Equal(3, await scope.ServiceProvider.GetRequiredService<Fishbowl.Data.Photos.PhotoRepository>()
                .FillPlacesAsync(Fishbowl.Core.ContextRef.User(Owner), 100, Ct));

        var places = (await Ok(await c.GetAsync($"{P}/places", Ct))).GetProperty("places").EnumerateArray().ToList();
        Assert.Equal(["Hamburg", "Lisbon", "Paris"], places.Select(p => p.GetProperty("name").GetString()).Order());
        var lis = places.Single(p => p.GetProperty("name").GetString() == "Lisbon");
        Assert.Equal("Lissabon", lis.GetProperty("nameDe").GetString());
        Assert.Equal("PT", lis.GetProperty("country").GetString());
        Assert.Equal(lisbon, lis.GetProperty("coverId").GetString());
        var detail = await Ok(await c.GetAsync($"{P}/{lisbon}", Ct));
        Assert.Equal("Lisbon", detail.GetProperty("place").GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, (await Ok(await c.GetAsync($"{P}/{xmas}", Ct))).GetProperty("place").ValueKind);
        var atLisbon = await Ok(await c.GetAsync($"{P}/months?place={Id(lis)}", Ct));
        Assert.Equal("2024-07", Assert.Single(atLisbon.GetProperty("months").EnumerateArray()).GetProperty("month").GetString());

        async Task<string[]> Found(string query)
        {
            var months = (await Ok(await c.GetAsync($"{P}/months?{query}", Ct))).GetProperty("months").EnumerateArray()
                .Select(m => m.GetProperty("month").GetString()!).ToList();
            var ids = new List<string>();
            foreach (var m in months)
                ids.AddRange((await Ok(await c.GetAsync($"{P}?month={m}&{query}", Ct))).GetProperty("photos").EnumerateArray().Select(Id));
            return ids.Order().ToArray();
        }
        string[] Of(params string[] ids) => ids.Order().ToArray();
        Assert.Equal(Of(lisbon), await Found("q=lissabon"));
        Assert.Equal(Of(lisbon), await Found("q=Lisb"));
        Assert.Equal(Of(lisbon), await Found("q=Portugal"));
        Assert.Equal(Of(hamburg), await Found("q=deutschland"));
        Assert.Equal(Of(paris), await Found("q=Frankreich"));
        Assert.Empty(await Found("q=spanien"));
        Assert.Equal(Of(lisbon, xmas), await Found("q=2024"));
        Assert.Equal(Of(lisbon), await Found("q=juli%202024"));
        Assert.Equal(Of(paris, hamburg), await Found("q=November"));
        Assert.Equal(Of(paris), await Found("q=canon"));
        Assert.Equal(Of(xmas), await Found("q=weihnachten"));
        Assert.Empty(await Found("q=hamburg%202023"));
        Assert.Empty(await Found("q=100%25"));

        // That day in earlier years: 18 November, then a day either side.
        Assert.Equal(Of(paris), await Found("around=11-18&days=0&before=2026"));
        Assert.Equal(Of(paris, hamburg), await Found("around=11-18&days=1&before=2026"));
        Assert.Equal(Of(hamburg), await Found("around=11-18&days=1&before=2023"));

        // An album's cover: its newest, else the one chosen while it is in it.
        var album = Id(await Ok(await c.PostAsync($"{P}/albums", Body(new { name = "Trips" }), Ct)));
        await Ok(await c.PostAsync($"{P}/albums/{album}/items", Body(new { ids = new[] { lisbon, paris } }), Ct));
        JsonElement Album(JsonElement list) => list.GetProperty("albums").EnumerateArray().Single(a => Id(a) == album);
        var a1 = Album(await Ok(await c.GetAsync($"{P}/albums", Ct)));
        Assert.Equal(lisbon, a1.GetProperty("coverId").GetString());
        Assert.False(a1.GetProperty("coverChosen").GetBoolean());
        Assert.False(string.IsNullOrEmpty(a1.GetProperty("coverVersion").GetString()));
        Assert.Equal(HttpStatusCode.NoContent, (await c.PutAsync($"{P}/albums/{album}/cover", Body(new { photoId = paris }), Ct)).StatusCode);
        var a2 = Album(await Ok(await c.GetAsync($"{P}/albums", Ct)));
        Assert.Equal(paris, a2.GetProperty("coverId").GetString());
        Assert.True(a2.GetProperty("coverChosen").GetBoolean());
        var refused = await c.PutAsync($"{P}/albums/{album}/cover", Body(new { photoId = hamburg }), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("not_in_album", await refused.Content.ReadAsStringAsync(Ct));
        // Taken out of the album, the chosen cover lets the newest back.
        await Ok(await c.PostAsync($"{P}/albums/{album}/items/remove", Body(new { ids = new[] { paris } }), Ct));
        Assert.Equal(lisbon, Album(await Ok(await c.GetAsync($"{P}/albums", Ct))).GetProperty("coverId").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await c.PutAsync($"{P}/albums/{album}/cover", Body(new { photoId = (string?)null }), Ct)).StatusCode);
    }

    // A picture with something in it (a flat one has no fingerprint).
    private static byte[] Picture(string taken, string from, string to, int x, int width = 600, int height = 400)
    {
        using var image = new MagickImage($"gradient:{from}-{to}", (uint)width, (uint)height);
        new Drawables().FillColor(MagickColors.White).Circle(x * width / 600.0, height / 2.0, x * width / 600.0 + width / 8.0, height / 2.0).Draw(image);
        new Drawables().FillColor(MagickColors.Black).Rectangle(width * 0.7, height * 0.1, width * 0.9, height * 0.3).Draw(image);
        var exif = new ExifProfile();
        exif.SetValue(ExifTag.DateTimeOriginal, taken);
        image.SetProfile(exif);
        return image.ToByteArray(MagickFormat.Jpeg);
    }

    // Duplicates: the same bytes; the same picture smaller with the same
    // date; another picture never. Keeping one moves the others' favourite
    // and albums to it and sends them to the trash; "not duplicates" is kept.
    [Fact]
    public async Task Duplicates_AreFound_Kept_AndIgnored()
    {
        var c = As(Owner);
        const string P = "/api/v1/photos";
        string Id(JsonElement e) => e.GetProperty("id").GetString()!;
        var first = Picture("2021:05:01 10:00:00", "navy", "skyblue", 150);
        var a1 = Id(await Ok(await Upload(c, P, "a.jpg", first)));
        var a2 = Id(await Ok(await Upload(c, P, "a-copy.jpg", first)));
        var b1 = Id(await Ok(await Upload(c, P, "b.jpg", Picture("2022:06:01 12:00:00", "darkred", "orange", 420))));
        var b2 = Id(await Ok(await Upload(c, P, "b-small.jpg", Picture("2022:06:01 12:00:00", "darkred", "orange", 420, 300, 200))));
        var other = Id(await Ok(await Upload(c, P, "c.jpg", Picture("2022:06:01 12:03:00", "darkgreen", "yellow", 520))));

        async Task<List<JsonElement>> Groups() =>
            (await Ok(await c.GetAsync($"{P}/duplicates", Ct))).GetProperty("groups").EnumerateArray().ToList();
        string[] Members(JsonElement g) => g.GetProperty("photos").EnumerateArray().Select(Id).Order().ToArray();
        var groups = await Groups();
        Assert.Equal(2, groups.Count);
        var exact = groups.Single(g => g.GetProperty("exact").GetBoolean());
        Assert.Equal(new[] { a1, a2 }.Order(), Members(exact));
        var near = groups.Single(g => !g.GetProperty("exact").GetBoolean());
        Assert.Equal(new[] { b1, b2 }.Order(), Members(near));
        Assert.Equal(b1, near.GetProperty("keep").GetString());   // the larger picture
        Assert.DoesNotContain(groups, g => Members(g).Contains(other));

        // Keep the larger: the smaller's favourite and album go with it.
        await Ok(await c.PutAsync($"{P}/favorite", Body(new { ids = new[] { b2 }, favorite = true }), Ct));
        var album = Id(await Ok(await c.PostAsync($"{P}/albums", Body(new { name = "June" }), Ct)));
        await Ok(await c.PostAsync($"{P}/albums/{album}/items", Body(new { ids = new[] { b2 } }), Ct));
        var resolved = await Ok(await c.PostAsync($"{P}/duplicates/resolve", Body(new { keep = b1, remove = new[] { b2 } }), Ct));
        Assert.Equal(1, resolved.GetProperty("trashed").GetInt32());
        var kept = await Ok(await c.GetAsync($"{P}/{b1}", Ct));
        Assert.True(kept.GetProperty("favorite").GetBoolean());
        Assert.Contains(album, kept.GetProperty("albums").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync($"{P}/{b2}", Ct)).StatusCode);

        // Not duplicates: the pair stays apart from now on.
        Assert.Equal(HttpStatusCode.NoContent, (await c.PostAsync($"{P}/duplicates/ignore", Body(new { ids = new[] { a1, a2 } }), Ct)).StatusCode);
        Assert.Empty(await Groups());
    }

    [Fact]
    public async Task Upload_Timeline_Preview_Favourite_Albums_Trash()
    {
        var c = As(Owner);
        const string P = "/api/v1/photos";
        var a = await Ok(await Upload(c, P, "a.jpg", Jpeg("2024:07:01 18:30:05")));
        var b = await Ok(await Upload(c, P, "b.jpg", Jpeg("2023:12:24 20:00:00", "Orange")));
        Assert.True(a.GetProperty("preview").GetBoolean(), "an upload's preview is made at once");
        var aId = a.GetProperty("id").GetString()!;
        var bId = b.GetProperty("id").GetString()!;

        var months = await Ok(await c.GetAsync($"{P}/months", Ct));
        Assert.Equal(["2024-07", "2023-12"], months.GetProperty("months").EnumerateArray().Select(m => m.GetProperty("month").GetString()));
        var july = await Ok(await c.GetAsync($"{P}?month=2024-07", Ct));
        var item = Assert.Single(july.GetProperty("photos").EnumerateArray());
        Assert.Equal(aId, item.GetProperty("id").GetString());
        Assert.False(item.TryGetProperty("path", out _), "the grid's items carry no path");
        Assert.Equal(HttpStatusCode.BadRequest, (await c.GetAsync($"{P}?month=2024-7", Ct)).StatusCode);

        var detail = await Ok(await c.GetAsync($"{P}/{aId}", Ct));
        Assert.Equal("Photos/2024/07/a.jpg", detail.GetProperty("path").GetString());
        Assert.Equal("original", detail.GetProperty("parts")[0].GetProperty("role").GetString());

        var preview = await c.GetAsync($"{P}/{aId}/preview/s?v={item.GetProperty("version").GetString()}", Ct);
        Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
        Assert.Equal("image/webp", preview.Content.Headers.ContentType!.MediaType);
        Assert.Contains("immutable", preview.Headers.CacheControl!.ToString());
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync($"{P}/{aId}/preview/x", Ct)).StatusCode);
        var status = await Ok(await c.GetAsync($"{P}/status", Ct));
        Assert.True(status.GetProperty("images").GetBoolean());
        Assert.Equal(0, status.GetProperty("previewsToMake").GetInt32());

        await Ok(await c.PutAsync($"{P}/favorite", Body(new { ids = new[] { bId }, favorite = true }), Ct));
        var favs = await Ok(await c.GetAsync($"{P}/months?favorites=true", Ct));
        Assert.Equal("2023-12", Assert.Single(favs.GetProperty("months").EnumerateArray()).GetProperty("month").GetString());

        var album = await Ok(await c.PostAsync($"{P}/albums", Body(new { name = "Summer" }), Ct));
        var albumId = album.GetProperty("id").GetString()!;
        Assert.Equal(1, (await Ok(await c.PostAsync($"{P}/albums/{albumId}/items", Body(new { ids = new[] { aId } }), Ct))).GetProperty("added").GetInt32());
        var albums = await Ok(await c.GetAsync($"{P}/albums", Ct));
        var listed = Assert.Single(albums.GetProperty("albums").EnumerateArray());
        Assert.Equal("Summer", listed.GetProperty("name").GetString());
        Assert.Equal(1, listed.GetProperty("count").GetInt32());
        Assert.Equal(aId, listed.GetProperty("coverId").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await c.PatchAsync($"{P}/albums/{albumId}", Body(new { name = "Sommer" }), Ct)).StatusCode);
        var empty = await c.PatchAsync($"{P}/albums/{albumId}", Body(new { name = " " }), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        Assert.Contains("name_required", await empty.Content.ReadAsStringAsync(Ct));
        Assert.Equal(HttpStatusCode.NotFound, (await c.PatchAsync($"{P}/albums/nope", Body(new { name = "x" }), Ct)).StatusCode);

        await Ok(await c.PostAsync($"{P}/trash", Body(new { ids = new[] { aId } }), Ct));
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync($"{P}/{aId}", Ct)).StatusCode);
        var trash = await c.GetStringAsync("/api/v1/files/trash", Ct);
        Assert.Contains("Photos/2024/07/a.jpg", trash);

        var refused = await Upload(c, P, "notes.txt", "hello"u8.ToArray());
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("not_a_photo", await refused.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task InASpace_AReaderLooks_OnlyAWriterChanges()
    {
        var spaces = new SpaceRepository(_db);
        var space = await spaces.CreateAsync(Owner, "Family " + Guid.NewGuid().ToString("N")[..6], Ct);
        await spaces.AddMemberAsync(space.Id, Reader, SpaceRole.Reader, Ct);
        var p = $"/api/v1/spaces/{space.Slug}/photos";
        var photo = await Ok(await Upload(As(Owner), p, "beach.jpg", Jpeg("2024:08:02 11:00:00")));
        var id = photo.GetProperty("id").GetString()!;

        var reader = As(Reader);
        await Ok(await reader.GetAsync($"{p}/months", Ct));
        await Ok(await reader.GetAsync($"{p}/{id}", Ct));
        Assert.Equal(HttpStatusCode.Forbidden, (await Upload(reader, p, "x.jpg", Jpeg("2024:08:02 11:00:00"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.PutAsync($"{p}/favorite", Body(new { ids = new[] { id }, favorite = true }), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.PostAsync($"{p}/trash", Body(new { ids = new[] { id } }), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.PostAsync($"{p}/albums", Body(new { name = "Mine" }), Ct)).StatusCode);

        // The space's files, not the owner's own.
        var list = await As(Owner).GetStringAsync($"/api/v1/spaces/{space.Slug}/files/list?path=Photos/2024/08", Ct);
        Assert.Contains("beach.jpg", list);
        Assert.Empty((await Ok(await As(Owner).GetAsync("/api/v1/photos/months", Ct))).GetProperty("months").EnumerateArray());
    }

    [Fact]
    public async Task AKey_GetsNothing()
    {
        var keys = new ApiKeyRepository(_db);
        var token = (await keys.IssueAsync(Owner, Fishbowl.Core.ContextRef.User(Owner), "photos",
            new[] { "read:files", "write:files" }, Ct)).RawToken;
        var c = _factory.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.Equal(HttpStatusCode.Forbidden, (await c.GetAsync("/api/v1/photos/months", Ct)).StatusCode);
    }
}
