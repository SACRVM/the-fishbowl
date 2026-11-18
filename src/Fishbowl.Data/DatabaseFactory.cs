using System.Data;
using Microsoft.Data.Sqlite;
using Dapper;
using Fishbowl.Core;
using Fishbowl.Core.Util;
using Fishbowl.Data.Mail;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fishbowl.Data;

public class DatabaseFactory
{
    /// <summary>The user/space schema head: the PRAGMA user_version a context
    /// DB has once it is open. Raise it with every ApplyUserVN.</summary>
    public const int UserSchemaHead = 34;

    private readonly string _dataRoot;
    private readonly string _usersPath;
    private readonly string _spacesPath;
    private readonly string _systemDbPath;
    private readonly ILogger<DatabaseFactory> _logger;
    // One lock per DB file: the lazy migrations must not run twice at once.
    // A fresh space opened by two parallel requests (a Files pane lists and
    // reads its usage together) would otherwise both see user_version 7 and
    // both ALTER TABLE — "duplicate column name".
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, object> _initLocks = new(StringComparer.OrdinalIgnoreCase);
    // The files already in write-ahead-log mode (see OpenAndInitialize).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _wal = new(StringComparer.OrdinalIgnoreCase);

    static DatabaseFactory()
    {
        Fishbowl.Data.Dapper.DapperConventions.Install();
    }

    // File names within a context folder. The folder *is* the unit of "this
    // user's data" — drop the folder onto another Fishbowl instance and the
    // import flow can pick up notes + future siblings (attachments, exports,
    // local indexes) atomically. Naming the file deterministically inside
    // the folder keeps the path predictable for backup tools.
    public const string PersonalDbFileName = "personal.db";
    public const string SpaceDbFileName = "space.db";

    // Public roots so admin tooling (cold import) can enumerate folders
    // without depending on internal state. Read-only — never overwrite from
    // outside the factory.
    public string UsersRoot => _usersPath;
    public string SpacesRoot => _spacesPath;

    public DatabaseFactory(string dataRoot = "fishbowl-data", ILogger<DatabaseFactory>? logger = null)
    {
        _logger = logger ?? NullLogger<DatabaseFactory>.Instance;

        // Ensure absolute or relative path is handled correctly
        _dataRoot = Path.GetFullPath(dataRoot);
        _usersPath = Path.Combine(_dataRoot, "users");
        _spacesPath = Path.Combine(_dataRoot, "spaces");
        _systemDbPath = Path.Combine(_dataRoot, "system.db");

        if (!Directory.Exists(_usersPath)) Directory.CreateDirectory(_usersPath);
        if (!Directory.Exists(_spacesPath)) Directory.CreateDirectory(_spacesPath);

        // One-shot rename of the pre-Spaces on-disk layout: any leftover
        // `teams/` folder (folder-per-context `teams/{id}/team.db` or the
        // ancient flat `teams/{id}.db`) is slid into `spaces/{id}/space.db`.
        // Idempotent; never overwrites an existing space folder. See
        // MigrateTeamsFolderToSpaces.
        MigrateTeamsFolderToSpaces();
    }

    // Resolves the on-disk path for a given context. Folder-per-context layout:
    //   users/{userId}/personal.db
    //   spaces/{spaceId}/space.db
    // Public so admin tooling (cold import) can list/validate folders without
    // having to duplicate the convention.
    public string ResolveContextPath(ContextRef ctx) => ctx.Type switch
    {
        ContextType.User => Path.Combine(_usersPath, ctx.Id, PersonalDbFileName),
        ContextType.Space => Path.Combine(_spacesPath, ctx.Id, SpaceDbFileName),
        _ => throw new ArgumentException($"Unknown context type: {ctx.Type}", nameof(ctx)),
    };

    // The context's folder — users/{userId}/ or spaces/{spaceId}/ — which
    // holds the DB and, since user schema v9, the files/ tree. Only
    // Fishbowl.Data.Files touches files/.
    public string ResolveContextFolder(ContextRef ctx) => ctx.Type switch
    {
        ContextType.User => Path.Combine(_usersPath, ctx.Id),
        ContextType.Space => Path.Combine(_spacesPath, ctx.Id),
        _ => throw new ArgumentException($"Context type {ctx.Type} has no folder of its own.", nameof(ctx)),
    };

    // Rebuildable data of a context that no quota, archive, export or
    // snapshot should carry — photo previews: fishbowl-data/cache/users/{id}
    // or cache/spaces/{id}, beside (not in) the context's own folder. A cold
    // import doesn't bring it; it is made again.
    public string ResolveCacheFolder(ContextRef ctx) => ctx.Type switch
    {
        ContextType.User => Path.Combine(_dataRoot, "cache", "users", ctx.Id),
        ContextType.Space => Path.Combine(_dataRoot, "cache", "spaces", ctx.Id),
        _ => throw new ArgumentException($"Context type {ctx.Type} has no folder of its own.", nameof(ctx)),
    };

    // The retired per-app databases (users|spaces/<id>/apps/<appId>/app.db).
    // Nothing opens them any more; the archivers still carry the files along
    // so no one's data silently disappears.
    public const string AppDbFileName = "app.db";

    // Preferred primary entrypoint: one context resolves to one file. Personal
    // and shared spaces share an identical schema and identical migrations —
    // CONCEPT.md § Spaces is explicit that space DBs are structurally identical
    // to user DBs, so EnsureUserInitialized applies to both.
    //
    // Context connections also load sqlite-vec (`vec0`) before migrations run;
    // v4 creates a `vec_notes` virtual table so the extension must be live
    // during EnsureUserInitialized, not just at query time.
    public IDbConnection CreateContextConnection(ContextRef ctx)
    {
        var dbPath = ResolveContextPath(ctx);
        MigrateLegacyLayoutIfPresent(ctx, dbPath);
        if (ctx.Type == ContextType.User && !File.Exists(dbPath)) EnsureAccountMayStore(ctx.Id);

        // Ensure the parent folder exists before SQLite tries to create the
        // file — SqliteOpenMode.ReadWriteCreate creates the file but not the
        // directory tree above it.
        var parent = Path.GetDirectoryName(dbPath);
        if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent))
            Directory.CreateDirectory(parent);

        return OpenAndInitialize(dbPath, EnsureUserInitialized, loadVec: true);
    }

    // The second wall behind the request gate: a personal DB is only ever
    // created for an active account. A users row in any other state (pending,
    // disabled, blocked) refuses; no row at all is allowed, because tooling
    // and tests open contexts for ids that were never registered — unless the
    // id belongs to a deleted account (system v12 tombstone), so a session
    // that outlived the delete can't bring the folder back. Runs only when
    // the file doesn't exist yet, so existing DBs pay nothing.
    private void EnsureAccountMayStore(string userId)
    {
        using var system = CreateSystemConnection();
        var state = system.ExecuteScalar<string?>(
            "SELECT state FROM users WHERE id = @userId", new { userId });
        if (state is null && system.ExecuteScalar<long>(
                "SELECT COUNT(*) FROM deleted_users WHERE id = @userId COLLATE NOCASE", new { userId }) > 0)
            state = "deleted";
        if (state is not null && state != Fishbowl.Core.Auth.UserStates.Active)
            throw new Fishbowl.Core.Auth.InactiveAccountException(userId, state);
    }

    // Idempotent one-shot move for installs that pre-date folder-per-context.
    // Looks for the legacy flat path (users/{id}.db, teams/{id}.db); if found
    // and the new path doesn't exist, slides the file into place. Logs at
    // info so the operator can see it happened. Pre-existing new path wins —
    // never overwrite real data.
    private void MigrateLegacyLayoutIfPresent(ContextRef ctx, string newPath)
    {
        if (File.Exists(newPath)) return;

        // Space data (any legacy `teams/` layout) is migrated wholesale at
        // factory construction by MigrateTeamsFolderToSpaces; here we only
        // handle the User flat→folder case (users/{id}.db → users/{id}/personal.db).
        var legacy = ctx.Type switch
        {
            ContextType.User => Path.Combine(_usersPath, $"{ctx.Id}.db"),
            _ => null,
        };
        if (legacy is null || !File.Exists(legacy)) return;

        try
        {
            var parent = Path.GetDirectoryName(newPath);
            if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent))
                Directory.CreateDirectory(parent);

            // Close any pooled handles to the legacy file before moving —
            // Microsoft.Data.Sqlite holds connections open in a pool and a
            // pending handle would block File.Move on Windows.
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Move(legacy, newPath);
            _logger.LogInformation("Migrated legacy DB layout: {Legacy} → {New}", legacy, newPath);
        }
        catch (Exception ex)
        {
            // Don't crash the open path — fall through and let SQLite create a
            // fresh empty file at the new path. The legacy file stays put for
            // manual recovery if anyone needs it. Loud log so the operator
            // notices.
            _logger.LogError(ex,
                "Failed to migrate legacy DB layout {Legacy} → {New}; opening fresh DB at new path",
                legacy, newPath);
        }
    }

    // One-shot rename of the pre-Spaces on-disk layout to `spaces/`. Two legacy
    // shapes are folded in: the folder-per-context `teams/{id}/team.db` (with
    // any nested `apps/` moving along atomically) and the ancient flat
    // `teams/{id}.db`. Both land at `spaces/{id}/space.db`. Idempotent: an
    // existing `spaces/{id}` target is never overwritten — real data wins.
    // Runs once at construction (before any context open). Mirrors the
    // close-pools-then-move discipline of MigrateLegacyLayoutIfPresent.
    private void MigrateTeamsFolderToSpaces()
    {
        var legacyTeamsPath = Path.Combine(_dataRoot, "teams");
        if (!Directory.Exists(legacyTeamsPath)) return;

        try
        {
            // Drop pooled handles so Windows lets us move the files.
            SqliteConnection.ClearAllPools();

            // Folder-per-context: teams/{id}/...  → spaces/{id}/...
            foreach (var teamDir in Directory.EnumerateDirectories(legacyTeamsPath))
            {
                var id = Path.GetFileName(teamDir);
                var target = Path.Combine(_spacesPath, id);
                if (Directory.Exists(target)) continue; // never overwrite real data

                Directory.Move(teamDir, target);

                var oldDb = Path.Combine(target, "team.db");
                var newDb = Path.Combine(target, SpaceDbFileName);
                if (File.Exists(oldDb) && !File.Exists(newDb))
                    File.Move(oldDb, newDb);

                _logger.LogInformation("Migrated team folder to space: {Old} → {New}", teamDir, target);
            }

            // Ancient flat layout: teams/{id}.db → spaces/{id}/space.db
            foreach (var flat in Directory.EnumerateFiles(legacyTeamsPath, "*.db"))
            {
                var id = Path.GetFileNameWithoutExtension(flat);
                var targetDir = Path.Combine(_spacesPath, id);
                var newDb = Path.Combine(targetDir, SpaceDbFileName);
                if (File.Exists(newDb)) continue; // never overwrite real data

                Directory.CreateDirectory(targetDir);
                File.Move(flat, newDb);
                _logger.LogInformation("Migrated legacy flat team DB to space: {Old} → {New}", flat, newDb);
            }

            // Remove the now-empty legacy root so the migration doesn't re-run.
            if (!Directory.EnumerateFileSystemEntries(legacyTeamsPath).Any())
                Directory.Delete(legacyTeamsPath);
        }
        catch (Exception ex)
        {
            // Don't crash boot — leave the legacy files in place for manual
            // recovery and log loudly so the operator notices.
            _logger.LogError(ex, "Failed migrating teams/ folder to spaces/; legacy files left in place");
        }
    }

    // Legacy entrypoint — kept so cookie-auth call sites (which only know a
    // userId) stay minimal-diff. Delegates to the context-aware method.
    public IDbConnection CreateConnection(string userId)
        => CreateContextConnection(ContextRef.User(userId));

    public IDbConnection CreateSystemConnection()
    {
        return OpenAndInitialize(_systemDbPath, EnsureSystemInitialized, loadVec: false);
    }

    public async Task WithContextTransactionAsync(
        ContextRef ctx,
        Func<IDbConnection, IDbTransaction, CancellationToken, Task> work,
        CancellationToken ct = default)
    {
        using var db = CreateContextConnection(ctx);
        using var tx = db.BeginTransaction();
        try
        {
            await work(db, tx, ct);
            tx.Commit();
        }
        catch
        {
            tx.Rollback();
            throw;
        }
    }

    public async Task<T> WithContextTransactionAsync<T>(
        ContextRef ctx,
        Func<IDbConnection, IDbTransaction, CancellationToken, Task<T>> work,
        CancellationToken ct = default)
    {
        using var db = CreateContextConnection(ctx);
        using var tx = db.BeginTransaction();
        try
        {
            var result = await work(db, tx, ct);
            tx.Commit();
            return result;
        }
        catch
        {
            tx.Rollback();
            throw;
        }
    }

    public Task WithUserTransactionAsync(
        string userId,
        Func<IDbConnection, IDbTransaction, CancellationToken, Task> work,
        CancellationToken ct = default)
        => WithContextTransactionAsync(ContextRef.User(userId), work, ct);

    public Task<T> WithUserTransactionAsync<T>(
        string userId,
        Func<IDbConnection, IDbTransaction, CancellationToken, Task<T>> work,
        CancellationToken ct = default)
        => WithContextTransactionAsync(ContextRef.User(userId), work, ct);

    // Write-ahead log: readers never wait for a writer, a writer never waits
    // for readers — with the rollback journal a mail sync writing for minutes
    // stalled every read behind it. The mode lives in the file (the -wal and
    // -shm files beside it come and go with the connections; a closed file
    // is checkpointed back into the .db), so this runs once per file and
    // process. A file that can't switch right now (another process holds it)
    // stays as it is and is asked again on the next open. WAL needs a local
    // disk — the data folder on a network share is not supported.
    private void UseWriteAheadLog(IDbConnection connection, string key)
    {
        try
        {
            var mode = connection.ExecuteScalar<string>("PRAGMA journal_mode = WAL");
            if (string.Equals(mode, "wal", StringComparison.OrdinalIgnoreCase)) _wal[key] = true;
        }
        catch (SqliteException ex)
        {
            _logger.LogWarning("Database stays in its journal mode for now (code {Code})", ex.SqliteErrorCode);
        }
    }

    private IDbConnection OpenAndInitialize(string dbPath, Action<IDbConnection> initializer, bool loadVec)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString();

        var connection = new SqliteConnection(connectionString);
        try
        {
            connection.Open();

            if (loadVec) SqliteVecLoader.LoadInto(connection);

            var key = Path.GetFullPath(dbPath);
            lock (_initLocks.GetOrAdd(key, _ => new object()))
            {
                if (!_wal.ContainsKey(key)) UseWriteAheadLog(connection, key);
                initializer(connection);
            }
        }
        catch
        {
            // A migration that throws must not leave the file open (Windows
            // then refuses to move or delete it until the process ends).
            connection.Dispose();
            throw;
        }

        return connection;
    }

    private void EnsureUserInitialized(IDbConnection connection)
    {
        var version = connection.ExecuteScalar<long>("PRAGMA user_version");

        if (version < 1)
        {
            ApplyUserInitialSchema(connection);
            connection.Execute("PRAGMA user_version = 1");
            _logger.LogInformation("Applied user schema v1 to {DbPath}", ((SqliteConnection)connection).DataSource);
            version = 1;
        }

        if (version < 2)
        {
            ApplyUserV2(connection);
            connection.Execute("PRAGMA user_version = 2");
            _logger.LogInformation("Applied user schema v2 to {DbPath}", ((SqliteConnection)connection).DataSource);
            version = 2;
        }

        if (version < 3)
        {
            ApplyUserV3(connection);
            connection.Execute("PRAGMA user_version = 3");
            _logger.LogInformation("Applied user schema v3 to {DbPath}", ((SqliteConnection)connection).DataSource);
            version = 3;
        }
        else if (version == 3)
        {
            // V3 was reshaped during pre-commit iteration (three-flag model,
            // new seed set). A DB still at v3 may carry an older v3 shape:
            // reconcile it once, on the way to v4. Every DB past v3 went
            // through here already — running it on every open took a write
            // lock per request ("database is locked" under load).
            ReconcileUserV3(connection);
        }

        if (version < 4)
        {
            ApplyUserV4(connection);
            connection.Execute("PRAGMA user_version = 4");
            _logger.LogInformation("Applied user schema v4 to {DbPath}", ((SqliteConnection)connection).DataSource);
            version = 4;
        }

        if (version < 5)
        {
            ApplyUserV5(connection);
            connection.Execute("PRAGMA user_version = 5");
            _logger.LogInformation("Applied user schema v5 to {DbPath}", ((SqliteConnection)connection).DataSource);
            version = 5;
        }

        if (version < 6)
        {
            ApplyUserV6(connection);
            connection.Execute("PRAGMA user_version = 6");
            _logger.LogInformation("Applied user schema v6 to {DbPath}", ((SqliteConnection)connection).DataSource);
            version = 6;
        }

        if (version < 7)
        {
            ApplyUserV7(connection);
            connection.Execute("PRAGMA user_version = 7");
            _logger.LogInformation("Applied user schema v7 to {DbPath}", ((SqliteConnection)connection).DataSource);
            version = 7;
        }

        if (version < 8)
        {
            ApplyUserV8(connection);
            connection.Execute("PRAGMA user_version = 8");
            _logger.LogInformation("Applied user schema v8 to {DbPath}", ((SqliteConnection)connection).DataSource);
            version = 8;
        }

        if (version < 9)
        {
            ApplyUserV9(connection);
            connection.Execute("PRAGMA user_version = 9");
            _logger.LogInformation("Applied user schema v9 to {DbPath}", ((SqliteConnection)connection).DataSource);
            version = 9;
        }

        if (version < 10)
        {
            ApplyUserV10(connection);
            connection.Execute("PRAGMA user_version = 10");
            _logger.LogInformation("Applied user schema v10 to {DbPath}", ((SqliteConnection)connection).DataSource);
            version = 10;
        }

        if (version < 11)
        {
            ApplyUserV11(connection);
            connection.Execute("PRAGMA user_version = 11");
            _logger.LogInformation("Applied user schema v11 to {DbPath}", ((SqliteConnection)connection).DataSource);
            version = 11;
        }

        if (version < 12)
        {
            ApplyUserV12(connection);
            connection.Execute("PRAGMA user_version = 12");
            _logger.LogInformation("Applied user schema v12 to {DbPath}", ((SqliteConnection)connection).DataSource);
            version = 12;
        }

        if (version < 13)
        {
            ApplyUserV13(connection);
            connection.Execute("PRAGMA user_version = 13");
            _logger.LogInformation("Applied user schema v13 to {DbPath}", ((SqliteConnection)connection).DataSource);
            version = 13;
        }

        if (version < 14)
        {
            ApplyUserV14(connection);
            connection.Execute("PRAGMA user_version = 14");
            _logger.LogInformation("Applied user schema v14 to {DbPath}", ((SqliteConnection)connection).DataSource);
            version = 14;
        }

        if (version < 15)
        {
            ApplyUserV15(connection);
            connection.Execute("PRAGMA user_version = 15");
            _logger.LogInformation("Applied user schema v15 to {DbPath}", ((SqliteConnection)connection).DataSource);
            version = 15;
        }

        if (version < 16)
        {
            ApplyUserV16(connection);
            connection.Execute("PRAGMA user_version = 16");
            _logger.LogInformation("Applied user schema v16 to {DbPath}", ((SqliteConnection)connection).DataSource);
            version = 16;
        }

        if (version < 17)
        {
            ApplyUserV17(connection);
            connection.Execute("PRAGMA user_version = 17");
            _logger.LogInformation("Applied user schema v17 to {DbPath}", ((SqliteConnection)connection).DataSource);
            version = 17;
        }

        if (version < 18)
        {
            ApplyUserV18(connection);
            connection.Execute("PRAGMA user_version = 18");
            _logger.LogInformation("Applied user schema v18 to {DbPath}", ((SqliteConnection)connection).DataSource);
            version = 18;
        }

        if (version < 19)
        {
            // The trusted mode is gone (space-apps spec, 2026-10-03): an app
            // installed that way becomes sandboxed without a pin — it won't
            // start until its owner reviews the update the desktop offers
            // and re-pins it.
            var hasApps = connection.ExecuteScalar<long>("SELECT COUNT(*) FROM sqlite_master WHERE name = 'desktop_apps'") > 0;
            if (hasApps)
                connection.Execute("UPDATE desktop_apps SET mode = 'sandboxed', entry_integrity = NULL WHERE mode = 'trusted';");
            connection.Execute("PRAGMA user_version = 19");
            _logger.LogInformation("Applied user schema v19 to {DbPath}", ((SqliteConnection)connection).DataSource);
            version = 19;
        }

        if (version < 20)
        {
            ApplyUserV20(connection);
            connection.Execute("PRAGMA user_version = 20");
            _logger.LogInformation("Applied user schema v20 to {DbPath}", ((SqliteConnection)connection).DataSource);
            version = 20;
        }

        if (version < 21)
        {
            ApplyUserV21(connection);
            connection.Execute("PRAGMA user_version = 21");
            _logger.LogInformation("Applied user schema v21 to {DbPath}", ((SqliteConnection)connection).DataSource);
            version = 21;
        }

        if (version < 22)
        {
            ApplyUserV22(connection);
            connection.Execute("PRAGMA user_version = 22");
            _logger.LogInformation("Applied user schema v22 to {DbPath}", ((SqliteConnection)connection).DataSource);
            version = 22;
        }

        if (version < 23)
        {
            ApplyUserV23(connection);
            connection.Execute("PRAGMA user_version = 23");
            _logger.LogInformation("Applied user schema v23 to {DbPath}", ((SqliteConnection)connection).DataSource);
            version = 23;
        }

        if (version < 24)
        {
            ApplyUserV24(connection);
            connection.Execute("PRAGMA user_version = 24");
            _logger.LogInformation("Applied user schema v24 to {DbPath}", ((SqliteConnection)connection).DataSource);
            version = 24;
        }

        if (version < 25)
        {
            ApplyUserV25(connection);
            connection.Execute("PRAGMA user_version = 25");
            _logger.LogInformation("Applied user schema v25 to {DbPath}", ((SqliteConnection)connection).DataSource);
            version = 25;
        }

        if (version < 26)
        {
            ApplyUserV26(connection);
            connection.Execute("PRAGMA user_version = 26");
            _logger.LogInformation("Applied user schema v26 to {DbPath}", ((SqliteConnection)connection).DataSource);
            version = 26;
        }

        if (version < 27)
        {
            ApplyUserV27(connection);
            connection.Execute("PRAGMA user_version = 27");
            _logger.LogInformation("Applied user schema v27 to {DbPath}", ((SqliteConnection)connection).DataSource);
            version = 27;
        }

        if (version < 28)
        {
            ApplyUserV28(connection);
            connection.Execute("PRAGMA user_version = 28");
            _logger.LogInformation("Applied user schema v28 to {DbPath}", ((SqliteConnection)connection).DataSource);
            version = 28;
        }

        if (version < 29)
        {
            ApplyUserV29(connection);
            connection.Execute("PRAGMA user_version = 29");
            _logger.LogInformation("Applied user schema v29 to {DbPath}", ((SqliteConnection)connection).DataSource);
            version = 29;
        }

        if (version < 30)
        {
            ApplyUserV30(connection);
            connection.Execute("PRAGMA user_version = 30");
            _logger.LogInformation("Applied user schema v30 to {DbPath}", ((SqliteConnection)connection).DataSource);
            version = 30;
        }

        if (version < 31)
        {
            ApplyUserV31(connection);
            connection.Execute("PRAGMA user_version = 31");
            _logger.LogInformation("Applied user schema v31 to {DbPath}", ((SqliteConnection)connection).DataSource);
            version = 31;
        }

        if (version < 32)
        {
            ApplyUserV32(connection);
            connection.Execute("PRAGMA user_version = 32");
            _logger.LogInformation("Applied user schema v32 to {DbPath}", ((SqliteConnection)connection).DataSource);
            version = 32;
        }

        if (version < 33)
        {
            ApplyUserV33(connection);
            connection.Execute("PRAGMA user_version = 33");
            _logger.LogInformation("Applied user schema v33 to {DbPath}", ((SqliteConnection)connection).DataSource);
            version = 33;
        }

        if (version < 34)
        {
            ApplyUserV34(connection);
            connection.Execute($"PRAGMA user_version = {UserSchemaHead}");
            _logger.LogInformation("Applied user schema v34 to {DbPath}", ((SqliteConnection)connection).DataSource);
        }
    }

    // Photos the person said aren't duplicates of each other: a pair a row,
    // the smaller id first. No foreign keys — a row of a photo that went is
    // harmless, and one that comes back keeps the answer.
    private static void ApplyUserV34(IDbConnection connection) => connection.Execute(@"
        CREATE TABLE IF NOT EXISTS photo_not_dupes (
            a  TEXT NOT NULL,
            b  TEXT NOT NULL,
            PRIMARY KEY (a, b)
        );");

    // Photos, finished (spec 2026-10-30-photos-design, decided 2026-11-18): a
    // photo's place by name — `place` the town's GeoNames id (PlaceFinder),
    // '' when none is near (looked up once; NULL = not yet), `country` its ISO code — and `phash`,
    // a 64-bit fingerprint of the picture for near-duplicates (from the small
    // preview); an album's chosen cover (`cover_id`, NULL = its newest).
    private static void ApplyUserV33(IDbConnection connection)
    {
        bool Lacks(string table, string column) =>
            connection.ExecuteScalar<long>("SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = @table", new { table }) > 0
            && !connection.Query<string>($"SELECT name FROM pragma_table_info('{table}')").Contains(column);
        if (Lacks("photos", "place")) connection.Execute("ALTER TABLE photos ADD COLUMN place TEXT;");
        if (Lacks("photos", "country")) connection.Execute("ALTER TABLE photos ADD COLUMN country TEXT;");
        if (Lacks("photos", "phash")) connection.Execute("ALTER TABLE photos ADD COLUMN phash INTEGER;");
        if (Lacks("photo_albums", "cover_id")) connection.Execute("ALTER TABLE photo_albums ADD COLUMN cover_id TEXT;");
        connection.Execute(@"
            CREATE INDEX IF NOT EXISTS ix_photos_place ON photos (country, place) WHERE gone_at IS NULL AND place IS NOT NULL;
            CREATE INDEX IF NOT EXISTS ix_photos_unplaced ON photos (taken_at) WHERE place IS NULL AND latitude IS NOT NULL AND gone_at IS NULL;
            CREATE INDEX IF NOT EXISTS ix_photos_unhashed ON photos (taken_at) WHERE phash IS NULL AND thumb = 1 AND gone_at IS NULL;");
    }

    // Photos (spec 2026-10-30-photos-design): a photo is one or more files
    // under the workspace's Photos/ folder — its parts (the original, an
    // edit, a Live Photo's movie, a RAW) — plus what files can't hold. `path`
    // is the part the timeline shows. `gone_at` marks a photo whose files
    // left the library (the Files trash, a move out of Photos/): it comes
    // back with its albums when its file does, and goes for good after the
    // trash's retention. `thumb` says whether its previews are made (0 to
    // make, 1 made, 2 couldn't). The indexer's place in the files journal is
    // photo_state.cursor.
    private static void ApplyUserV32(IDbConnection connection) => connection.Execute(@"
        CREATE TABLE IF NOT EXISTS photos (
            id            TEXT PRIMARY KEY,
            kind          TEXT NOT NULL CHECK (kind IN ('photo','video','live')),
            path          TEXT NOT NULL,
            taken_at      TEXT NOT NULL,
            taken_offset  INTEGER,
            month         TEXT NOT NULL,
            width         INTEGER,
            height        INTEGER,
            duration      REAL,
            latitude      REAL,
            longitude     REAL,
            camera        TEXT,
            favorite      INTEGER NOT NULL DEFAULT 0,
            title         TEXT,
            description   TEXT,
            keywords      TEXT NOT NULL DEFAULT '[]',
            source_id     TEXT,
            content_id    TEXT,
            burst_id      TEXT,
            thumb         INTEGER NOT NULL DEFAULT 0,
            gone_at       TEXT,
            created_by    TEXT,
            created_at    TEXT NOT NULL,
            updated_at    TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_photos_timeline ON photos (taken_at DESC, id DESC) WHERE gone_at IS NULL;
        CREATE INDEX IF NOT EXISTS ix_photos_month ON photos (month) WHERE gone_at IS NULL;
        CREATE INDEX IF NOT EXISTS ix_photos_thumb ON photos (taken_at) WHERE thumb = 0 AND gone_at IS NULL;
        CREATE INDEX IF NOT EXISTS ix_photos_content ON photos (content_id) WHERE content_id IS NOT NULL;
        CREATE UNIQUE INDEX IF NOT EXISTS ux_photos_source ON photos (source_id) WHERE source_id IS NOT NULL;

        CREATE TABLE IF NOT EXISTS photo_parts (
            photo_id  TEXT NOT NULL REFERENCES photos(id) ON DELETE CASCADE,
            role      TEXT NOT NULL CHECK (role IN ('original','edited','live','raw')),
            path      TEXT NOT NULL,
            size      INTEGER,
            sha256    TEXT,
            PRIMARY KEY (photo_id, role)
        );
        CREATE UNIQUE INDEX IF NOT EXISTS ux_photo_parts_path ON photo_parts (path);
        CREATE INDEX IF NOT EXISTS ix_photo_parts_sha ON photo_parts (sha256) WHERE sha256 IS NOT NULL;

        CREATE TABLE IF NOT EXISTS photo_albums (
            id          TEXT PRIMARY KEY,
            name        TEXT NOT NULL,
            parent_id   TEXT REFERENCES photo_albums(id) ON DELETE CASCADE,
            kind        TEXT NOT NULL DEFAULT 'album' CHECK (kind IN ('album','folder','shared')),
            position    REAL NOT NULL,
            source_id   TEXT,
            created_by  TEXT,
            created_at  TEXT NOT NULL,
            updated_at  TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS photo_album_items (
            album_id  TEXT NOT NULL REFERENCES photo_albums(id) ON DELETE CASCADE,
            photo_id  TEXT NOT NULL REFERENCES photos(id) ON DELETE CASCADE,
            position  REAL NOT NULL,
            added_at  TEXT NOT NULL,
            PRIMARY KEY (album_id, photo_id)
        );
        CREATE INDEX IF NOT EXISTS ix_photo_album_items_photo ON photo_album_items (photo_id);

        CREATE TABLE IF NOT EXISTS photo_state (
            id      INTEGER PRIMARY KEY CHECK (id = 1),
            cursor  TEXT
        );");

    // Notes as documents for agents (spec 2026-11-06-notes-for-agents): tags
    // on todos, a note's slug (unique in any case) and lock, what agents
    // changed (note_versions), the Notes app's saved filters, and what a tag
    // means.
    private static void ApplyUserV31(IDbConnection connection)
    {
        // A table a test's hand-built old DB never had is left alone.
        bool Table(string table) => connection.ExecuteScalar<long>(
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = @table", new { table }) > 0;
        bool Lacks(string table, string column) => Table(table)
            && !connection.Query<string>($"SELECT name FROM pragma_table_info('{table}')").Contains(column);
        if (Lacks("todos", "tags")) connection.Execute("ALTER TABLE todos ADD COLUMN tags TEXT NOT NULL DEFAULT '[]';");
        if (Lacks("notes", "slug")) connection.Execute("ALTER TABLE notes ADD COLUMN slug TEXT;");
        if (Lacks("notes", "locked")) connection.Execute("ALTER TABLE notes ADD COLUMN locked INTEGER NOT NULL DEFAULT 0;");
        if (Lacks("tags", "description")) connection.Execute("ALTER TABLE tags ADD COLUMN description TEXT;");
        if (Table("notes"))
            connection.Execute("CREATE UNIQUE INDEX IF NOT EXISTS ux_notes_slug ON notes(slug COLLATE NOCASE) WHERE slug IS NOT NULL;");
        connection.Execute(@"
            CREATE TABLE IF NOT EXISTS note_versions (
                id        TEXT PRIMARY KEY,
                note_id   TEXT NOT NULL,
                title     TEXT NOT NULL,
                content   TEXT,
                tags      TEXT NOT NULL DEFAULT '[]',
                saved_at  TEXT NOT NULL,
                saved_by  TEXT,
                source    TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_note_versions_note ON note_versions(note_id, saved_at);
            CREATE TABLE IF NOT EXISTS note_filters (
                id          TEXT PRIMARY KEY,
                name        TEXT NOT NULL,
                expr        TEXT NOT NULL,
                position    REAL NOT NULL,
                created_by  TEXT,
                created_at  TEXT NOT NULL
            );");
    }

    // Apple Mail writes "text, photo, text" as text parts around the photo,
    // and only the first was kept: mail without HTML that has files is read
    // once more (parts = 0), and the sync takes the whole text
    // (ImapMailbox.TextFragments, MailSyncer.RepairPartsAsync).
    private static void ApplyUserV30(IDbConnection connection) => connection.Execute(@"
        UPDATE mail_messages SET parts = 0
        WHERE body_html IS NULL AND body_html_z IS NULL AND coalesce(attachments, '[]') <> '[]';");

    // A part sent inline counts as an attachment unless the HTML shows it (a
    // photo the iPhone puts inline in a mail without HTML was lost). `parts`
    // is 1 where a message's attachment list follows that rule. Mail stored
    // before it that may have lost a part — none listed and more bytes than
    // its text and HTML explain (the HTML is packed, about a seventh) — or that
    // was stored without any body gets 0: the sync reads its body once more, a
    // share a pass (MailSyncer.RepairPartsAsync).
    private static void ApplyUserV29(IDbConnection connection)
    {
        var cols = connection.Query<string>("SELECT name FROM pragma_table_info('mail_messages')").ToList();
        if (!cols.Contains("parts")) connection.Execute("ALTER TABLE mail_messages ADD COLUMN parts INTEGER NOT NULL DEFAULT 1;");
        connection.Execute(@"
            UPDATE mail_messages SET parts = 0
            WHERE coalesce(attachments, '[]') = '[]' AND (
                   (body_text IS NULL AND body_html IS NULL AND body_html_z IS NULL)
                OR (body_html IS NULL AND body_html_z IS NULL AND size > 20000)
                OR size - 1.4 * (7 * coalesce(length(body_html_z), 0) + coalesce(length(body_html), 0) + coalesce(length(body_text), 0)) > 50000);
            CREATE INDEX IF NOT EXISTS ix_mail_messages_parts ON mail_messages(account_id) WHERE parts = 0;");
    }

    // Pinned conversations: kept on top of the list until unpinned. A
    // conversation has no row of its own (it is its messages' thread_id), so
    // the pin is one; threads that merge keep it (MailRepository.InsertAsync).
    private static void ApplyUserV28(IDbConnection connection) => connection.Execute(@"
        CREATE TABLE IF NOT EXISTS mail_pins (
            thread_id TEXT PRIMARY KEY,
            pinned_at TEXT NOT NULL
        );");

    // Mail found by meaning (mail spec, decision 15): a vector per message in
    // vec_mail, keyed by its id, made in the background (EmbeddingBackfill) —
    // `embedded` marks the messages that have one, the partial index finds the
    // rest without a scan. `search_meta` says which model a workspace's
    // vectors come from: another model means all of them are made again.
    private static void ApplyUserV27(IDbConnection connection)
    {
        var cols = connection.Query<string>("SELECT name FROM pragma_table_info('mail_messages')").ToList();
        if (!cols.Contains("embedded"))
            connection.Execute("ALTER TABLE mail_messages ADD COLUMN embedded INTEGER NOT NULL DEFAULT 0;");
        connection.Execute(@"
            CREATE INDEX IF NOT EXISTS ix_mail_messages_unembedded ON mail_messages (sent_at) WHERE embedded = 0;
            CREATE VIRTUAL TABLE IF NOT EXISTS vec_mail USING vec0(
                id TEXT PRIMARY KEY,
                embedding FLOAT[384]
            );
            CREATE TABLE IF NOT EXISTS search_meta (
                key TEXT PRIMARY KEY,
                value TEXT
            );");
    }

    // Mail rules (mail spec, decision 11): conditions and actions as JSON;
    // every rule that matches applies, so there is no order.
    private static void ApplyUserV26(IDbConnection connection) => connection.Execute(@"
        CREATE TABLE IF NOT EXISTS mail_rules (
            id TEXT PRIMARY KEY,
            name TEXT NOT NULL,
            enabled INTEGER NOT NULL DEFAULT 1,
            match_all INTEGER NOT NULL DEFAULT 1,
            conditions TEXT NOT NULL DEFAULT '[]',
            add_tags TEXT NOT NULL DEFAULT '[]',
            archive INTEGER NOT NULL DEFAULT 0,
            mark_read INTEGER NOT NULL DEFAULT 0,
            created_by TEXT,
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL
        );");

    // Mail takes less room (2026-10-09). The HTML as sent is kept packed in
    // body_html_z (MailBodies, about a seventh); body_html stays for rows a
    // trash restore brings back from before. mail_fts becomes contentless:
    // it held a second copy of every subject, address list and text, and
    // search only ever matches against it (MATCH), never reads it back.
    // Rows are packed in chunks, each its own transaction, so the WAL stays
    // small; the room it frees is given back with one VACUUM. On a large
    // mailbox the first open after the update takes a few minutes.
    private static void ApplyUserV25(IDbConnection connection)
    {
        var cols = connection.Query<string>("SELECT name FROM pragma_table_info('mail_messages')").ToList();
        if (cols.Count == 0) return;   // a test DB without mail
        if (!cols.Contains("body_html_z")) connection.Execute("ALTER TABLE mail_messages ADD COLUMN body_html_z BLOB;");

        var pending = connection.Query<(long RowId, long Length)>(
            "SELECT rowid, length(body_html) FROM mail_messages WHERE body_html IS NOT NULL ORDER BY rowid").ToList();
        for (var i = 0; i < pending.Count;)
        {
            // At most 500 rows or 32 MB of text at a time.
            var chunk = new List<long>();
            long chars = 0;
            while (i < pending.Count && chunk.Count < 500 && (chunk.Count == 0 || chars + pending[i].Length <= 32 << 20))
            {
                chars += pending[i].Length;
                chunk.Add(pending[i++].RowId);
            }
            using var tx = connection.BeginTransaction();
            var rows = connection.Query<(long RowId, string Html)>(
                "SELECT rowid, body_html FROM mail_messages WHERE rowid IN @chunk", new { chunk = chunk.ToArray() }, tx).ToList();
            var packed = new byte[]?[rows.Count];
            Parallel.For(0, rows.Count, n => packed[n] = MailBodies.Pack(rows[n].Html));
            for (var n = 0; n < rows.Count; n++)
                connection.Execute("UPDATE mail_messages SET body_html = NULL, body_html_z = @z WHERE rowid = @rowId",
                    new { rowId = rows[n].RowId, z = packed[n] }, tx);
            tx.Commit();
        }

        var fts = connection.ExecuteScalar<string?>("SELECT sql FROM sqlite_master WHERE name = 'mail_fts'");
        if (fts is not null && !fts.Contains("contentless_delete", StringComparison.OrdinalIgnoreCase))
        {
            using var tx = connection.BeginTransaction();
            connection.Execute(@"
                DROP TABLE IF EXISTS mail_fts_new;
                CREATE VIRTUAL TABLE mail_fts_new USING fts5(subject, people, body, content='', contentless_delete=1);
                INSERT INTO mail_fts_new (rowid, subject, people, body) SELECT rowid, subject, people, body FROM mail_fts;
                DROP TABLE mail_fts;
                ALTER TABLE mail_fts_new RENAME TO mail_fts;", transaction: tx);
            tx.Commit();
        }

        var free = connection.ExecuteScalar<long>("PRAGMA freelist_count") * connection.ExecuteScalar<long>("PRAGMA page_size");
        if (free > 64L << 20)
        {
            connection.Execute("VACUUM");
            connection.Execute("PRAGMA wal_checkpoint(TRUNCATE)");
        }
    }

    // Mail phase 2 (mail spec, decisions 3, 12, 18): `archived` — a message
    // archived here that has no place to move from on the server (what was
    // sent: it stays in Sent, the conversation leaves the list); `sent_by` —
    // the API key that sent it; drafts, written in markdown, with their files
    // (uploaded or taken from Files: the bytes; a forwarded original: where it
    // is, fetched when the mail goes).
    private static void ApplyUserV24(IDbConnection connection)
    {
        var cols = connection.Query<string>("SELECT name FROM pragma_table_info('mail_messages')").ToList();
        if (!cols.Contains("archived")) connection.Execute("ALTER TABLE mail_messages ADD COLUMN archived INTEGER NOT NULL DEFAULT 0;");
        if (!cols.Contains("sent_by")) connection.Execute("ALTER TABLE mail_messages ADD COLUMN sent_by TEXT;");
        connection.Execute(@"
            CREATE TABLE IF NOT EXISTS mail_drafts (
                id TEXT PRIMARY KEY,
                account_id TEXT,
                kind TEXT NOT NULL DEFAULT 'new',
                ref_message_id TEXT,
                thread_id TEXT,
                to_list TEXT NOT NULL DEFAULT '[]',
                cc_list TEXT NOT NULL DEFAULT '[]',
                bcc_list TEXT NOT NULL DEFAULT '[]',
                subject TEXT NOT NULL DEFAULT '',
                body TEXT NOT NULL DEFAULT '',
                created_by TEXT,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_mail_drafts_thread ON mail_drafts (thread_id);
            CREATE TABLE IF NOT EXISTS mail_draft_files (
                draft_id TEXT NOT NULL,
                idx INTEGER NOT NULL,
                name TEXT NOT NULL,
                mime TEXT NOT NULL,
                size INTEGER NOT NULL,
                data BLOB,
                source_message_id TEXT,
                source_index INTEGER,
                PRIMARY KEY (draft_id, idx)
            );");
    }

    // Mail deleted only in Fishbowl (mail spec, decision 8): the sync never
    // brings it back. One row per message key (role '', uid 0) and one per
    // place it had on the server, so those UIDs aren't fetched again; a trash
    // restore removes them all and the next pass finds its places again.
    private static void ApplyUserV23(IDbConnection connection) =>
        connection.Execute(@"
            CREATE TABLE IF NOT EXISTS mail_tombstones (
                account_id TEXT NOT NULL,
                message_key TEXT NOT NULL,
                role TEXT NOT NULL DEFAULT '',
                uid INTEGER NOT NULL DEFAULT 0,
                created_at TEXT NOT NULL,
                PRIMARY KEY (account_id, message_key, role, uid)
            )");

    // Mail (spec 2026-10-07-mail-design): a workspace's accounts — the
    // password encrypted with the instance's Mail:CredentialKey — each synced
    // folder's state, one message per account and Message-ID with the places
    // it lies on the server (mail_locations), the references and addresses
    // threads and contacts are found by, and mail_fts (rowid = the message's).
    private static void ApplyUserV22(IDbConnection connection)
    {
        connection.Execute(@"
            CREATE TABLE IF NOT EXISTS mail_accounts (
                id TEXT PRIMARY KEY,
                name TEXT NOT NULL,
                address TEXT NOT NULL,
                display_name TEXT,
                aliases TEXT,
                provider TEXT NOT NULL,
                username TEXT NOT NULL,
                secret BLOB NOT NULL,
                imap_host TEXT NOT NULL,
                imap_port INTEGER NOT NULL,
                imap_security TEXT NOT NULL,
                smtp_host TEXT NOT NULL,
                smtp_port INTEGER NOT NULL,
                smtp_security TEXT NOT NULL,
                state TEXT NOT NULL DEFAULT 'new',
                last_error TEXT,
                last_sync_at TEXT,
                backfill_done INTEGER NOT NULL DEFAULT 0,
                created_by TEXT,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS mail_folders (
                account_id TEXT NOT NULL,
                role TEXT NOT NULL,
                name TEXT NOT NULL,
                uid_validity INTEGER NOT NULL,
                uid_next INTEGER NOT NULL,
                highest_modseq INTEGER,
                backfill_below INTEGER NOT NULL,
                PRIMARY KEY (account_id, role)
            );
            CREATE TABLE IF NOT EXISTS mail_messages (
                id TEXT PRIMARY KEY,
                account_id TEXT NOT NULL,
                message_key TEXT NOT NULL,
                thread_id TEXT NOT NULL,
                in_reply_to TEXT,
                refs TEXT,
                direction TEXT NOT NULL,
                state TEXT NOT NULL,
                from_name TEXT,
                from_address TEXT,
                to_list TEXT,
                cc_list TEXT,
                bcc_list TEXT,
                reply_to TEXT,
                subject TEXT,
                subject_key TEXT,
                sent_at TEXT NOT NULL,
                snippet TEXT,
                body_text TEXT,
                body_html TEXT,
                attachments TEXT,
                size INTEGER,
                seen INTEGER NOT NULL DEFAULT 0,
                flagged INTEGER NOT NULL DEFAULT 0,
                tags TEXT,
                list_id TEXT,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                UNIQUE (account_id, message_key)
            );
            CREATE INDEX IF NOT EXISTS ix_mail_messages_thread ON mail_messages(thread_id, sent_at);
            CREATE INDEX IF NOT EXISTS ix_mail_messages_sent ON mail_messages(sent_at DESC);
            CREATE INDEX IF NOT EXISTS ix_mail_messages_key ON mail_messages(message_key);
            CREATE INDEX IF NOT EXISTS ix_mail_messages_subject ON mail_messages(subject_key, sent_at);
            CREATE TABLE IF NOT EXISTS mail_locations (
                message_id TEXT NOT NULL,
                account_id TEXT NOT NULL,
                role TEXT NOT NULL,
                uid INTEGER NOT NULL,
                PRIMARY KEY (account_id, role, uid)
            );
            CREATE INDEX IF NOT EXISTS ix_mail_locations_message ON mail_locations(message_id);
            CREATE TABLE IF NOT EXISTS mail_refs (
                message_id TEXT NOT NULL,
                ref TEXT NOT NULL,
                PRIMARY KEY (message_id, ref)
            );
            CREATE INDEX IF NOT EXISTS ix_mail_refs_ref ON mail_refs(ref);
            CREATE TABLE IF NOT EXISTS mail_addresses (
                message_id TEXT NOT NULL,
                address TEXT NOT NULL,
                field TEXT NOT NULL,
                PRIMARY KEY (message_id, address, field)
            );
            CREATE INDEX IF NOT EXISTS ix_mail_addresses_address ON mail_addresses(address);
            CREATE VIRTUAL TABLE IF NOT EXISTS mail_fts USING fts5(subject, people, body);");
    }

    // Every event, todo and contact gets an iCalendar / vCard UID (sync spec,
    // 2026-10-06): "<id>@fishbowl" for the rows there are, unique per table.
    // Idempotent: a column that is there stays, a set uid isn't touched.
    private static void ApplyUserV21(IDbConnection connection)
    {
        foreach (var table in new[] { "events", "todos", "contacts" })
        {
            var cols = connection.Query<string>($"SELECT name FROM pragma_table_info('{table}')").ToList();
            if (cols.Count == 0) continue;   // a test DB without the table
            if (!cols.Contains("uid")) connection.Execute($"ALTER TABLE {table} ADD COLUMN uid TEXT;");
            connection.Execute($"UPDATE {table} SET uid = id || '@fishbowl' WHERE uid IS NULL OR uid = '';");
            connection.Execute($"CREATE UNIQUE INDEX IF NOT EXISTS ux_{table}_uid ON {table}(uid);");
        }
    }

    // notes_fts holds no secret text (NoteRepository.FtsContent). Rows
    // written before were indexed with the raw content, so a `:::secret`
    // block stored in the clear made its note findable by the secret: those
    // rows are indexed again, stripped. Idempotent — a stripped row has no
    // block left to strip.
    private static void ApplyUserV20(IDbConnection connection)
    {
        using var tx = connection.BeginTransaction();
        var hasFts = connection.ExecuteScalar<long>(
            "SELECT COUNT(*) FROM sqlite_master WHERE name IN ('notes', 'notes_fts')", transaction: tx) == 2;
        if (hasFts)
        {
            var rows = connection.Query<(long RowId, string? Content)>(
                "SELECT rowid, content FROM notes", transaction: tx).ToList();
            foreach (var (rowId, content) in rows)
            {
                if (!SecretStripper.ContainsSecret(content)) continue;
                connection.Execute("UPDATE notes_fts SET content = @content WHERE rowid = @rowId",
                    new { rowId, content = SecretStripper.Strip(content) }, transaction: tx);
            }
        }
        tx.Commit();
    }

    // Contacts become persons and organisations with one vCard-based field
    // set (space-apps spec, phase 6). The single email/phone stay as "the
    // first one" and seed the new lists.
    private static void ApplyUserV18(IDbConnection connection)
    {
        var cols = connection.Query<string>("SELECT name FROM pragma_table_info('contacts')").ToList();
        if (cols.Count == 0) return;   // a test DB that never had contacts
        void Add(string name, string type)
        {
            if (!cols.Contains(name)) connection.Execute($"ALTER TABLE contacts ADD COLUMN {name} {type};");
        }
        Add("kind", "TEXT NOT NULL DEFAULT 'person'");
        foreach (var c in new[] { "salutation", "honorific", "first_name", "last_name", "organisation_id", "role", "birthday",
                     "legal_form", "industry", "customer_number", "vat_id", "tax_number", "trade_register",
                     "emails", "phones", "addresses", "website", "iban", "bic", "account_holder", "language", "tags", "photo" })
            Add(c, "TEXT");
        connection.Execute(@"
            UPDATE contacts SET emails = json_array(json_object('label', NULL, 'value', email))
                WHERE emails IS NULL AND email IS NOT NULL AND email <> '';
            UPDATE contacts SET phones = json_array(json_object('label', NULL, 'value', phone))
                WHERE phones IS NULL AND phone IS NOT NULL AND phone <> '';
            CREATE INDEX IF NOT EXISTS idx_contacts_organisation ON contacts(organisation_id);");
    }

    // A space's error store for its own apps (AppErrors): the newest few
    // hundred, newest first. Personal DBs get the table too (one schema).
    private static void ApplyUserV17(IDbConnection connection)
    {
        connection.Execute(@"
            CREATE TABLE IF NOT EXISTS app_errors (
                id TEXT PRIMARY KEY,
                at TEXT NOT NULL,
                app TEXT NOT NULL,
                kind TEXT NOT NULL,
                message TEXT NOT NULL,
                detail TEXT,
                user_id TEXT
            );
            CREATE INDEX IF NOT EXISTS ix_app_errors_at ON app_errors(at DESC);
            CREATE INDEX IF NOT EXISTS ix_app_errors_app ON app_errors(app, kind, at);");
    }

    // Tiles have a default size per app now (the housekeeping ones start
    // small). Until then every tile write stored the size it showed, so a
    // stored "medium" was never a choice — it goes back to "the default".
    private static void ApplyUserV16(IDbConnection connection)
    {
        connection.Execute("UPDATE desktop_tiles SET size = NULL WHERE size = 'medium';");
    }

    // Searchable table columns: a row of a table with searchable columns is
    // indexed by its title + those values — full text in rows_fts, a vector
    // in vec_rows — keyed "<table>/<row id>". Same model, same 70/30 blend
    // as notes (TableRepository.SearchAsync).
    private void ApplyUserV15(IDbConnection connection)
    {
        var cols = connection.Query<string>("SELECT name FROM pragma_table_info('db_columns')").ToList();
        if (!cols.Contains("searchable"))
            connection.Execute("ALTER TABLE db_columns ADD COLUMN searchable INTEGER NOT NULL DEFAULT 0;");
        connection.Execute(@"
            CREATE VIRTUAL TABLE IF NOT EXISTS rows_fts USING fts5(row_key UNINDEXED, text);
            CREATE VIRTUAL TABLE IF NOT EXISTS vec_rows USING vec0(
                id TEXT PRIMARY KEY,
                embedding FLOAT[384]
            );");
    }

    // Space tables (space-apps spec, phase 3): what a space's own tables are
    // — their description, the columns' types, options and links. The rows
    // live in t_<name> tables (Fishbowl.Data.Tables.TableRepository). The
    // same schema as every context DB; only spaces use it.
    private void ApplyUserV14(IDbConnection connection)
    {
        connection.Execute(@"
            CREATE TABLE IF NOT EXISTS db_tables (
                name         TEXT PRIMARY KEY,
                description  TEXT,
                own_rows     INTEGER NOT NULL DEFAULT 0,
                created_by   TEXT,
                created_at   TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS db_columns (
                table_name    TEXT NOT NULL,
                name          TEXT NOT NULL,
                kind          TEXT NOT NULL,
                description   TEXT,
                required      INTEGER NOT NULL DEFAULT 0,
                default_value TEXT,
                is_unique     INTEGER NOT NULL DEFAULT 0,
                options       TEXT,
                multiple      INTEGER NOT NULL DEFAULT 0,
                link_target   TEXT,
                position      INTEGER NOT NULL,
                PRIMARY KEY (table_name, name)
            );
            CREATE INDEX IF NOT EXISTS idx_db_columns_link ON db_columns(link_target);");
    }

    // One trash for everything (space-apps spec, decision 13): a deleted
    // note, todo, event or contact leaves its row as a JSON snapshot here —
    // the row itself is really gone, so unique values are free again.
    // Restore puts the snapshot back or refuses. Files keep their own
    // file_trash (the bytes live on disk); the Trash app shows both.
    private void ApplyUserV13(IDbConnection connection)
    {
        connection.Execute(@"
            CREATE TABLE IF NOT EXISTS trash (
                id          TEXT PRIMARY KEY,
                kind        TEXT NOT NULL,
                item_id     TEXT NOT NULL,
                title       TEXT,
                data        TEXT NOT NULL,
                deleted_by  TEXT,
                deleted_at  TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_trash_deleted_at ON trash(deleted_at);");
    }

    private void EnsureSystemInitialized(IDbConnection connection)
    {
        var version = connection.ExecuteScalar<long>("PRAGMA user_version");

        if (version < 1)
        {
            ApplySystemInitialSchema(connection);
            connection.Execute("PRAGMA user_version = 1");
            _logger.LogInformation("Applied system schema v1");
            version = 1;
        }

        if (version < 2)
        {
            ApplySystemV2(connection);
            connection.Execute("PRAGMA user_version = 2");
            _logger.LogInformation("Applied system schema v2");
            version = 2;
        }

        if (version < 3)
        {
            ApplySystemV3(connection);
            connection.Execute("PRAGMA user_version = 3");
            _logger.LogInformation("Applied system schema v3");
            version = 3;
        }

        if (version < 4)
        {
            ApplySystemV4(connection);
            connection.Execute("PRAGMA user_version = 4");
            _logger.LogInformation("Applied system schema v4");
            version = 4;
        }

        if (version < 5)
        {
            ApplySystemV5(connection);
            connection.Execute("PRAGMA user_version = 5");
            _logger.LogInformation("Applied system schema v5");
            version = 5;
        }

        if (version < 6)
        {
            ApplySystemV6(connection);
            connection.Execute("PRAGMA user_version = 6");
            _logger.LogInformation("Applied system schema v6");
            version = 6;
        }

        if (version < 7)
        {
            ApplySystemV7(connection);
            connection.Execute("PRAGMA user_version = 7");
            _logger.LogInformation("Applied system schema v7");
            version = 7;
        }

        if (version < 8)
        {
            ApplySystemV8(connection);
            connection.Execute("PRAGMA user_version = 8");
            _logger.LogInformation("Applied system schema v8");
            version = 8;
        }

        if (version < 9)
        {
            ApplySystemV9(connection);
            connection.Execute("PRAGMA user_version = 9");
            _logger.LogInformation("Applied system schema v9");
            version = 9;
        }

        if (version < 10)
        {
            ApplySystemV10(connection);
            connection.Execute("PRAGMA user_version = 10");
            _logger.LogInformation("Applied system schema v10");
            version = 10;
        }

        if (version < 11)
        {
            ApplySystemV11(connection);
            connection.Execute("PRAGMA user_version = 11");
            _logger.LogInformation("Applied system schema v11");
            version = 11;
        }

        if (version < 12)
        {
            ApplySystemV12(connection);
            connection.Execute("PRAGMA user_version = 12");
            _logger.LogInformation("Applied system schema v12");
            version = 12;
        }

        if (version < 13)
        {
            ApplySystemV13(connection);
            connection.Execute("PRAGMA user_version = 13");
            _logger.LogInformation("Applied system schema v13");
            version = 13;
        }

        if (version < 14)
        {
            ApplySystemV14(connection);
            connection.Execute("PRAGMA user_version = 14");
            _logger.LogInformation("Applied system schema v14");
            version = 14;
        }

        if (version < 15)
        {
            ApplySystemV15(connection);
            connection.Execute("PRAGMA user_version = 15");
            _logger.LogInformation("Applied system schema v15");
            version = 15;
        }

        if (version < 16)
        {
            ApplySystemV16(connection);
            connection.Execute("PRAGMA user_version = 16");
            _logger.LogInformation("Applied system schema v16");
            version = 16;
        }

        if (version < 17)
        {
            ApplySystemV17(connection);
            connection.Execute("PRAGMA user_version = 17");
            _logger.LogInformation("Applied system schema v17");
            version = 17;
        }

        if (version < 18)
        {
            ApplySystemV18(connection);
            connection.Execute("PRAGMA user_version = 18");
            _logger.LogInformation("Applied system schema v18");
        }
    }

    // Calendar subscription links (sync spec, phase 1): a workspace's events
    // as /feeds/<token>.ics; only the token's SHA-256 is kept.
    private static void ApplySystemV18(IDbConnection connection)
    {
        connection.Execute(@"
            CREATE TABLE IF NOT EXISTS calendar_feeds (
                id           TEXT PRIMARY KEY,
                token_hash   TEXT NOT NULL UNIQUE,
                context_type TEXT NOT NULL,
                context_id   TEXT NOT NULL,
                created_by   TEXT NOT NULL,
                created_at   TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_calendar_feeds_context ON calendar_feeds(context_type, context_id, created_by);");
    }

    // OAuth for MCP clients (space-apps spec phase 7, claude.ai connectors):
    // dynamically registered clients and one-time authorization codes (only
    // the code's SHA-256 is kept). The access token is an ordinary API key.
    private static void ApplySystemV17(IDbConnection connection)
    {
        connection.Execute(@"
            CREATE TABLE IF NOT EXISTS oauth_clients (
                client_id     TEXT PRIMARY KEY,
                name          TEXT NOT NULL,
                redirect_uris TEXT NOT NULL,
                created_at    TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS oauth_codes (
                code_hash      TEXT PRIMARY KEY,
                client_id      TEXT NOT NULL,
                user_id        TEXT NOT NULL,
                context_type   TEXT NOT NULL,
                context_id     TEXT NOT NULL,
                scopes         TEXT NOT NULL,
                redirect_uri   TEXT NOT NULL,
                code_challenge TEXT NOT NULL,
                expires_at     TEXT NOT NULL,
                used           INTEGER NOT NULL DEFAULT 0
            );");
    }

    // A space owner's choice: messages from the space's apps reach chat with
    // their text (default: a fixed line without it).
    private void ApplySystemV16(IDbConnection connection)
    {
        var cols = connection.Query<string>("SELECT name FROM pragma_table_info('spaces')").ToList();
        if (cols.Count > 0 && !cols.Contains("app_message_text"))
            connection.Execute("ALTER TABLE spaces ADD COLUMN app_message_text INTEGER NOT NULL DEFAULT 0;");
    }

    // A session stamp per account: every password change rotates it, and the
    // request gate ends cookie sessions that carry an older one. NULL (never
    // rotated) leaves existing sessions alone.
    private void ApplySystemV15(IDbConnection connection)
    {
        var cols = connection.Query<string>("SELECT name FROM pragma_table_info('users')").ToList();
        if (!cols.Contains("session_stamp"))
            connection.Execute("ALTER TABLE users ADD COLUMN session_stamp TEXT;");
    }

    // Space roles become a staircase (space-apps spec § Roles): 'readonly' is
    // renamed 'reader' and 'designer' joins between member and admin. SQLite
    // can't alter a CHECK, so the table is rebuilt. Plus invitation links:
    // one-time, expiring, with a role; only the token's SHA-256 is stored.
    private void ApplySystemV14(IDbConnection connection)
    {
        using var tx = connection.BeginTransaction();
        var hasMembers = connection.ExecuteScalar<long>(
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'space_members'", transaction: tx) > 0;
        // (Every real system.db has it since v2; only trimmed test fixtures don't.)
        if (hasMembers)
            connection.Execute(@"
            CREATE TABLE space_members_new (
                space_id   TEXT NOT NULL REFERENCES spaces(id),
                user_id    TEXT NOT NULL REFERENCES users(id),
                role       TEXT NOT NULL CHECK(role IN ('reader','member','designer','admin','owner')),
                joined_at  TEXT NOT NULL,
                PRIMARY KEY (space_id, user_id)
            );
            INSERT INTO space_members_new(space_id, user_id, role, joined_at)
                SELECT space_id, user_id, CASE role WHEN 'readonly' THEN 'reader' ELSE role END, joined_at
                FROM space_members;
            DROP TABLE space_members;
            ALTER TABLE space_members_new RENAME TO space_members;
            CREATE INDEX IF NOT EXISTS idx_space_members_user ON space_members(user_id);", transaction: tx);
        connection.Execute(@"
            CREATE TABLE IF NOT EXISTS space_invites (
                id          TEXT PRIMARY KEY,
                space_id    TEXT NOT NULL,
                token_hash  TEXT NOT NULL UNIQUE,
                role        TEXT NOT NULL CHECK(role IN ('reader','member','designer','admin')),
                created_by  TEXT NOT NULL,
                created_at  TEXT NOT NULL,
                expires_at  TEXT NOT NULL,
                used_by     TEXT,
                used_at     TEXT
            );
            CREATE INDEX IF NOT EXISTS idx_space_invites_space ON space_invites(space_id);", transaction: tx);
        tx.Commit();
    }

    // UI language: a Languages code ("en", "de") or NULL = automatic (the
    // browser's language when there is a table for it, else English).
    private void ApplySystemV13(IDbConnection connection)
    {
        var cols = connection.Query<string>("SELECT name FROM pragma_table_info('users')").ToList();
        if (!cols.Contains("language"))
            connection.Execute("ALTER TABLE users ADD COLUMN language TEXT;");
    }

    // Admin A3: deleted accounts leave a tombstone (id + when, nothing else).
    // The request gate refuses a session that outlived the delete, and the
    // factory won't create a personal DB for the id again.
    private void ApplySystemV12(IDbConnection connection)
    {
        connection.Execute(@"
            CREATE TABLE IF NOT EXISTS deleted_users (
                id          TEXT PRIMARY KEY,
                deleted_at  TEXT NOT NULL
            );");
    }

    private void ApplyUserInitialSchema(IDbConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        try
        {
            // Notes
            connection.Execute(@"
                CREATE TABLE IF NOT EXISTS notes (
                    id          TEXT PRIMARY KEY,
                    title       TEXT NOT NULL,
                    content     TEXT,
                    content_secret BLOB,
                    type        TEXT NOT NULL DEFAULT 'note',
                    tags        TEXT,
                    created_by  TEXT NOT NULL,
                    created_at  TEXT NOT NULL,
                    updated_at  TEXT NOT NULL,
                    pinned      INTEGER DEFAULT 0,
                    archived    INTEGER DEFAULT 0
                );", transaction: transaction);

            // Events
            connection.Execute(@"
                CREATE TABLE IF NOT EXISTS events (
                    id              TEXT PRIMARY KEY,
                    title           TEXT NOT NULL,
                    description     TEXT,
                    start_at        TEXT NOT NULL,
                    end_at          TEXT,
                    all_day         INTEGER DEFAULT 0,
                    rrule           TEXT,
                    location        TEXT,
                    reminder_minutes INTEGER,
                    external_id     TEXT,
                    external_source TEXT,
                    created_by      TEXT NOT NULL,
                    created_at      TEXT NOT NULL,
                    updated_at      TEXT NOT NULL
                );", transaction: transaction);

            // Sync Sources
            connection.Execute(@"
                CREATE TABLE IF NOT EXISTS sync_sources (
                    id          TEXT PRIMARY KEY,
                    type        TEXT NOT NULL,
                    config      TEXT NOT NULL,
                    last_synced TEXT,
                    enabled     INTEGER DEFAULT 1
                );", transaction: transaction);

            // Reminders
            connection.Execute(@"
                CREATE TABLE IF NOT EXISTS reminders (
                    id            TEXT PRIMARY KEY,
                    event_id      TEXT NOT NULL REFERENCES events(id),
                    scheduled_at  TEXT NOT NULL,
                    sent_at       TEXT,
                    channel_type  TEXT NOT NULL,
                    channel_id    TEXT NOT NULL
                );", transaction: transaction);

            // Todos
            connection.Execute(@"
                CREATE TABLE IF NOT EXISTS todos (
                    id            TEXT PRIMARY KEY,
                    title         TEXT NOT NULL,
                    description   TEXT,
                    due_at        TEXT,
                    reminder_at   TEXT,
                    source        TEXT,
                    created_by    TEXT NOT NULL,
                    created_at    TEXT NOT NULL,
                    updated_at    TEXT NOT NULL,
                    completed_at  TEXT
                );", transaction: transaction);

            // FTS
            connection.Execute(@"
                CREATE VIRTUAL TABLE IF NOT EXISTS notes_fts USING fts5(
                    title,
                    content,
                    tags
                );", transaction: transaction);

            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    private void ApplyUserV2(IDbConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        try
        {
            // Tag metadata: notes still hold tag *names* in their JSON `tags`
            // column; this table adds per-tag presentation (color slot) and
            // makes "list all tags" cheap.
            connection.Execute(@"
                CREATE TABLE IF NOT EXISTS tags (
                    name        TEXT PRIMARY KEY,
                    color       TEXT NOT NULL,
                    created_at  TEXT NOT NULL
                );", transaction: transaction);

            // Backfill from existing notes' JSON tags arrays so v1 users keep
            // the tags they already have and get deterministic default colors.
            var existing = connection.Query<string>(
                @"SELECT DISTINCT je.value
                  FROM notes, json_each(notes.tags) je
                  WHERE je.value IS NOT NULL AND je.value != ''",
                transaction: transaction).ToList();

            var now = DateTime.UtcNow.ToString("o");
            foreach (var name in existing)
            {
                connection.Execute(
                    "INSERT OR IGNORE INTO tags(name, color, created_at) VALUES (@name, @color, @createdAt)",
                    new { name, color = TagPalette.DefaultFor(name), createdAt = now },
                    transaction: transaction);
            }

            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    private void ApplyUserV3(IDbConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        try
        {
            // Three independent per-tag flags (see Fishbowl.Core.Util.SystemTags):
            //  is_system       — name is load-bearing; rename/delete rejected.
            //  user_assignable — UI dropdown offers this tag to pick. When 0,
            //                    only system/MCP writes can attach it to a note.
            //  user_removable  — fb-tag-chip renders a × for this tag. When 0,
            //                    the tag is locked onto whatever note holds it.
            AddColumnIfMissing(connection, transaction, "tags", "is_system", "INTEGER NOT NULL DEFAULT 0");
            AddColumnIfMissing(connection, transaction, "tags", "user_assignable", "INTEGER NOT NULL DEFAULT 1");
            AddColumnIfMissing(connection, transaction, "tags", "user_removable", "INTEGER NOT NULL DEFAULT 1");

            ReconcileSystemTagRows(connection, transaction);
            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    // sqlite-vec virtual table — one row per note, 384-dim float embedding
    // (MiniLM-L6-v2 output size). `id` mirrors `notes.id` so joins are direct.
    // No backfill here: existing notes embed lazily on next write, or in bulk
    // via the Settings "re-index all" action.
    private void ApplyUserV4(IDbConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        try
        {
            connection.Execute(@"
                CREATE VIRTUAL TABLE IF NOT EXISTS vec_notes USING vec0(
                    id TEXT PRIMARY KEY,
                    embedding FLOAT[384]
                );", transaction: transaction);

            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    // Contacts: CONCEPT.md § Contacts — "Not an address book. A living
    // record of the people who matter." Stored in the same user/team DB
    // so the "one file = one context" invariant holds. FTS follows the
    // notes_fts pattern (plain FTS5, rowid mirrored manually by the repo
    // — no external-content FTS, so we stay flexible on schema changes).
    // Secret blocks deliberately don't exist here: there's no encrypted
    // column on contacts, hence no stripping layer.
    private void ApplyUserV5(IDbConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        try
        {
            connection.Execute(@"
                CREATE TABLE IF NOT EXISTS contacts (
                    id          TEXT PRIMARY KEY,
                    name        TEXT NOT NULL,
                    email       TEXT,
                    phone       TEXT,
                    notes       TEXT,
                    archived    INTEGER DEFAULT 0,
                    created_by  TEXT NOT NULL,
                    created_at  TEXT NOT NULL,
                    updated_at  TEXT NOT NULL
                );", transaction: transaction);

            // Lowercase-name index for stable alphabetical list ordering.
            connection.Execute(@"
                CREATE INDEX IF NOT EXISTS idx_contacts_name_lower
                ON contacts(LOWER(name));", transaction: transaction);

            connection.Execute(@"
                CREATE VIRTUAL TABLE IF NOT EXISTS contacts_fts USING fts5(
                    name, email, phone, notes
                );", transaction: transaction);

            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    // Apps registry: per-owner index of Apps owned by this user/team. The
    // App's own data lives in `<owner-folder>/apps/<id>/app.db` whose schema
    // is owner-defined (Fishbowl.Data.Repositories.AppSchemaRepository).
    // Slug is unique within the owner — two owners may both have an app
    // called `todos`. Name is human-readable display only.
    private void ApplyUserV6(IDbConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        try
        {
            connection.Execute(@"
                CREATE TABLE IF NOT EXISTS apps (
                    id          TEXT PRIMARY KEY,
                    slug        TEXT NOT NULL UNIQUE,
                    name        TEXT NOT NULL,
                    created_by  TEXT NOT NULL,
                    created_at  TEXT NOT NULL
                );", transaction: transaction);

            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    // Secret vault v2 (docs/superpowers/specs/2026-09-25-secret-vault-design.md):
    // wrapped copies of the context's vault key, one row per way to unlock it.
    // Lives in the context DB, not system.db, so a user/space folder carries
    // its vault along on cold import.
    private void ApplyUserV7(IDbConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        try
        {
            connection.Execute(@"
                CREATE TABLE IF NOT EXISTS vault_keyslots (
                    id             TEXT PRIMARY KEY,
                    kind           TEXT NOT NULL CHECK (kind IN ('passphrase', 'recovery', 'passkey')),
                    label          TEXT NOT NULL DEFAULT '',
                    kdf            TEXT NOT NULL,
                    credential_id  TEXT,
                    wrapped_key    BLOB NOT NULL,
                    created_at     TEXT NOT NULL,
                    last_used_at   TEXT
                );", transaction: transaction);

            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    // Idempotent: runs once on a DB still at v3, before v4. Safe because it
    // only touches system-tagged rows and reconciles them against the current
    // SystemTags.Seeds. Drops the `is_system` flag from any stale reserved
    // names that were seeded by an earlier v3 iteration — they become regular
    // user tags that can be renamed/deleted normally.
    private void ReconcileUserV3(IDbConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        try
        {
            // If a pre-reshape v3 only added `is_system`, fill in the other two.
            AddColumnIfMissing(connection, transaction, "tags", "user_assignable", "INTEGER NOT NULL DEFAULT 1");
            AddColumnIfMissing(connection, transaction, "tags", "user_removable", "INTEGER NOT NULL DEFAULT 1");

            ReconcileSystemTagRows(connection, transaction);
            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    private static void AddColumnIfMissing(
        IDbConnection connection, IDbTransaction? tx, string table, string column, string ddlType)
    {
        var exists = connection.ExecuteScalar<long>(
            $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = @col",
            new { col = column }, transaction: tx);
        if (exists == 0)
        {
            connection.Execute($"ALTER TABLE {table} ADD COLUMN {column} {ddlType}", transaction: tx);
        }
    }

    private static void ReconcileSystemTagRows(IDbConnection connection, IDbTransaction tx)
    {
        var now = DateTime.UtcNow.ToString("o");
        var reserved = Fishbowl.Core.Util.SystemTags.ReservedNames;

        // Demote any existing is_system rows whose names are no longer in the
        // reserved set (stale iteration artefacts become regular user tags).
        connection.Execute(@"
            UPDATE tags SET is_system = 0, user_assignable = 1, user_removable = 1
            WHERE is_system = 1 AND name NOT IN @reserved",
            new { reserved }, transaction: tx);

        // Upsert each current seed into the correct shape.
        foreach (var spec in Fishbowl.Core.Util.SystemTags.Seeds)
        {
            connection.Execute(
                @"INSERT OR IGNORE INTO tags(name, color, created_at, is_system, user_assignable, user_removable)
                  VALUES (@name, @color, @createdAt, 1, @assign, @remove)",
                new
                {
                    name = spec.Name,
                    color = spec.Color,
                    createdAt = now,
                    assign = spec.UserAssignable ? 1 : 0,
                    remove = spec.UserRemovable ? 1 : 0
                }, transaction: tx);
            connection.Execute(
                @"UPDATE tags SET is_system = 1, user_assignable = @assign, user_removable = @remove
                  WHERE name = @name",
                new
                {
                    name = spec.Name,
                    assign = spec.UserAssignable ? 1 : 0,
                    remove = spec.UserRemovable ? 1 : 0
                }, transaction: tx);
        }
    }

    private void ApplySystemV2(IDbConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        try
        {
            // Teams: shared workspaces with their own fixed-schema .db file
            // under `fishbowl-data/teams/{id}/team.db`. Slug is URL-safe,
            // unique per-deployment (a single Fishbowl instance can't have
            // two teams named 'fishbowl-dev').
            connection.Execute(@"
                CREATE TABLE IF NOT EXISTS teams (
                    id          TEXT PRIMARY KEY,
                    slug        TEXT NOT NULL UNIQUE,
                    name        TEXT NOT NULL,
                    created_by  TEXT NOT NULL REFERENCES users(id),
                    created_at  TEXT NOT NULL
                );", transaction: transaction);

            // Membership + role. Composite PK = (team, user). CHECK constraint
            // mirrors the SpaceRole enum in Fishbowl.Core.Models — keep the two
            // in sync. (Historical v2 DDL: created as team_members here, renamed
            // to space_members in v8 — see ApplySystemV8.)
            connection.Execute(@"
                CREATE TABLE IF NOT EXISTS team_members (
                    team_id    TEXT NOT NULL REFERENCES teams(id),
                    user_id    TEXT NOT NULL REFERENCES users(id),
                    role       TEXT NOT NULL CHECK(role IN ('readonly','member','admin','owner')),
                    joined_at  TEXT NOT NULL,
                    PRIMARY KEY (team_id, user_id)
                );", transaction: transaction);

            // Hot-path queries: "what teams am I in?" and "is this user in
            // this team?". The composite PK covers team-side lookups; this
            // index covers user-side lookups.
            connection.Execute(
                "CREATE INDEX IF NOT EXISTS idx_team_members_user ON team_members(user_id)",
                transaction: transaction);

            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    private void ApplySystemV3(IDbConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        try
        {
            // Bearer tokens minted by users to authenticate programmatic
            // clients (Claude Code, curl, etc). `key_hash` stores SHA-256 of
            // the raw token; `key_prefix` is the first 12 chars of the raw
            // token (covers "fb_live_" + 4 random chars) and backs the index
            // that narrows candidates before the constant-time compare.
            // `scopes` is a JSON array — handler in Fishbowl.Data.Dapper
            // keeps List<string> ↔ JSON round-tripping transparent.
            connection.Execute(@"
                CREATE TABLE IF NOT EXISTS api_keys (
                    id            TEXT PRIMARY KEY,
                    user_id       TEXT NOT NULL REFERENCES users(id),
                    context_type  TEXT NOT NULL CHECK(context_type IN ('user','team')),
                    context_id    TEXT NOT NULL,
                    name          TEXT NOT NULL,
                    key_hash      TEXT NOT NULL,
                    key_prefix    TEXT NOT NULL,
                    scopes        TEXT NOT NULL,
                    created_at    TEXT NOT NULL,
                    last_used_at  TEXT,
                    revoked_at    TEXT
                );", transaction: transaction);

            // Partial index — only live keys. Revoked keys stay in the table
            // for audit but don't pollute the lookup hot path.
            connection.Execute(
                "CREATE INDEX IF NOT EXISTS idx_api_keys_prefix ON api_keys(key_prefix) WHERE revoked_at IS NULL",
                transaction: transaction);

            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    // Notification fan-out (CONCEPT.md § Notification Channels): one row per
    // (user, channel_type, channel_id). The bot stores DM channel IDs here on
    // first link; the future reminder engine reads this table to dispatch.
    // discord_link_codes is a one-shot redemption table — the web UI mints a
    // code, the user DMs `/link <code>` to the bot, the bot redeems it and
    // creates the user_mappings row. Codes expire after 10 minutes so a
    // forgotten code can't be re-used by whoever finds it on a screen.
    private void ApplySystemV4(IDbConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        try
        {
            connection.Execute(@"
                CREATE TABLE IF NOT EXISTS notification_channels (
                    id            TEXT PRIMARY KEY,
                    user_id       TEXT NOT NULL REFERENCES users(id),
                    channel_type  TEXT NOT NULL,
                    channel_id    TEXT NOT NULL,
                    enabled       INTEGER NOT NULL DEFAULT 1,
                    created_at    TEXT NOT NULL,
                    UNIQUE (user_id, channel_type)
                );", transaction: transaction);

            connection.Execute(
                "CREATE INDEX IF NOT EXISTS idx_notif_channels_user ON notification_channels(user_id)",
                transaction: transaction);

            connection.Execute(@"
                CREATE TABLE IF NOT EXISTS discord_link_codes (
                    code         TEXT PRIMARY KEY,
                    user_id      TEXT NOT NULL REFERENCES users(id),
                    created_at   TEXT NOT NULL,
                    expires_at   TEXT NOT NULL,
                    redeemed_at  TEXT
                );", transaction: transaction);

            connection.Execute(
                "CREATE INDEX IF NOT EXISTS idx_discord_link_codes_user ON discord_link_codes(user_id)",
                transaction: transaction);

            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    // Local username/password auth — alternative to Google OAuth so a LAN
    // install with no internet still has a working login. Hash + salt are
    // nullable: existing Google-mapped users have no password and that's
    // fine. `is_admin` flips the bit on the first user created (during setup
    // wizard) and on anyone explicitly promoted later — admin is required
    // to use the cold-DB-import endpoint.
    private void ApplySystemV5(IDbConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        try
        {
            AddColumnIfMissing(connection, transaction, "users", "password_hash", "TEXT");
            AddColumnIfMissing(connection, transaction, "users", "password_salt", "TEXT");
            AddColumnIfMissing(connection, transaction, "users", "is_admin", "INTEGER NOT NULL DEFAULT 0");

            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    // Forces a password change on next login. Admin-reset flow flips this on
    // when minting a temporary password the operator hands the user out-of-band
    // (chat / paper / yelling across the office). The successful change-password
    // call flips it off again. Avoids needing an SMTP server for password
    // reset on a self-hosted LAN install.
    private void ApplySystemV6(IDbConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        try
        {
            AddColumnIfMissing(connection, transaction, "users", "must_change_password",
                "INTEGER NOT NULL DEFAULT 0");
            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    // Apps platform — expands api_keys to support a third context type.
    // SQLite can't ALTER a CHECK constraint in-place, so the canonical
    // rename-via-shadow-table dance: build api_keys_new with the broader
    // CHECK, copy every existing row (owner pair NULL for legacy user/team
    // keys), drop the old table, rename. A compound CHECK pins the
    // (context_type='app') ↔ (owner_type IS NOT NULL AND owner_id IS NOT NULL)
    // invariant so a misfilled row can't sneak in.
    private void ApplySystemV7(IDbConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        try
        {
            connection.Execute(@"
                CREATE TABLE api_keys_new (
                    id            TEXT PRIMARY KEY,
                    user_id       TEXT NOT NULL REFERENCES users(id),
                    context_type  TEXT NOT NULL CHECK(context_type IN ('user','team','app')),
                    context_id    TEXT NOT NULL,
                    owner_type    TEXT     CHECK(owner_type IS NULL OR owner_type IN ('user','team')),
                    owner_id      TEXT,
                    name          TEXT NOT NULL,
                    key_hash      TEXT NOT NULL,
                    key_prefix    TEXT NOT NULL,
                    scopes        TEXT NOT NULL,
                    created_at    TEXT NOT NULL,
                    last_used_at  TEXT,
                    revoked_at    TEXT,
                    CHECK ((context_type = 'app') = (owner_type IS NOT NULL AND owner_id IS NOT NULL))
                );", transaction: transaction);

            connection.Execute(@"
                INSERT INTO api_keys_new
                  (id, user_id, context_type, context_id, owner_type, owner_id, name,
                   key_hash, key_prefix, scopes, created_at, last_used_at, revoked_at)
                SELECT id, user_id, context_type, context_id, NULL, NULL, name,
                       key_hash, key_prefix, scopes, created_at, last_used_at, revoked_at
                FROM api_keys;", transaction: transaction);

            connection.Execute("DROP TABLE api_keys;", transaction: transaction);
            connection.Execute("ALTER TABLE api_keys_new RENAME TO api_keys;", transaction: transaction);

            connection.Execute(
                "CREATE INDEX IF NOT EXISTS idx_api_keys_prefix ON api_keys(key_prefix) WHERE revoked_at IS NULL",
                transaction: transaction);

            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    // Team → Space rename. The sub-database primitive formerly called a "team"
    // is now a "space" (shared *or* solo). This renames the system.db tables
    // and rewrites the api_keys context discriminator. The on-disk folder move
    // (teams/ → spaces/) happens separately in MigrateTeamsFolderToSpaces.
    // Append-only migration: ApplySystemV2/V3/V7 still create the old-named
    // `teams`/`team_members` + old CHECK on fresh installs; this runs right
    // after and renames them, so fresh and upgraded DBs converge on the same
    // schema.
    private void ApplySystemV8(IDbConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        try
        {
            // Rename the tables. SQLite (legacy_alter_table off) auto-updates
            // the FK reference in team_members → spaces and the column's index.
            connection.Execute("ALTER TABLE teams RENAME TO spaces;", transaction: transaction);
            connection.Execute("ALTER TABLE team_members RENAME TO space_members;", transaction: transaction);
            connection.Execute("ALTER TABLE space_members RENAME COLUMN team_id TO space_id;", transaction: transaction);

            // The user-side membership index keeps its old name after a table
            // rename; drop + recreate under the new name for clarity.
            connection.Execute("DROP INDEX IF EXISTS idx_team_members_user;", transaction: transaction);
            connection.Execute(
                "CREATE INDEX IF NOT EXISTS idx_space_members_user ON space_members(user_id);",
                transaction: transaction);

            // api_keys can't have its CHECK constraints altered in place, so the
            // same shadow-table dance as V7: build the new table with 'space' in
            // both CHECK lists, copy every row rewriting the 'team' literal in
            // context_type and owner_type, drop + rename, recreate the index.
            connection.Execute(@"
                CREATE TABLE api_keys_new (
                    id            TEXT PRIMARY KEY,
                    user_id       TEXT NOT NULL REFERENCES users(id),
                    context_type  TEXT NOT NULL CHECK(context_type IN ('user','space','app')),
                    context_id    TEXT NOT NULL,
                    owner_type    TEXT     CHECK(owner_type IS NULL OR owner_type IN ('user','space')),
                    owner_id      TEXT,
                    name          TEXT NOT NULL,
                    key_hash      TEXT NOT NULL,
                    key_prefix    TEXT NOT NULL,
                    scopes        TEXT NOT NULL,
                    created_at    TEXT NOT NULL,
                    last_used_at  TEXT,
                    revoked_at    TEXT,
                    CHECK ((context_type = 'app') = (owner_type IS NOT NULL AND owner_id IS NOT NULL))
                );", transaction: transaction);

            connection.Execute(@"
                INSERT INTO api_keys_new
                  (id, user_id, context_type, context_id, owner_type, owner_id, name,
                   key_hash, key_prefix, scopes, created_at, last_used_at, revoked_at)
                SELECT id, user_id,
                       CASE context_type WHEN 'team' THEN 'space' ELSE context_type END,
                       context_id,
                       CASE owner_type   WHEN 'team' THEN 'space' ELSE owner_type   END,
                       owner_id, name,
                       key_hash, key_prefix, scopes, created_at, last_used_at, revoked_at
                FROM api_keys;", transaction: transaction);

            connection.Execute("DROP TABLE api_keys;", transaction: transaction);
            connection.Execute("ALTER TABLE api_keys_new RENAME TO api_keys;", transaction: transaction);

            connection.Execute(
                "CREATE INDEX IF NOT EXISTS idx_api_keys_prefix ON api_keys(key_prefix) WHERE revoked_at IS NULL",
                transaction: transaction);

            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    // V9: per-user and per-space display settings — a space's colour (shown
    // while you are in it), a user's personal accent (TagPalette slot names,
    // NULL = kit default) and a user's date & time format (DateFormats name,
    // NULL = ISO).
    private void ApplySystemV9(IDbConnection connection)
    {
        // Column by column, only when missing: user_version is bumped after
        // the commit, and a crash in between must not make every later open
        // fail with "duplicate column".
        using var transaction = connection.BeginTransaction();
        try
        {
            AddColumnIfMissing(connection, transaction, "spaces", "color", "TEXT");
            // The personal workspace's colour since 2026-10-18 (`personalColor`
            // on /me) — before, an accent over every workspace without one.
            AddColumnIfMissing(connection, transaction, "users", "accent", "TEXT");
            AddColumnIfMissing(connection, transaction, "users", "date_format", "TEXT");
            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    // User V8: todos.position — the user's own order (drag to reorder in the
    // todo list). REAL, so a move writes one row: the midpoint of its new
    // neighbours. Existing todos are numbered in creation order.
    private void ApplyUserV8(IDbConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        try
        {
            // A stub DB that only carries a version (migration fixtures) has
            // no todos table; there is nothing to number then.
            var hasTodos = connection.ExecuteScalar<long>(
                "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'todos'",
                transaction: transaction) > 0;
            if (!hasTodos) { transaction.Commit(); return; }
            // Already there: this ran and committed, and only the version
            // bump after it was lost (a crash in between) — the numbering
            // below went with the column.
            var hasPosition = connection.ExecuteScalar<long>(
                "SELECT COUNT(*) FROM pragma_table_info('todos') WHERE name = 'position'",
                transaction: transaction) > 0;
            if (hasPosition) { transaction.Commit(); return; }
            connection.Execute("ALTER TABLE todos ADD COLUMN position REAL;", transaction: transaction);
            connection.Execute(@"
                UPDATE todos SET position = (
                    SELECT COUNT(*) FROM todos t2
                    WHERE t2.created_at < todos.created_at
                       OR (t2.created_at = todos.created_at AND t2.id <= todos.id));",
                transaction: transaction);
            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    // User V9: the Files app (docs/superpowers/specs/2026-09-26-files-app-design.md).
    // The folder files/ beside this DB is the truth for names, tree and bytes;
    // these tables hold only what the file system can't: a rebuildable index
    // (reconcile baseline + sniffed type / hash cache), the change journal
    // (seq = sync cursor), trash bookkeeping and one state row.
    private void ApplyUserV9(IDbConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        try
        {
            connection.Execute(@"
                CREATE TABLE IF NOT EXISTS file_index (
                    path_key    TEXT PRIMARY KEY,
                    path        TEXT NOT NULL,
                    parent_key  TEXT NOT NULL,
                    kind        TEXT NOT NULL CHECK (kind IN ('file','folder','link')),
                    size        INTEGER,
                    mtime       TEXT,
                    sha256      TEXT,
                    mime        TEXT,
                    created_by  TEXT
                );
                CREATE INDEX IF NOT EXISTS ix_file_index_parent ON file_index (parent_key);

                CREATE TABLE IF NOT EXISTS file_changes (
                    seq         INTEGER PRIMARY KEY AUTOINCREMENT,
                    op          TEXT NOT NULL CHECK (op IN ('create','modify','move','delete')),
                    kind        TEXT NOT NULL CHECK (kind IN ('file','folder')),
                    path        TEXT NOT NULL,
                    old_path    TEXT,
                    size        INTEGER,
                    mtime       TEXT,
                    etag        TEXT,
                    sha256      TEXT,
                    trashed     INTEGER NOT NULL DEFAULT 0,
                    source      TEXT NOT NULL CHECK (source IN ('api','disk')),
                    actor       TEXT,
                    at          TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS file_trash (
                    id            TEXT PRIMARY KEY,
                    original_path TEXT NOT NULL,
                    kind          TEXT NOT NULL,
                    size          INTEGER NOT NULL,
                    deleted_at    TEXT NOT NULL,
                    deleted_by    TEXT
                );

                CREATE TABLE IF NOT EXISTS file_state (
                    id              INTEGER PRIMARY KEY CHECK (id = 1),
                    epoch           TEXT NOT NULL,
                    floor_seq       INTEGER NOT NULL DEFAULT 0,
                    case_sensitive  INTEGER NOT NULL,
                    last_scan_at    TEXT
                );", transaction: transaction);
            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    // User V10: the desktop (docs/superpowers/specs/2026-09-26-desktop-apps-design.md).
    // desktop_tiles holds the user's arrangement of built-in and installed
    // tiles; desktop_apps the apps installed into this workspace — the
    // manifest as read at install, the pinned entry hash (sandboxed only)
    // and the capabilities the owner granted. The server never fetches an
    // app: everything here was posted by the owner's browser.
    private void ApplyUserV10(IDbConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        try
        {
            connection.Execute(@"
                CREATE TABLE IF NOT EXISTS desktop_tiles (
                    key         TEXT PRIMARY KEY,
                    position    REAL,
                    size        TEXT,
                    color       TEXT,
                    hidden      INTEGER NOT NULL DEFAULT 0
                );

                CREATE TABLE IF NOT EXISTS desktop_apps (
                    id              TEXT PRIMARY KEY,
                    manifest_url    TEXT NOT NULL,
                    manifest        TEXT NOT NULL,
                    origin          TEXT NOT NULL,
                    entry_url       TEXT NOT NULL,
                    entry_integrity TEXT,
                    version         TEXT,
                    mode            TEXT NOT NULL CHECK (mode IN ('sandboxed','trusted')),
                    granted         TEXT NOT NULL DEFAULT '[]',
                    installed_at    TEXT NOT NULL,
                    updated_at      TEXT NOT NULL
                );", transaction: transaction);
            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    // v11: events.time_zone, the IANA zone the event was written in. A
    // recurring series expands in that zone's wall-clock time, so "every
    // Tuesday 18:00" stays 18:00 across DST. Null (older rows, API clients
    // that send none) keeps the pre-v11 UTC expansion.
    private void ApplyUserV11(IDbConnection connection)
    {
        // A hand-seeded test DB may have no events table at all; nothing to widen then.
        var cols = connection.Query<string>("SELECT name FROM pragma_table_info('events')").ToList();
        if (cols.Count > 0 && !cols.Contains("time_zone"))
            connection.Execute("ALTER TABLE events ADD COLUMN time_zone TEXT");
    }

    // V12: all-day events become dates. `start_date` / `end_date`
    // (`YYYY-MM-DD`, end exclusive, iCal style) on all_day rows; start_at /
    // end_at are rewritten to `<date>T00:00:00Z` anchors. Existing rows were
    // local midnight of their writer, stored as a UTC instant: the date is
    // that instant's local date in time_zone when the row has one (v11+),
    // else the +12 h rule (AllDayDates.DateOf); the length is the rounded
    // day count of end − start, at least one day (a missing or zero-length
    // end is one day). Idempotent: only rows without a start_date are touched.
    private void ApplyUserV12(IDbConnection connection)
    {
        var cols = connection.Query<string>("SELECT name FROM pragma_table_info('events')").ToList();
        if (cols.Count == 0) return;
        if (!cols.Contains("start_date"))
            connection.Execute("ALTER TABLE events ADD COLUMN start_date TEXT");
        if (!cols.Contains("end_date"))
            connection.Execute("ALTER TABLE events ADD COLUMN end_date TEXT");
        var hasZone = cols.Contains("time_zone");

        using var transaction = connection.BeginTransaction();
        var rows = connection.Query<(string Id, string StartAt, string? EndAt, string? TimeZone)>(
            $"SELECT id, start_at, end_at, {(hasZone ? "time_zone" : "NULL")} FROM events WHERE all_day = 1 AND start_date IS NULL",
            transaction: transaction).ToList();
        foreach (var r in rows)
        {
            if (!DateTime.TryParse(r.StartAt, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.RoundtripKind, out var start))
                continue;
            DateTime? end = DateTime.TryParse(r.EndAt, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out var e) ? e : null;
            var date = AllDayDates.DateOf(start, RRule.ResolveZone(r.TimeZone));
            var endDate = date.AddDays(AllDayDates.SpanDays(start, end));
            connection.Execute(@"
                UPDATE events SET start_date = @sd, end_date = @ed, start_at = @sa, end_at = @ea
                WHERE id = @id",
                new
                {
                    sd = AllDayDates.ToText(date),
                    ed = AllDayDates.ToText(endDate),
                    sa = AllDayDates.Anchor(date).ToString("o"),
                    ea = AllDayDates.Anchor(endDate).ToString("o"),
                    id = r.Id,
                }, transaction);
        }
        transaction.Commit();
    }

    // V10: how long the secret vault stays unlocked without a secret
    // operation (minutes; NULL = the default 15). A per-user setting, like
    // the accent: it follows the user to every device.
    private void ApplySystemV10(IDbConnection connection)
    {
        // Only when missing — a crash before the version bump re-runs this.
        AddColumnIfMissing(connection, null, "users", "vault_auto_lock_minutes", "INTEGER");
    }

    // V11: administration. Account state + approval + quota on users (every
    // existing row is active, so an upgrade locks nobody out), the system
    // inbox (`messages`, ids and numbers only) and the admin log
    // (`admin_audit`, ids only — never names, e-mail or values).
    private void ApplySystemV11(IDbConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        try
        {
            AddColumnIfMissing(connection, transaction, "users", "state", "TEXT NOT NULL DEFAULT 'active'");
            AddColumnIfMissing(connection, transaction, "users", "quota_bytes", "INTEGER");
            AddColumnIfMissing(connection, transaction, "users", "approved_by", "TEXT");
            AddColumnIfMissing(connection, transaction, "users", "approved_at", "TEXT");
            AddColumnIfMissing(connection, transaction, "users", "last_sign_in_at", "TEXT");

            connection.Execute(@"
                CREATE TABLE IF NOT EXISTS messages (
                    id            TEXT PRIMARY KEY,
                    recipient_id  TEXT NOT NULL,
                    kind          TEXT NOT NULL,
                    subject_type  TEXT,
                    subject_id    TEXT,
                    data          TEXT,
                    created_at    TEXT NOT NULL,
                    read_at       TEXT,
                    done_at       TEXT
                );", transaction: transaction);
            connection.Execute(
                "CREATE INDEX IF NOT EXISTS idx_messages_recipient ON messages(recipient_id, created_at);",
                transaction: transaction);
            connection.Execute(
                "CREATE INDEX IF NOT EXISTS idx_messages_subject ON messages(kind, subject_type, subject_id);",
                transaction: transaction);

            connection.Execute(@"
                CREATE TABLE IF NOT EXISTS admin_audit (
                    id           TEXT PRIMARY KEY,
                    actor_id     TEXT NOT NULL,
                    action       TEXT NOT NULL,
                    target_type  TEXT,
                    target_id    TEXT,
                    at           TEXT NOT NULL
                );", transaction: transaction);

            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    private void ApplySystemInitialSchema(IDbConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        try
        {
            connection.Execute(@"
                CREATE TABLE IF NOT EXISTS users (
                    id          TEXT PRIMARY KEY,
                    name        TEXT,
                    email       TEXT,
                    avatar_url  TEXT,
                    created_at  TEXT NOT NULL
                );", transaction: transaction);

            connection.Execute(@"
                CREATE TABLE IF NOT EXISTS user_mappings (
                    provider    TEXT NOT NULL,
                    provider_id TEXT NOT NULL,
                    user_id     TEXT NOT NULL REFERENCES users(id),
                    PRIMARY KEY (provider, provider_id)
                );", transaction: transaction);

            connection.Execute(@"
                CREATE TABLE IF NOT EXISTS system_config (
                    key         TEXT PRIMARY KEY,
                    value       TEXT,
                    updated_at  TEXT NOT NULL
                );", transaction: transaction);

            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }
}
