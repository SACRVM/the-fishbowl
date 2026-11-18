using System.Globalization;
using Dapper;
using Fishbowl.Core;
using Fishbowl.Core.Files;
using Fishbowl.Media;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fishbowl.Data.Photos;

/// <summary>
/// Makes the photos' previews in the background (spec decision 5), the
/// newest first, so the timeline fills from the top. They live in the
/// workspace's cache folder (<see cref="DatabaseFactory.ResolveCacheFolder"/>),
/// keyed by the photo's id: a move keeps them, a replaced file makes them
/// again (the indexer sets thumb back to 0).
/// </summary>
public sealed class PhotoPreviews
{
    private readonly DatabaseFactory _db;
    private readonly IFileService _files;
    private readonly Thumbnailer _thumbs;
    private readonly ILogger<PhotoPreviews> _logger;

    public PhotoPreviews(DatabaseFactory db, IFileService files, Thumbnailer thumbs, ILogger<PhotoPreviews>? logger = null)
    {
        _db = db;
        _files = files;
        _thumbs = thumbs;
        _logger = logger ?? NullLogger<PhotoPreviews>.Instance;
    }

    public enum Size { Small, Large }

    public static string PathOf(DatabaseFactory db, ContextRef ctx, string photoId, Size size)
    {
        var bucket = photoId.Length >= 2 ? photoId[^2..] : "00";
        return Path.Combine(db.ResolveCacheFolder(ctx), "photos", bucket, $"{photoId}-{(size == Size.Small ? "s" : "l")}.webp");
    }

    /// <summary>Removes a photo's previews (it went for good).</summary>
    public static void Forget(DatabaseFactory db, ContextRef ctx, string photoId)
    {
        foreach (var size in new[] { Size.Small, Size.Large })
        {
            try { File.Delete(PathOf(db, ctx, photoId, size)); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private sealed class Todo
    {
        public string Id { get; set; } = "";
        public string Path { get; set; } = "";
    }

    /// <summary>Makes up to <paramref name="max"/> photos' previews; how many it tried.</summary>
    public async Task<int> RunAsync(ContextRef ctx, int max, CancellationToken ct = default)
    {
        if (!_thumbs.CanMakeImages) return 0;
        List<Todo> todo;
        using (var db = _db.CreateContextConnection(ctx))
            todo = db.Query<Todo>(@"
                SELECT id, path FROM photos
                WHERE thumb = 0 AND gone_at IS NULL AND (kind <> 'video' OR @videos)
                ORDER BY taken_at DESC LIMIT @max", new { videos = _thumbs.CanMakeVideos, max }).ToList();

        foreach (var t in todo)
        {
            ct.ThrowIfCancellationRequested();
            await MakeAsync(ctx, t.Id, t.Path, ct);
        }
        return todo.Count;
    }

    /// <summary>One photo's previews now (an upload shows at once).</summary>
    public async Task MakeNowAsync(ContextRef ctx, string id, CancellationToken ct = default)
    {
        if (!_thumbs.CanMakeImages) return;
        Todo? t;
        using (var db = _db.CreateContextConnection(ctx))
            t = db.QuerySingleOrDefault<Todo>("SELECT id, path FROM photos WHERE id = @id AND thumb = 0 AND gone_at IS NULL", new { id });
        if (t is not null && _thumbs.CanMake(MediaTypes.KindOf(t.Path))) await MakeAsync(ctx, t.Id, t.Path, ct);
    }

    private async Task MakeAsync(ContextRef ctx, string id, string path, CancellationToken ct)
    {
        string local;
        try { local = await _files.LocalPathAsync(ctx, path, ct); }
        catch (FileStoreException)
        {
            // The file isn't there (the indexer hasn't seen it go yet).
            return;
        }
        var state = PhotoThumbStates.Made;
        Thumbnails? made = null;
        try
        {
            made = await _thumbs.MakeAsync(local, MediaTypes.KindOf(path),
                PathOf(_db, ctx, id, Size.Small), PathOf(_db, ctx, id, Size.Large), ct);
        }
        catch (ThumbnailException ex)
        {
            state = PhotoThumbStates.Failed;
            _logger.LogInformation("No preview for photo {PhotoId}: {Reason}", id, ex.Message);
        }
        // The fingerprint for near-duplicates, from the small preview.
        var phash = made is null ? null : PerceptualHash.Of(PathOf(_db, ctx, id, Size.Small));
        using var db = _db.CreateContextConnection(ctx);
        // The size as shown counts for the grid's layout; a video keeps the
        // size its file says.
        db.Execute(@"UPDATE photos SET thumb = @state,
                         width = CASE WHEN @w IS NOT NULL AND kind <> 'video' THEN @w ELSE coalesce(width, @w) END,
                         height = CASE WHEN @h IS NOT NULL AND kind <> 'video' THEN @h ELSE coalesce(height, @h) END,
                         phash = @phash,
                         updated_at = @now
                     WHERE id = @id AND path = @path",
            new { state, w = made?.Width, h = made?.Height, phash, id, path, now = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture) });
    }

    /// <summary>
    /// Fingerprints for photos whose previews were made before there were
    /// any (user schema v33): read from their small preview, `max` a pass.
    /// </summary>
    public async Task<int> FillHashesAsync(ContextRef ctx, int max, CancellationToken ct = default)
    {
        List<string> ids;
        using (var db = _db.CreateContextConnection(ctx))
            ids = (await db.QueryAsync<string>(new CommandDefinition(
                "SELECT id FROM photos WHERE phash IS NULL AND thumb = 1 AND gone_at IS NULL AND kind <> 'video' ORDER BY taken_at DESC LIMIT @max",
                new { max }, cancellationToken: ct))).ToList();
        if (ids.Count == 0) return 0;
        var hashes = new List<(string Id, long Hash)>();
        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            // 0 for a preview that can't be read: not asked again, never a twin.
            hashes.Add((id, PerceptualHash.Of(PathOf(_db, ctx, id, Size.Small)) ?? 0));
        }
        using (var db = _db.CreateContextConnection(ctx))
        {
            using var tx = db.BeginTransaction();
            foreach (var (id, hash) in hashes)
                db.Execute("UPDATE photos SET phash = @hash WHERE id = @id", new { id, hash }, tx);
            tx.Commit();
        }
        return hashes.Count;
    }
}
