using System.Globalization;
using System.Text.RegularExpressions;
using Fishbowl.Core;
using Fishbowl.Core.Auth;
using Fishbowl.Core.Files;
using Fishbowl.Core.Mcp;
using Fishbowl.Core.Models;
using Fishbowl.Core.Repositories;
using Fishbowl.Data;
using Fishbowl.Data.Photos;
using Fishbowl.Media;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace Fishbowl.Api.Endpoints;

// The Photos app (spec 2026-10-30-photos-design), both workspaces
// (/api/v1/photos/… and /api/v1/spaces/<slug>/photos/…). Cookie only for
// now: what an agent may do with a family's photos is a later decision.
//   GET    …/months?favorites=&album=&place=&q=&around=&days=&before=   the timeline's sections, newest first
//   GET    …?month=YYYY-MM&…the same…       one month's photos, newest first
//          q: every word a year, a month (en/de), a place or country, a camera, a file name or a title;
//          around=MM-DD (± days 0–15) and before=<year>: that day in earlier years
//   GET    …/places                          the towns there are photos of (GeoNames, shipped), with counts and covers
//   POST   …/zip { ids } → { url }            a ten-minute link: GET …/zip/{token} streams the originals as one ZIP
//   GET    …/duplicates                      groups of the same picture; POST …/duplicates/resolve { keep, remove },
//          POST …/duplicates/ignore { ids }   writers
//   GET    …/{id}                            a photo with its parts and albums
//   GET    …/{id}/preview/{s|l}?v=           its preview (WebP); 404 preview_not_ready
//   PUT    …/favorite   { ids, favorite }    writers
//   POST   …/trash      { ids }              writers: the files go to the Files trash
//   POST   …/upload?name=                    writers: the file as the body
//   GET    …/albums, POST …/albums { name }, PATCH|DELETE …/albums/{id},
//   POST   …/albums/{id}/items { ids }, POST …/albums/{id}/items/remove { ids }
//   PUT    …/albums/{id}/cover { photoId }  one of its photos, null = its newest
//   GET    …/status                          what the server can preview, how far it is
public static class PhotosApi
{
    private static readonly Regex MonthPattern = new(@"^\d{4}-(0[1-9]|1[0-2])$", RegexOptions.CultureInvariant);

    public static IEndpointRouteBuilder MapPhotosApi(this IEndpointRouteBuilder routes)
    {
        Map(routes.MapGroup("/api/v1/photos").RequireAuthorization(), space: false);
        Map(routes.MapGroup("/api/v1/spaces/{slug}/photos").RequireAuthorization(), space: true);
        return routes;
    }

    private sealed record Target(ContextRef Ctx, string UserId);

    private static async Task<(Target? T, IResult? Error)> ResolveAsync(HttpContext http, bool space, bool write, CancellationToken ct)
    {
        var user = http.User;
        var userId = user.FindFirst(McpContextClaims.UserId)?.Value;
        if (string.IsNullOrEmpty(userId)) return (null, Results.Unauthorized());
        if (user.Identity?.AuthenticationType == McpContextClaims.BearerScheme) return (null, Results.Forbid());
        if (!space) return (new Target(ContextRef.User(userId), userId), null);
        var spaces = http.RequestServices.GetRequiredService<ISpaceRepository>();
        var resolved = await SpacesApi.ResolveSpaceAsync((string)http.Request.RouteValues["slug"]!, user, spaces, ct);
        if (resolved.Error is not null) return (null, resolved.Error);
        if (write && !resolved.Role!.Value.CanWrite()) return (null, Results.Forbid());
        return (new Target(ContextRef.Space(resolved.Space!.Id), userId), null);
    }

    private static async Task<IResult> Run(HttpContext http, bool space, bool write, Func<Target, PhotoRepository, CancellationToken, Task<IResult>> op)
    {
        var ct = http.RequestAborted;
        var (t, err) = await ResolveAsync(http, space, write, ct);
        if (err is not null) return err;
        try { return await op(t!, http.RequestServices.GetRequiredService<PhotoRepository>(), ct); }
        catch (PhotoException ex) { return ApiErrors.Json(ex.Status, ex.Code, ex.Message); }
        catch (FileStoreException ex) { return FilesApi.Fail(ex); }
    }

    // What the grid needs of a photo, and no path: the detail has those.
    private static object Item(Photo p) => new
    {
        p.Id,
        p.Kind,
        p.TakenAt,
        offset = p.TakenOffset,
        p.Width,
        p.Height,
        p.Duration,
        p.Favorite,
        preview = p.Thumb,
        // Changes when the preview does, so the browser may keep it for good.
        version = p.UpdatedAt.Ticks.ToString(CultureInfo.InvariantCulture),
    };

    private static readonly Regex DayPattern = new(@"^(0[1-9]|1[0-2])-(0[1-9]|[12]\d|3[01])$", RegexOptions.CultureInvariant);

    // The list's narrowing from the query string: favourites, an album, a
    // place, a search (q), a day of the year in earlier years (around=MM-DD,
    // days=0–15, before=<year>).
    private static PhotoFilter FilterOf(HttpRequest r)
    {
        string? S(string k) => r.Query.TryGetValue(k, out var v) && !string.IsNullOrWhiteSpace(v) ? v.ToString().Trim() : null;
        int? I(string k) => int.TryParse(S(k), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;
        var around = S("around");
        var q = S("q");
        return new PhotoFilter(
            Favorites: S("favorites") == "true",
            AlbumId: S("album"),
            Place: S("place"),
            Query: q is { Length: > 200 } ? q[..200] : q,
            Around: around is not null && DayPattern.IsMatch(around) ? around : null,
            Days: Math.Clamp(I("days") ?? 0, 0, 15),
            BeforeYear: I("before"));
    }

    // A town as the client shows it: its name in the UI's language (German
    // where it differs) and the country's ISO code, which the browser names.
    private static object? PlaceJson(Place? p) => p is null ? null : new { p.Id, p.Name, nameDe = p.NameDe, p.Country };

    public sealed record IdsBody(string[]? Ids);
    public sealed record FavoriteBody(string[]? Ids, bool Favorite);
    public sealed record AlbumBody(string? Name);
    public sealed record CoverBody(string? PhotoId);
    public sealed record ResolveBody(string? Keep, string[]? Remove);

    // What a ZIP link stands for: whose, which workspace, which photos — for
    // a few minutes, in memory.
    private sealed record ZipTicket(string UserId, ContextRef Ctx, string[] Ids);
    private static readonly TimeSpan ZipTicketLife = TimeSpan.FromMinutes(10);

    private static string[] Ids(string[]? ids) => (ids ?? []).Where(i => !string.IsNullOrWhiteSpace(i)).ToArray();

    private static void Map(RouteGroupBuilder g, bool space)
    {
        var tag = space ? "Space" : "";

        g.MapGet("/months", (HttpContext http, CancellationToken _) => Run(http, space, write: false, async (t, photos, ct) =>
            Results.Ok(new { months = await photos.MonthsAsync(t.Ctx, FilterOf(http.Request), ct) })))
            .WithName($"List{tag}PhotoMonths").WithSummary("The timeline's months with how many photos each, newest first.");

        g.MapGet("", (string? month, HttpContext http) => Run(http, space, write: false, async (t, photos, ct) =>
        {
            if (month is null || !MonthPattern.IsMatch(month))
                return ApiErrors.BadRequest("month_invalid", "month is YYYY-MM.");
            var list = await photos.MonthAsync(t.Ctx, FilterOf(http.Request), month, ct);
            return Results.Ok(new { month, photos = list.Select(Item) });
        })).WithName($"List{tag}Photos").WithSummary("One month's photos, newest first.");

        g.MapGet("/{id}", (string id, HttpContext http) => Run(http, space, write: false, async (t, photos, ct) =>
        {
            var d = await photos.GetAsync(t.Ctx, id, ct) ?? throw PhotoException.NotFound();
            var p = d.Photo;
            return Results.Ok(new
            {
                p.Id,
                p.Kind,
                p.Path,
                p.TakenAt,
                offset = p.TakenOffset,
                p.Month,
                p.Width,
                p.Height,
                p.Duration,
                p.Latitude,
                p.Longitude,
                place = PlaceJson(photos.PlaceOf(p.Place)),
                p.Camera,
                p.Favorite,
                p.Title,
                p.Description,
                p.Keywords,
                preview = p.Thumb,
                version = p.UpdatedAt.Ticks.ToString(CultureInfo.InvariantCulture),
                parts = d.Parts.Select(x => new { x.Role, x.Path, x.Size, kind = MediaTypes.KindOf(x.Path).ToString().ToLowerInvariant() }),
                albums = d.AlbumIds,
            });
        })).WithName($"Get{tag}Photo").WithSummary("A photo with its parts (files) and the albums it is in.");

        g.MapGet("/{id}/preview/{size}", (string id, string size, string? v, HttpContext http) => Run(http, space, write: false, (t, photos, ct) =>
        {
            if (size is not ("s" or "l")) return Task.FromResult(ApiErrors.NotFound("not_found", "A preview is s or l."));
            if (!Ulid.TryParse(id, out _)) return Task.FromResult(ApiErrors.NotFound("not_found", "There is no such photo."));
            var db = http.RequestServices.GetRequiredService<DatabaseFactory>();
            var file = PhotoPreviews.PathOf(db, t.Ctx, id, size == "s" ? PhotoPreviews.Size.Small : PhotoPreviews.Size.Large);
            if (!File.Exists(file)) return Task.FromResult(ApiErrors.NotFound("preview_not_ready", "This photo's preview isn't made yet."));
            http.Response.Headers.CacheControl = v is null ? "private, no-cache" : "private, max-age=31536000, immutable";
            http.Response.Headers["X-Content-Type-Options"] = "nosniff";
            return Task.FromResult(Results.File(file, "image/webp"));
        })).WithName($"Get{tag}PhotoPreview").WithSummary("A photo's preview as WebP: s for the grid, l for the viewer.");

        g.MapPut("/favorite", (FavoriteBody body, HttpContext http) => Run(http, space, write: true, async (t, photos, ct) =>
            Results.Ok(new { changed = await photos.SetFavoriteAsync(t.Ctx, Ids(body.Ids), body.Favorite, ct) })))
            .WithName($"Favorite{tag}Photos").WithSummary("Marks photos as favourites, or not.");

        g.MapPost("/trash", (IdsBody body, HttpContext http) => Run(http, space, write: true, async (t, photos, ct) =>
            Results.Ok(new { trashed = await photos.TrashAsync(t.Ctx, Ids(body.Ids), t.UserId, ct) })))
            .WithName($"Trash{tag}Photos").WithSummary("Sends photos' files to the Files trash; restored there, a photo comes back with its albums.");

        g.MapPost("/upload", (string? name, HttpContext http) => Run(http, space, write: true, async (t, photos, ct) =>
        {
            if (string.IsNullOrWhiteSpace(name)) return ApiErrors.BadRequest("name_required", "name is the file's name.");
            var photo = await photos.UploadAsync(t.Ctx, name, http.Request.Body, http.Request.ContentLength, t.UserId, ct);
            if (photo is null) return Results.Accepted();
            // Its previews now, so it shows in the grid at once.
            await http.RequestServices.GetRequiredService<PhotoPreviews>().MakeNowAsync(t.Ctx, photo.Id, ct);
            var fresh = (await photos.GetAsync(t.Ctx, photo.Id, ct))?.Photo ?? photo;
            return Results.Ok(Item(fresh));
        })).DisableAntiforgery().WithName($"Upload{tag}Photo")
            .WithSummary("Adds a photo or video (the body) to Photos/<year>/<month>/ by the date it was taken.");

        // A second parameter: a lambda of HttpContext alone binds as a RequestDelegate,
        // and its IResult would never be written.
        g.MapGet("/albums", (HttpContext http, CancellationToken _) => Run(http, space, write: false, async (t, photos, ct) =>
            Results.Ok(new { albums = await photos.AlbumsAsync(t.Ctx, ct) })))
            .WithName($"List{tag}PhotoAlbums").WithSummary("The albums with their size and cover.");

        g.MapPost("/albums", (AlbumBody body, HttpContext http) => Run(http, space, write: true, async (t, photos, ct) =>
            Results.Ok(await photos.CreateAlbumAsync(t.Ctx, body.Name, t.UserId, ct))))
            .WithName($"Create{tag}PhotoAlbum").WithSummary("Makes an album.");

        g.MapPatch("/albums/{id}", (string id, AlbumBody body, HttpContext http) => Run(http, space, write: true, async (t, photos, ct) =>
        {
            await photos.RenameAlbumAsync(t.Ctx, id, body.Name, ct);
            return Results.NoContent();
        })).WithName($"Rename{tag}PhotoAlbum").WithSummary("Renames an album.");

        g.MapDelete("/albums/{id}", (string id, HttpContext http) => Run(http, space, write: true, async (t, photos, ct) =>
        {
            await photos.DeleteAlbumAsync(t.Ctx, id, ct);
            return Results.NoContent();
        })).WithName($"Delete{tag}PhotoAlbum").WithSummary("Deletes an album; its photos stay in the library.");

        g.MapPut("/albums/{id}/cover", (string id, CoverBody body, HttpContext http) => Run(http, space, write: true, async (t, photos, ct) =>
        {
            await photos.SetCoverAsync(t.Ctx, id, string.IsNullOrWhiteSpace(body.PhotoId) ? null : body.PhotoId, ct);
            return Results.NoContent();
        })).WithName($"Set{tag}PhotoAlbumCover").WithSummary("Makes one of an album's photos its cover (null: its newest).");

        g.MapPost("/albums/{id}/items", (string id, IdsBody body, HttpContext http) => Run(http, space, write: true, async (t, photos, ct) =>
            Results.Ok(new { added = await photos.AddToAlbumAsync(t.Ctx, id, Ids(body.Ids), ct) })))
            .WithName($"Add{tag}PhotosToAlbum").WithSummary("Puts photos into an album.");

        g.MapPost("/albums/{id}/items/remove", (string id, IdsBody body, HttpContext http) => Run(http, space, write: true, async (t, photos, ct) =>
            Results.Ok(new { removed = await photos.RemoveFromAlbumAsync(t.Ctx, id, Ids(body.Ids), ct) })))
            .WithName($"Remove{tag}PhotosFromAlbum").WithSummary("Takes photos out of an album (they stay in the library).");

        // Several photos as one ZIP: POST the ids, then the link it answers
        // downloads like any file (streamed, never built in memory). The
        // originals, each under its own name ("name (2).jpg" for a second).
        g.MapPost("/zip", (IdsBody body, HttpContext http) => Run(http, space, write: false, (t, photos, ct) =>
        {
            var ids = Ids(body.Ids).Distinct().Take(PhotoRepository.MaxIdsPerCall).ToArray();
            if (ids.Length == 0) return Task.FromResult(ApiErrors.BadRequest("ids_required", "Name the photos."));
            var token = Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
            http.RequestServices.GetRequiredService<IMemoryCache>().Set("photos-zip:" + token, new ZipTicket(t.UserId, t.Ctx, ids), ZipTicketLife);
            return Task.FromResult(Results.Ok(new { url = $"{http.Request.PathBase}{http.Request.Path}/{token}", count = ids.Length }));
        })).WithName($"Zip{tag}Photos").WithSummary("A link (for ten minutes) that downloads these photos' originals as one ZIP.");

        g.MapGet("/zip/{token}", (string token, HttpContext http) => Run(http, space, write: false, async (t, photos, ct) =>
        {
            var cache = http.RequestServices.GetRequiredService<IMemoryCache>();
            if (!cache.TryGetValue("photos-zip:" + token, out ZipTicket? ticket) || ticket is null
                || ticket.UserId != t.UserId || ticket.Ctx != t.Ctx)
                return ApiErrors.NotFound("zip_expired", "This download link has expired — choose the photos again.");
            var files = http.RequestServices.GetRequiredService<IFileService>();
            var entries = new List<(string Path, string Name)>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var id in ticket.Ids)
            {
                var d = await photos.GetAsync(t.Ctx, id, ct);
                var original = d?.Parts.FirstOrDefault(p => p.Role == PhotoRoles.Original) ?? d?.Parts.FirstOrDefault();
                if (original is null) continue;
                var name = original.Path[(original.Path.LastIndexOf('/') + 1)..];
                var stem = Path.GetFileNameWithoutExtension(name);
                var ext = Path.GetExtension(name);
                for (var n = 2; !names.Add(name); n++) name = $"{stem} ({n}){ext}";
                entries.Add((original.Path, name));
            }
            if (http.Features.Get<IHttpBodyControlFeature>() is { } body) body.AllowSynchronousIO = true;
            http.Response.Headers.CacheControl = "no-store";
            return Results.Stream(async stream =>
            {
                using var zip = new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true);
                foreach (var (path, name) in entries)
                {
                    FileReadHandle handle;
                    try { handle = await files.OpenReadAsync(t.Ctx, path, ct); }
                    catch (FileStoreException) { continue; }   // gone meanwhile
                    await using (handle.Stream)
                    {
                        var entry = zip.CreateEntry(name, Fishbowl.Data.Files.ZipExport.LevelFor(name));
                        if (handle.Entry.Mtime is { } mtime) entry.LastWriteTime = mtime < new DateTime(1980, 1, 2) ? new DateTime(1980, 1, 2) : mtime;
                        await using var target = entry.Open();
                        await handle.Stream.CopyToAsync(target, ct);
                    }
                }
            }, "application/zip", $"Photos-{DateTime.UtcNow:yyyyMMdd-HHmm}.zip");
        })).WithName($"Download{tag}PhotosZip").WithSummary("The ZIP a /zip link stands for.");

        g.MapGet("/duplicates", (HttpContext http, CancellationToken _) => Run(http, space, write: false, async (t, photos, ct) =>
            Results.Ok(new
            {
                groups = (await photos.DuplicatesAsync(t.Ctx, ct)).Select(d => new
                {
                    d.Exact,
                    d.Keep,
                    photos = d.Photos.Select(p => new
                    {
                        p.Id,
                        p.Kind,
                        p.Path,
                        p.TakenAt,
                        offset = p.TakenOffset,
                        p.Width,
                        p.Height,
                        p.Size,
                        p.Favorite,
                        p.Albums,
                        preview = p.Preview,
                        p.Version,
                    }),
                }),
            })))
            .WithName($"List{tag}PhotoDuplicates").WithSummary("Groups of photos that are the same picture (the same bytes, or nearly the same), newest first.");

        g.MapPost("/duplicates/resolve", (ResolveBody body, HttpContext http) => Run(http, space, write: true, async (t, photos, ct) =>
        {
            if (string.IsNullOrWhiteSpace(body.Keep)) return ApiErrors.BadRequest("keep_required", "Name the photo to keep.");
            return Results.Ok(new { trashed = await photos.ResolveDuplicatesAsync(t.Ctx, body.Keep, Ids(body.Remove), t.UserId, ct) });
        })).WithName($"Resolve{tag}PhotoDuplicates").WithSummary("Keeps one photo of a group: the others' favourite and albums move to it, their files go to the trash.");

        g.MapPost("/duplicates/ignore", (IdsBody body, HttpContext http) => Run(http, space, write: true, async (t, photos, ct) =>
        {
            await photos.IgnoreDuplicatesAsync(t.Ctx, Ids(body.Ids), ct);
            return Results.NoContent();
        })).WithName($"Ignore{tag}PhotoDuplicates").WithSummary("These photos aren't duplicates of each other.");

        g.MapGet("/places", (HttpContext http, CancellationToken _) => Run(http, space, write: false, async (t, photos, ct) =>
            Results.Ok(new { places = await photos.PlacesAsync(t.Ctx, ct) })))
            .WithName($"List{tag}PhotoPlaces").WithSummary("The places there are photos of, by name, the most first, each with a cover.");

        g.MapGet("/status", (HttpContext http, CancellationToken _) => Run(http, space, write: false, (t, photos, ct) =>
        {
            var thumbs = http.RequestServices.GetRequiredService<Thumbnailer>();
            var db = http.RequestServices.GetRequiredService<DatabaseFactory>();
            using var conn = db.CreateContextConnection(t.Ctx);
            var counts = Dapper.SqlMapper.QuerySingle<(long Todo, long Failed)>(conn, @"
                SELECT coalesce(sum(thumb = 0), 0), coalesce(sum(thumb = 2), 0) FROM photos WHERE gone_at IS NULL");
            return Task.FromResult(Results.Ok(new
            {
                images = thumbs.CanMakeImages,
                videos = thumbs.CanMakeVideos,
                previewsToMake = counts.Todo,
                previewsFailed = counts.Failed,
                folder = PhotoLibrary.Folder,
            }));
        })).WithName($"Get{tag}PhotoStatus").WithSummary("What this server can preview and how many previews are still to make.");
    }
}
