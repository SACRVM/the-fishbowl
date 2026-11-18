using System.Globalization;
using System.Text.Json;
using Dapper;
using Fishbowl.Core;
using Fishbowl.Core.Files;
using Fishbowl.Media;

namespace Fishbowl.Data.Photos;

/// <summary>
/// What the Photos app reads and changes. Photos themselves come and go with
/// their files (<see cref="PhotoIndexer"/>); here are the timeline, the
/// favourites, albums, deleting (the files go to the Files trash) and the
/// upload, which files a photo by the date it says it was taken.
/// </summary>
public sealed class PhotoRepository
{
    public const int MaxAlbumName = 200;
    public const int MaxIdsPerCall = 1000;

    private readonly DatabaseFactory _db;
    private readonly IFileService _files;
    private readonly PhotoIndexer _indexer;
    private readonly PlaceFinder _places;

    public PhotoRepository(DatabaseFactory db, IFileService files, PhotoIndexer indexer, PlaceFinder? places = null)
    {
        _db = db;
        _files = files;
        _indexer = indexer;
        _places = places ?? PlaceFinder.Shared;
    }

    private sealed class PhotoRow
    {
        public string Id { get; set; } = "";
        public string Kind { get; set; } = "";
        public string Path { get; set; } = "";
        public string TakenAt { get; set; } = "";
        public long? TakenOffset { get; set; }
        public string Month { get; set; } = "";
        public long? Width { get; set; }
        public long? Height { get; set; }
        public double? Duration { get; set; }
        public double? Latitude { get; set; }
        public double? Longitude { get; set; }
        public string? Camera { get; set; }
        public long Favorite { get; set; }
        public string? Title { get; set; }
        public string? Description { get; set; }
        public string Keywords { get; set; } = "[]";
        public long Thumb { get; set; }
        public string? CreatedBy { get; set; }
        public string CreatedAt { get; set; } = "";
        public string UpdatedAt { get; set; } = "";
        public string? Place { get; set; }
        public string? Country { get; set; }
    }

    private static DateTime Parse(string s) => DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private static Photo ToPhoto(PhotoRow r) => new(
        r.Id, r.Kind, r.Path, Parse(r.TakenAt), (int?)r.TakenOffset, r.Month, (int?)r.Width, (int?)r.Height, r.Duration,
        r.Latitude, r.Longitude, r.Camera, r.Favorite != 0, r.Title, r.Description,
        JsonSerializer.Deserialize<string[]>(r.Keywords) ?? [], r.Thumb == PhotoThumbStates.Made, r.CreatedBy,
        Parse(r.CreatedAt), Parse(r.UpdatedAt), string.IsNullOrEmpty(r.Place) ? null : r.Place, r.Country);

    // Month names a search knows, English and German, full and short.
    private static readonly Dictionary<string, int> MonthWords = new(StringComparer.Ordinal)
    {
        ["jan"] = 1,
        ["january"] = 1,
        ["januar"] = 1,
        ["janner"] = 1,
        ["feb"] = 2,
        ["february"] = 2,
        ["februar"] = 2,
        ["mar"] = 3,
        ["march"] = 3,
        ["marz"] = 3,
        ["maerz"] = 3,
        ["apr"] = 4,
        ["april"] = 4,
        ["may"] = 5,
        ["mai"] = 5,
        ["jun"] = 6,
        ["june"] = 6,
        ["juni"] = 6,
        ["jul"] = 7,
        ["july"] = 7,
        ["juli"] = 7,
        ["aug"] = 8,
        ["august"] = 8,
        ["sep"] = 9,
        ["sept"] = 9,
        ["september"] = 9,
        ["oct"] = 10,
        ["okt"] = 10,
        ["october"] = 10,
        ["oktober"] = 10,
        ["nov"] = 11,
        ["november"] = 11,
        ["dec"] = 12,
        ["dez"] = 12,
        ["december"] = 12,
        ["dezember"] = 12,
    };

    public const int MaxQueryWords = 8;

    private (string Where, DynamicParameters Args) Filter(PhotoFilter f)
    {
        var where = "p.gone_at IS NULL";
        var args = new DynamicParameters();
        if (f.Favorites) where += " AND p.favorite = 1";
        if (f.AlbumId is not null)
        {
            where += " AND p.id IN (SELECT photo_id FROM photo_album_items WHERE album_id = @album)";
            args.Add("album", f.AlbumId);
        }
        if (f.Place is not null)
        {
            where += " AND p.place = @place";
            args.Add("place", f.Place);
        }
        if (!string.IsNullOrWhiteSpace(f.Query))
        {
            var words = f.Query.Split((char[])[' ', '\t', ',', ';'], StringSplitOptions.RemoveEmptyEntries).Take(MaxQueryWords).ToArray();
            for (var i = 0; i < words.Length; i++)
            {
                var word = words[i];
                var key = PlaceFinder.Fold(word);
                if (key.Length == 4 && int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var year) && year is >= 1900 and <= 2100)
                {
                    where += $" AND p.month LIKE @y{i}";
                    args.Add($"y{i}", $"{year:D4}-%");
                    continue;
                }
                if (MonthWords.TryGetValue(key.TrimEnd('.'), out var month))
                {
                    where += $" AND substr(p.month, 6, 2) = @m{i}";
                    args.Add($"m{i}", month.ToString("D2", CultureInfo.InvariantCulture));
                    continue;
                }
                var like = "%" + word.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
                where += $@" AND (p.place IN @pl{i} OR p.country IN @co{i}
                             OR p.camera LIKE @t{i} ESCAPE '\' OR p.path LIKE @t{i} ESCAPE '\'
                             OR p.title LIKE @t{i} ESCAPE '\' OR p.description LIKE @t{i} ESCAPE '\')";
                args.Add($"pl{i}", _places.Named(word).Select(p => p.Id).ToArray());
                args.Add($"co{i}", _places.CountriesNamed(word).ToArray());
                args.Add($"t{i}", like);
            }
        }
        if (f.Around is { Length: 5 } around)
        {
            // The wall-clock day the camera saw, in the same year as the day asked for.
            const string local = "date(p.taken_at, coalesce(p.taken_offset, 0) || ' minutes')";
            where += $@" AND abs(julianday(strftime('%Y', {local}) || '-' || @around) - julianday({local})) <= @days";
            args.Add("around", around);
            args.Add("days", Math.Clamp(f.Days, 0, 15));
            if (f.BeforeYear is { } before)
            {
                where += $" AND CAST(strftime('%Y', {local}) AS INTEGER) < @before";
                args.Add("before", before);
            }
        }
        return (where, args);
    }

    // ───────────────────────────── reading ─────────────────────────────

    /// <summary>The timeline's sections: every month with photos, newest first.</summary>
    public async Task<IReadOnlyList<PhotoMonth>> MonthsAsync(ContextRef ctx, PhotoFilter filter, CancellationToken ct = default)
    {
        var (where, args) = Filter(filter);
        using var db = _db.CreateContextConnection(ctx);
        var rows = await db.QueryAsync<(string Month, long Count)>(new CommandDefinition(
            $"SELECT p.month, COUNT(*) FROM photos p WHERE {where} GROUP BY p.month ORDER BY p.month DESC", args, cancellationToken: ct));
        return rows.Select(r => new PhotoMonth(r.Month, (int)r.Count)).ToList();
    }

    /// <summary>One month's photos, newest first.</summary>
    public async Task<IReadOnlyList<Photo>> MonthAsync(ContextRef ctx, PhotoFilter filter, string month, CancellationToken ct = default)
    {
        var (where, args) = Filter(filter);
        args.Add("month", month);
        using var db = _db.CreateContextConnection(ctx);
        var rows = await db.QueryAsync<PhotoRow>(new CommandDefinition(
            $"SELECT p.* FROM photos p WHERE {where} AND p.month = @month ORDER BY p.taken_at DESC, p.id DESC",
            args, cancellationToken: ct));
        return rows.Select(ToPhoto).ToList();
    }

    public async Task<PhotoDetail?> GetAsync(ContextRef ctx, string id, CancellationToken ct = default)
    {
        using var db = _db.CreateContextConnection(ctx);
        var row = await db.QuerySingleOrDefaultAsync<PhotoRow>(new CommandDefinition(
            "SELECT * FROM photos WHERE id = @id AND gone_at IS NULL", new { id }, cancellationToken: ct));
        if (row is null) return null;
        var parts = (await db.QueryAsync<PhotoPart>(new CommandDefinition(
            "SELECT role, path, size, sha256 FROM photo_parts WHERE photo_id = @id ORDER BY role", new { id }, cancellationToken: ct))).ToList();
        var albums = (await db.QueryAsync<string>(new CommandDefinition(
            "SELECT album_id FROM photo_album_items WHERE photo_id = @id", new { id }, cancellationToken: ct))).ToList();
        return new PhotoDetail(ToPhoto(row), parts, albums);
    }

    // ───────────────────────────── places ─────────────────────────────

    /// <summary>A town by its id, from the shipped table.</summary>
    public Place? PlaceOf(string? id) => _places.Get(id);

    /// <summary>
    /// Names the places of photos that have GPS and no place yet: the
    /// nearest town within <see cref="PlaceFinder.MaxKm"/>, else '' (looked
    /// at, none near). Returns how many it named.
    /// </summary>
    public async Task<int> FillPlacesAsync(ContextRef ctx, int max, CancellationToken ct = default)
    {
        if (!_places.Available) return 0;
        using var db = _db.CreateContextConnection(ctx);
        var todo = (await db.QueryAsync<(string Id, double Lat, double Lon)>(new CommandDefinition(@"
            SELECT id, latitude, longitude FROM photos
            WHERE place IS NULL AND latitude IS NOT NULL AND longitude IS NOT NULL AND gone_at IS NULL
            ORDER BY taken_at DESC LIMIT @max", new { max }, cancellationToken: ct))).ToList();
        if (todo.Count == 0) return 0;
        using var tx = db.BeginTransaction();
        foreach (var (id, lat, lon) in todo)
        {
            var place = _places.Nearest(lat, lon);
            db.Execute("UPDATE photos SET place = @place, country = @country WHERE id = @id",
                new { id, place = place?.Id ?? "", country = place?.Country }, tx);
        }
        tx.Commit();
        return todo.Count;
    }

    /// <summary>Every place there are photos of, the most first, each with its newest as the cover.</summary>
    public async Task<IReadOnlyList<PhotoPlace>> PlacesAsync(ContextRef ctx, CancellationToken ct = default)
    {
        using var db = _db.CreateContextConnection(ctx);
        var rows = await db.QueryAsync<(string Place, string? Country, long Count, string? CoverId, string? CoverUpdatedAt)>(new CommandDefinition(@"
            WITH counted AS (
                SELECT place, max(country) AS country, COUNT(*) AS n FROM photos
                WHERE gone_at IS NULL AND place IS NOT NULL AND place <> '' GROUP BY place)
            SELECT c.place, c.country, c.n,
                   (SELECT id FROM photos p WHERE p.place = c.place AND p.gone_at IS NULL ORDER BY p.taken_at DESC LIMIT 1),
                   (SELECT updated_at FROM photos p WHERE p.place = c.place AND p.gone_at IS NULL ORDER BY p.taken_at DESC LIMIT 1)
            FROM counted c ORDER BY c.n DESC", cancellationToken: ct));
        var list = new List<PhotoPlace>();
        foreach (var r in rows)
        {
            var p = _places.Get(r.Place);
            if (p is null) continue;
            list.Add(new PhotoPlace(p.Id, p.Name, p.NameDe, p.Country, (int)r.Count, r.CoverId,
                r.CoverUpdatedAt is null ? null : Parse(r.CoverUpdatedAt).Ticks.ToString(CultureInfo.InvariantCulture)));
        }
        return list;
    }

    // ───────────────────────────── duplicates ─────────────────────────────

    private sealed class TwinRow
    {
        public string Id { get; set; } = "";
        public string Kind { get; set; } = "";
        public string Path { get; set; } = "";
        public string TakenAt { get; set; } = "";
        public long? TakenOffset { get; set; }
        public long? Width { get; set; }
        public long? Height { get; set; }
        public long Favorite { get; set; }
        public long? Phash { get; set; }
        public long Thumb { get; set; }
        public string UpdatedAt { get; set; } = "";
        public long? Size { get; set; }
        public string? Sha256 { get; set; }
        public long Albums { get; set; }
    }

    public const int MaxDuplicateGroups = 500;

    /// <summary>The time two shots of the same picture may lie apart.</summary>
    public static readonly TimeSpan SameMoment = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The library's duplicates, newest first: photos with the same bytes,
    /// and photos whose fingerprints are at most <see cref="PerceptualHash.SameWithin"/>
    /// bits apart and taken within <see cref="SameMoment"/> — a copy at
    /// another size, the next frame of a burst — or, taken whenever, at most
    /// <see cref="PerceptualHash.AlwaysSameWithin"/> apart in the same shape
    /// (a copy that lost its date). Pairs said not to be duplicates stay
    /// apart. Videos aren't compared.
    /// </summary>
    public async Task<IReadOnlyList<PhotoDuplicates>> DuplicatesAsync(ContextRef ctx, CancellationToken ct = default)
    {
        using var db = _db.CreateContextConnection(ctx);
        var rows = (await db.QueryAsync<TwinRow>(new CommandDefinition(@"
            SELECT p.id, p.kind, p.path, p.taken_at, p.taken_offset, p.width, p.height, p.favorite, p.phash, p.thumb, p.updated_at,
                   o.size, o.sha256,
                   (SELECT COUNT(*) FROM photo_album_items i WHERE i.photo_id = p.id) AS albums
            FROM photos p LEFT JOIN photo_parts o ON o.photo_id = p.id AND o.role = 'original'
            WHERE p.gone_at IS NULL AND p.kind <> 'video'", cancellationToken: ct))).ToList();
        var apart = (await db.QueryAsync<(string A, string B)>(new CommandDefinition(
            "SELECT a, b FROM photo_not_dupes", cancellationToken: ct))).Select(x => (x.A, x.B)).ToHashSet();

        var taken = rows.Select(r => Parse(r.TakenAt).Ticks).ToArray();
        var shape = rows.Select(r => r.Width is > 0 && r.Height is > 0 ? (double)r.Width.Value / r.Height.Value : 0).ToArray();
        bool Same(int i, int j)
        {
            var d = PerceptualHash.Distance(rows[i].Phash!.Value, rows[j].Phash!.Value);
            if (d <= PerceptualHash.SameWithin && Math.Abs(taken[i] - taken[j]) <= SameMoment.Ticks) return true;
            return d <= PerceptualHash.AlwaysSameWithin && shape[i] > 0 && shape[j] > 0 && Math.Abs(shape[i] / shape[j] - 1) < 0.03;
        }
        var parent = Enumerable.Range(0, rows.Count).ToArray();
        int Find(int i) { while (parent[i] != i) i = parent[i] = parent[parent[i]]; return i; }
        bool Apart(int i, int j) => apart.Contains(string.CompareOrdinal(rows[i].Id, rows[j].Id) < 0 ? (rows[i].Id, rows[j].Id) : (rows[j].Id, rows[i].Id));
        void Union(int i, int j) { if (!Apart(i, j)) parent[Find(i)] = Find(j); }

        // The same bytes.
        foreach (var same in Enumerable.Range(0, rows.Count).Where(i => rows[i].Sha256 is not null).GroupBy(i => rows[i].Sha256))
        {
            var first = same.First();
            foreach (var i in same.Skip(1)) Union(i, first);
        }
        // The same picture: within SameWithin bits. Eight one-byte slices —
        // two fingerprints that close share at least two of them, so only
        // photos in a common bucket are compared.
        var buckets = new Dictionary<int, List<int>>();
        for (var i = 0; i < rows.Count; i++)
        {
            if (rows[i].Phash is not { } h || h == 0) continue;
            for (var s = 0; s < 8; s++)
            {
                var key = s << 8 | (int)((unchecked((ulong)h) >> (s * 8)) & 0xFF);
                if (!buckets.TryGetValue(key, out var list)) buckets[key] = list = new List<int>();
                list.Add(i);
            }
        }
        foreach (var list in buckets.Values)
        {
            if (list.Count < 2 || list.Count > 4000) continue;   // a flat picture's slice says nothing
            for (var x = 0; x < list.Count; x++)
                for (var y = x + 1; y < list.Count; y++)
                {
                    var (i, j) = (list[x], list[y]);
                    if (Find(i) != Find(j) && Same(i, j)) Union(i, j);
                }
        }

        PhotoTwin Twin(TwinRow r) => new(r.Id, r.Kind, r.Path, Parse(r.TakenAt), (int?)r.TakenOffset, (int?)r.Width, (int?)r.Height,
            r.Size, r.Favorite != 0, (int)r.Albums, r.Thumb == PhotoThumbStates.Made, Parse(r.UpdatedAt).Ticks.ToString(CultureInfo.InvariantCulture));
        return Enumerable.Range(0, rows.Count).GroupBy(Find).Where(g => g.Count() > 1)
            .Select(g =>
            {
                var members = g.Select(i => rows[i]).OrderByDescending(r => r.TakenAt, StringComparer.Ordinal).ToList();
                var keep = members.OrderByDescending(r => (r.Width ?? 0) * (r.Height ?? 0)).ThenByDescending(r => r.Size ?? 0)
                    .ThenByDescending(r => r.Favorite).ThenByDescending(r => r.Albums).ThenBy(r => r.Path, StringComparer.Ordinal).First();
                var exact = members.All(r => r.Sha256 is not null && r.Sha256 == members[0].Sha256);
                return new PhotoDuplicates(exact, keep.Id, members.Select(Twin).ToList());
            })
            .OrderByDescending(d => d.Photos[0].TakenAt).Take(MaxDuplicateGroups).ToList();
    }

    /// <summary>
    /// Keeps one of a group: the others' favourite and albums move to it,
    /// then their files go to the Files trash (restored there, a photo comes
    /// back). Returns how many went.
    /// </summary>
    public async Task<int> ResolveDuplicatesAsync(ContextRef ctx, string keep, IReadOnlyList<string> remove, string actor, CancellationToken ct = default)
    {
        var others = remove.Where(id => id != keep).Distinct().Take(MaxIdsPerCall).ToArray();
        if (others.Length == 0) return 0;
        await _db.WithContextTransactionAsync(ctx, (db, tx, _) =>
        {
            if (db.ExecuteScalar<long>("SELECT COUNT(*) FROM photos WHERE id = @keep AND gone_at IS NULL", new { keep }, tx) == 0)
                throw PhotoException.NotFound();
            var now = Now();
            if (db.ExecuteScalar<long>("SELECT COUNT(*) FROM photos WHERE id IN @others AND favorite = 1", new { others }, tx) > 0)
                db.Execute("UPDATE photos SET favorite = 1, updated_at = @now WHERE id = @keep", new { keep, now }, tx);
            db.Execute(@"INSERT OR IGNORE INTO photo_album_items (album_id, photo_id, position, added_at)
                         SELECT album_id, @keep, position, @now FROM photo_album_items WHERE photo_id IN @others",
                new { keep, others, now }, tx);
            return Task.CompletedTask;
        }, ct);
        return await TrashAsync(ctx, others, actor, ct);
    }

    /// <summary>These photos aren't duplicates of each other: never grouped again.</summary>
    public async Task IgnoreDuplicatesAsync(ContextRef ctx, IReadOnlyList<string> ids, CancellationToken ct = default)
    {
        var list = ids.Distinct().Take(100).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        using var db = _db.CreateContextConnection(ctx);
        using var tx = db.BeginTransaction();
        for (var i = 0; i < list.Length; i++)
            for (var j = i + 1; j < list.Length; j++)
                db.Execute("INSERT OR IGNORE INTO photo_not_dupes (a, b) VALUES (@a, @b)", new { a = list[i], b = list[j] }, tx);
        tx.Commit();
        await Task.CompletedTask;
    }

    // ───────────────────────────── favourites ─────────────────────────────

    public async Task<int> SetFavoriteAsync(ContextRef ctx, IReadOnlyList<string> ids, bool favorite, CancellationToken ct = default)
    {
        if (ids.Count == 0) return 0;
        using var db = _db.CreateContextConnection(ctx);
        return await db.ExecuteAsync(new CommandDefinition(
            "UPDATE photos SET favorite = @f, updated_at = @now WHERE id IN @ids AND gone_at IS NULL",
            new { f = favorite ? 1 : 0, ids = ids.Take(MaxIdsPerCall).ToArray(), now = Now() }, cancellationToken: ct));
    }

    // ───────────────────────────── deleting ─────────────────────────────

    /// <summary>
    /// Every part's file to the Files trash; the photo is gone at once and
    /// comes back with its albums if its file is restored there.
    /// </summary>
    public async Task<int> TrashAsync(ContextRef ctx, IReadOnlyList<string> ids, string actor, CancellationToken ct = default)
    {
        var done = 0;
        foreach (var id in ids.Distinct().Take(MaxIdsPerCall))
        {
            List<string> paths;
            using (var db = _db.CreateContextConnection(ctx))
                paths = db.Query<string>(@"SELECT pp.path FROM photo_parts pp JOIN photos p ON p.id = pp.photo_id
                                           WHERE pp.photo_id = @id AND p.gone_at IS NULL", new { id }).ToList();
            if (paths.Count == 0) continue;
            foreach (var path in paths)
            {
                try { await _files.TrashAsync(ctx, path, actor, ct); }
                catch (FileStoreException e) when (e.Status == 404) { }
            }
            using (var db = _db.CreateContextConnection(ctx))
                db.Execute("UPDATE photos SET gone_at = @now, updated_at = @now WHERE id = @id AND gone_at IS NULL", new { id, now = Now() });
            done++;
        }
        return done;
    }

    // ───────────────────────────── albums ─────────────────────────────

    private sealed class AlbumRow
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string? ParentId { get; set; }
        public string Kind { get; set; } = "";
        public double Position { get; set; }
        public long Count { get; set; }
        public string? CoverId { get; set; }
        public string? CoverUpdatedAt { get; set; }
        public string? ChosenCover { get; set; }
        public string CreatedAt { get; set; } = "";
        public string UpdatedAt { get; set; } = "";
    }

    public async Task<IReadOnlyList<PhotoAlbum>> AlbumsAsync(ContextRef ctx, CancellationToken ct = default)
    {
        using var db = _db.CreateContextConnection(ctx);
        // The cover is the one chosen while it is still in the album, else
        // the album's newest photo.
        var rows = await db.QueryAsync<AlbumRow>(new CommandDefinition(@"
            WITH covers AS (
                SELECT a.id AS album_id, a.cover_id AS chosen,
                       coalesce(
                           (SELECT p.id FROM photo_album_items i JOIN photos p ON p.id = i.photo_id
                            WHERE i.album_id = a.id AND p.id = a.cover_id AND p.gone_at IS NULL),
                           (SELECT p.id FROM photo_album_items i JOIN photos p ON p.id = i.photo_id
                            WHERE i.album_id = a.id AND p.gone_at IS NULL ORDER BY p.taken_at DESC LIMIT 1)) AS cover_id
                FROM photo_albums a)
            SELECT a.id, a.name, a.parent_id, a.kind, a.position, a.created_at, a.updated_at,
                   (SELECT COUNT(*) FROM photo_album_items i JOIN photos p ON p.id = i.photo_id
                    WHERE i.album_id = a.id AND p.gone_at IS NULL) AS count,
                   c.cover_id, cp.updated_at AS cover_updated_at,
                   CASE WHEN c.cover_id = c.chosen THEN c.chosen END AS chosen_cover
            FROM photo_albums a JOIN covers c ON c.album_id = a.id LEFT JOIN photos cp ON cp.id = c.cover_id
            ORDER BY a.position, a.name", cancellationToken: ct));
        return rows.Select(r => new PhotoAlbum(r.Id, r.Name, r.ParentId, r.Kind, r.Position, (int)r.Count, r.CoverId,
            Parse(r.CreatedAt), Parse(r.UpdatedAt),
            r.CoverUpdatedAt is null ? null : Parse(r.CoverUpdatedAt).Ticks.ToString(CultureInfo.InvariantCulture),
            r.ChosenCover is not null)).ToList();
    }

    /// <summary>An album's cover: one of its photos, or null for its newest.</summary>
    public Task SetCoverAsync(ContextRef ctx, string albumId, string? photoId, CancellationToken ct = default) =>
        _db.WithContextTransactionAsync(ctx, (db, tx, _) =>
        {
            if (db.ExecuteScalar<long>("SELECT COUNT(*) FROM photo_albums WHERE id = @albumId", new { albumId }, tx) == 0)
                throw PhotoException.AlbumNotFound();
            if (photoId is not null && db.ExecuteScalar<long>(@"
                    SELECT COUNT(*) FROM photo_album_items i JOIN photos p ON p.id = i.photo_id
                    WHERE i.album_id = @albumId AND i.photo_id = @photoId AND p.gone_at IS NULL", new { albumId, photoId }, tx) == 0)
                throw PhotoException.NotInAlbum();
            db.Execute("UPDATE photo_albums SET cover_id = @photoId, updated_at = @now WHERE id = @albumId",
                new { albumId, photoId, now = Now() }, tx);
            return Task.CompletedTask;
        }, ct);

    private static string CheckName(string? name)
    {
        var n = (name ?? "").Trim();
        if (n.Length == 0) throw PhotoException.NameRequired();
        if (n.Length > MaxAlbumName) throw PhotoException.NameTooLong();
        return n;
    }

    public async Task<PhotoAlbum> CreateAlbumAsync(ContextRef ctx, string? name, string actor, CancellationToken ct = default)
    {
        var n = CheckName(name);
        var id = Ulid.NewUlid().ToString();
        var now = Now();
        using (var db = _db.CreateContextConnection(ctx))
        {
            var position = (db.ExecuteScalar<double?>("SELECT MAX(position) FROM photo_albums") ?? 0) + 1;
            await db.ExecuteAsync(new CommandDefinition(@"
                INSERT INTO photo_albums (id, name, parent_id, kind, position, created_by, created_at, updated_at)
                VALUES (@id, @n, NULL, 'album', @position, @actor, @now, @now)", new { id, n, position, actor, now }, cancellationToken: ct));
        }
        return (await AlbumsAsync(ctx, ct)).First(a => a.Id == id);
    }

    public async Task RenameAlbumAsync(ContextRef ctx, string id, string? name, CancellationToken ct = default)
    {
        var n = CheckName(name);
        using var db = _db.CreateContextConnection(ctx);
        if (await db.ExecuteAsync(new CommandDefinition("UPDATE photo_albums SET name = @n, updated_at = @now WHERE id = @id",
                new { n, id, now = Now() }, cancellationToken: ct)) == 0)
            throw PhotoException.AlbumNotFound();
    }

    /// <summary>Deletes the album; its photos stay in the library.</summary>
    public Task DeleteAlbumAsync(ContextRef ctx, string id, CancellationToken ct = default) =>
        _db.WithContextTransactionAsync(ctx, (db, tx, _) =>
        {
            var ids = db.Query<string>(@"
                WITH RECURSIVE sub(id) AS (SELECT @id UNION SELECT a.id FROM photo_albums a JOIN sub ON a.parent_id = sub.id)
                SELECT id FROM sub", new { id }, tx).ToArray();
            if (db.ExecuteScalar<long>("SELECT COUNT(*) FROM photo_albums WHERE id = @id", new { id }, tx) == 0)
                throw PhotoException.AlbumNotFound();
            db.Execute("DELETE FROM photo_album_items WHERE album_id IN @ids", new { ids }, tx);
            db.Execute("DELETE FROM photo_albums WHERE id IN @ids", new { ids }, tx);
            return Task.CompletedTask;
        }, ct);

    public Task<int> AddToAlbumAsync(ContextRef ctx, string albumId, IReadOnlyList<string> ids, CancellationToken ct = default) =>
        _db.WithContextTransactionAsync(ctx, (db, tx, _) =>
        {
            if (db.ExecuteScalar<long>("SELECT COUNT(*) FROM photo_albums WHERE id = @albumId", new { albumId }, tx) == 0)
                throw PhotoException.AlbumNotFound();
            var position = db.ExecuteScalar<double?>("SELECT MAX(position) FROM photo_album_items WHERE album_id = @albumId",
                new { albumId }, tx) ?? 0;
            var now = Now();
            var added = 0;
            foreach (var id in ids.Distinct().Take(MaxIdsPerCall))
                added += db.Execute(@"
                    INSERT OR IGNORE INTO photo_album_items (album_id, photo_id, position, added_at)
                    SELECT @albumId, id, @position, @now FROM photos WHERE id = @id AND gone_at IS NULL",
                    new { albumId, id, position = ++position, now }, tx);
            db.Execute("UPDATE photo_albums SET updated_at = @now WHERE id = @albumId", new { albumId, now }, tx);
            return Task.FromResult(added);
        }, ct);

    public Task<int> RemoveFromAlbumAsync(ContextRef ctx, string albumId, IReadOnlyList<string> ids, CancellationToken ct = default) =>
        _db.WithContextTransactionAsync(ctx, (db, tx, _) =>
        {
            if (db.ExecuteScalar<long>("SELECT COUNT(*) FROM photo_albums WHERE id = @albumId", new { albumId }, tx) == 0)
                throw PhotoException.AlbumNotFound();
            var removed = db.Execute("DELETE FROM photo_album_items WHERE album_id = @albumId AND photo_id IN @ids",
                new { albumId, ids = ids.Take(MaxIdsPerCall).ToArray() }, tx);
            db.Execute("UPDATE photo_albums SET updated_at = @now WHERE id = @albumId", new { albumId, now = Now() }, tx);
            return Task.FromResult(removed);
        }, ct);

    // ───────────────────────────── upload ─────────────────────────────

    /// <summary>
    /// Takes one uploaded photo or video: what it says it is decides where it
    /// goes — Photos/&lt;year&gt;/&lt;month&gt;/ by the day it was taken (the
    /// upload's day without one), a name that is taken gets " (2)". Then the
    /// indexer runs, so the photo is listed when this returns.
    /// </summary>
    public async Task<Photo?> UploadAsync(ContextRef ctx, string fileName, Stream body, long? contentLength, string actor,
        CancellationToken ct = default)
    {
        var name = Path.GetFileName(fileName.Replace('\\', '/'));
        if (!MediaTypes.IsMedia(name))
            throw new FileStoreException(400, "not_a_photo", "Only photos and videos go into the library.");
        if (contentLength is { } len) await _files.CheckRoomAsync(ctx, len, ct);

        // The file has to be read before its folder is known: it goes to a
        // temporary file in the cache first (outside quota), then through
        // the Files entry point like any upload.
        var tempDir = Path.Combine(_db.ResolveCacheFolder(ctx), "upload");
        Directory.CreateDirectory(tempDir);
        var temp = Path.Combine(tempDir, Ulid.NewUlid() + ".part");
        try
        {
            // Bounded like any upload, also when no length was sent.
            var max = (await _files.GetCapabilitiesAsync(ctx, ct)).MaxFileBytes;
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = await body.ReadAsync(buffer, ct)) > 0)
                {
                    total += read;
                    if (total > max) throw FileStoreException.TooLarge("file", "That file is larger than this server takes.");
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                }
            }

            MediaInfo info;
            await using (var read = File.OpenRead(temp))
                info = MediaReader.Read(read, name);
            var month = (info.TakenAt?.DateTime ?? DateTime.UtcNow).ToString("yyyy-MM", CultureInfo.InvariantCulture);
            var folder = PhotoLibrary.MonthFolder(month);

            var stem = Path.GetFileNameWithoutExtension(name);
            var ext = Path.GetExtension(name);
            for (var n = 1; ; n++)
            {
                var path = $"{folder}/{(n == 1 ? stem : $"{stem} ({n})")}{ext}";
                try
                {
                    await using var source = File.OpenRead(temp);
                    await _files.UploadAsync(ctx, path, source, source.Length, ifMatch: null, ifNoneMatchStar: true,
                        parents: true, actor, ct);
                    await _indexer.RunAsync(ctx, ct);
                    using var db = _db.CreateContextConnection(ctx);
                    var row = db.QuerySingleOrDefault<PhotoRow>(@"SELECT p.* FROM photos p JOIN photo_parts pp ON pp.photo_id = p.id
                                                                 WHERE pp.path = @path AND p.gone_at IS NULL", new { path });
                    return row is null ? null : ToPhoto(row);
                }
                catch (FileStoreException e) when (e.Status == 412 && n < 1000) { }
            }
        }
        finally
        {
            try { File.Delete(temp); } catch (IOException) { }
        }
    }

    private static string Now() => DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
}
