using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Application.Utilities;
using FluxIndex.Core.Domain.Entities;
using FluxIndex.Core.Domain.Exceptions;
using FluxIndex.Core.Domain.ValueObjects;
using Microsoft.Extensions.Logging;

namespace FluxIndex.Core.Application.Services.Base;

/// <summary>
/// Base class for vector store implementations.
/// Provides common functionality including validation, metadata handling, and search result processing.
/// Follows Template Method pattern - providers implement Core methods for storage-specific operations.
/// </summary>
/// <example>
/// // SQLite implementation:
/// public class SQLiteVectorStore : VectorStoreBase
/// {
///     protected override Task&lt;string&gt; StoreCoreAsync(DocumentChunk chunk, CancellationToken ct)
///     {
///         // SQLite-specific storage logic
///     }
///     protected override Task&lt;IEnumerable&lt;ScoredChunk&gt;&gt; SearchCoreAsync(
///         float[] queryEmbedding, int topK, Dictionary&lt;string, object&gt;? filters, CancellationToken ct)
///     {
///         // In-memory cosine similarity search; apply filters before any candidate trimming
///     }
/// }
/// </example>
public abstract partial class VectorStoreBase : IVectorStore
{
    protected ILogger? Logger { get; }

    protected VectorStoreBase()
    {
    }

    protected VectorStoreBase(ILogger logger)
    {
        Logger = logger;
    }

    #region Abstract Methods - Provider Must Implement

    /// <summary>
    /// Core storage implementation. Called after validation and metadata preparation.
    /// </summary>
    /// <param name="chunk">Chunk with validated and enriched metadata.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The stored chunk's ID.</returns>
    protected abstract Task<string> StoreCoreAsync(DocumentChunk chunk, CancellationToken cancellationToken);


    /// <summary>
    /// Core retrieval by ID implementation.
    /// </summary>
    protected abstract Task<DocumentChunk?> GetCoreAsync(string id, CancellationToken cancellationToken);

    /// <summary>
    /// Core vector search implementation.
    /// Returns results with scores; minScore filtering and sorting handled by base class.
    /// </summary>
    /// <param name="queryEmbedding">Query vector.</param>
    /// <param name="topK">Maximum results to return.</param>
    /// <param name="filters">Optional metadata equality filters. Implementations SHOULD apply these
    /// natively (or at least before any internal candidate trimming) so that matching chunks are not
    /// crowded out of the candidate window by higher-scoring non-matching chunks. The base class
    /// re-applies <see cref="MatchesMetadataFilter"/> as an idempotent correctness backstop, so an
    /// implementation that cannot push filters down may ignore this parameter at the cost of recall,
    /// never correctness.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Search results with scores (no minScore filtering needed).</returns>
    protected abstract Task<IEnumerable<ScoredChunk>> SearchCoreAsync(
        float[] queryEmbedding,
        int topK,
        Dictionary<string, object>? filters,
        CancellationToken cancellationToken);

    /// <summary>
    /// Core delete by ID implementation.
    /// </summary>
    protected abstract Task<bool> DeleteCoreAsync(string id, CancellationToken cancellationToken);

    /// <summary>
    /// Core update implementation.
    /// </summary>
    protected abstract Task<bool> UpdateCoreAsync(DocumentChunk chunk, CancellationToken cancellationToken);

    /// <summary>
    /// Core retrieval by document ID implementation.
    /// </summary>
    protected abstract Task<IEnumerable<DocumentChunk>> GetByDocumentIdCoreAsync(
        string documentId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Core delete by document ID implementation.
    /// </summary>
    protected abstract Task<bool> DeleteByDocumentIdCoreAsync(
        string documentId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Core count implementation.
    /// </summary>
    protected abstract Task<int> CountCoreAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Core clear implementation.
    /// </summary>
    protected abstract Task ClearCoreAsync(CancellationToken cancellationToken);

    #endregion

    #region Embedding identity

    private EmbeddingIdentity? _boundIdentity;
    private volatile bool _identityVerified;

    /// <inheritdoc />
    public EmbeddingIdentity? BoundIdentity => _boundIdentity;

    /// <inheritdoc />
    /// <remarks>
    /// Binding a different identity than the one already bound throws <see cref="EmbeddingModelMismatchException"/>. A
    /// store that records the identity (<see cref="ReadRecordedIdentityAsync"/>) also compares it with the record at its
    /// next write or search, so a model switched between processes — or between request scopes, for a store registered
    /// per scope — is refused too.
    /// </remarks>
    public void BindIdentity(EmbeddingIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        if (_boundIdentity is { } bound)
        {
            if (bound != identity)
                throw new EmbeddingModelMismatchException(bound, identity);
            return;
        }

        _boundIdentity = identity;
        _identityVerified = false;
    }

    /// <inheritdoc />
    public async Task<EmbeddingIdentity?> GetRecordedIdentityAsync(CancellationToken cancellationToken = default) =>
        EmbeddingIdentityRecord.Parse(await ReadRecordedIdentityAsync(cancellationToken));

    /// <summary>
    /// The identity recorded in the store (<see cref="EmbeddingIdentityRecord"/> form), or null when there is none. The
    /// default records nothing: such a store guards its identity within one instance only.
    /// </summary>
    protected virtual Task<string?> ReadRecordedIdentityAsync(CancellationToken cancellationToken) => Task.FromResult<string?>(null);

    /// <summary>Records <paramref name="record"/> (<see cref="EmbeddingIdentityRecord"/> form) as the store's identity.</summary>
    protected virtual Task WriteRecordedIdentityAsync(string record, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Removes the recorded identity — the store holds no vectors any more.</summary>
    protected virtual Task ForgetRecordedIdentityAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public Task<int?> CountVectorsOutsideSpaceAsync(string vectorSpaceRevision, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(vectorSpaceRevision);
        return CountVectorsOutsideSpaceCoreAsync(vectorSpaceRevision, cancellationToken);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<string>?> GetChunkIdsOutsideSpaceAsync(string vectorSpaceRevision, int limit, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(vectorSpaceRevision);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        return GetChunkIdsOutsideSpaceCoreAsync(vectorSpaceRevision, limit, cancellationToken);
    }

    /// <inheritdoc />
    public Task<int?> AdoptUnrecordedVectorsAsync(string vectorSpaceRevision, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(vectorSpaceRevision);
        return AdoptUnrecordedVectorsCoreAsync(vectorSpaceRevision, cancellationToken);
    }

    /// <summary>
    /// Records <paramref name="vectorSpaceRevision"/> on the stored vectors that have no revision and returns how many. The
    /// default keeps no revision and answers null.
    /// </summary>
    protected virtual Task<int?> AdoptUnrecordedVectorsCoreAsync(string vectorSpaceRevision, CancellationToken cancellationToken) =>
        Task.FromResult<int?>(null);

    /// <summary>
    /// Counts the vectors whose recorded <see cref="DocumentChunk.VectorSpaceRevision"/> is not
    /// <paramref name="vectorSpaceRevision"/> (or is missing). The default keeps no revision and answers null.
    /// </summary>
    protected virtual Task<int?> CountVectorsOutsideSpaceCoreAsync(string vectorSpaceRevision, CancellationToken cancellationToken) =>
        Task.FromResult<int?>(null);

    /// <summary>
    /// Up to <paramref name="limit"/> ids of the chunks <see cref="CountVectorsOutsideSpaceCoreAsync"/> counts, ordered by id.
    /// The default keeps no revision and answers null.
    /// </summary>
    protected virtual Task<IReadOnlyList<string>?> GetChunkIdsOutsideSpaceCoreAsync(string vectorSpaceRevision, int limit, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<string>?>(null);

    /// <inheritdoc />
    /// <remarks>False unless the store overrides it; the space members then throw <see cref="NotSupportedException"/>.</remarks>
    public virtual bool SupportsEmbeddingSpaces => false;

    /// <inheritdoc />
    public virtual Task<IReadOnlyList<string>> GetChunkIdsMissingFromSpaceAsync(EmbeddingIdentity space, int limit, CancellationToken cancellationToken = default) =>
        throw SpacesNotSupported();

    /// <inheritdoc />
    public virtual Task StoreInSpaceAsync(EmbeddingIdentity space, IReadOnlyList<DocumentChunk> chunks, CancellationToken cancellationToken = default) =>
        throw SpacesNotSupported();

    /// <inheritdoc />
    public virtual Task<bool> TryActivateSpaceAsync(EmbeddingIdentity space, CancellationToken cancellationToken = default) =>
        throw SpacesNotSupported();

    /// <inheritdoc />
    public virtual Task<bool> DropEmbeddingSpaceAsync(EmbeddingIdentity space, CancellationToken cancellationToken = default) =>
        throw SpacesNotSupported();

    /// <inheritdoc />
    public virtual Task<int> ResetActiveSpaceAsync(EmbeddingIdentity space, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} cannot reset its embedding space in place; clear it (ClearAsync) and index with the next model.");

    private NotSupportedException SpacesNotSupported() =>
        new($"{GetType().Name} does not keep embedding spaces, so it cannot switch embedding models.");

    /// <summary>
    /// Compares the bound identity with the recorded one, once per instance: a different record throws
    /// <see cref="EmbeddingModelMismatchException"/>; no record gets the bound identity recorded — adopted with a warning
    /// when the store already holds vectors written before identities were recorded. Nothing while no identity is bound.
    /// </summary>
    private async Task VerifyIdentityAsync(CancellationToken cancellationToken)
    {
        if (_identityVerified || _boundIdentity is not { } bound)
            return;

        if (EmbeddingIdentityRecord.Parse(await ReadRecordedIdentityAsync(cancellationToken)) is { } recorded)
        {
            if (recorded != bound)
                throw new EmbeddingModelMismatchException(recorded, bound);
        }
        else
        {
            var held = await CountCoreAsync(cancellationToken);
            await WriteRecordedIdentityAsync(EmbeddingIdentityRecord.Format(bound), cancellationToken);
            if (held > 0 && Logger is not null)
                LogIdentityAdopted(Logger, GetType().Name, held, bound.Provider, bound.Model, bound.Dimension);
        }

        _identityVerified = true;
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "{Store} holds {Count} vectors but recorded no embedding identity; recorded {Provider}/{Model} ({Dimension}d) as its identity. If its vectors were written by another model, re-index")]
    private static partial void LogIdentityAdopted(ILogger logger, string store, int count, string provider, string model, int dimension);

    #endregion

    #region IVectorStore Implementation

    /// <inheritdoc />
    public async Task<string> StoreAsync(DocumentChunk chunk, CancellationToken cancellationToken = default)
    {
        ValidateChunk(chunk);
        PrepareMetadata(chunk);
        await VerifyIdentityAsync(cancellationToken);
        return await StoreCoreAsync(chunk, cancellationToken);
    }

    /// <summary>
    /// What <see cref="StoreAsync"/> does before it writes, for a store that writes <paramref name="chunks"/> itself: validates
    /// each chunk, prepares its metadata and checks the bound embedding identity.
    /// </summary>
    protected async Task PrepareToStoreAsync(IEnumerable<DocumentChunk> chunks, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        foreach (var chunk in chunks)
        {
            ValidateChunk(chunk);
            PrepareMetadata(chunk);
        }

        await VerifyIdentityAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Default implementation processes chunks sequentially.
    /// Override for batch optimization if provider supports it.
    /// </remarks>
    public virtual async Task<IEnumerable<string>> StoreBatchAsync(
        IEnumerable<DocumentChunk> chunks,
        CancellationToken cancellationToken = default)
    {
        var ids = new List<string>();
        foreach (var chunk in chunks)
        {
            var id = await StoreAsync(chunk, cancellationToken);
            ids.Add(id);
        }
        return ids;
    }

    /// <inheritdoc />
    public Task<DocumentChunk?> GetAsync(string id, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(id))
            return Task.FromResult<DocumentChunk?>(null);

        return GetCoreAsync(id, cancellationToken);
    }

    /// <inheritdoc />
    public Task<DocumentChunk?> GetByIdAsync(string id, CancellationToken cancellationToken = default)
    {
        return GetAsync(id, cancellationToken);
    }

    /// <inheritdoc />
    public Task<IEnumerable<DocumentChunk>> GetByDocumentIdAsync(
        string documentId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(documentId))
            return Task.FromResult<IEnumerable<DocumentChunk>>([]);

        return GetByDocumentIdCoreAsync(documentId, cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Default implementation retrieves chunks individually.
    /// Override for batch optimization if provider supports it.
    /// </remarks>
    public virtual async Task<IEnumerable<DocumentChunk>> GetChunksByIdsAsync(
        IEnumerable<string> ids,
        CancellationToken cancellationToken = default)
    {
        var chunks = new List<DocumentChunk>();
        foreach (var id in ids)
        {
            var chunk = await GetAsync(id, cancellationToken);
            if (chunk != null)
                chunks.Add(chunk);
        }
        return chunks;
    }

    /// <inheritdoc />
    public async Task<IEnumerable<DocumentChunk>> SearchAsync(
        float[] queryEmbedding,
        int topK = 10,
        float minScore = 0.0f,
        Dictionary<string, object>? filters = null,
        CancellationToken cancellationToken = default)
    {
        if (queryEmbedding == null || queryEmbedding.Length == 0)
            return [];

        if (topK <= 0)
            return [];

        // Fail-loud at call time: unsupported filter values must throw here, not on (possibly
        // deferred) result enumeration, and regardless of whether any row reaches the backstop.
        ValidateFilters(filters);
        await VerifyIdentityAsync(cancellationToken);

        var results = await SearchCoreAsync(queryEmbedding, topK, filters, cancellationToken);

        // Metadata backstop MUST run before the topK trim: trimming first lets higher-scoring
        // non-matching chunks crowd matching ones out of the window (multi-tenant recall loss).
        // Idempotent w.r.t. native filtering done inside SearchCoreAsync.
        if (filters != null && filters.Count > 0)
        {
            var matcher = MetadataFilterMatcher.Compile(filters);
            results = results.Where(r => matcher.Matches(r.Chunk.DocumentId, r.Chunk.Metadata));
        }

        return SearchResultProcessor.FilterAndSort(results, minScore, topK);
    }

    /// <summary>
    /// Returns true if a chunk with <paramref name="documentId"/> and <paramref name="metadata"/>
    /// satisfies every entry in <paramref name="filters"/>: an entry under
    /// <see cref="FilterKeys.DocumentId"/> compares the document id, every other entry an equal
    /// (ordinal string, JSON-normalized) metadata value. A collection-valued filter entry
    /// matches when the value equals ANY of its elements (see
    /// <see cref="ExpandFilterValue"/>), and a collection-valued metadata value matches when ANY of
    /// its elements does (see <see cref="MetadataElements"/>). Shared by search post-filtering and
    /// <see cref="DeleteByFilterAsync"/> so both agree on match semantics.
    /// <para>
    /// This overload expands the filter on every call. Matching more than one row against the same
    /// filter — every in-memory post-filter loop does — belongs on
    /// <see cref="MetadataFilterMatcher.Compile"/> instead, which expands once.
    /// </para>
    /// </summary>
    public static bool MatchesMetadataFilter(
        string? documentId,
        IReadOnlyDictionary<string, object>? metadata,
        IReadOnlyDictionary<string, object> filters)
        => MetadataFilterMatcher.Compile(filters).Matches(documentId, metadata);

    /// <summary>
    /// Expands a filter value into its normalized match alternatives, enforcing the
    /// <see cref="IVectorStore.SearchAsync"/> filter contract:
    /// a scalar (string / number / bool / scalar <see cref="System.Text.Json.JsonElement"/>)
    /// yields one alternative; a collection of scalars (any non-string <see cref="System.Collections.IEnumerable"/>
    /// or a JsonElement array) yields one alternative per element (OR / MatchAny semantics).
    /// Anything else — arbitrary objects, nested collections, empty collections — throws
    /// <see cref="ArgumentException"/> so a filter is never silently un-matchable
    /// (previously e.g. a <c>List&lt;string&gt;</c> degraded to its <c>ToString()</c> type name
    /// and returned zero results without any signal).
    /// </summary>
    /// <param name="key">Filter key, used in exception messages only.</param>
    /// <param name="value">Filter value to expand.</param>
    public static IReadOnlyList<string?> ExpandFilterValue(string key, object? value)
    {
        switch (value)
        {
            case null:
            case string:
            case bool:
                return [NormalizeFilterValue(value)];

            case System.Text.Json.JsonElement je:
                switch (je.ValueKind)
                {
                    case System.Text.Json.JsonValueKind.Array:
                        var elements = new List<string?>();
                        foreach (var item in je.EnumerateArray())
                        {
                            if (item.ValueKind is System.Text.Json.JsonValueKind.Array
                                or System.Text.Json.JsonValueKind.Object)
                                throw UnsupportedFilterValue(key, $"a JSON array containing a nested {item.ValueKind}");
                            elements.Add(NormalizeFilterValue(item));
                        }
                        return elements.Count > 0
                            ? elements
                            : throw EmptyFilterCollection(key);

                    case System.Text.Json.JsonValueKind.Object:
                        throw UnsupportedFilterValue(key, "a JSON object");

                    default:
                        return [NormalizeFilterValue(je)];
                }

            case System.Collections.IEnumerable enumerable:
                var alternatives = new List<string?>();
                foreach (var item in enumerable)
                {
                    if (item is System.Collections.IEnumerable and not string
                        || item is System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.Array or System.Text.Json.JsonValueKind.Object })
                        throw UnsupportedFilterValue(key, "a collection containing nested collections or objects");
                    if (item is not (null or string or bool or IFormattable or System.Text.Json.JsonElement))
                        throw UnsupportedFilterValue(key, $"a collection containing a {item.GetType().Name}");
                    alternatives.Add(NormalizeFilterValue(item));
                }
                return alternatives.Count > 0
                    ? alternatives
                    : throw EmptyFilterCollection(key);

            case IFormattable:
                return [NormalizeFilterValue(value)];

            default:
                throw UnsupportedFilterValue(key, $"a {value.GetType().Name}");
        }
    }

    /// <summary>
    /// Eagerly validates every filter value against the IVectorStore filter contract
    /// (via <see cref="ExpandFilterValue"/>), throwing <see cref="ArgumentException"/> for
    /// unsupported values. Call at API entry points so violations surface at call time.
    /// </summary>
    public static void ValidateFilters(IReadOnlyDictionary<string, object>? filters)
    {
        if (filters is not { Count: > 0 })
            return;
        foreach (var (key, value) in filters)
            ExpandFilterValue(key, value);
    }

    private static ArgumentException UnsupportedFilterValue(string key, string what) => new(
        $"Filter '{key}' has an unsupported value: {what}. Supported: a scalar " +
        "(string/number/bool/scalar JsonElement) for equality, or a collection of scalars " +
        "for multi-value OR (MatchAny) matching.");

    private static ArgumentException EmptyFilterCollection(string key) => new(
        $"Filter '{key}' is an empty collection - its match semantics are ambiguous. " +
        "Pass at least one value, or omit the key to not filter on it.");

    /// <summary>
    /// The elements of a collection-valued metadata value (an array, a list, a JSON array), or null when the value is a
    /// scalar or an object. A chunk whose metadata holds several values for a key matches a filter naming any of them, in
    /// every store and in the keyword index.
    /// </summary>
    public static IReadOnlyList<object?>? MetadataElements(object? value) => value switch
    {
        null or string or System.Collections.IDictionary => null,
        System.Text.Json.JsonElement json => json.ValueKind == System.Text.Json.JsonValueKind.Array
            ? [.. json.EnumerateArray().Select(item => (object?)item)]
            : null,
        System.Collections.IEnumerable collection => [.. collection.Cast<object?>()],
        _ => null,
    };

    /// <summary>
    /// Normalizes a metadata/filter value to its JSON text representation so that values compare
    /// equal across a JSON round-trip (e.g. .NET <c>true</c> vs a deserialized
    /// <see cref="System.Text.Json.JsonElement"/> reading "true") and across native store
    /// pushdown (jsonb text extraction) vs in-memory comparison.
    /// </summary>
    public static string? NormalizeFilterValue(object? value) => value switch
    {
        null => null,
        bool b => b ? "true" : "false",
        System.Text.Json.JsonElement je => je.ValueKind switch
        {
            System.Text.Json.JsonValueKind.True => "true",
            System.Text.Json.JsonValueKind.False => "false",
            _ => je.ToString(),
        },
        IFormattable f => f.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
        _ => value.ToString(),
    };

    /// <inheritdoc />
    /// <remarks>
    /// Default implementation throws; stores capable of metadata-scoped deletion override this.
    /// </remarks>
    public virtual Task<int> DeleteByFilterAsync(
        Dictionary<string, object> filters,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException(
            $"{GetType().Name} does not support DeleteByFilterAsync.");

    /// <inheritdoc />
    /// <remarks>
    /// Default implementation throws; every store derived from this base in FluxIndex overrides it.
    /// </remarks>
    public virtual Task<int> ReassignDocumentAsync(
        string oldDocumentId,
        string newDocumentId,
        IReadOnlyDictionary<string, string> chunkIdMap,
        IReadOnlyDictionary<string, object?>? metadataUpdates = null,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException(
            $"{GetType().Name} does not support ReassignDocumentAsync.");

    /// <inheritdoc />
    public Task<bool> DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(id))
            return Task.FromResult(false);

        return DeleteCoreAsync(id, cancellationToken);
    }

    /// <inheritdoc />
    public Task<bool> DeleteByDocumentIdAsync(string documentId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(documentId))
            return Task.FromResult(false);

        return DeleteByDocumentIdCoreAsync(documentId, cancellationToken);
    }

    /// <inheritdoc />
    public virtual async Task<bool> ExistsAsync(string id, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(id))
            return false;

        var chunk = await GetCoreAsync(id, cancellationToken);
        return chunk != null;
    }

    /// <inheritdoc />
    public virtual async Task<bool> UpdateAsync(DocumentChunk chunk, CancellationToken cancellationToken = default)
    {
        if (chunk == null || string.IsNullOrWhiteSpace(chunk.Id))
            return false;

        // Update timestamp in metadata
        chunk.Metadata = MetadataHelper.EnsureInitialized(chunk.Metadata);
        MetadataHelper.SetUpdatedTimestamp(chunk.Metadata);

        await VerifyIdentityAsync(cancellationToken);
        return await UpdateCoreAsync(chunk, cancellationToken);
    }

    /// <inheritdoc />
    public Task<int> CountAsync(CancellationToken cancellationToken = default)
    {
        return CountCoreAsync(cancellationToken);
    }

    /// <inheritdoc />
    public Task<int> GetCountAsync(CancellationToken cancellationToken = default)
    {
        return CountCoreAsync(cancellationToken);
    }

    /// <inheritdoc />
    public virtual Task<int> GetDistinctDocumentCountAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult(0);
    }

    /// <inheritdoc />
    public virtual IAsyncEnumerable<string> GetDocumentIdsAsync(CancellationToken cancellationToken = default)
        => throw new NotSupportedException($"{GetType().Name} does not list document ids.");

    /// <inheritdoc />
    /// <remarks>The recorded embedding identity goes with the vectors: the next write records the identity bound then.</remarks>
    public async Task ClearAsync(CancellationToken cancellationToken = default)
    {
        await ClearCoreAsync(cancellationToken);
        await ForgetRecordedIdentityAsync(cancellationToken);
        _identityVerified = false;
    }

    #endregion

    #region Helper Methods

    /// <summary>
    /// Validates chunk before storage.
    /// Override to add provider-specific validation.
    /// </summary>
    protected virtual void ValidateChunk(DocumentChunk chunk)
    {
        ArgumentNullException.ThrowIfNull(chunk);

        if (string.IsNullOrWhiteSpace(chunk.Content))
        {
            if (Logger is not null) LogStoringEmptyContent(Logger, chunk.DocumentId);
        }
    }

    /// <summary>
    /// Prepares metadata before storage.
    /// Ensures metadata is initialized and adds standard fields.
    /// </summary>
    protected virtual void PrepareMetadata(DocumentChunk chunk)
    {
        MetadataHelper.AddStandardFields(MetadataHelper.ForStorage(chunk), chunk);
    }

    /// <summary>
    /// Restores rich metadata (ChunkMetadata, ChunkQuality) from stored metadata.
    /// Call this in GetCoreAsync and SearchCoreAsync implementations to restore full chunk state.
    /// </summary>
    protected virtual void RestoreRichMetadata(DocumentChunk chunk) => MetadataHelper.RestoreRichMetadata(chunk);

    /// <summary>
    /// Helper for computing cosine similarity (delegates to VectorMathUtilities).
    /// </summary>
    protected static float ComputeCosineSimilarity(float[]? a, float[]? b)
    {
        return VectorMathUtilities.CosineSimilarity(a, b);
    }

    /// <summary>
    /// Helper for computing magnitude (delegates to VectorMathUtilities).
    /// </summary>
    protected static float ComputeMagnitude(float[]? vector)
    {
        return VectorMathUtilities.ComputeMagnitude(vector);
    }

    /// <summary>
    /// Helper for fast cosine similarity with pre-computed query magnitude.
    /// </summary>
    protected static float ComputeFastCosineSimilarity(float[] query, float[] candidate, float queryMagnitude)
    {
        return VectorMathUtilities.FastCosineSimilarity(query, candidate, queryMagnitude);
    }

    #endregion

    #region LoggerMessage Definitions

    [LoggerMessage(Level = LogLevel.Warning, Message = "Storing chunk with empty content (DocumentId: {DocumentId})")]
    private static partial void LogStoringEmptyContent(ILogger logger, string documentId);

    #endregion
}
