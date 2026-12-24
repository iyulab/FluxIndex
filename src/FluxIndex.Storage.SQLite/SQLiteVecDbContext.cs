using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Text.Json;
using System.Globalization;
using FluxIndex.Core.Application.Utilities;

namespace FluxIndex.Storage.SQLite;

/// <summary>
/// sqlite-vec 확장을 지원하는 SQLite 데이터베이스 컨텍스트
/// </summary>
public partial class SQLiteVecDbContext : DbContext
{
    private readonly SQLiteVecOptions _options;
    private readonly ISQLiteVecExtensionLoader _extensionLoader;
    private readonly ILogger<SQLiteVecDbContext> _logger;

    public SQLiteVecDbContext(
        DbContextOptions<SQLiteVecDbContext> options,
        IOptions<SQLiteVecOptions> sqliteOptions,
        ISQLiteVecExtensionLoader extensionLoader,
        ILogger<SQLiteVecDbContext> logger)
        : base(options)
    {
        _options = sqliteOptions.Value;
        _extensionLoader = extensionLoader;
        _logger = logger;

        // Every write rolls its whole transaction back when it fails, so the savepoint EF Core opens around SaveChanges
        // inside one is never used. It is not free: with temp_store = MEMORY (the default here) SQLite walks the savepoint's
        // journal from its start for every statement that fires a trigger, and a large delete grows with its square.
        Database.AutoSavepointsEnabled = false;
    }

    // 메타데이터 테이블 (기존 방식과 호환)
    public DbSet<VectorChunkEntity> VectorChunks { get; set; }

    // 레거시 테이블 (마이그레이션 중에만 사용)
    public DbSet<VectorEntity> LegacyVectors { get; set; }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // VectorChunkEntity 구성 (메타데이터만 저장, 벡터는 vec0 테이블에)
        modelBuilder.Entity<VectorChunkEntity>(entity =>
        {
            entity.ToTable("vector_chunks");

            entity.HasKey(e => e.Id);

            entity.Property(e => e.Id)
                .HasMaxLength(50)
                .IsRequired();

            entity.Property(e => e.DocumentId)
                .HasMaxLength(50)
                .IsRequired();

            entity.Property(e => e.Content)
                .IsRequired();

            // 메타데이터를 JSON으로 저장
            entity.Property(e => e.Metadata)
                .HasConversion(
                    new ValueConverter<Dictionary<string, object>, string>(
                        v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
                        v => MetadataValues.Deserialize(v)
                    ),
                    new ValueComparer<Dictionary<string, object>>(
                        (l, r) => JsonSerializer.Serialize(l) == JsonSerializer.Serialize(r),
                        v => v == null ? 0 : JsonSerializer.Serialize(v).GetHashCode(),
                        v => new Dictionary<string, object>(v ?? new())
                    )
                );

            entity.Property(e => e.CreatedAt)
                .HasDefaultValueSql("CURRENT_TIMESTAMP");

            // 인덱스
            entity.HasIndex(e => e.DocumentId);
            entity.HasIndex(e => e.ChunkIndex);
            entity.HasIndex(e => e.CreatedAt);
        });

        // 레거시 VectorEntity 구성 (마이그레이션 지원용)
        modelBuilder.Entity<VectorEntity>(entity =>
        {
            entity.ToTable("legacy_vectors");

            entity.HasKey(e => e.Id);

            entity.Property(e => e.Id)
                .HasMaxLength(50)
                .IsRequired();

            entity.Property(e => e.DocumentId)
                .HasMaxLength(50)
                .IsRequired();

            entity.Property(e => e.Content)
                .IsRequired();

            // 기존 방식: embedding을 JSON으로 저장
            entity.Property(e => e.Embedding)
                .HasConversion(
                    new ValueConverter<float[]?, string?>(
                        v => v != null ? JsonSerializer.Serialize(v, (JsonSerializerOptions?)null) : null,
                        v => !string.IsNullOrEmpty(v) ? JsonSerializer.Deserialize<float[]>(v, (JsonSerializerOptions?)null) : null
                    ),
                    new ValueComparer<float[]?>(
                        (l, r) => (l == null && r == null) || (l != null && r != null && l.SequenceEqual(r)),
                        v => v == null ? 0 : v.Aggregate(0, (acc, x) => HashCode.Combine(acc, x.GetHashCode())),
                        v => v == null ? null : v.ToArray()
                    )
                );

            entity.Property(e => e.Metadata)
                .HasConversion(
                    new ValueConverter<Dictionary<string, object>, string>(
                        v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
                        v => MetadataValues.Deserialize(v)
                    ),
                    new ValueComparer<Dictionary<string, object>>(
                        (l, r) => JsonSerializer.Serialize(l) == JsonSerializer.Serialize(r),
                        v => v == null ? 0 : JsonSerializer.Serialize(v).GetHashCode(),
                        v => new Dictionary<string, object>(v ?? new())
                    )
                );

            entity.HasIndex(e => e.DocumentId);
            entity.HasIndex(e => e.ChunkIndex);
        });
    }

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        base.OnConfiguring(optionsBuilder);

        if (_options.UseSQLiteVec)
        {
            // sqlite-vec 확장 사용 시 추가 설정
            optionsBuilder.LogTo(message => LogEfCoreSql(_logger, message));
        }
    }

    /// <summary>
    /// 데이터베이스 초기화 (sqlite-vec 확장 로드 및 vec0 테이블 생성)
    /// </summary>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            // Model tables per owned table (not EnsureCreated, which is a no-op once any table exists),
            // plus any nullable column the current model declares that an older database lacks — and
            // the backfill that gives those older rows a real value.
            SQLiteSchemaProvisioner.Provision(this);
            await TotalChunksBackfill.RunAsync(this, "vector_chunks", cancellationToken);
            await ChunkMetadataIndex.EnsureAsync(this, cancellationToken);

            if (_options.UseSQLiteVec)
            {
                await InitializeSQLiteVecAsync(cancellationToken);
            }

            if (_options.UseFts5)
            {
                await InitializeFts5Async(cancellationToken);
            }

            if (_options.AutoMigrateFromLegacy)
            {
                await MigrateFromLegacyAsync(cancellationToken);
            }

            LogDbInitialized(_logger);
        }
        catch (Exception ex)
        {
            LogDbInitFailed(_logger, ex);
            throw;
        }
    }

    /// <summary>
    /// FTS5 전문 검색 테이블 초기화
    /// </summary>
    private async Task InitializeFts5Async(CancellationToken cancellationToken)
    {
        try
        {
            var connection = Database.GetDbConnection();
            if (connection.State != System.Data.ConnectionState.Open)
            {
                await connection.OpenAsync(cancellationToken);
            }

            // FTS5 테이블이 이미 존재하는지 확인
            using var checkCommand = connection.CreateCommand();
            checkCommand.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='chunk_fts'";
            var tableExists = Convert.ToInt32(await checkCommand.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) > 0;

            if (!tableExists)
            {
                // FTS5 가상 테이블 생성 (콘텐츠 테이블과 연결)
                using var createCommand = connection.CreateCommand();
                createCommand.CommandText = $@"
                    CREATE VIRTUAL TABLE IF NOT EXISTS chunk_fts USING fts5(
                        content,
                        content='vector_chunks',
                        content_rowid='rowid',
                        tokenize='{_options.Fts5Tokenizer}'
                    )";
                await createCommand.ExecuteNonQueryAsync(cancellationToken);

                // FTS5 트리거 생성 (자동 동기화)
                // INSERT 트리거
                using var insertTrigger = connection.CreateCommand();
                insertTrigger.CommandText = @"
                    CREATE TRIGGER IF NOT EXISTS chunk_fts_insert AFTER INSERT ON vector_chunks BEGIN
                        INSERT INTO chunk_fts(rowid, content) VALUES (NEW.rowid, NEW.Content);
                    END";
                await insertTrigger.ExecuteNonQueryAsync(cancellationToken);

                // DELETE 트리거
                using var deleteTrigger = connection.CreateCommand();
                deleteTrigger.CommandText = @"
                    CREATE TRIGGER IF NOT EXISTS chunk_fts_delete AFTER DELETE ON vector_chunks BEGIN
                        INSERT INTO chunk_fts(chunk_fts, rowid, content) VALUES('delete', OLD.rowid, OLD.Content);
                    END";
                await deleteTrigger.ExecuteNonQueryAsync(cancellationToken);

                // UPDATE 트리거
                using var updateTrigger = connection.CreateCommand();
                updateTrigger.CommandText = @"
                    CREATE TRIGGER IF NOT EXISTS chunk_fts_update AFTER UPDATE ON vector_chunks BEGIN
                        INSERT INTO chunk_fts(chunk_fts, rowid, content) VALUES('delete', OLD.rowid, OLD.Content);
                        INSERT INTO chunk_fts(rowid, content) VALUES (NEW.rowid, NEW.Content);
                    END";
                await updateTrigger.ExecuteNonQueryAsync(cancellationToken);

                LogFts5Created(_logger, _options.Fts5Tokenizer);
            }
            else
            {
                LogFts5AlreadyExists(_logger);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogFts5InitFailed(_logger, ex);
            // FTS5 실패는 치명적이지 않음 - 벡터 검색은 계속 작동
        }
    }

    /// <summary>
    /// FTS5 인덱스 재구성 (기존 데이터 인덱싱)
    /// </summary>
    public async Task RebuildFts5IndexAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var connection = Database.GetDbConnection();
            if (connection.State != System.Data.ConnectionState.Open)
            {
                await connection.OpenAsync(cancellationToken);
            }

            LogFts5RebuildStarted(_logger);

            // 기존 FTS 데이터 삭제 후 재구성
            using var rebuildCommand = connection.CreateCommand();
            rebuildCommand.CommandText = @"
                INSERT INTO chunk_fts(chunk_fts) VALUES('delete-all');
                INSERT INTO chunk_fts(rowid, content) SELECT rowid, Content FROM vector_chunks";
            await rebuildCommand.ExecuteNonQueryAsync(cancellationToken);

            LogFts5RebuildCompleted(_logger);
        }
        catch (Exception ex)
        {
            LogFts5RebuildFailed(_logger, ex);
            throw;
        }
    }

    /// <summary>
    /// sqlite-vec 확장 초기화
    /// </summary>
    private async Task InitializeSQLiteVecAsync(CancellationToken cancellationToken)
    {
        try
        {
            var connection = Database.GetDbConnection();
            if (connection.State != System.Data.ConnectionState.Open)
            {
                await connection.OpenAsync(cancellationToken);
            }

            // sqlite-vec 확장 로드
            var extensionLoaded = await _extensionLoader.LoadExtensionAsync((Microsoft.Data.Sqlite.SqliteConnection)connection, cancellationToken);

            if (extensionLoaded)
            {
                if (_options.EmbeddingFingerprint is null)
                {
                    // The vec0 table is named by the embedding fingerprint, which is only known once
                    // IVectorStore.BindIdentity has run — typically after host start, from the consumer
                    // that owns the embedder. Defer the identity-dependent part to the store's
                    // EnsureInitializedAsync (first bound access). The extension itself was validated
                    // above, so a missing native library still surfaces here.
                    LogVecTableDeferredUntilBind(_logger);
                    return;
                }

                // Migrate legacy table if exists
                await MigrateLegacyVecTableAsync(
                    (Microsoft.Data.Sqlite.SqliteConnection)connection, cancellationToken);

                // vec0 가상 테이블 생성
                await _extensionLoader.CreateVecTableAsync(
                    (Microsoft.Data.Sqlite.SqliteConnection)connection,
                    _options.GetVecTableName(),
                    _options.VectorDimension,
                    _options.VecTableOptions,
                    cancellationToken);

                LogVecExtensionInitialized(_logger);
            }
            else
            {
                if (!_options.FallbackToInMemoryOnError)
                {
                    throw new InvalidOperationException(
                        "The sqlite-vec extension could not be loaded. " +
                        "Check that the extension file exists, or enable FallbackToInMemoryOnError.");
                }
                LogVecExtensionFallback(_logger);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogVecExtensionInitError(_logger, ex);

            if (!_options.FallbackToInMemoryOnError)
            {
                throw;
            }

            LogContinueWithFallback(_logger);
        }
    }

    /// <summary>
    /// Legacy "chunk_embeddings" 테이블을 차원 기반 이름으로 자동 마이그레이션
    /// </summary>
    internal async Task MigrateLegacyVecTableAsync(
        Microsoft.Data.Sqlite.SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        // Safe: GetVecTableName() returns "chunk_embeddings_{fingerprint}" — no injection risk
        var newTableName = _options.GetVecTableName();

        // Check if legacy "chunk_embeddings" table exists
        using var checkCmd = connection.CreateCommand();
        checkCmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name='chunk_embeddings'";
        var legacyExists = await checkCmd.ExecuteScalarAsync(cancellationToken) != null;

        if (!legacyExists)
            return;

        // Check if the new dimension-based table already exists
        using var checkNewCmd = connection.CreateCommand();
        checkNewCmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name=@tableName";
        checkNewCmd.Parameters.AddWithValue("@tableName", newTableName);
        var newExists = await checkNewCmd.ExecuteScalarAsync(cancellationToken) != null;

        if (newExists)
        {
            // Both exist — drop legacy to avoid confusion
            using var dropCmd = connection.CreateCommand();
            dropCmd.CommandText = "DROP TABLE IF EXISTS chunk_embeddings";
            await dropCmd.ExecuteNonQueryAsync(cancellationToken);
            LogLegacyVecTableDropped(_logger, newTableName);
            return;
        }

        // vec0 virtual tables may not support ALTER TABLE RENAME
        // Use copy strategy: create new table, copy data, drop old
        try
        {
            // Try rename first (fastest)
            using var renameCmd = connection.CreateCommand();
            renameCmd.CommandText = $"ALTER TABLE chunk_embeddings RENAME TO {newTableName}";
            await renameCmd.ExecuteNonQueryAsync(cancellationToken);
            LogLegacyVecTableRenamed(_logger, newTableName);
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            // Rename failed (vec0 virtual tables may not support ALTER TABLE RENAME)
            // Fall back to copy strategy
            LogLegacyVecTableRenameFailed(_logger);

            // Create new table
            var createSql = _options.GetVecTableSchema();
            using var createCmd = connection.CreateCommand();
            createCmd.CommandText = createSql.Replace("CREATE VIRTUAL TABLE", "CREATE VIRTUAL TABLE IF NOT EXISTS");
            await createCmd.ExecuteNonQueryAsync(cancellationToken);

            // Copy data
            using var copyCmd = connection.CreateCommand();
            copyCmd.CommandText = $"INSERT INTO {newTableName} (chunk_id, embedding) SELECT chunk_id, embedding FROM chunk_embeddings";
            await copyCmd.ExecuteNonQueryAsync(cancellationToken);

            // Drop legacy
            using var dropCmd = connection.CreateCommand();
            dropCmd.CommandText = "DROP TABLE chunk_embeddings";
            await dropCmd.ExecuteNonQueryAsync(cancellationToken);

            LogLegacyVecTableCopied(_logger, newTableName);
        }
    }

    /// <summary>
    /// 레거시 데이터 마이그레이션
    /// </summary>
    private async Task MigrateFromLegacyAsync(CancellationToken cancellationToken)
    {
        try
        {
            // 레거시 테이블이 존재하는지 확인
            var hasLegacyData = await Database.ExecuteSqlRawAsync(
                "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='vectors'",
                cancellationToken) > 0;

            if (!hasLegacyData)
            {
                LogNoLegacyData(_logger);
                return;
            }

            var legacyCount = await LegacyVectors.CountAsync(cancellationToken);
            if (legacyCount == 0)
            {
                LogLegacyTableEmpty(_logger);
                return;
            }

            LogMigrationStarted(_logger, legacyCount);

            // 배치 단위로 마이그레이션
            const int batchSize = 1000;
            var processed = 0;

            while (processed < legacyCount)
            {
                var legacyBatch = await LegacyVectors
                    .Skip(processed)
                    .Take(batchSize)
                    .ToListAsync(cancellationToken);

                foreach (var legacy in legacyBatch)
                {
                    // VectorChunkEntity로 변환
                    var chunk = new VectorChunkEntity
                    {
                        Id = legacy.Id,
                        DocumentId = legacy.DocumentId,
                        ChunkIndex = legacy.ChunkIndex,
                        TotalChunks = legacy.TotalChunks,
                        Content = legacy.Content,
                        TokenCount = legacy.TokenCount,
                        Metadata = legacy.Metadata,
                        CreatedAt = DateTime.UtcNow
                    };

                    VectorChunks.Add(chunk);

                    // vec0 테이블에 벡터 저장 (sqlite-vec 사용 시)
                    if (_options.UseSQLiteVec && legacy.Embedding != null)
                    {
                        await StoreVectorInVecTableAsync(legacy.Id, legacy.Embedding, cancellationToken);
                    }
                }

                await SaveChangesAsync(cancellationToken);
                processed += legacyBatch.Count;

                LogMigrationProgress(_logger, processed, legacyCount);
            }

            LogMigrationCompleted(_logger);
        }
        catch (Exception ex)
        {
            LogMigrationFailed(_logger, ex);
            throw;
        }
    }

    /// <summary>
    /// vec0 테이블에 벡터 저장
    /// </summary>
    public async Task StoreVectorInVecTableAsync(string chunkId, float[] embedding, CancellationToken cancellationToken = default)
    {
        if (!_options.UseSQLiteVec || embedding == null)
            return;

        try
        {
            // 벡터를 적절한 형식으로 변환
            var vectorString = "[" + string.Join(",", embedding.Select(f => f.ToString("F6", CultureInfo.InvariantCulture))) + "]";

            // vec0 가상 테이블은 INSERT OR REPLACE를 지원하지 않으므로 DELETE + INSERT 사용
            var vecTable = _options.GetVecTableName();

            // 먼저 기존 벡터 삭제 (존재하지 않아도 오류 없음)
            var deleteSql = $"DELETE FROM {vecTable} WHERE chunk_id = {{0}}";
            await Database.ExecuteSqlRawAsync(
                deleteSql,
                new object[] { chunkId },
                cancellationToken);

            // 새 벡터 삽입
            var insertSql = $"INSERT INTO {vecTable} (chunk_id, embedding) VALUES ({{0}}, {{1}})";
            await Database.ExecuteSqlRawAsync(
                insertSql,
                new object[] { chunkId, vectorString },
                cancellationToken);
        }
        catch (Exception ex)
        {
            LogVecStoreError(_logger, ex, chunkId);
            throw;
        }
    }

    /// <summary>
    /// Delete a chunk's embedding from every known fingerprint vec0 table.
    /// </summary>
    /// <remarks>
    /// Historically this method only deleted from the current fingerprint's table
    /// (<see cref="SQLiteVecOptions.GetVecTableName"/>), which silently leaked rows
    /// in vec0 tables belonging to superseded fingerprints (issue:
    /// upstream-fluxindex-legacy-fingerprint-vec0-orphan). It now iterates over all
    /// <c>chunk_embeddings_&lt;fingerprint&gt;</c> tables discovered via
    /// <see cref="EnumerateVecTableNamesAsync"/> within a single transaction.
    /// chunk_id is unique across the FluxIndex schema so at most one table contains
    /// the row; non-matching tables produce a 0-row DELETE which is safe.
    /// </remarks>
    public async Task DeleteVectorFromVecTableAsync(string chunkId, CancellationToken cancellationToken = default)
    {
        if (!_options.UseSQLiteVec)
            return;

        try
        {
            var tables = await EnumerateVecTableNamesAsync(cancellationToken);
            if (tables.Count == 0)
                return;

            // No inner transaction: SQLiteVecVectorStore.DeleteAsync / DeleteByDocumentIdAsync
            // call this method from inside an already-open transaction. SQLite does not allow
            // nested transactions, so starting one here would throw "connection is already
            // in a transaction". The outer caller provides atomicity; direct callers accept
            // partial-success semantics (matching the pre-0.13.7 behavior of this method).
            foreach (var tableName in tables)
            {
                // tableName already passed IsValidFingerprintVecTableName inside the
                // enumerator; safe to interpolate.
                var deleteSql = $"DELETE FROM {tableName} WHERE chunk_id = {{0}}";
                var affected = await Database.ExecuteSqlRawAsync(
                    deleteSql,
                    new object[] { chunkId },
                    cancellationToken);

                if (affected > 0)
                    LogVecChunkDeleted(_logger, tableName, chunkId, affected);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Not swallowed: callers delete inside their write transaction, and a vector left in any vec0 table would be
            // searched (or, in another embedding space, made active) for a chunk that no longer has that text.
            LogVecDeleteError(_logger, ex, chunkId);
            throw;
        }
    }

    /// <summary>
    /// Deletes a chunk's embedding from every fingerprint vec0 table except <paramref name="keepTable"/> — the vectors of other
    /// embedding spaces, when the chunk's text changed and the kept table's vector is replaced separately (or kept). Runs inside
    /// the caller's transaction; a failure propagates, because a vector left in another space would describe the old text.
    /// </summary>
    internal async Task DeleteVectorFromVecTablesExceptAsync(string chunkId, string keepTable, CancellationToken cancellationToken = default)
    {
        if (!_options.UseSQLiteVec)
            return;

        foreach (var tableName in await EnumerateVecTableNamesAsync(cancellationToken))
        {
            if (string.Equals(tableName, keepTable, StringComparison.Ordinal))
                continue;
            // tableName passed IsValidFingerprintVecTableName inside the enumerator; safe to interpolate.
            var deleteSql = $"DELETE FROM {tableName} WHERE chunk_id = {{0}}";
            await Database.ExecuteSqlRawAsync(deleteSql, new object[] { chunkId }, cancellationToken);
        }
    }

    /// <summary>
    /// Moves a chunk's stored embedding from <paramref name="oldChunkId"/> to <paramref name="newChunkId"/> in whichever
    /// fingerprint vec0 table holds it. vec0 cannot update its primary key, so the stored vector bytes are read back and
    /// inserted under the new id before the old row is deleted — the vector itself is never recomputed. Runs inside the
    /// caller's transaction; unlike <see cref="DeleteVectorFromVecTableAsync"/> a failure propagates, because a moved
    /// chunk that silently lost its vector would drop out of every search.
    /// </summary>
    /// <returns>Whether a vector was found and moved.</returns>
    internal async Task<bool> MoveVectorInVecTablesAsync(string oldChunkId, string newChunkId, CancellationToken cancellationToken = default)
    {
        if (!_options.UseSQLiteVec)
            return false;

        var moved = false;
        foreach (var tableName in await EnumerateVecTableNamesAsync(cancellationToken))
        {
            // tableName passed IsValidFingerprintVecTableName inside the enumerator; safe to interpolate.
            var selectSql = $"SELECT embedding AS \"Value\" FROM {tableName} WHERE chunk_id = {{0}}";
            var stored = await Database
                .SqlQueryRaw<byte[]>(selectSql, oldChunkId)
                .ToListAsync(cancellationToken);
            if (stored.Count == 0)
                continue;

            var insertSql = $"INSERT INTO {tableName} (chunk_id, embedding) VALUES ({{0}}, {{1}})";
            await Database.ExecuteSqlRawAsync(insertSql, new object[] { newChunkId, stored[0] }, cancellationToken);
            var deleteSql = $"DELETE FROM {tableName} WHERE chunk_id = {{0}}";
            await Database.ExecuteSqlRawAsync(deleteSql, new object[] { oldChunkId }, cancellationToken);
            moved = true;
        }

        return moved;
    }

    /// <summary>
    /// Reads the stored vectors of <paramref name="chunkIds"/> from the vec0 table <paramref name="tableName"/> — the table
    /// the store's bound embedding identity writes. vec0 keeps each vector as a little-endian float32 blob; a chunk with no
    /// row (stored without an embedding) is absent from the result. One point lookup per id on the table's primary key,
    /// on one prepared command.
    /// </summary>
    internal async Task<Dictionary<string, float[]>> ReadVectorsAsync(
        string tableName, IEnumerable<string> chunkIds, CancellationToken cancellationToken = default)
    {
        var vectors = new Dictionary<string, float[]>(StringComparer.Ordinal);
        if (!_options.UseSQLiteVec || !IsValidFingerprintVecTableName(tableName))
            return vectors;

        var connection = (Microsoft.Data.Sqlite.SqliteConnection)Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
            await connection.OpenAsync(cancellationToken);
        await _extensionLoader.LoadExtensionAsync(connection, cancellationToken);

        using var cmd = connection.CreateCommand();
        // tableName passed IsValidFingerprintVecTableName above; safe to interpolate.
        cmd.CommandText = $"SELECT embedding FROM {tableName} WHERE chunk_id = $id";
        var id = cmd.Parameters.Add("$id", Microsoft.Data.Sqlite.SqliteType.Text);

        foreach (var chunkId in chunkIds)
        {
            id.Value = chunkId;
            if (await cmd.ExecuteScalarAsync(cancellationToken) is byte[] blob && blob.Length % sizeof(float) == 0)
                vectors[chunkId] = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(blob).ToArray();
        }

        return vectors;
    }

    /// <summary>
    /// Enumerate all vec0 virtual tables in the current database whose name follows the
    /// FluxIndex fingerprint convention ("chunk_embeddings_&lt;fingerprint&gt;").
    /// Used by cross-fingerprint cleanup paths (DELETE across legacy fingerprints,
    /// startup orphan sweep). Result is fresh per call — sqlite_master scan is cheap
    /// (in-memory schema, microseconds).
    /// </summary>
    /// <remarks>
    /// The filter mirrors <c>SQLiteVecVectorStore.ListCollectionsAsync</c>: <c>type='table' AND sql LIKE '%vec0%'</c>.
    /// Shadow tables (<c>*_rowids</c>, <c>*_chunks</c>) are excluded because their CREATE SQL
    /// does not reference vec0. The additional name-prefix filter guards against unrelated
    /// vec0 tables a host might have created outside the FluxIndex naming convention.
    /// </remarks>
    internal async Task<IReadOnlyList<string>> EnumerateVecTableNamesAsync(CancellationToken cancellationToken = default)
    {
        if (!_options.UseSQLiteVec)
            return Array.Empty<string>();

        var connection = (Microsoft.Data.Sqlite.SqliteConnection)Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
            await connection.OpenAsync(cancellationToken);

        await _extensionLoader.LoadExtensionAsync(connection, cancellationToken);

        var results = new List<string>();
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            "SELECT name FROM sqlite_master " +
            "WHERE type = 'table' " +
            "AND sql LIKE '%vec0%' " +
            "AND name LIKE 'chunk_embeddings_%'";

        using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var name = reader.GetString(0);
            if (IsValidFingerprintVecTableName(name))
                results.Add(name);
        }

        return results;
    }

    /// <summary>
    /// Validates that a table name matches the chunk_embeddings_&lt;identifier&gt; convention with
    /// a non-empty alphanumeric/underscore identifier suffix. Defends DELETE statements against
    /// any sqlite_master row whose name passed the LIKE filter but contains unexpected characters.
    /// </summary>
    private static bool IsValidFingerprintVecTableName(string name)
    {
        const string prefix = "chunk_embeddings_";
        if (!name.StartsWith(prefix, StringComparison.Ordinal) || name.Length <= prefix.Length)
            return false;

        for (int i = prefix.Length; i < name.Length; i++)
        {
            var c = name[i];
            if (!char.IsLetterOrDigit(c) && c != '_')
                return false;
        }
        return true;
    }

    private const string OrphanSweepMigrationId = "orphan-sweep-v1";

    /// <summary>
    /// Idempotent one-time cleanup that removes orphan rows
    /// (chunk_id present in a fingerprint vec0 table but absent from vector_chunks)
    /// from every fingerprint vec0 table found in the database. Returns the total
    /// number of orphan rows removed across all tables, or -1 if the sweep was
    /// skipped (already executed previously or no fingerprint tables present).
    /// </summary>
    /// <remarks>
    /// Cleans up orphans accumulated by the pre-0.13.7 single-table delete behavior
    /// (issue: upstream-fluxindex-legacy-fingerprint-vec0-orphan). After a successful
    /// run, a marker is written to <c>__fluxindex_migrations</c> so subsequent
    /// startups skip the sweep. If a single table fails, the marker is NOT written —
    /// the next startup retries; tables already cleaned will report 0 orphans on retry.
    /// </remarks>
    internal async Task<int> SweepOrphanVectorsAsync(CancellationToken cancellationToken = default)
    {
        if (!_options.UseSQLiteVec)
            return -1;

        var connection = (Microsoft.Data.Sqlite.SqliteConnection)Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
            await connection.OpenAsync(cancellationToken);

        await EnsureMigrationMarkerTableAsync(connection, cancellationToken);
        if (await MigrationMarkerExistsAsync(connection, OrphanSweepMigrationId, cancellationToken))
            return -1;

        var tables = await EnumerateVecTableNamesAsync(cancellationToken);
        if (tables.Count == 0)
        {
            // No vec0 tables — record the marker so we don't keep re-checking on every startup.
            await WriteMigrationMarkerAsync(connection, OrphanSweepMigrationId, cancellationToken);
            return 0;
        }

        // Collect the live chunk_id set once (vector_chunks rows are the source of truth).
        var liveChunkIds = await LoadLiveChunkIdsAsync(connection, cancellationToken);

        int totalRemoved = 0;
        bool anyTableFailed = false;
        foreach (var tableName in tables)
        {
            try
            {
                var removed = await SweepOrphanRowsFromTableAsync(connection, tableName, liveChunkIds, cancellationToken);
                totalRemoved += removed;
                if (removed > 0)
                    LogOrphanSweepTableSummary(_logger, tableName, removed);
                else
                    LogOrphanSweepTableEmpty(_logger, tableName);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                anyTableFailed = true;
                LogOrphanSweepTableFailed(_logger, ex, tableName);
            }
        }

        if (!anyTableFailed)
            await WriteMigrationMarkerAsync(connection, OrphanSweepMigrationId, cancellationToken);

        LogOrphanSweepCompleted(_logger, totalRemoved, tables.Count);
        return totalRemoved;
    }

    private static async Task EnsureMigrationMarkerTableAsync(
        Microsoft.Data.Sqlite.SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            "CREATE TABLE IF NOT EXISTS __fluxindex_migrations (" +
            "id TEXT PRIMARY KEY, " +
            "applied_at TEXT NOT NULL)";
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<bool> MigrationMarkerExistsAsync(
        Microsoft.Data.Sqlite.SqliteConnection connection,
        string migrationId,
        CancellationToken cancellationToken)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM __fluxindex_migrations WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", migrationId);
        var result = await cmd.ExecuteScalarAsync(cancellationToken);
        return Convert.ToInt32(result, CultureInfo.InvariantCulture) > 0;
    }

    private static async Task WriteMigrationMarkerAsync(
        Microsoft.Data.Sqlite.SqliteConnection connection,
        string migrationId,
        CancellationToken cancellationToken)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            "INSERT OR IGNORE INTO __fluxindex_migrations (id, applied_at) " +
            "VALUES ($id, $at)";
        cmd.Parameters.AddWithValue("$id", migrationId);
        cmd.Parameters.AddWithValue("$at", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<HashSet<string>> LoadLiveChunkIdsAsync(
        Microsoft.Data.Sqlite.SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);

        // vector_chunks may not exist on a brand-new database; treat as empty set.
        using var checkCmd = connection.CreateCommand();
        checkCmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='vector_chunks'";
        var exists = Convert.ToInt32(await checkCmd.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) > 0;
        if (!exists)
            return ids;

        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT Id FROM vector_chunks";
        using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            ids.Add(reader.GetString(0));

        return ids;
    }

    private static async Task<int> SweepOrphanRowsFromTableAsync(
        Microsoft.Data.Sqlite.SqliteConnection connection,
        string tableName,
        HashSet<string> liveChunkIds,
        CancellationToken cancellationToken)
    {
        // tableName was validated by IsValidFingerprintVecTableName in the enumerator.
        var orphanIds = new List<string>();
        using (var selectCmd = connection.CreateCommand())
        {
            selectCmd.CommandText = $"SELECT chunk_id FROM {tableName}";
            using var reader = await selectCmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var id = reader.GetString(0);
                if (!liveChunkIds.Contains(id))
                    orphanIds.Add(id);
            }
        }

        if (orphanIds.Count == 0)
            return 0;

        int removed = 0;
        using var deleteCmd = connection.CreateCommand();
        deleteCmd.CommandText = $"DELETE FROM {tableName} WHERE chunk_id = $id";
        var idParam = deleteCmd.CreateParameter();
        idParam.ParameterName = "$id";
        deleteCmd.Parameters.Add(idParam);
        await deleteCmd.PrepareAsync(cancellationToken);

        foreach (var orphanId in orphanIds)
        {
            idParam.Value = orphanId;
            removed += await deleteCmd.ExecuteNonQueryAsync(cancellationToken);
        }
        return removed;
    }

    /// <summary>
    /// Non-destructive diagnostic that detects <c>chunk_embeddings_&lt;fingerprint&gt;</c> tables whose
    /// fingerprint diverges from the currently-bound effective fingerprint yet still hold committed
    /// vectors. Vector search binds to a single effective fingerprint, so such tables are never
    /// queried — their vectors are silently unreachable, leaving vector recall below keyword (FTS)
    /// coverage. Emits a WARN per orphan table and returns the detected tables.
    /// </summary>
    /// <remarks>
    /// Distinct from <see cref="SweepOrphanVectorsAsync"/>, which removes orphan <em>rows</em>
    /// (chunk_id absent from vector_chunks) but never reconciles a whole table whose fingerprint
    /// diverges while still holding live vectors. This method NEVER deletes: cross-fingerprint
    /// vectors are the sole copy under a different embedding identity, so recovery requires reindex,
    /// not a bare drop. It carries no migration marker and runs on every startup so the warning
    /// persists until the orphan is reconciled. Returns an empty list when sqlite-vec is disabled,
    /// no effective fingerprint is bound (call BindIdentity first), or no orphan table holds vectors.
    /// </remarks>
    internal async Task<IReadOnlyList<CrossFingerprintOrphanTable>> DetectCrossFingerprintOrphanTablesAsync(
        CancellationToken cancellationToken = default)
    {
        if (!_options.UseSQLiteVec || _options.EmbeddingFingerprint is null)
            return Array.Empty<CrossFingerprintOrphanTable>();

        var connection = (Microsoft.Data.Sqlite.SqliteConnection)Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
            await connection.OpenAsync(cancellationToken);

        var effectiveTable = _options.GetVecTableName();
        var tables = await EnumerateVecTableNamesAsync(cancellationToken);

        var orphans = new List<CrossFingerprintOrphanTable>();
        foreach (var tableName in tables)
        {
            if (string.Equals(tableName, effectiveTable, StringComparison.Ordinal))
                continue;

            var count = await CountVecTableRowsAsync(connection, tableName, cancellationToken);
            if (count <= 0)
                continue;

            var fingerprint = tableName.Substring(VecTableNamePrefix.Length);
            orphans.Add(new CrossFingerprintOrphanTable(tableName, fingerprint, count));
            LogCrossFingerprintOrphanTable(_logger, tableName, fingerprint, count, effectiveTable);
        }

        if (orphans.Count > 0)
            LogCrossFingerprintOrphanSummary(_logger, orphans.Count, effectiveTable);

        return orphans;
    }

    private const string VecTableNamePrefix = "chunk_embeddings_";

    private static async Task<long> CountVecTableRowsAsync(
        Microsoft.Data.Sqlite.SqliteConnection connection,
        string tableName,
        CancellationToken cancellationToken)
    {
        // tableName was validated by IsValidFingerprintVecTableName in the enumerator.
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM {tableName}";
        var result = await cmd.ExecuteScalarAsync(cancellationToken);
        return Convert.ToInt64(result, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// sqlite-vec 확장 사용 여부 확인
    /// </summary>
    public async Task<bool> IsSQLiteVecAvailableAsync(CancellationToken cancellationToken = default)
    {
        if (!_options.UseSQLiteVec)
            return false;

        try
        {
            var connection = Database.GetDbConnection();
            return await _extensionLoader.IsExtensionLoadedAsync((Microsoft.Data.Sqlite.SqliteConnection)connection, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    #region LoggerMessage Definitions

    [LoggerMessage(Level = LogLevel.Debug, Message = "EF Core SQL: {Message}")]
    private static partial void LogEfCoreSql(ILogger logger, string message);

    [LoggerMessage(Level = LogLevel.Information, Message = "Database initialization completed")]
    private static partial void LogDbInitialized(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "Database initialization failed")]
    private static partial void LogDbInitFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "FTS5 table created: tokenizer={Tokenizer}")]
    private static partial void LogFts5Created(ILogger logger, string tokenizer);

    [LoggerMessage(Level = LogLevel.Debug, Message = "FTS5 table already exists")]
    private static partial void LogFts5AlreadyExists(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "FTS5 initialization failed")]
    private static partial void LogFts5InitFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "FTS5 index rebuild started")]
    private static partial void LogFts5RebuildStarted(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "FTS5 index rebuild completed")]
    private static partial void LogFts5RebuildCompleted(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "FTS5 index rebuild failed")]
    private static partial void LogFts5RebuildFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "sqlite-vec extension initialization completed")]
    private static partial void LogVecExtensionInitialized(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "sqlite-vec extension load failed, using fallback mode")]
    private static partial void LogVecExtensionFallback(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "sqlite-vec table creation deferred until an embedding identity is bound (IVectorStore.BindIdentity)")]
    private static partial void LogVecTableDeferredUntilBind(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "sqlite-vec extension initialization error")]
    private static partial void LogVecExtensionInitError(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Continuing in fallback mode")]
    private static partial void LogContinueWithFallback(ILogger logger);

    [LoggerMessage(Level = LogLevel.Debug, Message = "No legacy data found")]
    private static partial void LogNoLegacyData(ILogger logger);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Legacy table is empty")]
    private static partial void LogLegacyTableEmpty(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Legacy data migration started: {Count} records")]
    private static partial void LogMigrationStarted(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Migration progress: {Processed}/{Total}")]
    private static partial void LogMigrationProgress(ILogger logger, int processed, int total);

    [LoggerMessage(Level = LogLevel.Information, Message = "Legacy data migration completed")]
    private static partial void LogMigrationCompleted(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "Legacy data migration failed")]
    private static partial void LogMigrationFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to store vector in vec0 table: {ChunkId}")]
    private static partial void LogVecStoreError(ILogger logger, Exception exception, string chunkId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to delete vector from vec0 table: {ChunkId}")]
    private static partial void LogVecDeleteError(ILogger logger, Exception exception, string chunkId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Deleted vector from {VecTable} for chunk {ChunkId} ({Affected} row(s))")]
    private static partial void LogVecChunkDeleted(ILogger logger, string vecTable, string chunkId, int affected);

    [LoggerMessage(Level = LogLevel.Information, Message = "Orphan sweep: removed {Removed} orphan vec0 row(s) from {VecTable}")]
    private static partial void LogOrphanSweepTableSummary(ILogger logger, string vecTable, int removed);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Orphan sweep: {VecTable} clean (no orphans)")]
    private static partial void LogOrphanSweepTableEmpty(ILogger logger, string vecTable);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Orphan sweep failed on {VecTable}; marker will not be written and the sweep will retry on next startup")]
    private static partial void LogOrphanSweepTableFailed(ILogger logger, Exception exception, string vecTable);

    [LoggerMessage(Level = LogLevel.Information, Message = "Orphan sweep completed: {TotalRemoved} total orphan row(s) removed across {TableCount} vec0 table(s)")]
    private static partial void LogOrphanSweepCompleted(ILogger logger, int totalRemoved, int tableCount);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cross-fingerprint orphan vec table {VecTable} (fingerprint {Fingerprint}) holds {VectorCount} vector(s) not queried under effective table {EffectiveTable}; reindex required (sweep does not delete cross-fingerprint tables)")]
    private static partial void LogCrossFingerprintOrphanTable(ILogger logger, string vecTable, string fingerprint, long vectorCount, string effectiveTable);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cross-fingerprint orphan scan: {OrphanCount} vec table(s) hold unreachable vectors under effective table {EffectiveTable}; vector recall is below keyword coverage until reindex")]
    private static partial void LogCrossFingerprintOrphanSummary(ILogger logger, int orphanCount, string effectiveTable);

    [LoggerMessage(Level = LogLevel.Information, Message = "Dropped legacy chunk_embeddings table (dimension-based table {NewTable} already exists)")]
    private static partial void LogLegacyVecTableDropped(ILogger logger, string newTable);

    [LoggerMessage(Level = LogLevel.Information, Message = "Migrated legacy chunk_embeddings table to {NewTable} via rename")]
    private static partial void LogLegacyVecTableRenamed(ILogger logger, string newTable);

    [LoggerMessage(Level = LogLevel.Warning, Message = "ALTER TABLE RENAME failed for vec0 table, using copy strategy")]
    private static partial void LogLegacyVecTableRenameFailed(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Migrated legacy chunk_embeddings table to {NewTable} via copy")]
    private static partial void LogLegacyVecTableCopied(ILogger logger, string newTable);

    #endregion
}

/// <summary>
/// A <c>chunk_embeddings_&lt;fingerprint&gt;</c> table whose fingerprint diverges from the effective
/// fingerprint while still holding committed vectors that vector search never queries. Reported by
/// <see cref="SQLiteVecDbContext.DetectCrossFingerprintOrphanTablesAsync"/>. Such a table is the sole
/// copy of its vectors under a different embedding identity, so it is never auto-deleted — reconciling
/// it requires re-embedding the source content under the effective model (reindex).
/// </summary>
/// <param name="TableName">Full vec0 table name, e.g. <c>chunk_embeddings_d660d102</c>.</param>
/// <param name="Fingerprint">Fingerprint suffix of the table (the part after <c>chunk_embeddings_</c>).</param>
/// <param name="VectorCount">Number of committed vectors in the orphan table.</param>
public readonly record struct CrossFingerprintOrphanTable(string TableName, string Fingerprint, long VectorCount);

/// <summary>
/// 벡터 청크 메타데이터 엔티티 (sqlite-vec 사용 시)
/// </summary>
public class VectorChunkEntity
{
    public string Id { get; set; } = string.Empty;
    public string DocumentId { get; set; } = string.Empty;
    public int ChunkIndex { get; set; }
    /// <summary>Nullable so the column can be added in place; see <see cref="TotalChunksBackfill"/>.</summary>
    public int? TotalChunks { get; set; }
    public string Content { get; set; } = string.Empty;
    public int TokenCount { get; set; }
    public Dictionary<string, object> Metadata { get; set; } = new();
    public DateTime CreatedAt { get; set; }
}