using System.Runtime.CompilerServices;
using System.Text.Json;
using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Application.Services.Base;
using FluxIndex.Core.Application.Utilities;
using FluxIndex.Core.Domain.Entities;
using FluxIndex.Core.Domain.Exceptions;
using FluxIndex.Core.Domain.ValueObjects;
using Google.Protobuf.Collections;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Qdrant.Client;
using Qdrant.Client.Grpc;

namespace FluxIndex.Storage.Qdrant;

/// <summary>
/// Qdrant implementation of IVectorStore for high-performance vector similarity search.
/// Supports dynamic dimension adaptation via CollectionNamingStrategy.
/// </summary>
public partial class QdrantVectorStore : IVectorStore, IAsyncDisposable, IDisposable
{
    private readonly QdrantClient _client;
    private readonly QdrantOptions _options;
    private readonly ILogger<QdrantVectorStore> _logger;
    private bool _collectionInitialized;

    // Dynamic dimension adaptation fields
    private string? _resolvedCollectionName;
    private int? _detectedDimension;
    private EmbeddingIdentity? _boundIdentity;
    private readonly SemaphoreSlim _initLock = new(1, 1);

    public QdrantVectorStore(
        IOptions<QdrantOptions> options,
        ILogger<QdrantVectorStore> logger)
    {
        _options = options.Value;

        // A non-positive page size would make every scroll either return nothing or never advance.
        // Rejecting it here names the misconfiguration; absorbing it would surface later as an empty
        // collection or a hang.
        if (_options.ScrollPageSize < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                _options.ScrollPageSize,
                $"{nameof(QdrantOptions)}.{nameof(QdrantOptions.ScrollPageSize)} must be at least 1.");
        }

        _logger = logger;
        _client = CreateClient();
    }

    private QdrantClient CreateClient()
    {
        if (!string.IsNullOrEmpty(_options.ApiKey))
        {
            // Qdrant Cloud connection
            return new QdrantClient(
                host: _options.Host,
                https: _options.UseHttps,
                apiKey: _options.ApiKey,
                grpcTimeout: TimeSpan.FromSeconds(_options.TimeoutSeconds));
        }

        // Local Qdrant connection
        return new QdrantClient(
            host: _options.Host,
            port: _options.GrpcPort,
            https: _options.UseHttps,
            grpcTimeout: TimeSpan.FromSeconds(_options.TimeoutSeconds));
    }

    /// <summary>
    /// Ensures the collection exists for the given embedding dimension.
    /// With ModelFingerprint strategy, uses <see cref="BoundIdentity"/> fingerprint.
    /// Without a bound identity it falls back to a dimension suffix, creating dimension-specific
    /// collections automatically.
    /// </summary>
    /// <exception cref="InvalidOperationException">Thrown when collection initialization fails.</exception>
    private async Task EnsureCollectionForDimensionAsync(int dimension, CancellationToken ct)
    {
        // Fast path: already initialized for this dimension
        if (_detectedDimension == dimension && _collectionInitialized && _resolvedCollectionName != null)
            return;

        await _initLock.WaitAsync(ct);
        try
        {
            // Double-check after acquiring lock
            if (_detectedDimension == dimension && _collectionInitialized && _resolvedCollectionName != null)
                return;

            // Resolve collection name based on naming strategy
            var collectionName = _options.NamingStrategy switch
            {
                CollectionNamingStrategy.ModelFingerprint when _boundIdentity is not null
                    => $"{_options.BaseCollectionName}_{_boundIdentity.Fingerprint}",
                CollectionNamingStrategy.ModelFingerprint
                    => $"{_options.BaseCollectionName}_{dimension}",  // fallback if no identity bound yet
                _ => _options.BaseCollectionName
            };

            try
            {
                var collections = await _client.ListCollectionsAsync(ct);
                var exists = collections.Any(c => c == collectionName);

                if (!exists && _options.CreateCollectionOnStartup)
                {
                    // Set _resolvedCollectionName before creating (used in CreateCollectionWithDimensionAsync)
                    _resolvedCollectionName = collectionName;
                    await CreateCollectionWithDimensionAsync(dimension, ct);

                    // Verify the collection actually exists after creation. Client/server version
                    // skew (e.g. Qdrant.Client 1.18.x against a Qdrant 1.18.0 server) can make
                    // CreateCollectionAsync silently no-op; without this check the store would log
                    // "ready" and then fail every upsert with an opaque NotFound.
                    var afterCreate = await _client.ListCollectionsAsync(ct);
                    if (!afterCreate.Any(c => c == collectionName))
                    {
                        throw new InvalidOperationException(
                            $"Qdrant reported success creating collection '{collectionName}', but it is absent afterwards. Check Qdrant client/server version compatibility.");
                    }

                    collections = afterCreate;
                }
                else if (!exists)
                {
                    // Collection missing and auto-create disabled: subsequent upserts will fail with
                    // NotFound. Surface this instead of logging "ready" over a non-existent collection.
                    throw new InvalidOperationException(
                        $"Qdrant collection '{collectionName}' does not exist and CreateCollectionOnStartup is disabled. Create the collection or enable auto-create.");
                }

                await VerifyRecordedIdentityAsync(collectionName, created: !exists, ct);

                // Serving an empty collection while a sibling of the same base name holds data means
                // the resolved name changed under an existing deployment (naming strategy, or the
                // bound embedding identity). Nothing else reports it: the collection is valid and
                // empty, so the store logs "ready" and every search returns zero results without an
                // error. Checked on every initialization rather than only at creation, so a restart
                // does not lose the signal - and it goes quiet by itself once the new collection has
                // been indexed, which is why one collection per embedding model does not warn.
                await WarnIfServingEmptyBesidePopulatedSiblingAsync(collectionName, collections, ct);

                // Only update state after successful initialization
                _resolvedCollectionName = collectionName;
                _detectedDimension = dimension;
                _collectionInitialized = true;

                LogCollectionReady(_logger, _resolvedCollectionName!, dimension, _options.NamingStrategy);
            }
            catch (Exception ex)
            {
                // Surface initialization failures instead of masking them. The previous behaviour
                // set _collectionInitialized = true here, which made the store report "ready" while
                // every subsequent upsert failed with an opaque NotFound, and blocked any retry on
                // the next call (e.g. when Qdrant was merely still starting up). Leave state unset so
                // the next operation retries, and propagate so the caller and operator see the cause.
                LogCollectionInitFailed(_logger, ex, collectionName);
                throw;
            }
        }
        finally
        {
            _initLock.Release();
        }
    }

    /// <summary>The collection metadata key under which the embedding identity of the stored vectors is recorded.</summary>
    internal const string IdentityMetadataKey = "fluxindex_embedding_identity";

    /// <inheritdoc />
    /// <remarks>
    /// The record in the collection's metadata, written when an identity is bound (with either naming strategy). Once a switch
    /// has pointed the active alias at an embedding space, the identity of that space. Null when the collection does not
    /// exist, has no record, or — with <see cref="CollectionNamingStrategy.ModelFingerprint"/>, before any switch — no
    /// identity is bound to name it.
    /// </remarks>
    public async Task<EmbeddingIdentity?> GetRecordedIdentityAsync(CancellationToken cancellationToken = default)
    {
        // Once a switch has pointed the active alias at a space, that space is the store's identity.
        if (SupportsEmbeddingSpaces && await ReadActiveCollectionAsync(cancellationToken) is { } activeCollection)
            return await ReadCollectionIdentityAsync(activeCollection, cancellationToken);

        var collectionName = _resolvedCollectionName ?? _options.NamingStrategy switch
        {
            CollectionNamingStrategy.ModelFingerprint when _boundIdentity is not null
                => $"{_options.BaseCollectionName}_{_boundIdentity.Fingerprint}",
            CollectionNamingStrategy.ModelFingerprint => null,
            _ => _options.BaseCollectionName
        };
        if (collectionName is null)
            return null;

        var collections = await _client.ListCollectionsAsync(cancellationToken);
        if (!collections.Any(c => c == collectionName))
            return null;

        var info = await _client.GetCollectionInfoAsync(collectionName, cancellationToken);
        return info.Config?.Metadata is { } metadata && metadata.TryGetValue(IdentityMetadataKey, out var value)
            ? RecordedIdentity.Parse(value.StringValue)
            : null;
    }

    /// <summary>
    /// Compares the embedding identity recorded in the collection's metadata with the bound one, so a model switched
    /// under an existing collection is refused across restarts, not only within one process.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Only where the collection name does not already carry the identity: with
    /// <see cref="CollectionNamingStrategy.ModelFingerprint"/> and a bound identity every model has its own collection.
    /// Nothing is checked while no identity is bound.
    /// </para>
    /// <para>
    /// A recorded identity that differs throws <see cref="EmbeddingModelMismatchException"/>. A collection without a
    /// record gets the bound identity recorded; when it already holds points (written before identities were recorded)
    /// the identity is adopted with a warning, since nothing says which model wrote them - refusing would break every
    /// existing deployment on upgrade. A server that keeps no collection metadata never returns a record, so the check
    /// degrades to the in-process one.
    /// </para>
    /// </remarks>
    private async Task VerifyRecordedIdentityAsync(string collectionName, bool created, CancellationToken ct)
    {
        if (_boundIdentity is not { } current)
            return;

        var info = await _client.GetCollectionInfoAsync(collectionName, ct);
        if (info.Config?.Metadata is { } metadata
            && metadata.TryGetValue(IdentityMetadataKey, out var value)
            && RecordedIdentity.Parse(value.StringValue) is { } recorded)
        {
            if (recorded != current)
                throw new EmbeddingModelMismatchException(recorded, current);
            return;
        }

        var hasPoints = !created && await _client.CountAsync(collectionName, cancellationToken: ct) > 0;
        await _client.UpdateCollectionAsync(
            collectionName,
            metadata: new Dictionary<string, Value> { [IdentityMetadataKey] = RecordedIdentity.Format(current) },
            cancellationToken: ct);
        // A fingerprint-named collection carries its identity in its name; adopting a record there is not news.
        if (hasPoints && _options.NamingStrategy == CollectionNamingStrategy.Fixed)
            LogIdentityAdopted(_logger, collectionName, current.Provider, current.Model, current.Dimension);
    }

    /// <summary>
    /// Reports collections that could hold data written under a previous naming outcome for the same
    /// base name, when the collection about to be served is itself empty.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The emptiness test is what keeps this precise. The harmful state is not "siblings exist" -
    /// one collection per embedding model is exactly what <see cref="CollectionNamingStrategy.ModelFingerprint"/>
    /// is for - it is "this store is about to serve nothing while the data sits next door". That
    /// condition clears itself as soon as the new collection is indexed, so the warning stops without
    /// anyone suppressing it.
    /// </para>
    /// <para>
    /// Throws instead of warning when <see cref="QdrantOptions.FailOnCollectionMismatch"/> is set.
    /// A created collection is left in place either way - deleting it would put a destructive call on
    /// the initialization path.
    /// </para>
    /// </remarks>
    private async Task WarnIfServingEmptyBesidePopulatedSiblingAsync(
        string collectionName,
        IReadOnlyList<string> existingCollections,
        CancellationToken ct)
    {
        var siblings = QdrantCollectionSiblings.Find(
            _options.BaseCollectionName, collectionName, existingCollections);

        if (siblings.Count == 0)
            return;

        try
        {
            if (await _client.CountAsync(collectionName, cancellationToken: ct) > 0)
                return;   // Serving real data; whatever the siblings hold is not this store's problem.
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Cannot tell whether we are empty. Saying nothing would be the silent failure this
            // check exists to prevent, so fall through and report what the siblings hold.
            LogSiblingCountFailed(_logger, ex, collectionName);
        }

        var counted = new List<(string Name, long? Count)>(siblings.Count);
        foreach (var sibling in siblings)
        {
            try
            {
                counted.Add((sibling, (long)await _client.CountAsync(sibling, cancellationToken: ct)));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // A sibling can be mid-deletion, or unreadable with these credentials. An
                // incomplete warning is worth more than none, so record it as unknown and continue.
                LogSiblingCountFailed(_logger, ex, sibling);
                counted.Add((sibling, null));
            }
        }

        if (QdrantCollectionSiblings.DescribePopulated(counted) is not { } detail)
            return;

        if (_options.FailOnCollectionMismatch)
        {
            throw new InvalidOperationException(
                $"Qdrant collection '{collectionName}' is empty, but these collections share base name " +
                $"'{_options.BaseCollectionName}' and hold data: {detail}. This usually means the naming strategy " +
                $"or the bound embedding identity changed, in which case the existing data will not be visible and " +
                $"every search will return nothing. Re-index into '{collectionName}' or migrate the old collection. " +
                $"Set FailOnCollectionMismatch to false to downgrade this to a warning.");
        }

        LogPopulatedSiblings(_logger, collectionName, _options.BaseCollectionName, detail);
    }

    /// <summary>
    /// Creates a new collection with the specified dimension.
    /// </summary>
    private Task CreateCollectionWithDimensionAsync(int dimension, CancellationToken ct) =>
        CreateCollectionAsync(_resolvedCollectionName!, dimension, ct);

    /// <summary>Creates <paramref name="collectionName"/> with the store's distance, HNSW and payload indexes.</summary>
    private async Task CreateCollectionAsync(string collectionName, int dimension, CancellationToken ct)
    {
        var distance = _options.DistanceMetric switch
        {
            QdrantDistanceMetric.Cosine => Distance.Cosine,
            QdrantDistanceMetric.Euclid => Distance.Euclid,
            QdrantDistanceMetric.Dot => Distance.Dot,
            _ => Distance.Cosine
        };

        await _client.CreateCollectionAsync(
            collectionName: collectionName,
            vectorsConfig: new VectorParams
            {
                Size = (ulong)dimension,
                Distance = distance
            },
            onDiskPayload: _options.OnDiskPayload,
            hnswConfig: new HnswConfigDiff
            {
                M = (ulong)_options.HnswM,
                EfConstruct = (ulong)_options.HnswEfConstruct
            },
            cancellationToken: ct);

        // Create payload indexes for filtering
        await _client.CreatePayloadIndexAsync(
            collectionName: collectionName,
            fieldName: "document_id",
            schemaType: PayloadSchemaType.Keyword,
            cancellationToken: ct);

        await _client.CreatePayloadIndexAsync(
            collectionName: collectionName,
            fieldName: "chunk_index",
            schemaType: PayloadSchemaType.Integer,
            cancellationToken: ct);

        LogCollectionCreated(_logger, collectionName, dimension);
    }

    /// <summary>
    /// Legacy method for backward compatibility. Uses VectorSize from options.
    /// Prefer using EnsureCollectionForDimensionAsync with actual embedding dimension.
    /// </summary>
    private async Task EnsureCollectionAsync(CancellationToken ct)
    {
        // For Fixed strategy or when dimension is unknown, use configured VectorSize
        var dimension = _options.NamingStrategy == CollectionNamingStrategy.Fixed
            ? _options.VectorSize
            : _detectedDimension ?? _options.VectorSize;

        await EnsureCollectionForDimensionAsync(dimension, ct);
    }

    /// <inheritdoc />
    public string? ResolvedStoreName => _resolvedCollectionName;

    /// <inheritdoc />
    public int? DetectedDimension => _detectedDimension;

    /// <inheritdoc />
    public EmbeddingIdentity? BoundIdentity => _boundIdentity;

    /// <summary>
    /// Binds an embedding identity to this store.
    /// Once bound, the collection name is determined by the identity's fingerprint (when using ModelFingerprint strategy).
    /// If the store was previously bound to a different identity, throws <see cref="EmbeddingModelMismatchException"/>.
    /// </summary>
    public void BindIdentity(EmbeddingIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);

        if (_boundIdentity is not null && _boundIdentity != identity)
        {
            throw new EmbeddingModelMismatchException(_boundIdentity, identity);
        }

        if (_boundIdentity is null)
        {
            _boundIdentity = identity;
            // Reset initialization state to force re-resolution with the new identity
            _collectionInitialized = false;
            LogIdentityBound(_logger, identity.Provider, identity.Model, identity.Dimension);
        }
    }

    #region Store Operations

    public async Task<string> StoreAsync(DocumentChunk chunk, CancellationToken cancellationToken = default)
    {
        if (chunk.Embedding == null || chunk.Embedding.Length == 0)
        {
            throw new ArgumentException("Chunk must have embedding", nameof(chunk));
        }

        // Dynamic dimension detection: use actual embedding dimension
        await EnsureCollectionForDimensionAsync(chunk.Embedding.Length, cancellationToken);
        await ThrowIfSwitchedAwayAsync(cancellationToken);

        var point = CreatePointFromChunk(chunk);

        await _client.UpsertAsync(
            collectionName: _resolvedCollectionName!,
            points: [point],
            cancellationToken: cancellationToken);

        LogChunkStored(_logger, chunk.Id, chunk.DocumentId);
        return chunk.Id;
    }

    public async Task<IEnumerable<string>> StoreBatchAsync(
        IEnumerable<DocumentChunk> chunks,
        CancellationToken cancellationToken = default)
    {
        var chunkList = chunks.ToList();
        if (chunkList.Count == 0) return [];

        // A Qdrant point is a vector: a chunk without one cannot be stored here. Dropping it (as this used to) returned
        // fewer ids than chunks with no error, and the indexer carried on as if the document were stored.
        var missing = chunkList.Count(c => c.Embedding is not { Length: > 0 });
        if (missing > 0)
        {
            throw new ArgumentException(
                $"{missing} of {chunkList.Count} chunk(s) have no embedding; the Qdrant store keeps vectors only. " +
                "Register an embedding service (a keyword-only context needs a store that keeps chunks without vectors, " +
                "such as SQLite).", nameof(chunks));
        }

        var validChunks = chunkList;

        // Dynamic dimension detection: use dimension from first valid chunk
        var dimension = validChunks[0].Embedding!.Length;

        // Validate all chunks have consistent dimensions (Critical: prevents data corruption)
        var inconsistentChunks = validChunks
            .Where(c => c.Embedding!.Length != dimension)
            .Select(c => new { c.Id, Dimension = c.Embedding!.Length })
            .ToList();

        if (inconsistentChunks.Count > 0)
        {
            var examples = string.Join(", ", inconsistentChunks.Take(3).Select(c => $"{c.Id}({c.Dimension}d)"));
            throw new InvalidOperationException(
                $"Batch contains chunks with inconsistent embedding dimensions. " +
                $"Expected {dimension}, found mismatches: {examples}" +
                (inconsistentChunks.Count > 3 ? $" and {inconsistentChunks.Count - 3} more" : ""));
        }

        await EnsureCollectionForDimensionAsync(dimension, cancellationToken);
        await ThrowIfSwitchedAwayAsync(cancellationToken);

        var points = validChunks.Select(CreatePointFromChunk).ToList();

        await _client.UpsertAsync(
            collectionName: _resolvedCollectionName!,
            points: points,
            cancellationToken: cancellationToken);

        LogBatchStored(_logger, validChunks.Count, dimension);
        return validChunks.Select(c => c.Id);
    }

    /// <summary>
    /// A metadata value as payload: the text a filter compares, or a list of them for a collection, so that a filter naming
    /// one element matches it (Qdrant matches a keyword against each element of an array).
    /// </summary>
    internal static Value ToPayloadValue(object? value)
    {
        if (VectorStoreBase.MetadataElements(value) is not { } elements)
            return VectorStoreBase.NormalizeFilterValue(value) ?? string.Empty;

        var list = new ListValue();
        foreach (var element in elements)
            list.Values.Add(VectorStoreBase.NormalizeFilterValue(element) ?? string.Empty);
        return new Value { ListValue = list };
    }

    /// <summary>The metadata value <see cref="ToPayloadValue"/> stored: a string, or a list of strings.</summary>
    internal static object FromPayloadValue(Value value) =>
        value.KindCase == Value.KindOneofCase.ListValue
            ? value.ListValue.Values.Select(element => element.StringValue).ToList()
            : value.StringValue;

    private PointStruct CreatePointFromChunk(DocumentChunk chunk)
    {
        // A chunk stored without an id gets one here and reads it back from the returned ids, the
        // same as every other store. Left empty, the point would have been keyed on the hash of ""
        // and the caller told its id was "" - a row nobody could find or delete by id.
        chunk.EnsureId();

        var payload = new Dictionary<string, Value>
        {
            [ChunkIdPayloadKey] = chunk.Id,
            ["document_id"] = chunk.DocumentId,
            ["content"] = chunk.Content,
            ["chunk_index"] = chunk.ChunkIndex,
            ["total_chunks"] = chunk.TotalChunks,
            ["token_count"] = chunk.TokenCount,
            ["created_at"] = chunk.CreatedAt.ToString("O")
        };
        if (chunk.VectorSpaceRevision is { } revision)
            payload[VectorSpaceRevisionPayloadKey] = revision;

        // Add custom properties
        foreach (var prop in chunk.Properties)
        {
            payload[$"prop_{prop.Key}"] = prop.Value?.ToString() ?? string.Empty;
        }

        // Add metadata (with the chunk's rich state serialized into the reserved keys)
        {
            foreach (var meta in MetadataHelper.ForStorage(chunk))
            {
                payload[$"meta_{meta.Key}"] = ToPayloadValue(meta.Value);
            }
        }

        return new PointStruct
        {
            Id = ToPointId(chunk.Id),
            Vectors = chunk.Embedding!,
            Payload = { payload }
        };
    }

    #endregion

    #region Retrieve Operations

    public async Task<DocumentChunk?> GetAsync(string id, CancellationToken cancellationToken = default)
    {
        return await GetByIdAsync(id, cancellationToken);
    }

    public async Task<DocumentChunk?> GetByIdAsync(string id, CancellationToken cancellationToken = default)
    {
        await EnsureCollectionAsync(cancellationToken);

        try
        {
            var guid = ToPointId(id);

            var points = await _client.RetrieveAsync(
                collectionName: _resolvedCollectionName!,
                id: guid,
                withPayload: true,
                withVectors: true,
                cancellationToken: cancellationToken);

            var point = points.Count > 0 ? points[0] : null;
            if (point == null) return null;

            return MapPointToChunk(point);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogRetrieveChunkFailed(_logger, ex, id);
            return null;
        }
    }

    public async Task<IEnumerable<DocumentChunk>> GetByDocumentIdAsync(
        string documentId,
        CancellationToken cancellationToken = default)
    {
        await EnsureCollectionAsync(cancellationToken);

        var points = await ScrollAllAsync(
            DocumentIdFilter(documentId),
            new WithPayloadSelector { Enable = true },
            new WithVectorsSelector { Enable = true },
            cancellationToken);

        return points.Select(MapPointToChunk).ToList();
    }

    /// <summary>
    /// Returns the ids of every chunk belonging to a document, without fetching their content or
    /// vectors.
    /// </summary>
    /// <remarks>
    /// The caller that needs this - resolving which points to delete - consumes only the ids, so
    /// requesting the full payload made the response orders of magnitude larger than the information
    /// used. Only the chunk-id payload field is selected, and vectors are excluded entirely.
    /// </remarks>
    public async Task<IReadOnlyList<string>> GetChunkIdsByDocumentIdAsync(
        string documentId,
        CancellationToken cancellationToken = default)
    {
        await EnsureCollectionAsync(cancellationToken);

        var points = await ScrollAllAsync(
            DocumentIdFilter(documentId),
            new WithPayloadSelector
            {
                Include = new PayloadIncludeSelector { Fields = { ChunkIdPayloadKey } }
            },
            new WithVectorsSelector { Enable = false },
            cancellationToken);

        return points
            .Select(p => ChunkIdFromPayload(p.Payload) ?? p.Id.Uuid)
            .ToList();
    }

    private static Filter DocumentIdFilter(string documentId) => new()
    {
        Must =
        {
            new Condition
            {
                Field = new FieldCondition
                {
                    Key = "document_id",
                    Match = new Match { Keyword = documentId }
                }
            }
        }
    };

    /// <summary>
    /// Scrolls the resolved collection to completion, bounded by
    /// <see cref="QdrantOptions.ScrollPageSize"/> per response rather than by the size of the data.
    /// </summary>
    private Task<List<RetrievedPoint>> ScrollAllAsync(
        Filter? filter,
        WithPayloadSelector payloadSelector,
        WithVectorsSelector vectorsSelector,
        CancellationToken cancellationToken)
        => QdrantScroll.AllPagesAsync<RetrievedPoint>(
            async (offset, ct) =>
            {
                var response = await _client.ScrollAsync(
                    collectionName: _resolvedCollectionName!,
                    filter: filter,
                    limit: (uint)_options.ScrollPageSize,
                    payloadSelector: payloadSelector,
                    vectorsSelector: vectorsSelector,
                    offset: offset,
                    cancellationToken: ct);

                return (response.Result, response.NextPageOffset);
            },
            cancellationToken);

    public async Task<IEnumerable<DocumentChunk>> GetChunksByIdsAsync(
        IEnumerable<string> ids,
        CancellationToken cancellationToken = default)
    {
        await EnsureCollectionAsync(cancellationToken);

        var idList = ids.ToList();
        if (idList.Count == 0) return [];

        var results = new List<DocumentChunk>();

        foreach (var id in idList)
        {
            var points = await _client.RetrieveAsync(
                collectionName: _resolvedCollectionName!,
                id: ToPointId(id),
                withPayload: true,
                withVectors: true,
                cancellationToken: cancellationToken);

            var point = points.Count > 0 ? points[0] : null;
            if (point != null)
            {
                results.Add(MapPointToChunk(point));
            }
        }

        return results;
    }

    private DocumentChunk MapPointToChunk(RetrievedPoint point)
    {
        var payload = point.Payload;

        var chunk = new DocumentChunk
        {
            Id = ChunkIdFromPayload(payload) ?? point.Id.Uuid,
            DocumentId = GetPayloadString(payload, "document_id"),
            Content = GetPayloadString(payload, "content"),
            ChunkIndex = GetPayloadInt(payload, "chunk_index"),
            TotalChunks = GetPayloadInt(payload, "total_chunks"),
            TokenCount = GetPayloadInt(payload, "token_count"),
            CreatedAt = GetPayloadDateTime(payload, "created_at"),
            VectorSpaceRevision = payload.TryGetValue(VectorSpaceRevisionPayloadKey, out var revision) && revision.HasStringValue ? revision.StringValue : null
        };

        // Extract embedding from vectors
        var denseVector = point.Vectors?.Vector?.GetDenseVector();
        if (denseVector?.Data is { Count: > 0 })
        {
            chunk.SetEmbedding(denseVector.Data.ToArray());
        }

        // Extract custom properties
        foreach (var kv in payload.Where(p => p.Key.StartsWith("prop_", StringComparison.Ordinal)))
        {
            var key = kv.Key[5..]; // Remove "prop_" prefix
            chunk.AddProperty(key, GetPayloadString(payload, kv.Key));
        }

        // Extract metadata
        chunk.Metadata = new Dictionary<string, object>();
        foreach (var kv in payload.Where(p => p.Key.StartsWith("meta_", StringComparison.Ordinal)))
        {
            var key = kv.Key[5..]; // Remove "meta_" prefix
            chunk.Metadata[key] = FromPayloadValue(kv.Value);
        }

        // Include standard fields in metadata for consumer apps (RAG source citation)
        chunk.Metadata["chunkIndex"] = chunk.ChunkIndex;
        chunk.Metadata["totalChunks"] = chunk.TotalChunks;
        chunk.Metadata["tokenCount"] = chunk.TokenCount;

        // Restore rich metadata (ChunkMetadata, ChunkQuality)
        MetadataHelper.RestoreRichMetadata(chunk);

        return chunk;
    }

    #endregion

    #region Search Operations

    public async Task<IEnumerable<DocumentChunk>> SearchAsync(
        float[] queryEmbedding,
        int topK = 10,
        float minScore = 0.0f,
        Dictionary<string, object>? filters = null,
        CancellationToken cancellationToken = default)
    {
        // Dynamic dimension adaptation: switch collection if dimension changed
        // (e.g., user changed embedding model in settings without restart)
        if (_detectedDimension.HasValue && queryEmbedding.Length != _detectedDimension.Value)
        {
            LogDimensionSwitch(_logger, _detectedDimension.Value, queryEmbedding.Length);
        }

        // Ensure collection exists for this dimension (creates if needed, switches if dimension changed)
        await EnsureCollectionForDimensionAsync(queryEmbedding.Length, cancellationToken);
        await ThrowIfSwitchedAwayAsync(cancellationToken);

        // If collection doesn't exist and auto-creation is disabled, return empty results
        if (_resolvedCollectionName == null)
        {
            return [];
        }

        // Verify the collection actually exists (may not if just switching to a new dimension)
        try
        {
            var collections = await _client.ListCollectionsAsync(cancellationToken);
            if (!collections.Any(c => c == _resolvedCollectionName))
            {
                LogCollectionNotFound(_logger, _resolvedCollectionName);
                return [];
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogCollectionCheckFailed(_logger, ex, _resolvedCollectionName);
            return [];
        }

        var qdrantFilter = BuildQdrantFilter(filters);

        var results = await _client.QueryAsync(
            collectionName: _resolvedCollectionName!,
            query: queryEmbedding,
            filter: qdrantFilter,
            scoreThreshold: minScore,
            limit: (ulong)topK,
            payloadSelector: true,
            cancellationToken: cancellationToken);

        return results.Select(r =>
        {
            var chunk = MapScoredPointToChunk(r);
            chunk.Score = r.Score;
            return chunk;
        });
    }

    /// <summary>
    /// Converts a filter dictionary to a Qdrant Filter with Must conditions.
    /// Keys are mapped to Qdrant payload field names:
    /// - Standard fields (document_id, chunk_index, etc.) → used directly
    /// - Keys with prop_/meta_ prefix → used as-is
    /// - Other keys → prefixed with meta_ (consistent with metadata storage convention)
    /// Values follow the IVectorStore filter contract (see VectorStoreBase.ExpandFilterValue):
    /// a scalar becomes a keyword Match, a collection of scalars becomes MatchAny (Keywords),
    /// and unsupported value types throw instead of silently matching nothing.
    /// </summary>
    internal static Filter? BuildQdrantFilter(Dictionary<string, object>? filters)
    {
        if (filters == null || filters.Count == 0)
            return null;

        var filter = new Filter();
        foreach (var (key, value) in filters)
        {
            var payloadKey = key switch
            {
                FilterKeys.DocumentId or "content" or "chunk_index" or "total_chunks"
                    or "token_count" or "created_at" => key,
                _ when key.StartsWith("prop_", StringComparison.Ordinal) => key,
                _ when key.StartsWith("meta_", StringComparison.Ordinal) => key,
                _ => $"meta_{key}"
            };

            var alternatives = VectorStoreBase.ExpandFilterValue(key, value);
            Match match;
            if (alternatives.Count == 1)
            {
                match = new Match { Keyword = alternatives[0] ?? string.Empty };
            }
            else
            {
                var keywords = new RepeatedStrings();
                foreach (var alternative in alternatives)
                    keywords.Strings.Add(alternative ?? string.Empty);
                match = new Match { Keywords = keywords };
            }

            filter.Must.Add(new Condition
            {
                Field = new FieldCondition
                {
                    Key = payloadKey,
                    Match = match
                }
            });
        }

        return filter;
    }

    private static DocumentChunk MapScoredPointToChunk(ScoredPoint point)
    {
        var payload = point.Payload;

        var chunk = new DocumentChunk
        {
            Id = ChunkIdFromPayload(payload) ?? point.Id.Uuid,
            DocumentId = GetPayloadString(payload, "document_id"),
            Content = GetPayloadString(payload, "content"),
            ChunkIndex = GetPayloadInt(payload, "chunk_index"),
            TotalChunks = GetPayloadInt(payload, "total_chunks"),
            TokenCount = GetPayloadInt(payload, "token_count"),
            CreatedAt = GetPayloadDateTime(payload, "created_at"),
            VectorSpaceRevision = payload.TryGetValue(VectorSpaceRevisionPayloadKey, out var revision) && revision.HasStringValue ? revision.StringValue : null
        };

        // Extract embedding from vectors if present
        var scoredDenseVector = point.Vectors?.Vector?.GetDenseVector();
        if (scoredDenseVector?.Data is { Count: > 0 })
        {
            chunk.SetEmbedding(scoredDenseVector.Data.ToArray());
        }

        // Extract custom properties
        foreach (var kv in payload.Where(p => p.Key.StartsWith("prop_", StringComparison.Ordinal)))
        {
            var key = kv.Key[5..];
            chunk.AddProperty(key, GetPayloadString(payload, kv.Key));
        }

        // Extract metadata
        chunk.Metadata = new Dictionary<string, object>();
        foreach (var kv in payload.Where(p => p.Key.StartsWith("meta_", StringComparison.Ordinal)))
        {
            var key = kv.Key[5..];
            chunk.Metadata[key] = FromPayloadValue(kv.Value);
        }

        // Include standard fields in metadata for consumer apps (RAG source citation)
        chunk.Metadata["chunkIndex"] = chunk.ChunkIndex;
        chunk.Metadata["totalChunks"] = chunk.TotalChunks;
        chunk.Metadata["tokenCount"] = chunk.TokenCount;

        // Restore rich metadata (ChunkMetadata, ChunkQuality)
        MetadataHelper.RestoreRichMetadata(chunk);

        return chunk;
    }


    #endregion

    #region Update/Delete Operations

    public async Task<bool> UpdateAsync(DocumentChunk chunk, CancellationToken cancellationToken = default)
    {
        if (chunk.Embedding == null || chunk.Embedding.Length == 0)
        {
            throw new ArgumentException("Chunk must have embedding for update", nameof(chunk));
        }

        // Validate dimension consistency if collection is already initialized
        if (_detectedDimension.HasValue && chunk.Embedding.Length != _detectedDimension.Value)
        {
            throw new InvalidOperationException(
                $"Chunk embedding dimension ({chunk.Embedding.Length}) does not match " +
                $"collection dimension ({_detectedDimension.Value}). " +
                $"Cannot update chunk '{chunk.Id}' with different dimension.");
        }

        // Use actual embedding dimension for collection resolution
        await EnsureCollectionForDimensionAsync(chunk.Embedding.Length, cancellationToken);
        await ThrowIfSwitchedAwayAsync(cancellationToken);

        var point = CreatePointFromChunk(chunk);

        await _client.UpsertAsync(
            collectionName: _resolvedCollectionName!,
            points: [point],
            cancellationToken: cancellationToken);

        return true;
    }

    public async Task<bool> DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        await EnsureCollectionAsync(cancellationToken);
        await ThrowIfSwitchedAwayAsync(cancellationToken);

        var guid = ToPointId(id);

        await _client.DeleteAsync(
            collectionName: _resolvedCollectionName!,
            id: guid,
            cancellationToken: cancellationToken);

        LogChunkDeleted(_logger, id);
        return true;
    }

    public async Task<bool> DeleteByDocumentIdAsync(string documentId, CancellationToken cancellationToken = default)
    {
        await EnsureCollectionAsync(cancellationToken);
        await ThrowIfSwitchedAwayAsync(cancellationToken);

        var filter = new Filter
        {
            Must =
            {
                new Condition
                {
                    Field = new FieldCondition
                    {
                        Key = "document_id",
                        Match = new Match { Keyword = documentId }
                    }
                }
            }
        };

        await _client.DeleteAsync(
            collectionName: _resolvedCollectionName!,
            filter: filter,
            cancellationToken: cancellationToken);

        LogDocumentChunksDeleted(_logger, documentId);
        return true;
    }

    /// <inheritdoc />
    public async Task<int> DeleteByFilterAsync(
        Dictionary<string, object> filters,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filters);
        if (filters.Count == 0)
            throw new ArgumentException(
                "Filter must contain at least one key/value; use ClearAsync to remove all vectors.",
                nameof(filters));

        await EnsureCollectionAsync(cancellationToken);
        await ThrowIfSwitchedAwayAsync(cancellationToken);

        var qdrantFilter = BuildQdrantFilter(filters);
        if (qdrantFilter is null)
            return 0;

        // Count first — Qdrant's DeleteAsync(filter) returns an operation result, not a count.
        var count = (int)await _client.CountAsync(
            _resolvedCollectionName!, qdrantFilter, cancellationToken: cancellationToken);
        if (count == 0)
            return 0;

        await _client.DeleteAsync(
            collectionName: _resolvedCollectionName!,
            filter: qdrantFilter,
            cancellationToken: cancellationToken);

        return count;
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// A point id derives from the chunk id (<see cref="ChunkStorageId"/>), so a new chunk id is a new point. The old
    /// points are read back <em>with their vectors</em> and written under the new point ids with the rewritten payload,
    /// then the old points are deleted — the vectors travel as stored and nothing is re-embedded.
    /// </para>
    /// <para>
    /// Qdrant has no multi-operation transaction. The new points are upserted before the old ones are deleted, so an
    /// interrupted call leaves the document present under both ids (recoverable by calling again with the old id
    /// removed, or by deleting the new document) rather than under neither.
    /// </para>
    /// </remarks>
    public async Task<int> ReassignDocumentAsync(
        string oldDocumentId,
        string newDocumentId,
        IReadOnlyDictionary<string, string> chunkIdMap,
        IReadOnlyDictionary<string, object?>? metadataUpdates = null,
        CancellationToken cancellationToken = default)
    {
        DocumentReassignment.ValidateArguments(oldDocumentId, newDocumentId, chunkIdMap);
        await EnsureCollectionAsync(cancellationToken);
        await ThrowIfSwitchedAwayAsync(cancellationToken);
        if (_resolvedCollectionName is null)
            return 0;

        var points = await ScrollAllAsync(
            DocumentIdFilter(oldDocumentId),
            new WithPayloadSelector { Enable = true },
            new WithVectorsSelector { Enable = true },
            cancellationToken);
        if (points.Count == 0)
            return 0;

        var chunkIds = points.Select(p => ChunkIdFromPayload(p.Payload) ?? p.Id.Uuid).ToList();
        DocumentReassignment.EnsureCovered(chunkIds, chunkIdMap);

        var targetCount = await _client.CountAsync(
            _resolvedCollectionName, DocumentIdFilter(newDocumentId), cancellationToken: cancellationToken);
        if (targetCount > 0)
            throw DocumentReassignment.TargetDocumentNotEmpty(newDocumentId);

        var newPointIds = chunkIds.Select(id => (PointId)ToPointId(chunkIdMap[id])).ToList();
        var existing = await _client.RetrieveAsync(
            _resolvedCollectionName,
            newPointIds,
            new WithPayloadSelector { Include = new PayloadIncludeSelector { Fields = { ChunkIdPayloadKey } } },
            new WithVectorsSelector { Enable = false },
            cancellationToken: cancellationToken);
        if (existing.Count > 0)
            throw DocumentReassignment.TargetChunkIdsTaken(
                existing.Select(p => ChunkIdFromPayload(p.Payload) ?? p.Id.Uuid).ToList());

        var moved = new List<PointStruct>(points.Count);
        for (var i = 0; i < points.Count; i++)
        {
            var point = points[i];
            var newId = chunkIdMap[chunkIds[i]];
            var dense = point.Vectors?.Vector?.GetDenseVector();
            if (dense?.Data is not { Count: > 0 })
                throw new InvalidOperationException(
                    $"Point for chunk '{chunkIds[i]}' has no dense vector to carry over; the document was not moved.");

            var payload = new Dictionary<string, Value>(point.Payload.Count);
            foreach (var (key, value) in point.Payload)
                payload[key] = value;
            payload[ChunkIdPayloadKey] = newId;
            payload["document_id"] = newDocumentId;

            // Metadata lives in meta_-prefixed string and string-list fields (see CreatePointFromChunk); rewrite it through the shared
            // rules and write it back in the same form.
            var metadata = payload
                .Where(kv => kv.Key.StartsWith("meta_", StringComparison.Ordinal))
                .ToDictionary(kv => kv.Key[5..], kv => FromPayloadValue(kv.Value));
            var rewritten = DocumentReassignment.RewriteMetadata(
                metadata, oldDocumentId, newDocumentId, newId, metadataUpdates);
            foreach (var key in metadata.Keys)
                payload.Remove($"meta_{key}");
            foreach (var (key, value) in rewritten)
                payload[$"meta_{key}"] = ToPayloadValue(value);

            moved.Add(new PointStruct
            {
                Id = ToPointId(newId),
                Vectors = dense.Data.ToArray(),
                Payload = { payload }
            });
        }

        await _client.UpsertAsync(
            collectionName: _resolvedCollectionName,
            points: moved,
            cancellationToken: cancellationToken);

        await _client.DeleteAsync(
            collectionName: _resolvedCollectionName,
            ids: points.Select(p => Guid.Parse(p.Id.Uuid)).ToList(),
            cancellationToken: cancellationToken);

        return points.Count;
    }

    public async Task<bool> ExistsAsync(string id, CancellationToken cancellationToken = default)
    {
        var chunk = await GetByIdAsync(id, cancellationToken);
        return chunk != null;
    }

    #endregion

    #region Count/Clear Operations

    /// <summary>The payload key holding the vector-space revision a point's vector was computed in (absent when none was reported).</summary>
    private const string VectorSpaceRevisionPayloadKey = "vector_space_revision";

    /// <summary>Points whose recorded revision is not <paramref name="vectorSpaceRevision"/> — including points written without one.</summary>
    private static Filter OutsideSpaceFilter(string vectorSpaceRevision) => new()
    {
        MustNot =
        {
            new Condition
            {
                Field = new FieldCondition
                {
                    Key = VectorSpaceRevisionPayloadKey,
                    Match = new Match { Keyword = vectorSpaceRevision }
                }
            }
        }
    };

    /// <inheritdoc />
    /// <remarks>Every point of a collection holds a vector, so every point whose revision differs or was never recorded counts.</remarks>
    public async Task<int?> CountVectorsOutsideSpaceAsync(string vectorSpaceRevision, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(vectorSpaceRevision);
        await EnsureCollectionAsync(cancellationToken);
        return (int)await _client.CountAsync(
            _resolvedCollectionName!, OutsideSpaceFilter(vectorSpaceRevision), exact: true, cancellationToken: cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>?> GetChunkIdsOutsideSpaceAsync(string vectorSpaceRevision, int limit, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(vectorSpaceRevision);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        await EnsureCollectionAsync(cancellationToken);
        var response = await _client.ScrollAsync(
            collectionName: _resolvedCollectionName!,
            filter: OutsideSpaceFilter(vectorSpaceRevision),
            limit: (uint)limit,
            payloadSelector: new WithPayloadSelector { Include = new PayloadIncludeSelector { Fields = { ChunkIdPayloadKey } } },
            vectorsSelector: false,
            cancellationToken: cancellationToken);
        return response.Result.Select(p => ChunkIdFromPayload(p.Payload) ?? p.Id.Uuid).ToList();
    }

    /// <inheritdoc />
    /// <remarks>Sets the revision payload on every point that has none (Qdrant's is-empty condition on the payload key).</remarks>
    public async Task<int?> AdoptUnrecordedVectorsAsync(string vectorSpaceRevision, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(vectorSpaceRevision);
        await EnsureCollectionAsync(cancellationToken);
        await ThrowIfSwitchedAwayAsync(cancellationToken);
        var unrecorded = new Filter
        {
            Must = { new Condition { IsEmpty = new IsEmptyCondition { Key = VectorSpaceRevisionPayloadKey } } }
        };
        var count = (int)await _client.CountAsync(_resolvedCollectionName!, unrecorded, exact: true, cancellationToken: cancellationToken);
        if (count == 0)
            return 0;

        await _client.SetPayloadAsync(
            _resolvedCollectionName!,
            new Dictionary<string, Value> { [VectorSpaceRevisionPayloadKey] = vectorSpaceRevision },
            unrecorded,
            cancellationToken: cancellationToken);
        return count;
    }

    public async Task<int> CountAsync(CancellationToken cancellationToken = default)
    {
        return await GetCountAsync(cancellationToken);
    }

    public async Task<int> GetCountAsync(CancellationToken cancellationToken = default)
    {
        await EnsureCollectionAsync(cancellationToken);

        var info = await _client.GetCollectionInfoAsync(_resolvedCollectionName!, cancellationToken);
        return (int)info.PointsCount;
    }

    public async Task<int> GetDistinctDocumentCountAsync(CancellationToken cancellationToken = default)
    {
        return (await ReadDocumentIdsAsync(cancellationToken)).Count;
    }

    /// <inheritdoc />
    /// <remarks>The whole collection is scrolled (document ids only) before the first id is returned.</remarks>
    public async IAsyncEnumerable<string> GetDocumentIdsAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var documentId in await ReadDocumentIdsAsync(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return documentId;
        }
    }

    private async Task<HashSet<string>> ReadDocumentIdsAsync(CancellationToken cancellationToken)
    {
        await EnsureCollectionAsync(cancellationToken);

        var points = await ScrollAllAsync(
            filter: null,
            new WithPayloadSelector
            {
                Include = new PayloadIncludeSelector { Fields = { "document_id" } }
            },
            new WithVectorsSelector { Enable = false },
            cancellationToken);

        var documentIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var point in points)
        {
            var docId = GetPayloadString(point.Payload, "document_id");
            if (!string.IsNullOrEmpty(docId))
                documentIds.Add(docId);
        }

        return documentIds;
    }

    /// <summary>
    /// Deletes this store's collection - the one a first store or search would use, whether or not this instance has
    /// touched it yet. The next store or search creates it again.
    /// </summary>
    /// <remarks>
    /// The collection is the one this instance resolved, or else the one the naming strategy names: the base name
    /// (<see cref="CollectionNamingStrategy.Fixed"/>), or the base name and the bound identity's fingerprint
    /// (<see cref="CollectionNamingStrategy.ModelFingerprint"/>). A missing collection is nothing to clear.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// The naming strategy is <see cref="CollectionNamingStrategy.ModelFingerprint"/>, no identity is bound, and this
    /// instance has not resolved a collection: which collection is this store's cannot be known.
    /// </exception>
    public async Task ClearAsync(CancellationToken cancellationToken = default)
    {
        await _initLock.WaitAsync(cancellationToken);
        try
        {
            var collectionToClear = _resolvedCollectionName ?? _options.NamingStrategy switch
            {
                CollectionNamingStrategy.ModelFingerprint when _boundIdentity is not null
                    => $"{_options.BaseCollectionName}_{_boundIdentity.Fingerprint}",
                CollectionNamingStrategy.ModelFingerprint => throw new InvalidOperationException(
                    $"Cannot tell which collection to clear: the naming strategy is ModelFingerprint and no embedding identity " +
                    $"is bound, so the collection under '{_options.BaseCollectionName}' depends on the model. Bind the " +
                    "identity (BindIdentity) first, or use the store through a retriever or indexer that binds it."),
                _ => _options.BaseCollectionName
            };

            var collections = await _client.ListCollectionsAsync(cancellationToken);
            if (SupportsEmbeddingSpaces && await ReadActiveCollectionAsync(cancellationToken) is not null)
            {
                // A switched deployment: every space goes, and the alias, so the next write starts a fresh index.
                await _client.UpdateAliasesAsync(
                    [new AliasOperations { DeleteAlias = new DeleteAlias { AliasName = ActiveAliasName } }],
                    cancellationToken: cancellationToken);
                foreach (var space in collections.Where(c => c != collectionToClear && IsSpaceCollection(c)))
                {
#pragma warning disable CA2016 // Qdrant SDK does not accept CancellationToken for DeleteCollectionAsync
                    await _client.DeleteCollectionAsync(space);
#pragma warning restore CA2016
                }
            }
            if (!collections.Any(c => c == collectionToClear))
            {
                LogClearNoCollection(_logger, collectionToClear);
            }
            else
            {
                // A failed delete propagates: a caller that clears for a clean start must not proceed over old data.
#pragma warning disable CA2016 // Qdrant SDK does not accept CancellationToken for DeleteCollectionAsync
                await _client.DeleteCollectionAsync(collectionToClear);
#pragma warning restore CA2016
                LogCollectionCleared(_logger, collectionToClear);
            }

            // Reset state under lock to prevent race conditions
            _collectionInitialized = false;
            _detectedDimension = null;
            _resolvedCollectionName = null;

            // Note: Do NOT recreate collection here. Let next Store/Search operation
            // initialize with the correct dimension automatically.
        }
        finally
        {
            _initLock.Release();
        }
    }

    #endregion

    #region Helper Methods

    /// <summary>Whether <paramref name="collection"/> is a space of this base name: <c>{base}_</c> and an 8-hex fingerprint.</summary>
    private bool IsSpaceCollection(string collection)
    {
        var prefix = _options.BaseCollectionName + "_";
        if (!collection.StartsWith(prefix, StringComparison.Ordinal) || collection.Length != prefix.Length + 8)
            return false;
        return collection.AsSpan(prefix.Length).ToString().All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));
    }

    private static string GetPayloadString(MapField<string, Value> payload, string key)
    {
        if (payload.TryGetValue(key, out var value))
        {
            return value.StringValue ?? string.Empty;
        }
        return string.Empty;
    }

    private static int GetPayloadInt(MapField<string, Value> payload, string key)
    {
        if (payload.TryGetValue(key, out var value))
        {
            return (int)value.IntegerValue;
        }
        return 0;
    }

    private static DateTime GetPayloadDateTime(MapField<string, Value> payload, string key)
    {
        if (payload.TryGetValue(key, out var value) && !string.IsNullOrEmpty(value.StringValue))
        {
            if (DateTime.TryParse(value.StringValue, out var dt))
            {
                return dt;
            }
        }
        return DateTime.UtcNow;
    }

    #endregion

    /// <summary>
    /// Disposes synchronously, for a container or scope disposed with <c>Dispose()</c> (which throws on a service that is
    /// only <see cref="IAsyncDisposable"/>). Blocks on <see cref="DisposeAsync"/>.
    /// </summary>
    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
        GC.SuppressFinalize(this);
    }

    public ValueTask DisposeAsync()
    {
        _client.Dispose();
        _initLock.Dispose();
        GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }

    #region LoggerMessage Definitions

    [LoggerMessage(Level = LogLevel.Information, Message = "Qdrant collection ready: '{Collection}' (dim={Dimension}, strategy={Strategy})")]
    private static partial void LogCollectionReady(ILogger logger, string collection, int dimension, CollectionNamingStrategy strategy);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to initialize Qdrant collection '{Collection}'; the failure is propagated and the next operation retries")]
    private static partial void LogCollectionInitFailed(ILogger logger, Exception exception, string collection);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Qdrant collection '{Collection}' is empty, but these collections share base name '{BaseName}' and hold data: {Siblings}. If the naming strategy or the embedding identity changed, that data is not visible here and every search will return nothing - re-index or migrate it.")]
    private static partial void LogPopulatedSiblings(ILogger logger, string collection, string baseName, string siblings);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Could not count points in sibling collection '{Collection}'")]
    private static partial void LogSiblingCountFailed(ILogger logger, Exception exception, string collection);

    [LoggerMessage(Level = LogLevel.Information, Message = "Created Qdrant collection '{CollectionName}' with dimension {Dimension}")]
    private static partial void LogCollectionCreated(ILogger logger, string collectionName, int dimension);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Stored chunk {ChunkId} for document {DocumentId}")]
    private static partial void LogChunkStored(ILogger logger, string chunkId, string documentId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Stored {Count} chunks in batch (dim={Dimension})")]
    private static partial void LogBatchStored(ILogger logger, int count, int dimension);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Failed to retrieve chunk {ChunkId}")]
    private static partial void LogRetrieveChunkFailed(ILogger logger, Exception exception, string chunkId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Deleted chunk {ChunkId}")]
    private static partial void LogChunkDeleted(ILogger logger, string chunkId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Deleted chunks for document {DocumentId}")]
    private static partial void LogDocumentChunksDeleted(ILogger logger, string documentId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Clear: Qdrant collection '{CollectionName}' does not exist, nothing to clear")]
    private static partial void LogClearNoCollection(ILogger logger, string collectionName);

    [LoggerMessage(Level = LogLevel.Information, Message = "Cleared Qdrant collection '{CollectionName}'")]
    private static partial void LogCollectionCleared(ILogger logger, string collectionName);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Qdrant collection '{CollectionName}' holds points but recorded no embedding identity; recorded {Provider}/{Model} ({Dimension}d) as its identity. If its points were written by another model, re-index it")]
    private static partial void LogIdentityAdopted(ILogger logger, string collectionName, string provider, string model, int dimension);

    [LoggerMessage(Level = LogLevel.Information, Message = "Search dimension changed from {OldDimension} to {NewDimension}, switching collection")]
    private static partial void LogDimensionSwitch(ILogger logger, int oldDimension, int newDimension);

    [LoggerMessage(Level = LogLevel.Information, Message = "Collection '{CollectionName}' not found, returning empty results")]
    private static partial void LogCollectionNotFound(ILogger logger, string collectionName);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to check collection '{CollectionName}' existence")]
    private static partial void LogCollectionCheckFailed(ILogger logger, Exception exception, string collectionName);

    [LoggerMessage(Level = LogLevel.Information, Message = "Embedding identity bound: {Provider}:{Model} ({Dimension}d)")]
    private static partial void LogIdentityBound(ILogger logger, string provider, string model, int dimension);

    #endregion
}
