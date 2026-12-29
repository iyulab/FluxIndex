using System.Text.Json;
using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Application.Services.KeywordSearch;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Pgvector;
using Pgvector.EntityFrameworkCore;
using FluxIndex.Core.Application.Utilities;

namespace FluxIndex.Storage.PostgreSQL.EntityGraph;

/// <summary>
/// PostgreSQL implementation of IGraphStore using adjacency list + recursive CTEs.
/// Provides entity graph storage for the Hybrid Tier in polyglot persistence.
/// </summary>
public partial class PostgresEntityGraphStore : IGraphStore
{
    private readonly IDbContextFactory<EntityGraphDbContext> _contextFactory;
    private readonly EntityGraphOptions _options;
    private readonly ILogger<PostgresEntityGraphStore> _logger;
    private readonly JsonSerializerOptions _jsonOptions;

    public PostgresEntityGraphStore(
        IDbContextFactory<EntityGraphDbContext> contextFactory,
        IOptions<EntityGraphOptions> options,
        ILogger<PostgresEntityGraphStore> logger)
    {
        _contextFactory = contextFactory;
        _options = options.Value;
        _logger = logger;
        _jsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };
    }

    #region Entity Operations

    public async Task<string> StoreEntityAsync(GraphEntity entity, CancellationToken ct = default)
    {
        await StoreEntitiesBatchAsync([entity], ct);
        return entity.Id;
    }

    /// <remarks>
    /// A write merges into a stored row of the same id: the row keeps every chunk, document and surface form it already
    /// lists and gains the written ones (the other fields are replaced). The entity graph build derives a node's id from
    /// its identity, so two builds of one partition running at once write the same row; without the merge the second
    /// would erase the first one's provenance, and without the retry below its insert would fail on the key. The merge reads
    /// the stored row and writes it back; a concurrent write between the two moves the row's <c>UpdatedAt</c> token, so this
    /// write fails and is retried over a fresh read instead of dropping what the other writer added. Removing a chunk from an
    /// entity is <see cref="UpdateEntityAsync"/>'s job.
    /// </remarks>
    public async Task<IReadOnlyList<string>> StoreEntitiesBatchAsync(
        IEnumerable<GraphEntity> entities,
        CancellationToken ct = default)
    {
        var list = entities.ToList();
        return await RetryLostRaceAsync(() => StoreEntitiesOnceAsync(list, ct), insertsRace: true);
    }

    /// <summary>
    /// Attempts per entity write. A write retries when it lost a race - another writer changed a row between this write's
    /// read and its save, or inserted the same id first - so the last of N writers converging on one row needs N attempts.
    /// Ten covers the concurrent builds of one partition a host runs; a conflict on any row of a batch retries the whole
    /// batch over a fresh context.
    /// </summary>
    private const int MaxWriteAttempts = 10;

    private static async Task<T> RetryLostRaceAsync<T>(Func<Task<T>> write, bool insertsRace)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await write();
            }
            catch (DbUpdateException ex) when (attempt < MaxWriteAttempts && (insertsRace || ex is DbUpdateConcurrencyException))
            {
                // Read again and apply the write over what the other writer left.
            }
        }
    }

    private async Task<IReadOnlyList<string>> StoreEntitiesOnceAsync(IReadOnlyList<GraphEntity> entities, CancellationToken ct)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(ct);
        var ids = new List<string>();

        foreach (var entity in entities)
        {
            var existing = await context.Entities.FindAsync([entity.Id], ct);
            if (existing != null)
            {
                context.Entry(existing).CurrentValues.SetValues(MapToDbEntity(WithStoredLists(entity, MapToGraphEntity(existing))));
                existing.UpdatedAt = DateTimeOffset.UtcNow;
            }
            else
            {
                context.Entities.Add(MapToDbEntity(entity));
            }
            ids.Add(entity.Id);
        }

        await context.SaveChangesAsync(ct);
        return ids;
    }

    private static GraphEntity WithStoredLists(GraphEntity written, GraphEntity stored) => written with
    {
        ChunkIds = stored.ChunkIds.Union(written.ChunkIds).ToList(),
        DocumentIds = stored.DocumentIds.Union(written.DocumentIds).ToList(),
        SurfaceForms = stored.SurfaceForms.Union(written.SurfaceForms).ToList(),
    };

    public async Task<GraphEntity?> GetEntityByIdAsync(string id, CancellationToken ct = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(ct);
        return await GetEntityByIdAsync(context, id, ct);
    }

    private async Task<GraphEntity?> GetEntityByIdAsync(EntityGraphDbContext context, string id, CancellationToken ct)
    {
        var dbEntity = await context.Entities.FindAsync([id], ct);
        return dbEntity != null ? MapToGraphEntity(dbEntity) : null;
    }

    public async Task<IReadOnlyList<GraphEntity>> GetEntitiesByNameAsync(
        string name,
        bool fuzzyMatch = false,
        string partition = GraphPartition.Default,
        CancellationToken ct = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(ct);
        ArgumentNullException.ThrowIfNull(partition);
        var names = MatchingText.StoredNames(name);
        var folded = names[0];
        var lowered = names[^1];

        var inPartition = context.Entities.Where(e => e.Partition == partition);
        var query = fuzzyMatch
            ? inPartition.Where(e => e.NormalizedName.Contains(folded) || e.NormalizedName.Contains(lowered))
            : inPartition.Where(e => e.NormalizedName == folded || e.NormalizedName == lowered);

        var dbEntities = await query.Take(_options.DefaultPageSize).ToListAsync(ct);
        return dbEntities.Select(MapToGraphEntity).ToList();
    }

    public async Task<IReadOnlyList<GraphEntity>> GetEntitiesByNormalizedNamesAsync(
        IEnumerable<string> normalizedNames,
        string partition = GraphPartition.Default,
        CancellationToken ct = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(ct);
        ArgumentNullException.ThrowIfNull(partition);
        var names = normalizedNames.Distinct(StringComparer.Ordinal).ToList();
        if (names.Count == 0) return [];

        var dbEntities = await context.Entities
            .Where(e => e.Partition == partition && names.Contains(e.NormalizedName))
            .ToListAsync(ct);

        return dbEntities.Select(MapToGraphEntity).ToList();
    }

    public async Task<IReadOnlyList<GraphEntity>> GetEntitiesByTypeAsync(
        NamedEntityType type,
        int limit = 100,
        string partition = GraphPartition.Default,
        CancellationToken ct = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(ct);
        ArgumentNullException.ThrowIfNull(partition);
        var dbEntities = await context.Entities
            .Where(e => e.Partition == partition && e.EntityType == (int)type)
            .OrderByDescending(e => e.ImportanceScore)
            .Take(limit)
            .ToListAsync(ct);

        return dbEntities.Select(MapToGraphEntity).ToList();
    }

    /// <remarks>
    /// Replaces every field, so it is how a chunk is taken away from an entity. A write that lands between this call's read
    /// and its save is retried over, not merged: the caller's entity wins. A caller that computed the entity from an earlier
    /// read (as forgetting and reassigning chunks do) can therefore replace over chunks a concurrent build added since.
    /// </remarks>
    public Task<bool> UpdateEntityAsync(GraphEntity entity, CancellationToken ct = default) =>
        RetryLostRaceAsync(async () =>
        {
            await using var context = await _contextFactory.CreateDbContextAsync(ct);
            var existing = await context.Entities.FindAsync([entity.Id], ct);
            if (existing == null) return false;

            var dbEntity = MapToDbEntity(entity);
            context.Entry(existing).CurrentValues.SetValues(dbEntity);
            existing.UpdatedAt = DateTimeOffset.UtcNow;

            await context.SaveChangesAsync(ct);
            return true;
        }, insertsRace: false);

    public Task<bool> DeleteEntityAsync(string id, CancellationToken ct = default) =>
        RetryLostRaceAsync(async () =>
        {
            await using var context = await _contextFactory.CreateDbContextAsync(ct);
            var entity = await context.Entities.FindAsync([id], ct);
            if (entity == null) return false;

            context.Entities.Remove(entity);
            await context.SaveChangesAsync(ct);
            return true;
        }, insertsRace: false);

    /// <remarks>
    /// One read and one save under the rows' <c>UpdatedAt</c> tokens, retried over a fresh read when a concurrent write
    /// changed a row in between — a chunk a build adds meanwhile is kept, and its entity trimmed rather than deleted.
    /// </remarks>
    public Task<GraphEntityChunkRemoval> RemoveEntityChunksAsync(
        IReadOnlyCollection<string> chunkIds,
        string partition = GraphPartition.Default,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(chunkIds);
        ArgumentNullException.ThrowIfNull(partition);
        var removed = chunkIds.ToHashSet(StringComparer.Ordinal);
        if (removed.Count == 0) return Task.FromResult(new GraphEntityChunkRemoval());

        return RetryLostRaceAsync(async () =>
        {
            await using var context = await _contextFactory.CreateDbContextAsync(ct);
            var trimmed = new List<string>();
            var deleted = new List<string>();
            foreach (var row in await RowsListingAnyAsync(context, removed, partition, ct))
            {
                var entity = MapToGraphEntity(row);
                var remaining = GraphEntityChunks.Without(entity.ChunkIds, removed);
                if (remaining.Count == 0)
                {
                    context.Entities.Remove(row);
                    deleted.Add(row.Id);
                    continue;
                }

                context.Entry(row).CurrentValues.SetValues(MapToDbEntity(entity with { ChunkIds = remaining }));
                row.UpdatedAt = DateTimeOffset.UtcNow;
                trimmed.Add(row.Id);
            }

            await context.SaveChangesAsync(ct);
            return new GraphEntityChunkRemoval { TrimmedEntityIds = trimmed, DeletedEntityIds = deleted };
        }, insertsRace: false);
    }

    /// <remarks>One read and one save under the rows' <c>UpdatedAt</c> tokens, as <see cref="RemoveEntityChunksAsync"/>.</remarks>
    public Task<IReadOnlyList<string>> RemapEntityChunksAsync(
        IReadOnlyDictionary<string, string> chunkIdMap,
        string oldDocumentId,
        string newDocumentId,
        string partition = GraphPartition.Default,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(chunkIdMap);
        ArgumentException.ThrowIfNullOrWhiteSpace(oldDocumentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(newDocumentId);
        ArgumentNullException.ThrowIfNull(partition);
        if (chunkIdMap.Count == 0) return Task.FromResult<IReadOnlyList<string>>([]);

        return RetryLostRaceAsync<IReadOnlyList<string>>(async () =>
        {
            await using var context = await _contextFactory.CreateDbContextAsync(ct);
            var changed = new List<string>();
            foreach (var row in await RowsListingAnyAsync(context, chunkIdMap.Keys.ToHashSet(StringComparer.Ordinal), partition, ct))
            {
                var remapped = GraphEntityChunks.Remapped(MapToGraphEntity(row), chunkIdMap, oldDocumentId, newDocumentId);
                context.Entry(row).CurrentValues.SetValues(MapToDbEntity(remapped));
                row.UpdatedAt = DateTimeOffset.UtcNow;
                changed.Add(row.Id);
            }

            await context.SaveChangesAsync(ct);
            return changed;
        }, insertsRace: false);
    }

    // Tracked: the rows are changed and saved under their UpdatedAt tokens.
    private static Task<List<EntityGraphEntity>> RowsListingAnyAsync(
        EntityGraphDbContext context, IReadOnlySet<string> chunkIds, string partition, CancellationToken ct)
    {
        var array = chunkIds.ToArray();
        return context.Entities.AsTracking()
            .Where(e => e.Partition == partition && EF.Functions.JsonExistAny(e.ChunkIdsJson, array))
            .ToListAsync(ct);
    }

    #endregion

    #region Relationship Operations

    public async Task<string> StoreRelationshipAsync(
        GraphRelationship relationship,
        CancellationToken ct = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(ct);
        var dbEntity = MapToDbRelationship(relationship);

        var existing = await context.Relationships.FindAsync([relationship.Id], ct);
        if (existing != null)
        {
            context.Entry(existing).CurrentValues.SetValues(dbEntity);
        }
        else
        {
            context.Relationships.Add(dbEntity);
        }

        await context.SaveChangesAsync(ct);
        return relationship.Id;
    }

    public async Task<IReadOnlyList<string>> StoreRelationshipsBatchAsync(
        IEnumerable<GraphRelationship> relationships,
        CancellationToken ct = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(ct);
        var ids = new List<string>();
        var dbRelationships = relationships.Select(MapToDbRelationship).ToList();

        foreach (var dbRel in dbRelationships)
        {
            var existing = await context.Relationships.FindAsync([dbRel.Id], ct);
            if (existing != null)
            {
                context.Entry(existing).CurrentValues.SetValues(dbRel);
            }
            else
            {
                context.Relationships.Add(dbRel);
            }
            ids.Add(dbRel.Id);
        }

        await context.SaveChangesAsync(ct);
        return ids;
    }

    public async Task<IReadOnlyList<GraphRelationship>> GetRelationshipsAsync(
        string entityId,
        TraversalDirection direction = TraversalDirection.Both,
        CancellationToken ct = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(ct);
        return await GetRelationshipsAsync(context, entityId, direction, ct);
    }

    private async Task<IReadOnlyList<GraphRelationship>> GetRelationshipsAsync(
        EntityGraphDbContext context,
        string entityId,
        TraversalDirection direction,
        CancellationToken ct)
    {
        var query = direction switch
        {
            TraversalDirection.Outgoing => context.Relationships
                .Where(r => r.SourceEntityId == entityId),
            TraversalDirection.Incoming => context.Relationships
                .Where(r => r.TargetEntityId == entityId),
            _ => context.Relationships
                .Where(r => r.SourceEntityId == entityId || r.TargetEntityId == entityId)
        };

        var dbRelationships = await query.ToListAsync(ct);
        return dbRelationships.Select(MapToGraphRelationship).ToList();
    }

    public async Task<IReadOnlyList<GraphRelationship>> GetRelationshipsByTypeAsync(
        RelationType type,
        int limit = 100,
        string partition = GraphPartition.Default,
        CancellationToken ct = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(ct);
        ArgumentNullException.ThrowIfNull(partition);
        // A relationship belongs to the partition of the entities it connects; its source decides.
        var dbRelationships = await context.Relationships
            .Where(r => r.RelationType == (int)type
                && context.Entities.Any(e => e.Id == r.SourceEntityId && e.Partition == partition))
            .OrderByDescending(r => r.Weight)
            .Take(limit)
            .ToListAsync(ct);

        return dbRelationships.Select(MapToGraphRelationship).ToList();
    }

    public async Task<bool> DeleteRelationshipAsync(string relationshipId, CancellationToken ct = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(ct);
        var relationship = await context.Relationships.FindAsync([relationshipId], ct);
        if (relationship == null) return false;

        context.Relationships.Remove(relationship);
        await context.SaveChangesAsync(ct);
        return true;
    }

    #endregion

    #region Traversal Operations

    public async Task<GraphStoreTraversalResult> TraverseAsync(
        string startEntityId,
        GraphStoreTraversalOptions options,
        CancellationToken ct = default)
    {
        // One context for the whole walk, the iterative fallback included.
        await using var context = await _contextFactory.CreateDbContextAsync(ct);
        var startEntity = await GetEntityByIdAsync(context, startEntityId, ct);
        if (startEntity == null)
        {
            return new GraphStoreTraversalResult
            {
                StartEntity = new GraphEntity
                {
                    Id = startEntityId,
                    Name = "Not Found"
                },
                Entities = [],
                Relationships = [],
                Paths = new Dictionary<string, GraphPath>(),
                WasTruncated = false
            };
        }

        // Use recursive CTE for traversal
        var sql = BuildTraversalCte(startEntityId, options);

        var traversedEntityIds = new HashSet<string> { startEntityId };
        var traversedRelationshipIds = new HashSet<string>();
        var paths = new Dictionary<string, GraphPath>();
        int maxDepthReached = 0;
        bool wasTruncated = false;

        try
        {
            // Execute raw SQL for recursive CTE
            var results = await context.Database
                .SqlQueryRaw<TraversalResultRow>(sql)
                .ToListAsync(ct);

            foreach (var row in results)
            {
                traversedEntityIds.Add(row.EntityId);
                if (!string.IsNullOrEmpty(row.RelationshipId))
                {
                    traversedRelationshipIds.Add(row.RelationshipId);
                }
                maxDepthReached = Math.Max(maxDepthReached, row.Depth);

                // Build path
                if (!paths.ContainsKey(row.EntityId))
                {
                    var pathEntityIds = row.Path?.Split(',').ToList() ?? [row.EntityId];
                    paths[row.EntityId] = new GraphPath
                    {
                        EntityIds = pathEntityIds,
                        RelationshipIds = [], // Would need more complex query to track
                        TotalWeight = row.TotalWeight
                    };
                }

                if (traversedEntityIds.Count >= options.MaxNodes)
                {
                    wasTruncated = true;
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogTraversalCteFailed(_logger, ex);
            // Fallback to iterative BFS
            await TraverseIterativeAsync(
                context, startEntityId, options, traversedEntityIds,
                traversedRelationshipIds, ct);
        }

        // Load full entities
        var entities = await context.Entities
            .Where(e => traversedEntityIds.Contains(e.Id))
            .ToListAsync(ct);

        var relationships = await context.Relationships
            .Where(r => traversedRelationshipIds.Contains(r.Id) ||
                       (traversedEntityIds.Contains(r.SourceEntityId) &&
                        traversedEntityIds.Contains(r.TargetEntityId)))
            .ToListAsync(ct);

        return new GraphStoreTraversalResult
        {
            StartEntity = startEntity,
            Entities = entities.Select(MapToGraphEntity).ToList(),
            Relationships = relationships.Select(MapToGraphRelationship).ToList(),
            Paths = paths,
            MaxDepthReached = maxDepthReached,
            WasTruncated = wasTruncated
        };
    }

    public async Task<GraphPath?> FindShortestPathAsync(
        string sourceEntityId,
        string targetEntityId,
        int maxDepth = 5,
        CancellationToken ct = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(ct);
        // Dijkstra-like shortest path using recursive CTE
        var sql = $@"
WITH RECURSIVE shortest_path AS (
    -- Base case: start from source
    SELECT
        r.target_entity_id as entity_id,
        r.id as relationship_id,
        r.weight as total_weight,
        1 as depth,
        ARRAY['{sourceEntityId}', r.target_entity_id] as path,
        ARRAY[r.id] as rel_path
    FROM entity_graph_relationships r
    WHERE r.source_entity_id = '{sourceEntityId}'

    UNION ALL

    -- Recursive case
    SELECT
        r.target_entity_id,
        r.id,
        sp.total_weight + r.weight,
        sp.depth + 1,
        sp.path || r.target_entity_id,
        sp.rel_path || r.id
    FROM shortest_path sp
    JOIN entity_graph_relationships r ON r.source_entity_id = sp.entity_id
    WHERE sp.depth < {maxDepth}
      AND NOT r.target_entity_id = ANY(sp.path)
)
SELECT
    path,
    rel_path,
    total_weight
FROM shortest_path
WHERE entity_id = '{targetEntityId}'
ORDER BY total_weight
LIMIT 1";

        try
        {
            var result = await context.Database
                .SqlQueryRaw<ShortestPathRow>(sql)
                .FirstOrDefaultAsync(ct);

            if (result == null) return null;

            return new GraphPath
            {
                EntityIds = result.Path?.ToList() ?? [],
                RelationshipIds = result.RelPath?.ToList() ?? [],
                TotalWeight = result.TotalWeight
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogShortestPathCteFailed(_logger, ex);
            return null;
        }
    }

    public async Task<IReadOnlyList<GraphEntity>> GetNeighborsAsync(
        string entityId,
        int depth = 1,
        CancellationToken ct = default)
    {
        var result = await TraverseAsync(entityId, new GraphStoreTraversalOptions
        {
            MaxDepth = depth,
            MaxNodes = 100,
            Direction = TraversalDirection.Both
        }, ct);

        return result.Entities.Where(e => e.Id != entityId).ToList();
    }

    public async Task<IReadOnlyList<GraphEntity>> GetEntitiesByChunkIdsAsync(
        IEnumerable<string> chunkIds,
        string partition = GraphPartition.Default,
        CancellationToken ct = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(ct);
        ArgumentNullException.ThrowIfNull(partition);
        var chunkIdArray = chunkIds.Distinct().ToArray();
        if (chunkIdArray.Length == 0) return [];

        // jsonb ?| : true when any of the given strings is a top-level element of the chunk_ids
        // array — an exact element match, not the substring match a string Contains would be.
        var entities = await context.Entities
            .Where(e => e.Partition == partition && EF.Functions.JsonExistAny(e.ChunkIdsJson, chunkIdArray))
            .ToListAsync(ct);

        return entities.Select(MapToGraphEntity).ToList();
    }

    #endregion

    #region Community Operations

    public async Task<string> StoreCommunityAsync(
        GraphCommunity community,
        CancellationToken ct = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(ct);
        var dbEntity = MapToDbCommunity(community);

        var existing = await context.Communities.FindAsync([community.Id], ct);
        if (existing != null)
        {
            context.Entry(existing).CurrentValues.SetValues(dbEntity);
        }
        else
        {
            context.Communities.Add(dbEntity);
        }

        // Update memberships
        var existingMembers = await context.CommunityMembers
            .Where(m => m.CommunityId == community.Id)
            .ToListAsync(ct);

        context.CommunityMembers.RemoveRange(existingMembers);

        // Member rows reference entities (foreign key). Chunk membership is the community row's own
        // column.
        foreach (var entityId in community.EntityIds.Distinct())
        {
            context.CommunityMembers.Add(new EntityCommunityMemberEntity
            {
                CommunityId = community.Id,
                EntityId = entityId,
                MembershipScore = 1.0,
                JoinedAt = DateTimeOffset.UtcNow
            });
        }

        await context.SaveChangesAsync(ct);
        return community.Id;
    }

    public async Task<int> DeleteCommunitiesAsync(IEnumerable<string> communityIds, CancellationToken ct = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(ct);
        ArgumentNullException.ThrowIfNull(communityIds);
        var ids = communityIds.Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count == 0) return 0;

        var communities = await context.Communities.Where(c => ids.Contains(c.Id)).ToListAsync(ct);
        if (communities.Count == 0) return 0;

        context.CommunityMembers.RemoveRange(
            await context.CommunityMembers.Where(m => ids.Contains(m.CommunityId)).ToListAsync(ct));
        context.Communities.RemoveRange(communities);
        await context.SaveChangesAsync(ct);
        return communities.Count;
    }

    public async Task<GraphCommunity?> GetCommunityByIdAsync(
        string communityId,
        CancellationToken ct = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(ct);
        var dbCommunity = await context.Communities
            .Include(c => c.Members)
            .FirstOrDefaultAsync(c => c.Id == communityId, ct);

        return dbCommunity != null ? MapToGraphCommunity(dbCommunity) : null;
    }

    public async Task<IReadOnlyList<GraphCommunity>> GetCommunitiesForEntityAsync(
        string entityId,
        CancellationToken ct = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(ct);
        var communityIds = await context.CommunityMembers
            .Where(m => m.EntityId == entityId)
            .Select(m => m.CommunityId)
            .ToListAsync(ct);

        var communities = await context.Communities
            .Include(c => c.Members)
            .Where(c => communityIds.Contains(c.Id))
            .ToListAsync(ct);

        return communities.Select(MapToGraphCommunity).ToList();
    }

    public async Task<IReadOnlyList<GraphCommunity>> GetTopCommunitiesAsync(
        int limit = 10,
        string partition = GraphPartition.Default,
        CancellationToken ct = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(ct);
        ArgumentNullException.ThrowIfNull(partition);
        var communities = await context.Communities
            .Include(c => c.Members)
            .Where(c => c.Partition == partition)
            .OrderByDescending(c => c.ImportanceScore)
            .Take(limit)
            .ToListAsync(ct);

        return communities.Select(MapToGraphCommunity).ToList();
    }

    public async Task<IReadOnlyList<GraphCommunity>> GetCommunitiesByChunkIdsAsync(
        IEnumerable<string> chunkIds,
        string partition = GraphPartition.Default,
        CancellationToken ct = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(ct);
        ArgumentNullException.ThrowIfNull(partition);
        var chunkIdList = chunkIds.Distinct().ToList();
        if (chunkIdList.Count == 0) return [];

        // Primitive-collection membership translates to an array overlap on the chunk_ids column.
        var communities = await context.Communities
            .Include(c => c.Members)
            .Where(c => c.Partition == partition && c.ChunkIds != null && c.ChunkIds.Any(id => chunkIdList.Contains(id)))
            .ToListAsync(ct);

        return communities.Select(MapToGraphCommunity).ToList();
    }

    #endregion

    #region Statistics and Maintenance

    public async Task<GraphStoreStatistics> GetStatisticsAsync(string partition = GraphPartition.Default, CancellationToken ct = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(ct);
        ArgumentNullException.ThrowIfNull(partition);
        var entities = context.Entities.Where(e => e.Partition == partition);
        var relationships = context.Relationships
            .Where(r => context.Entities.Any(e => e.Id == r.SourceEntityId && e.Partition == partition));
        var entityCount = await entities.LongCountAsync(ct);
        var relationshipCount = await relationships.LongCountAsync(ct);
        var communityCount = await context.Communities.LongCountAsync(c => c.Partition == partition, ct);

        var entityCountsByType = await entities
            .GroupBy(e => e.EntityType)
            .Select(g => new { Type = g.Key, Count = g.LongCount() })
            .ToDictionaryAsync(x => (NamedEntityType)x.Type, x => x.Count, ct);

        var relationshipCountsByType = await relationships
            .GroupBy(r => r.RelationType)
            .Select(g => new { Type = g.Key, Count = g.LongCount() })
            .ToDictionaryAsync(x => (RelationType)x.Type, x => x.Count, ct);

        return new GraphStoreStatistics
        {
            EntityCount = entityCount,
            RelationshipCount = relationshipCount,
            CommunityCount = communityCount,
            EntityCountsByType = entityCountsByType,
            RelationshipCountsByType = relationshipCountsByType,
            AverageRelationshipsPerEntity = entityCount > 0
                ? (double)relationshipCount / entityCount
                : 0,
            LastUpdated = DateTimeOffset.UtcNow
        };
    }

    public async Task ClearAsync(CancellationToken ct = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(ct);
        await context.CommunityMembers.ExecuteDeleteAsync(ct);
        await context.Communities.ExecuteDeleteAsync(ct);
        await context.Relationships.ExecuteDeleteAsync(ct);
        await context.Entities.ExecuteDeleteAsync(ct);
    }

    #endregion

    #region Private Helpers

    private string BuildTraversalCte(string startEntityId, GraphStoreTraversalOptions options)
    {
        var directionCondition = options.Direction switch
        {
            TraversalDirection.Outgoing => "r.source_entity_id = t.entity_id",
            TraversalDirection.Incoming => "r.target_entity_id = t.entity_id",
            _ => "(r.source_entity_id = t.entity_id OR r.target_entity_id = t.entity_id)"
        };

        var nextEntityExpr = options.Direction switch
        {
            TraversalDirection.Outgoing => "r.target_entity_id",
            TraversalDirection.Incoming => "r.source_entity_id",
            _ => "CASE WHEN r.source_entity_id = t.entity_id THEN r.target_entity_id ELSE r.source_entity_id END"
        };

        var typeFilter = options.RelationTypes.Count > 0
            ? $"AND r.relation_type IN ({string.Join(",", options.RelationTypes.Select(t => (int)t))})"
            : "";

        var weightFilter = options.MinWeight > 0
            ? $"AND r.weight >= {options.MinWeight}"
            : "";

        return $@"
WITH RECURSIVE traversal AS (
    -- Base case: start entity
    SELECT
        '{startEntityId}'::text as entity_id,
        NULL::text as relationship_id,
        0 as depth,
        '{startEntityId}'::text as path,
        0.0::float8 as total_weight

    UNION ALL

    -- Recursive case: traverse relationships
    SELECT
        {nextEntityExpr} as entity_id,
        r.id as relationship_id,
        t.depth + 1 as depth,
        t.path || ',' || {nextEntityExpr} as path,
        t.total_weight + r.weight as total_weight
    FROM traversal t
    JOIN entity_graph_relationships r ON {directionCondition}
    WHERE t.depth < {Math.Min(options.MaxDepth, _options.MaxTraversalDepth)}
      AND NOT t.path LIKE '%' || {nextEntityExpr} || '%'
      {typeFilter}
      {weightFilter}
)
SELECT DISTINCT ON (entity_id)
    entity_id as EntityId,
    relationship_id as RelationshipId,
    depth as Depth,
    path as Path,
    total_weight as TotalWeight
FROM traversal
ORDER BY entity_id, depth
LIMIT {options.MaxNodes}";
    }

    private async Task TraverseIterativeAsync(
        EntityGraphDbContext context,
        string startEntityId,
        GraphStoreTraversalOptions options,
        HashSet<string> visitedEntities,
        HashSet<string> visitedRelationships,
        CancellationToken ct)
    {
        var queue = new Queue<(string EntityId, int Depth)>();
        queue.Enqueue((startEntityId, 0));

        while (queue.Count > 0 && visitedEntities.Count < options.MaxNodes)
        {
            var (currentId, depth) = queue.Dequeue();

            if (depth >= options.MaxDepth) continue;

            var relationships = await GetRelationshipsAsync(context, currentId, options.Direction, ct);

            foreach (var rel in relationships)
            {
                visitedRelationships.Add(rel.Id);

                var nextId = rel.SourceEntityId == currentId
                    ? rel.TargetEntityId
                    : rel.SourceEntityId;

                if (visitedEntities.Add(nextId))
                {
                    queue.Enqueue((nextId, depth + 1));
                }
            }
        }
    }

    private EntityGraphEntity MapToDbEntity(GraphEntity entity)
    {
        return new EntityGraphEntity
        {
            Id = entity.Id,
            Name = entity.Name,
            NormalizedName = entity.NormalizedName.Length > 0
                ? entity.NormalizedName
                : MatchingText.FoldName(entity.Name),
            Partition = entity.Partition ?? throw new ArgumentException("GraphEntity.Partition must not be null.", nameof(entity)),
            EntityType = (int)entity.Type,
            Description = entity.Description,
            Embedding = entity.Embedding != null ? new Vector(entity.Embedding) : null,
            Confidence = entity.Confidence,
            ImportanceScore = entity.ImportanceScore,
            MentionCount = entity.MentionCount,
            SurfaceFormsJson = JsonSerializer.Serialize(entity.SurfaceForms, _jsonOptions),
            ChunkIdsJson = JsonSerializer.Serialize(entity.ChunkIds, _jsonOptions),
            DocumentIdsJson = JsonSerializer.Serialize(entity.DocumentIds, _jsonOptions),
            ExternalLinksJson = JsonSerializer.Serialize(entity.ExternalLinks, _jsonOptions),
            PropertiesJson = JsonSerializer.Serialize(entity.Properties, _jsonOptions),
            CreatedAt = entity.CreatedAt,
            UpdatedAt = entity.UpdatedAt
        };
    }

    private GraphEntity MapToGraphEntity(EntityGraphEntity db)
    {
        return new GraphEntity
        {
            Id = db.Id,
            Name = db.Name,
            NormalizedName = db.NormalizedName,
            Partition = db.Partition,
            Type = (NamedEntityType)db.EntityType,
            Description = db.Description,
            Embedding = db.Embedding?.ToArray(),
            Confidence = db.Confidence,
            ImportanceScore = db.ImportanceScore,
            MentionCount = db.MentionCount,
            SurfaceForms = JsonSerializer.Deserialize<List<string>>(db.SurfaceFormsJson, _jsonOptions) ?? [],
            ChunkIds = JsonSerializer.Deserialize<List<string>>(db.ChunkIdsJson, _jsonOptions) ?? [],
            DocumentIds = JsonSerializer.Deserialize<List<string>>(db.DocumentIdsJson, _jsonOptions) ?? [],
            ExternalLinks = JsonSerializer.Deserialize<Dictionary<string, string>>(db.ExternalLinksJson, _jsonOptions) ?? new(),
            Properties = MetadataValues.Deserialize(db.PropertiesJson),
            CreatedAt = db.CreatedAt,
            UpdatedAt = db.UpdatedAt
        };
    }

    private EntityGraphRelationshipEntity MapToDbRelationship(GraphRelationship rel)
    {
        return new EntityGraphRelationshipEntity
        {
            Id = rel.Id,
            SourceEntityId = rel.SourceEntityId,
            TargetEntityId = rel.TargetEntityId,
            RelationType = (int)rel.Type,
            Label = rel.Label,
            Confidence = rel.Confidence,
            Weight = rel.Weight,
            IsDirectional = rel.IsDirectional,
            EvidenceChunkIdsJson = JsonSerializer.Serialize(rel.EvidenceChunkIds, _jsonOptions),
            EvidenceTextsJson = JsonSerializer.Serialize(rel.EvidenceTexts, _jsonOptions),
            PropertiesJson = JsonSerializer.Serialize(rel.Properties, _jsonOptions),
            CreatedAt = rel.CreatedAt
        };
    }

    private GraphRelationship MapToGraphRelationship(EntityGraphRelationshipEntity db)
    {
        return new GraphRelationship
        {
            Id = db.Id,
            SourceEntityId = db.SourceEntityId,
            TargetEntityId = db.TargetEntityId,
            Type = (RelationType)db.RelationType,
            Label = db.Label,
            Confidence = db.Confidence,
            Weight = db.Weight,
            IsDirectional = db.IsDirectional,
            EvidenceChunkIds = JsonSerializer.Deserialize<List<string>>(db.EvidenceChunkIdsJson, _jsonOptions) ?? [],
            EvidenceTexts = JsonSerializer.Deserialize<List<string>>(db.EvidenceTextsJson, _jsonOptions) ?? [],
            Properties = MetadataValues.Deserialize(db.PropertiesJson),
            CreatedAt = db.CreatedAt
        };
    }

    private EntityCommunityEntity MapToDbCommunity(GraphCommunity community)
    {
        return new EntityCommunityEntity
        {
            Id = community.Id,
            Name = community.Name,
            Partition = community.Partition ?? throw new ArgumentException("GraphCommunity.Partition must not be null.", nameof(community)),
            Summary = community.Summary,
            ImportanceScore = community.ImportanceScore,
            Level = community.Level,
            ParentCommunityId = community.ParentCommunityId,
            Embedding = community.Embedding != null ? new Vector(community.Embedding) : null,
            TopicsJson = JsonSerializer.Serialize(community.Topics, _jsonOptions),
            ChunkIds = community.ChunkIds.Distinct().ToList(),
            CreatedAt = community.CreatedAt
        };
    }

    private GraphCommunity MapToGraphCommunity(EntityCommunityEntity db)
    {
        return new GraphCommunity
        {
            Id = db.Id,
            Name = db.Name,
            Partition = db.Partition,
            Summary = db.Summary,
            ImportanceScore = db.ImportanceScore,
            Level = db.Level,
            ParentCommunityId = db.ParentCommunityId,
            Embedding = db.Embedding?.ToArray(),
            Topics = JsonSerializer.Deserialize<List<string>>(db.TopicsJson, _jsonOptions) ?? [],
            EntityIds = db.Members.Select(m => m.EntityId).Distinct().ToList(),
            ChunkIds = db.ChunkIds ?? [],
            CreatedAt = db.CreatedAt
        };
    }

    #endregion

    #region LoggerMessage Definitions

    [LoggerMessage(Level = LogLevel.Warning, Message = "Traversal CTE failed, falling back to iterative traversal")]
    private static partial void LogTraversalCteFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Shortest path CTE failed")]
    private static partial void LogShortestPathCteFailed(ILogger logger, Exception exception);

    #endregion

    #region Helper Types

    private sealed class TraversalResultRow
    {
        public string EntityId { get; set; } = string.Empty;
        public string? RelationshipId { get; set; }
        public int Depth { get; set; }
        public string? Path { get; set; }
        public double TotalWeight { get; set; }
    }

    private sealed class ShortestPathRow
    {
        public string[]? Path { get; set; }
        public string[]? RelPath { get; set; }
        public double TotalWeight { get; set; }
    }

    #endregion
}
