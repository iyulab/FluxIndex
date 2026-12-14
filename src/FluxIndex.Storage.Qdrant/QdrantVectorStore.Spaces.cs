using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Domain.Entities;
using FluxIndex.Core.Domain.Exceptions;
using FluxIndex.Core.Domain.ValueObjects;
using Qdrant.Client.Grpc;

namespace FluxIndex.Storage.Qdrant;

// Embedding spaces of the Qdrant store, with ModelFingerprint naming only. A space is the collection {base}_{fingerprint}
// (the collection each model already gets); its identity is recorded in the collection's metadata. The active space is the
// collection the alias {base}_active points at, written by the first TryActivateSpaceAsync and moved by one alias update
// (Qdrant applies the batch atomically). A deployment without the alias has never switched and behaves as before: binding
// another model writes into that model's own collection. Once the alias exists, a store bound to another identity is refused.
//
// Qdrant has no transactions: an operation reads the alias and then acts, so a write that read the alias just before a switch
// can still land in the previous collection after it. That window is one operation per process; the build is otherwise
// complete, because a space is made active only when it holds every chunk of the active one with the same text.
public partial class QdrantVectorStore
{
    private const string ContentPayloadKey = "content";

    /// <inheritdoc />
    /// <remarks>
    /// True with <see cref="CollectionNamingStrategy.ModelFingerprint"/>, where every model already has its own collection. A
    /// <see cref="CollectionNamingStrategy.Fixed"/> collection has one name and one vector size, so it keeps no spaces and
    /// another model is refused as before.
    /// </remarks>
    public bool SupportsEmbeddingSpaces => _options.NamingStrategy == CollectionNamingStrategy.ModelFingerprint;

    /// <summary>The alias that points at the active space's collection once a switch has happened.</summary>
    internal string ActiveAliasName => $"{_options.BaseCollectionName}_active";

    private string CollectionFor(EmbeddingIdentity identity) => $"{_options.BaseCollectionName}_{identity.Fingerprint}";

    /// <summary>The collection the active alias points at, or null when no switch has happened.</summary>
    private async Task<string?> ReadActiveCollectionAsync(CancellationToken cancellationToken)
    {
        var aliases = await _client.ListAliasesAsync(cancellationToken);
        return aliases.FirstOrDefault(a => a.AliasName == ActiveAliasName)?.CollectionName;
    }

    private async Task<EmbeddingIdentity?> ReadCollectionIdentityAsync(string collection, CancellationToken cancellationToken)
    {
        var info = await _client.GetCollectionInfoAsync(collection, cancellationToken);
        return info.Config?.Metadata is { } metadata && metadata.TryGetValue(IdentityMetadataKey, out var value)
            ? RecordedIdentity.Parse(value.StringValue)
            : null;
    }

    /// <summary>
    /// Refuses a store bound to an identity other than the active one, once a switch has pointed the active alias at a space.
    /// Read on every operation, so a process still on the previous model is refused on its next call.
    /// </summary>
    private async Task ThrowIfSwitchedAwayAsync(CancellationToken cancellationToken)
    {
        if (!SupportsEmbeddingSpaces || _boundIdentity is not { } bound)
            return;
        var active = await ReadActiveCollectionAsync(cancellationToken);
        if (active is null || active == CollectionFor(bound))
            return;
        var activeIdentity = await ReadCollectionIdentityAsync(active, cancellationToken)
            ?? throw new InvalidOperationException(
                $"The active embedding space alias '{ActiveAliasName}' points at '{active}', which records no embedding identity.");
        throw new EmbeddingModelMismatchException(activeIdentity, bound);
    }

    /// <summary>The active space: the alias target once a switch has happened, else the bound identity's collection.</summary>
    private async Task<(EmbeddingIdentity Identity, string Collection)> ReadActiveSpaceAsync(CancellationToken cancellationToken)
    {
        if (!SupportsEmbeddingSpaces)
            throw new NotSupportedException(
                "A Qdrant collection with Fixed naming keeps no embedding spaces; use ModelFingerprint naming to switch models.");
        if (await ReadActiveCollectionAsync(cancellationToken) is { } aliased)
        {
            var identity = await ReadCollectionIdentityAsync(aliased, cancellationToken)
                ?? throw new InvalidOperationException(
                    $"The active embedding space alias '{ActiveAliasName}' points at '{aliased}', which records no embedding identity.");
            return (identity, aliased);
        }
        if (_boundIdentity is not { } bound)
            throw new InvalidOperationException(
                "No embedding space has been made active and no embedding identity is bound, so there is no active space to " +
                "switch from. Bind the current identity (BindIdentity) first.");
        return (bound, CollectionFor(bound));
    }

    /// <summary>The collection of <paramref name="space"/>, which must not be the active space nor share its collection.</summary>
    private string InactiveCollectionFor(EmbeddingIdentity active, EmbeddingIdentity space)
    {
        if (active == space)
            throw new InvalidOperationException($"Embedding space {space} is the active space.");
        if (active.Fingerprint == space.Fingerprint)
            throw new InvalidOperationException(
                $"Embedding space {space} has the fingerprint of the active space {active}, so both would be the collection " +
                $"{CollectionFor(space)}. Spaces that differ only in dimension cannot be kept side by side; give the next model a Revision.");
        return CollectionFor(space);
    }

    private async Task<bool> CollectionExistsAsync(string collection, CancellationToken cancellationToken) =>
        (await _client.ListCollectionsAsync(cancellationToken)).Any(c => c == collection);

    /// <summary>Every point of <paramref name="collection"/> as chunk id → text, read page by page.</summary>
    private async Task<Dictionary<string, string>> ReadTextsAsync(string collection, CancellationToken cancellationToken)
    {
        var points = await QdrantScroll.AllPagesAsync<RetrievedPoint>(
            async (offset, ct) =>
            {
                var response = await _client.ScrollAsync(
                    collectionName: collection,
                    limit: (uint)_options.ScrollPageSize,
                    payloadSelector: new WithPayloadSelector
                    {
                        Include = new PayloadIncludeSelector { Fields = { ChunkIdPayloadKey, ContentPayloadKey } }
                    },
                    vectorsSelector: new WithVectorsSelector { Enable = false },
                    offset: offset,
                    cancellationToken: ct);
                return (response.Result, response.NextPageOffset);
            },
            cancellationToken);
        var texts = new Dictionary<string, string>(points.Count, StringComparer.Ordinal);
        foreach (var point in points)
            texts[ChunkIdFromPayload(point.Payload) ?? point.Id.Uuid] = GetPayloadString(point.Payload, ContentPayloadKey);
        return texts;
    }

    /// <summary>Ids of the active space's chunks that <paramref name="target"/> lacks or holds with other text, in id order.</summary>
    private async Task<List<string>> MissingAsync(string active, string target, int limit, CancellationToken cancellationToken)
    {
        var source = await ReadTextsAsync(active, cancellationToken);
        var built = await CollectionExistsAsync(target, cancellationToken)
            ? await ReadTextsAsync(target, cancellationToken)
            : new Dictionary<string, string>(StringComparer.Ordinal);
        return source
            .Where(kv => !built.TryGetValue(kv.Key, out var text) || !string.Equals(text, kv.Value, StringComparison.Ordinal))
            .Select(kv => kv.Key)
            .Order(StringComparer.Ordinal)
            .Take(limit)
            .ToList();
    }

    /// <inheritdoc />
    /// <remarks>
    /// A chunk is missing when the space's collection has no point for it, or has one with other text (the chunk was rewritten
    /// after its vector was built). Qdrant has no join, so each call reads both collections' ids and texts.
    /// </remarks>
    public async Task<IReadOnlyList<string>> GetChunkIdsMissingFromSpaceAsync(EmbeddingIdentity space, int limit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        var (active, activeCollection) = await ReadActiveSpaceAsync(cancellationToken);
        var target = InactiveCollectionFor(active, space);
        if (!await CollectionExistsAsync(activeCollection, cancellationToken))
            return [];
        return await MissingAsync(activeCollection, target, limit, cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The points go to the space's own collection, created on first use with the space's dimension and the store's distance,
    /// HNSW and payload-index settings, and its identity recorded in the collection metadata.
    /// </remarks>
    public async Task StoreInSpaceAsync(EmbeddingIdentity space, IReadOnlyList<DocumentChunk> chunks, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(chunks);
        foreach (var chunk in chunks)
        {
            ArgumentNullException.ThrowIfNull(chunk, nameof(chunks));
            if (chunk.Embedding is not { } embedding || embedding.Length != space.Dimension)
                throw new ArgumentException(
                    $"Chunk '{chunk.Id}' has no vector of the space's dimension {space.Dimension} (got {chunk.Embedding?.Length ?? 0}).", nameof(chunks));
        }

        var (active, _) = await ReadActiveSpaceAsync(cancellationToken);
        var target = InactiveCollectionFor(active, space);
        if (!await CollectionExistsAsync(target, cancellationToken))
        {
            await CreateCollectionAsync(target, space.Dimension, cancellationToken);
            await _client.UpdateCollectionAsync(
                target,
                metadata: new Dictionary<string, Value> { [IdentityMetadataKey] = RecordedIdentity.Format(space) },
                cancellationToken: cancellationToken);
        }
        else if (await ReadCollectionIdentityAsync(target, cancellationToken) is { } recorded && recorded != space)
        {
            throw new EmbeddingModelMismatchException(recorded, space);
        }

        if (chunks.Count == 0)
            return;
        await _client.UpsertAsync(collectionName: target, points: chunks.Select(CreatePointFromChunk).ToList(), cancellationToken: cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The check and the alias update are two requests: Qdrant has no transaction to hold them together. Points the active
    /// space no longer has are deleted from the new space first, then the alias is pointed at it in one atomic alias update.
    /// </remarks>
    public async Task<bool> TryActivateSpaceAsync(EmbeddingIdentity space, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        var (active, activeCollection) = await ReadActiveSpaceAsync(cancellationToken);
        if (active == space)
            return true;
        var target = InactiveCollectionFor(active, space);
        var activeExists = await CollectionExistsAsync(activeCollection, cancellationToken);

        if (!await CollectionExistsAsync(target, cancellationToken))
        {
            // No point was ever stored in the space: complete only when the active space holds none either.
            if (activeExists && await _client.CountAsync(activeCollection, exact: true, cancellationToken: cancellationToken) > 0)
                return false;
            await StoreInSpaceAsync(space, [], cancellationToken);
        }
        else if (activeExists)
        {
            if ((await MissingAsync(activeCollection, target, 1, cancellationToken)).Count > 0)
                return false;

            // Points of chunks deleted from the active space during the build.
            var source = await ReadTextsAsync(activeCollection, cancellationToken);
            var stale = (await ReadTextsAsync(target, cancellationToken)).Keys
                .Where(id => !source.ContainsKey(id))
                .Select(id => new PointId { Uuid = ToPointId(id).ToString() })
                .ToList();
            if (stale.Count > 0)
                await _client.DeleteAsync(target, stale, cancellationToken: cancellationToken);
        }

        // The previous active collection is recorded too, so it can be dropped by identity later.
        if (activeExists && await ReadCollectionIdentityAsync(activeCollection, cancellationToken) is null)
        {
            await _client.UpdateCollectionAsync(
                activeCollection,
                metadata: new Dictionary<string, Value> { [IdentityMetadataKey] = RecordedIdentity.Format(active) },
                cancellationToken: cancellationToken);
        }

        var operations = new List<AliasOperations>();
        if (await ReadActiveCollectionAsync(cancellationToken) is not null)
            operations.Add(new AliasOperations { DeleteAlias = new DeleteAlias { AliasName = ActiveAliasName } });
        operations.Add(new AliasOperations { CreateAlias = new CreateAlias { AliasName = ActiveAliasName, CollectionName = target } });
        await _client.UpdateAliasesAsync(operations, cancellationToken: cancellationToken);
        return true;
    }

    /// <inheritdoc />
    /// <remarks>Deletes the space's collection. The active space cannot be dropped.</remarks>
    public async Task<bool> DropEmbeddingSpaceAsync(EmbeddingIdentity space, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        var (active, _) = await ReadActiveSpaceAsync(cancellationToken);
        if (active == space)
            throw new InvalidOperationException(
                $"Embedding space {space} is the active space and cannot be dropped; switch to another model first.");
        var collection = CollectionFor(space);
        if (!await CollectionExistsAsync(collection, cancellationToken)
            || await ReadCollectionIdentityAsync(collection, cancellationToken) != space)
            return false;
        if (active.Fingerprint == space.Fingerprint)
            throw new InvalidOperationException(
                $"Embedding space {space} shares the collection of the active space {active} and cannot be dropped.");
#pragma warning disable CA2016 // Qdrant SDK does not accept CancellationToken for DeleteCollectionAsync
        await _client.DeleteCollectionAsync(collection);
#pragma warning restore CA2016
        return true;
    }
}
