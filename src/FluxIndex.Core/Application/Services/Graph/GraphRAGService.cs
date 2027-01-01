using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Flux.Abstractions;
using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Domain.Entities;
using FluxIndex.Core.Domain.ValueObjects;
using Microsoft.Extensions.Logging;
using System.Globalization;

namespace FluxIndex.Core.Application.Services.Graph;

/// <summary>
/// Full GraphRAG pipeline service that orchestrates entity graph, community detection,
/// and hierarchical summarization for comprehensive retrieval-augmented generation.
/// Supports both local (entity-centric) and global (community-level) search strategies.
/// </summary>
public partial class GraphRAGService : IGraphRAGService
{
    private readonly IEntityGraphService _entityGraphService;
    private readonly ILeidenCommunityService _leidenCommunityService;
    private readonly IHierarchicalSummarizationService _summarizationService;
    private readonly IEmbeddingService? _embeddingService;
    private readonly ITextCompletionService? _textCompletionService;
    private readonly IGraphStore? _graphStore;
    private readonly ILogger<GraphRAGService> _logger;

    // Query scope detection patterns
    private static readonly string[] LocalQueryIndicators = new[]
    {
        "who", "what is", "where is", "when did", "how does", "which",
        "define", "describe", "explain", "tell me about",
        "find", "locate", "identify", "name"
    };

    private static readonly string[] GlobalQueryIndicators = new[]
    {
        "summarize", "overview", "main themes", "key topics",
        "what are all", "list all", "compare", "contrast",
        "overall", "in general", "broadly", "comprehensively",
        "trends", "patterns", "analysis", "synthesis"
    };

    private static readonly string[] HybridQueryIndicators = new[]
    {
        "how does X relate to Y", "relationship between", "connection",
        "impact of", "effect on", "influence", "role of",
        "in context of", "with respect to"
    };

    public GraphRAGService(
        IEntityGraphService entityGraphService,
        ILeidenCommunityService leidenCommunityService,
        IHierarchicalSummarizationService summarizationService,
        IEmbeddingService? embeddingService = null,
        ITextCompletionService? textCompletionService = null,
        IGraphStore? graphStore = null,
        ILogger<GraphRAGService>? logger = null)
    {
        _entityGraphService = entityGraphService ?? throw new ArgumentNullException(nameof(entityGraphService));
        _leidenCommunityService = leidenCommunityService ?? throw new ArgumentNullException(nameof(leidenCommunityService));
        _summarizationService = summarizationService ?? throw new ArgumentNullException(nameof(summarizationService));
        _embeddingService = embeddingService;
        _textCompletionService = textCompletionService;
        _graphStore = graphStore;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<GraphRAGService>.Instance;
    }

    /// <inheritdoc />
    public async Task<GraphRAGIndex> BuildIndexAsync(
        IEnumerable<DocumentChunk> chunks,
        GraphRAGBuildOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        options ??= new GraphRAGBuildOptions();

        var chunkList = chunks.ToList();
        if (options.MaxChunks.HasValue && chunkList.Count > options.MaxChunks.Value)
        {
            chunkList = chunkList.Take(options.MaxChunks.Value).ToList();
        }

        LogGraphRAG13(_logger, chunkList.Count);

        // Refuse options that split one build across two partitions before either phase writes anything — the two
        // phases run in parallel, so a refusal raised inside one would not stop the other persisting.
        _ = ResolveEntityGraphOptions(options, options.Partition);
        _ = ResolveCommunityOptions(options, options.Partition);

        // Phase 1: Build entity graph
        var entityGraphTask = BuildEntityGraphAsync(chunkList, options, cancellationToken);

        // Phase 2: Build community hierarchy (in parallel if possible)
        var communityTask = BuildCommunityHierarchyAsync(chunkList, options, cancellationToken);

        EntityGraphResult entityGraph;
        CommunityHierarchy communityHierarchy;

        if (options.ParallelProcessing)
        {
            await Task.WhenAll(entityGraphTask, communityTask);
            entityGraph = await entityGraphTask;
            communityHierarchy = await communityTask;
        }
        else
        {
            entityGraph = await entityGraphTask;
            communityHierarchy = await communityTask;
        }

        // Phase 3: Generate hierarchical summaries
        var summaries = await GenerateSummariesAsync(
            communityHierarchy,
            chunkList,
            options,
            cancellationToken);

        sw.Stop();

        var chunkLookup = chunkList.ToDictionary(c => c.Id);

        var stats = new GraphRAGIndexStats
        {
            TotalChunks = chunkList.Count,
            TotalEntities = entityGraph.Entities.Count,
            TotalRelationships = entityGraph.Relations.Count,
            TotalCommunities = communityHierarchy.Levels.Sum(l => l.CommunityCount),
            HierarchyLevels = communityHierarchy.LevelCount,
            TotalSummaries = summaries.TotalCommunitiesSummarized,
            BuildTimeMs = sw.Elapsed.TotalMilliseconds
        };

        if (_logger.IsEnabled(LogLevel.Information))
            LogGraphRAG12(_logger, stats.TotalEntities, stats.TotalCommunities, stats.TotalSummaries, stats.BuildTimeMs);

        var index = new GraphRAGIndex
        {
            Partition = options.Partition,
            EntityGraph = entityGraph,
            CommunityHierarchy = communityHierarchy,
            Summaries = summaries,
            Chunks = chunkLookup,
            Stats = stats,
            Options = options
        };

        // Persist communities to graph store if available
        if (_graphStore != null)
        {
            await PersistCommunitiesToGraphStoreAsync(index, cancellationToken);
        }

        return index;
    }

    /// <summary>
    /// <paramref name="communities"/> ordered so that a community comes after its parent whenever the parent is among
    /// them (by depth below the topmost ancestor in the set; a parent outside the set counts as already stored).
    /// </summary>
    internal static IEnumerable<GraphCommunity> ParentsFirst(IReadOnlyList<GraphCommunity> communities)
    {
        var byId = new Dictionary<string, GraphCommunity>(StringComparer.Ordinal);
        foreach (var community in communities)
            byId.TryAdd(community.Id, community);

        int Depth(GraphCommunity community)
        {
            var depth = 0;
            var seen = new HashSet<string>(StringComparer.Ordinal) { community.Id };
            for (var parentId = community.ParentCommunityId;
                 parentId != null && byId.TryGetValue(parentId, out var parent) && seen.Add(parentId);
                 parentId = parent.ParentCommunityId)
            {
                depth++;
            }

            return depth;
        }

        return communities.Select((c, i) => (Community: c, Depth: Depth(c), Index: i))
            .OrderBy(x => x.Depth)
            .ThenBy(x => x.Index)
            .Select(x => x.Community);
    }

    /// <summary>
    /// Persists community information to the graph store for later traversal queries.
    /// </summary>
    private async Task PersistCommunitiesToGraphStoreAsync(GraphRAGIndex index, CancellationToken cancellationToken)
    {
        if (_graphStore == null) return;

        LogGraphRAG11(_logger);

        var persistedCount = 0;

        // Communities are chunk clusters; the store's member rows reference entities. Derive the
        // entity membership from the entity↔chunk mappings so both are persisted honestly.
        var entityIdsByChunk = index.EntityGraph.ChunkMappings
            .GroupBy(m => m.ChunkId)
            .ToDictionary(g => g.Key, g => g.Select(m => m.EntityId).Distinct().ToList());

        var toStore = new List<GraphCommunity>();
        foreach (var level in index.CommunityHierarchy.Levels)
        {
            foreach (var community in level.Communities)
            {
                var memberEntityIds = community.ChunkIds
                    .SelectMany(chunkId => entityIdsByChunk.GetValueOrDefault(chunkId) ?? [])
                    .Distinct()
                    .ToList();
                // Find matching summary from SummariesByLevel
                CommunitySummary? communitySummary = null;
                if (index.Summaries.SummariesByLevel.TryGetValue(level.LevelIndex, out var levelSummaries))
                {
                    communitySummary = levelSummaries.FirstOrDefault(s => s.CommunityId == community.Id);
                }

                var graphCommunity = new GraphCommunity
                {
                    Id = community.Id,
                    Partition = index.Partition,
                    Name = communitySummary?.Title ?? $"Community_{community.Id}",
                    Summary = communitySummary?.Summary,
                    EntityIds = memberEntityIds,
                    ChunkIds = community.ChunkIds,
                    Topics = communitySummary?.Themes.ToList() ?? [],
                    ImportanceScore = community.Cohesion,
                    Level = level.LevelIndex,
                    ParentCommunityId = community.ParentCommunityId,
                    Embedding = communitySummary?.Embedding?.Values
                };

                toStore.Add(graphCommunity);
            }
        }

        // A community row references its parent (a foreign key in the SQL stores), so parents are written first. Level
        // order does not give that: an incremental update renames a community that gained chunks and every ancestor
        // with it, so a child's parent can be a new row that a level-by-level loop has not written yet.
        foreach (var graphCommunity in ParentsFirst(toStore))
        {
            await _graphStore.StoreCommunityAsync(graphCommunity, cancellationToken);
            persistedCount++;
        }

        if (_logger.IsEnabled(LogLevel.Information))
            LogGraphRAG10(_logger, persistedCount);

        // Only now are the previous build's communities superseded (new rows first, so a reader never sees none).
        // A stored community that groups any chunk of this build but is not in the new hierarchy came from an
        // earlier build of these chunks: the chunks were clustered again, so its membership and summary are stale.
        // Community ids are upserted, so without this a changed document kept its old communities next to the new
        // ones and LoadIndexAsync returned both. A community that also spans chunks outside this build (a corpus-wide
        // build, re-built per document) is dropped too — a missing community is recoverable by building again, a
        // stale summary is read as current. Communities none of whose chunks are in this build are not touched here.
        var newIds = index.CommunityHierarchy.Levels
            .SelectMany(l => l.Communities)
            .Select(c => c.Id)
            .ToHashSet(StringComparer.Ordinal);
        var stored = await _graphStore.GetCommunitiesByChunkIdsAsync(index.Chunks.Keys, index.Partition, cancellationToken);
        var superseded = stored.Where(c => !newIds.Contains(c.Id)).Select(c => c.Id).ToList();
        if (superseded.Count > 0)
        {
            var deleted = await _graphStore.DeleteCommunitiesAsync(superseded, cancellationToken);
            if (_logger.IsEnabled(LogLevel.Information))
                LogSupersededCommunitiesDeleted(_logger, deleted, index.Partition);
        }
    }

    /// <inheritdoc />
    public async Task<GraphForgetResult> ForgetChunksAsync(
        IEnumerable<string> chunkIds,
        string partition = GraphPartition.Default,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chunkIds);
        ArgumentNullException.ThrowIfNull(partition);
        var forgotten = chunkIds.ToHashSet(StringComparer.Ordinal);
        if (_graphStore == null || forgotten.Count == 0)
            return new GraphForgetResult();

        // Communities first: a community's summary describes its chunks, so one that groups a forgotten chunk is stale.
        var communities = await _graphStore.GetCommunitiesByChunkIdsAsync(forgotten, partition, cancellationToken);
        var communitiesDeleted = communities.Count == 0
            ? 0
            : await _graphStore.DeleteCommunitiesAsync(communities.Select(c => c.Id), cancellationToken);

        // The store trims each entity against what is stored when it writes, so a build of the same partition running
        // now keeps the chunks it adds; an entity left without chunks goes with its relationships and memberships.
        var removal = await _graphStore.RemoveEntityChunksAsync(forgotten, partition, cancellationToken);
        var entitiesDeleted = removal.DeletedEntityIds.Count;
        var entitiesTrimmed = removal.TrimmedEntityIds.Count;
        var survivors = removal.TrimmedEntityIds;

        // A relationship's evidence came from chunks both its entities were extracted from, so every relationship with
        // forgotten evidence touches a surviving (trimmed) entity or was deleted with a deleted one.
        var relationshipsDeleted = 0;
        var relationshipsTrimmed = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entityId in survivors)
        {
            foreach (var relationship in await _graphStore.GetRelationshipsAsync(entityId, TraversalDirection.Both, cancellationToken))
            {
                if (!seen.Add(relationship.Id) || !relationship.EvidenceChunkIds.Any(forgotten.Contains))
                    continue;

                var evidence = relationship.EvidenceChunkIds.Where(id => !forgotten.Contains(id)).ToList();
                if (evidence.Count == 0)
                {
                    if (await _graphStore.DeleteRelationshipAsync(relationship.Id, cancellationToken))
                        relationshipsDeleted++;
                }
                else
                {
                    await _graphStore.StoreRelationshipAsync(relationship with { EvidenceChunkIds = evidence }, cancellationToken);
                    relationshipsTrimmed++;
                }
            }
        }

        var result = new GraphForgetResult
        {
            CommunitiesDeleted = communitiesDeleted,
            EntitiesDeleted = entitiesDeleted,
            EntitiesTrimmed = entitiesTrimmed,
            RelationshipsDeleted = relationshipsDeleted,
            RelationshipsTrimmed = relationshipsTrimmed
        };
        if (_logger.IsEnabled(LogLevel.Information))
            LogChunksForgotten(_logger, forgotten.Count, partition, communitiesDeleted, entitiesDeleted, entitiesTrimmed, relationshipsDeleted, relationshipsTrimmed);
        return result;
    }

    /// <inheritdoc />
    public async Task<GraphReassignResult> ReassignChunksAsync(
        IReadOnlyDictionary<string, string> chunkIdMap,
        string oldDocumentId,
        string newDocumentId,
        string partition = GraphPartition.Default,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chunkIdMap);
        ArgumentException.ThrowIfNullOrWhiteSpace(oldDocumentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(newDocumentId);
        ArgumentNullException.ThrowIfNull(partition);
        if (_graphStore == null || chunkIdMap.Count == 0)
            return new GraphReassignResult();

        string Map(string id) => chunkIdMap.TryGetValue(id, out var mapped) ? mapped : id;
        var mappedIds = chunkIdMap.Keys.ToList();

        var communitiesUpdated = 0;
        foreach (var community in await _graphStore.GetCommunitiesByChunkIdsAsync(mappedIds, partition, cancellationToken))
        {
            await _graphStore.StoreCommunityAsync(
                community with { ChunkIds = community.ChunkIds.Select(Map).Distinct(StringComparer.Ordinal).ToList() },
                cancellationToken);
            communitiesUpdated++;
        }

        // Remapped by the store against what is stored when it writes, as in ForgetChunksAsync.
        var entityIds = await _graphStore.RemapEntityChunksAsync(chunkIdMap, oldDocumentId, newDocumentId, partition, cancellationToken);
        var entitiesUpdated = entityIds.Count;

        // A relationship's evidence came from chunks both its entities were extracted from, so every relationship
        // evidenced by a mapped chunk touches one of the entities just rewritten.
        var relationshipsUpdated = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entityId in entityIds)
        {
            foreach (var relationship in await _graphStore.GetRelationshipsAsync(entityId, TraversalDirection.Both, cancellationToken))
            {
                if (!seen.Add(relationship.Id) || !relationship.EvidenceChunkIds.Any(chunkIdMap.ContainsKey))
                    continue;

                await _graphStore.StoreRelationshipAsync(
                    relationship with { EvidenceChunkIds = relationship.EvidenceChunkIds.Select(Map).Distinct(StringComparer.Ordinal).ToList() },
                    cancellationToken);
                relationshipsUpdated++;
            }
        }

        var result = new GraphReassignResult
        {
            EntitiesUpdated = entitiesUpdated,
            RelationshipsUpdated = relationshipsUpdated,
            CommunitiesUpdated = communitiesUpdated
        };
        if (_logger.IsEnabled(LogLevel.Information))
            LogChunksReassigned(_logger, chunkIdMap.Count, partition, entitiesUpdated, relationshipsUpdated, communitiesUpdated);
        return result;
    }

    /// <inheritdoc />
    public async Task<GraphRAGIndex> LoadIndexAsync(
        IEnumerable<DocumentChunk> chunks,
        GraphRAGLoadOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (_graphStore == null)
        {
            throw new InvalidOperationException(
                "LoadIndexAsync requires an IGraphStore. Register a graph store (e.g. AddNeo4jGraphStore / the SQLite or PostgreSQL entity graph store) before loading an index.");
        }

        options ??= new GraphRAGLoadOptions();
        var sw = Stopwatch.StartNew();

        var chunkList = chunks.ToList();
        var chunkLookup = chunkList
            .GroupBy(c => c.Id)
            .ToDictionary(g => g.Key, g => g.First());
        var scopeChunkIds = chunkLookup.Keys.ToList();

        var storedEntities = scopeChunkIds.Count == 0
            ? Array.Empty<GraphEntity>()
            : await _graphStore.GetEntitiesByChunkIdsAsync(scopeChunkIds, options.Partition, cancellationToken);

        var entities = new List<EntityNode>(storedEntities.Count);
        var mappings = new List<EntityChunkMapping>();
        foreach (var stored in storedEntities)
        {
            entities.Add(StoredGraphConversions.ToEntityNode(stored));
            mappings.AddRange(StoredGraphConversions.ToChunkMappings(stored, chunkLookup));
        }

        var relations = new List<EntityEdge>();
        if (options.LoadRelationships && entities.Count > 0)
        {
            var loadedIds = entities.Select(e => e.Id).ToHashSet();
            var seen = new HashSet<string>();
            foreach (var entity in entities)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var stored = await _graphStore.GetRelationshipsAsync(entity.Id, TraversalDirection.Both, cancellationToken);
                foreach (var r in stored)
                {
                    if (!seen.Add(r.Id)) continue;
                    if (!loadedIds.Contains(r.SourceEntityId) || !loadedIds.Contains(r.TargetEntityId)) continue;
                    relations.Add(StoredGraphConversions.ToEntityEdge(r));
                }
            }
        }

        var entityGraph = new EntityGraphResult
        {
            Partition = options.Partition,
            Entities = entities,
            Relations = relations,
            ChunkMappings = mappings,
            SourceChunkIds = scopeChunkIds,
            Stats = new EntityGraphStats
            {
                TotalEntities = entities.Count,
                TotalRelations = relations.Count,
                EntitiesByType = entities.GroupBy(e => e.Type).ToDictionary(g => g.Key, g => g.Count()),
                RelationsByType = relations.GroupBy(r => r.RelationType).ToDictionary(g => g.Key, g => g.Count())
            }
        };

        // Communities: every persisted community that groups at least one scope chunk, rebuilt into
        // the same hierarchy + summaries shape BuildIndexAsync produces, so global search and
        // UpdateIndexAsync work on a loaded index exactly as on a built one.
        var storedCommunities = scopeChunkIds.Count == 0
            ? Array.Empty<GraphCommunity>()
            : await _graphStore.GetCommunitiesByChunkIdsAsync(scopeChunkIds, options.Partition, cancellationToken);
        var (communityHierarchy, summaries) = RebuildCommunities(storedCommunities, chunkList.Count, chunkLookup);

        sw.Stop();
        LogGraphRAGIndexLoaded(_logger, entities.Count, relations.Count, storedCommunities.Count, chunkList.Count, sw.Elapsed.TotalMilliseconds);
        if (entities.Count > 0 && storedCommunities.Count == 0)
            LogGraphRAGLoadedWithoutCommunities(_logger);

        return new GraphRAGIndex
        {
            Partition = options.Partition,
            EntityGraph = entityGraph,
            CommunityHierarchy = communityHierarchy,
            Summaries = summaries,
            Chunks = chunkLookup,
            Stats = new GraphRAGIndexStats
            {
                TotalChunks = chunkList.Count,
                TotalEntities = entities.Count,
                TotalRelationships = relations.Count,
                TotalCommunities = storedCommunities.Count,
                HierarchyLevels = communityHierarchy.LevelCount,
                TotalSummaries = summaries.TotalCommunitiesSummarized,
                BuildTimeMs = sw.Elapsed.TotalMilliseconds
            }
        };
    }

    private static (CommunityHierarchy Hierarchy, HierarchicalSummaryResult Summaries) RebuildCommunities(
        IReadOnlyList<GraphCommunity> stored,
        int totalChunks,
        IReadOnlyDictionary<string, DocumentChunk> chunkLookup)
    {
        var hierarchyId = Guid.NewGuid().ToString();
        var levels = new List<CommunityLevel>();
        var summariesByLevel = new Dictionary<int, IReadOnlyList<CommunitySummary>>();
        var summarised = 0;

        foreach (var levelGroup in stored.GroupBy(c => c.Level).OrderBy(g => g.Key))
        {
            var communities = levelGroup
                .OrderByDescending(c => c.ImportanceScore)
                .Select((c, i) => new LeidenCommunity
                {
                    Id = c.Id,
                    Index = i,
                    ChunkIds = c.ChunkIds,
                    Cohesion = c.ImportanceScore,
                    ParentCommunityId = c.ParentCommunityId,
                    Summary = c.Summary
                })
                .ToList();
            levels.Add(new CommunityLevel { LevelIndex = levelGroup.Key, Communities = communities });

            var levelSummaries = levelGroup
                .Where(c => !string.IsNullOrEmpty(c.Summary))
                .Select(c => new CommunitySummary
                {
                    CommunityId = c.Id,
                    Level = c.Level,
                    Summary = c.Summary!,
                    Title = c.Name,
                    Themes = c.Topics,
                    Embedding = c.Embedding is { Length: > 0 } ? new EmbeddingVector(c.Embedding, "graph-store") : null,
                    Confidence = 1.0,
                    SourceChunkCount = c.ChunkIds.Count,
                    SourceChunkIds = c.ChunkIds
                })
                .ToList();
            if (levelSummaries.Count > 0)
            {
                summariesByLevel[levelGroup.Key] = levelSummaries;
                summarised += levelSummaries.Count;
            }
        }

        var hierarchy = new CommunityHierarchy { Id = hierarchyId, Levels = levels, TotalChunks = totalChunks };
        var summaries = new HierarchicalSummaryResult
        {
            HierarchyId = hierarchyId,
            SummariesByLevel = summariesByLevel,
            TotalCommunitiesSummarized = summarised,
            Hierarchy = hierarchy,
            ChunkLookup = chunkLookup
        };
        return (hierarchy, summaries);
    }

    public async Task<GraphRAGQueryResult> QueryAsync(
        string query,
        GraphRAGIndex index,
        GraphRAGQueryOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        options ??= new GraphRAGQueryOptions();

        if (_logger.IsEnabled(LogLevel.Information))
            LogGraphRAG9(_logger, query);

        // Detect query scope (or use forced scope)
        var scopeResult = options.ForceScope.HasValue
            ? new QueryScopeResult
            {
                Scope = options.ForceScope.Value,
                Confidence = 1.0,
                Reasoning = "Forced by options"
            }
            : await DetectQueryScopeAsync(query, cancellationToken);

        var scopeDetectionTime = sw.Elapsed.TotalMilliseconds;

        // Execute appropriate search strategy
        QueryScope usedScope = scopeResult.Scope;
        List<GraphRAGDocument> documents;
        List<GraphRAGEntity> relatedEntities = new();
        List<GraphRAGCommunity> relatedCommunities = new();
        IReadOnlyList<EntityRelationInfo> relationships = Array.Empty<EntityRelationInfo>();
        double localSearchTime = 0;
        double globalSearchTime = 0;

        switch (scopeResult.Scope)
        {
            case QueryScope.Local:
                var localResult = await LocalSearchAsync(query, index,
                    new LocalSearchOptions
                    {
                        MaxEntities = options.MaxResults,
                        MaxHops = 2,
                        MinEntityScore = options.MinConfidence
                    }, cancellationToken);
                localSearchTime = localResult.ProcessingTimeMs;
                documents = localResult.Documents.ToList();
                relatedEntities = localResult.MatchedEntities.ToList();
                relationships = localResult.Relationships;
                break;

            case QueryScope.Global:
                var globalResult = await GlobalSearchAsync(query, index,
                    new GlobalSearchOptions
                    {
                        MaxCommunities = options.MaxResults,
                        MinSimilarityThreshold = options.MinConfidence
                    }, cancellationToken);
                globalSearchTime = globalResult.ProcessingTimeMs;
                documents = ConvertGlobalToDocuments(globalResult);
                relatedCommunities = globalResult.MatchedCommunities
                    .Select(mc => new GraphRAGCommunity
                    {
                        Id = mc.CommunityId,
                        Title = mc.Summary?.Title,
                        Summary = mc.Summary?.Summary ?? "",
                        Relevance = mc.RelevanceScore,
                        Level = mc.Summary?.Level ?? 0
                    }).ToList();
                break;

            case QueryScope.Hybrid:
            default:
                var hybridResult = await HybridSearchAsync(query, index,
                    new HybridGraphSearchOptions
                    {
                        MaxResults = options.MaxResults,
                        LocalWeight = 0.6,
                        GlobalWeight = 0.4,
                        FusionStrategy = GraphFusionStrategy.ReciprocalRankFusion
                    }, cancellationToken);
                localSearchTime = hybridResult.LocalResult.ProcessingTimeMs;
                globalSearchTime = hybridResult.GlobalResult.ProcessingTimeMs;
                documents = hybridResult.FusedDocuments.ToList();
                relatedEntities = hybridResult.LocalResult.MatchedEntities.ToList();
                relationships = hybridResult.LocalResult.Relationships;
                relatedCommunities = hybridResult.GlobalResult.MatchedCommunities
                    .Select(mc => new GraphRAGCommunity
                    {
                        Id = mc.CommunityId,
                        Title = mc.Summary?.Title,
                        Summary = mc.Summary?.Summary ?? "",
                        Relevance = mc.RelevanceScore,
                        Level = mc.Summary?.Level ?? 0
                    }).ToList();
                usedScope = QueryScope.Hybrid;
                break;
        }

        // Generate answer if LLM is available
        // GraphRAGQueryOptions.IncludeCommunityContext: communities are left out of the answer and the result.
        if (!options.IncludeCommunityContext)
        {
            relatedCommunities = new();
        }

        var answer = "";
        var citations = new List<AnswerCitation>();
        double answerTime = 0;
        double confidence = 0;

        if (_textCompletionService != null && documents.Count != 0)
        {
            var answerSw = Stopwatch.StartNew();
            var (generatedAnswer, generatedCitations) = await GenerateAnswerAsync(
                query, documents, relatedCommunities, options, cancellationToken);
            answer = generatedAnswer;
            citations = generatedCitations;
            answerTime = answerSw.Elapsed.TotalMilliseconds;
            confidence = CalculateAnswerConfidence(documents, relatedEntities, relatedCommunities);
        }
        else
        {
            // If no LLM, construct answer from top documents
            answer = ConstructFallbackAnswer(query, documents);
            confidence = documents.Count != 0 ? documents.Average(d => d.Score) : 0;
        }

        sw.Stop();

        return new GraphRAGQueryResult
        {
            Query = query,
            Answer = answer,
            Confidence = confidence,
            UsedScope = usedScope,
            ScopeDetection = scopeResult,
            // IncludeContext: the answer was generated from the full text above; the result carries it only on request.
            Documents = documents.Take(options.MaxResults).Select(d => options.IncludeContext ? d : WithoutContent(d)).ToList(),
            RelatedEntities = relatedEntities,
            RelatedCommunities = relatedCommunities,
            Relationships = options.IncludeRelationships ? relationships : Array.Empty<EntityRelationInfo>(),
            Citations = citations,
            Stats = new QueryStats
            {
                TotalTimeMs = sw.Elapsed.TotalMilliseconds,
                ScopeDetectionTimeMs = scopeDetectionTime,
                LocalSearchTimeMs = localSearchTime,
                GlobalSearchTimeMs = globalSearchTime,
                AnswerGenerationTimeMs = answerTime,
                EntitiesMatched = relatedEntities.Count,
                CommunitiesMatched = relatedCommunities.Count,
                DocumentsRetrieved = documents.Count
            }
        };
    }

    /// <inheritdoc />
    public async Task<LocalSearchResult> LocalSearchAsync(
        string query,
        GraphRAGIndex index,
        LocalSearchOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        options ??= new LocalSearchOptions();

        if (_logger.IsEnabled(LogLevel.Information))
            LogGraphRAG8(_logger, query);

        // Use entity graph service for entity-centric search
        // MinEntityScore is the documented "minimum entity match score": the share of the query's
        // entities a chunk actually mentions (0..1). It is applied below to that share, not to the
        // PageRank-weighted chunk score — that one is probability mass spread over every entity in
        // the graph, so a 0.5 floor on it filters out every chunk of any graph larger than a handful
        // of entities.
        var entitySearchOptions = new EntitySearchOptions
        {
            TopK = options.MaxEntities,
            UsePersonalizedPageRank = true,
            MinScore = 0,
            IncludeExplanation = true
        };

        var entitySearchResult = await _entityGraphService.SearchByEntitiesAsync(
            query, index.EntityGraph, entitySearchOptions, cancellationToken);

        // Convert to GraphRAG document format
        var documents = entitySearchResult.Hits
            .Where(hit => hit.EntityMatchScore >= options.MinEntityScore)
            .Select(hit => new GraphRAGDocument
            {
                ChunkId = hit.ChunkId,
                DocumentId = GetDocumentId(hit.ChunkId, index),
                // Entity search works on the graph alone and never sees chunk text; the index does.
                Content = hit.Content.Length > 0 ? hit.Content
                    : index.Chunks.TryGetValue(hit.ChunkId, out var sourceChunk) ? sourceChunk.Content : string.Empty,
                Score = hit.Score,
                Source = "entity",
                RelatedEntityIds = hit.Entities.Select(e => e.Id).ToList()
            })
            .Take(options.MaxDocsPerEntity * options.MaxEntities)
            .ToList();

        // Get entity relationships
        var relationships = new List<EntityRelationInfo>();
        if (entitySearchResult.QueryEntities.Count != 0)
        {
            var traversalResult = await _entityGraphService.TraverseEntityRelationsAsync(
                entitySearchResult.QueryEntities.Select(e => e.Id),
                index.EntityGraph,
                new EntityTraversalOptions { MaxHops = options.MaxHops },
                cancellationToken);

            foreach (var path in traversalResult.Paths)
            {
                foreach (var relation in path.Relations)
                {
                    relationships.Add(new EntityRelationInfo
                    {
                        SourceEntityId = relation.SourceEntityId,
                        TargetEntityId = relation.TargetEntityId,
                        RelationType = relation.Label,
                        Strength = relation.Weight
                    });
                }
            }
        }

        // Generate answer if LLM is available
        string? answer = null;
        if (_textCompletionService != null && documents.Count != 0)
        {
            var context = string.Join("\n\n", documents.Take(5).Select(d => d.Content));
            answer = await GenerateLocalAnswerAsync(query, context, cancellationToken);
        }

        sw.Stop();

        return new LocalSearchResult
        {
            Query = query,
            MatchedEntities = entitySearchResult.QueryEntities
                .Select(e => new GraphRAGEntity
                {
                    Id = e.Id,
                    Text = e.Name,
                    Type = e.Type.ToString(),
                    Relevance = e.ImportanceScore
                }).ToList(),
            Documents = documents,
            Relationships = relationships,
            Answer = answer,
            Confidence = documents.Count != 0 ? documents.Average(d => d.Score) : 0,
            ProcessingTimeMs = sw.Elapsed.TotalMilliseconds
        };
    }

    /// <inheritdoc />
    public async Task<GlobalSearchResult> GlobalSearchAsync(
        string query,
        GraphRAGIndex index,
        GlobalSearchOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        options ??= new GlobalSearchOptions();

        if (_logger.IsEnabled(LogLevel.Information))
            LogGraphRAG7(_logger, query);

        if (index.Summaries.TotalCommunitiesSummarized == 0 && index.Summaries.SummariesByLevel.Count == 0)
            LogGraphRAGGlobalSearchWithoutSummaries(_logger);

        // Use hierarchical summarization service for global search
        var globalResult = await _summarizationService.GlobalSearchAsync(
            query,
            index.Summaries,
            options,
            cancellationToken);

        sw.Stop();

        return new GlobalSearchResult
        {
            Query = query,
            Answer = globalResult.Answer,
            MatchedCommunities = globalResult.MatchedCommunities,
            SearchLevel = globalResult.SearchLevel,
            TotalCommunitiesSearched = globalResult.TotalCommunitiesSearched,
            ProcessingTimeMs = sw.Elapsed.TotalMilliseconds,
            UsedQueryExpansion = globalResult.UsedQueryExpansion,
            ExpandedQueries = globalResult.ExpandedQueries
        };
    }

    /// <inheritdoc />
    public async Task<HybridGraphSearchResult> HybridSearchAsync(
        string query,
        GraphRAGIndex index,
        HybridGraphSearchOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        options ??= new HybridGraphSearchOptions();

        if (_logger.IsEnabled(LogLevel.Information))
            LogGraphRAG6(_logger, query);

        // Execute local and global searches in parallel
        var localTask = LocalSearchAsync(query, index, options.LocalOptions, cancellationToken);
        var globalTask = GlobalSearchAsync(query, index, options.GlobalOptions, cancellationToken);

        await Task.WhenAll(localTask, globalTask);

        var localResult = await localTask;
        var globalResult = await globalTask;

        // Fuse results based on strategy
        var fusedDocuments = FuseResults(
            localResult.Documents,
            ConvertGlobalToDocuments(globalResult),
            options);

        // Generate combined answer
        var answer = "";
        double confidence = 0;

        if (_textCompletionService != null)
        {
            answer = await GenerateHybridAnswerAsync(
                query, localResult, globalResult, cancellationToken);
            confidence = CalculateHybridConfidence(localResult, globalResult, fusedDocuments);
        }
        else
        {
            answer = localResult.Answer ?? globalResult.Answer.Text;
            confidence = fusedDocuments.Count != 0 ? fusedDocuments.Average(d => d.Score) : 0;
        }

        sw.Stop();

        return new HybridGraphSearchResult
        {
            Query = query,
            LocalResult = localResult,
            GlobalResult = globalResult,
            FusedDocuments = fusedDocuments,
            Answer = answer,
            FusionStrategy = options.FusionStrategy,
            Confidence = confidence,
            ProcessingTimeMs = sw.Elapsed.TotalMilliseconds
        };
    }

    /// <inheritdoc />
    public Task<QueryScopeResult> DetectQueryScopeAsync(
        string query,
        CancellationToken cancellationToken = default)
    {
        var lowerQuery = query.ToLowerInvariant();

        // Calculate indicator scores
        double localScore = LocalQueryIndicators.Count(i => lowerQuery.Contains(i)) / (double)LocalQueryIndicators.Length;
        double globalScore = GlobalQueryIndicators.Count(i => lowerQuery.Contains(i)) / (double)GlobalQueryIndicators.Length;
        double hybridScore = HybridQueryIndicators.Count(i => lowerQuery.Contains(i)) / (double)HybridQueryIndicators.Length;

        // Calculate specificity (shorter queries with specific terms are more local)
        double specificityScore = CalculateSpecificityScore(lowerQuery);

        // Calculate thematic score (queries about concepts/themes are more global)
        double thematicScore = CalculateThematicScore(lowerQuery);

        // Entity mention detection (proper nouns, capitalized words in original)
        var detectedEntities = DetectEntityMentions(query);
        double entityMentionScore = Math.Min(detectedEntities.Count / 3.0, 1.0);

        // Aggregation indicators
        bool hasAggregation = lowerQuery.Contains("all") || lowerQuery.Contains("every") ||
                             lowerQuery.Contains("most") || lowerQuery.Contains("many");
        double aggregationScore = hasAggregation ? 0.7 : 0.0;

        // Comparative indicators
        bool hasComparison = lowerQuery.Contains("compare") || lowerQuery.Contains("versus") ||
                            lowerQuery.Contains(" vs ") || lowerQuery.Contains("difference");
        double comparativeScore = hasComparison ? 0.6 : 0.0;

        // Calculate final scope
        double localWeight = localScore + specificityScore + entityMentionScore;
        double globalWeight = globalScore + thematicScore + aggregationScore;
        double hybridWeight = hybridScore + comparativeScore;

        QueryScope scope;
        double confidence;
        string reasoning;

        if (hybridWeight > Math.Max(localWeight, globalWeight) * 0.8)
        {
            scope = QueryScope.Hybrid;
            confidence = hybridWeight / (localWeight + globalWeight + hybridWeight + 0.1);
            reasoning = "Query involves relationships or comparisons between specific and general concepts";
        }
        else if (localWeight > globalWeight * 1.2)
        {
            scope = QueryScope.Local;
            confidence = localWeight / (localWeight + globalWeight + 0.1);
            reasoning = "Query is specific, mentions entities, or asks for factual information";
        }
        else if (globalWeight > localWeight * 1.2)
        {
            scope = QueryScope.Global;
            confidence = globalWeight / (localWeight + globalWeight + 0.1);
            reasoning = "Query is broad, asks for summaries, or requires thematic understanding";
        }
        else
        {
            // Balanced - use hybrid
            scope = QueryScope.Hybrid;
            confidence = 0.6;
            reasoning = "Query has both specific and broad aspects";
        }

        var result = new QueryScopeResult
        {
            Scope = scope,
            Confidence = Math.Min(confidence, 1.0),
            Reasoning = reasoning,
            DetectedEntities = detectedEntities,
            DetectedThemes = DetectThemes(lowerQuery),
            Indicators = new QueryIndicators
            {
                SpecificityScore = specificityScore,
                EntityMentionScore = entityMentionScore,
                ThematicScore = thematicScore,
                AggregationScore = aggregationScore,
                ComparativeScore = comparativeScore
            }
        };

        return Task.FromResult(result);
    }

    /// <inheritdoc />
    public async Task<GraphRAGIndex> UpdateIndexAsync(
        GraphRAGIndex index,
        IEnumerable<DocumentChunk> newChunks,
        GraphRAGUpdateOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new GraphRAGUpdateOptions();
        var chunkList = newChunks.ToList();

        _ = ResolveEntityGraphOptions(index.Options, index.Partition);
        _ = ResolveCommunityOptions(index.Options, index.Partition);

        LogGraphRAG5(_logger, chunkList.Count);

        // Build entity graph for new chunks — in the index's partition, which a loaded index carries even though its
        // build options were never recorded.
        var newEntityGraph = await _entityGraphService.BuildEntityGraphAsync(
            chunkList,
            ResolveEntityGraphOptions(index.Options, index.Partition),
            cancellationToken);

        // Merge with existing entity graph
        EntityGraphResult mergedEntityGraph;
        if (options.MergeEntities)
        {
            mergedEntityGraph = await _entityGraphService.MergeEntityGraphsAsync(
                new[] { index.EntityGraph, newEntityGraph },
                cancellationToken: cancellationToken);
        }
        else
        {
            // Simple merge without deduplication
            mergedEntityGraph = new EntityGraphResult
            {
                Id = index.EntityGraph.Id,
                Partition = index.Partition,
                Entities = index.EntityGraph.Entities.Concat(newEntityGraph.Entities).ToList(),
                Relations = index.EntityGraph.Relations.Concat(newEntityGraph.Relations).ToList(),
                ChunkMappings = index.EntityGraph.ChunkMappings.Concat(newEntityGraph.ChunkMappings).ToList(),
                SourceChunkIds = index.EntityGraph.SourceChunkIds.Concat(newEntityGraph.SourceChunkIds).ToList()
            };
        }

        // Update community hierarchy if needed
        CommunityHierarchy updatedHierarchy;
        if (options.RebuildCommunities)
        {
            var leidenChunks = index.Chunks.Values.Concat(chunkList)
                .Where(c => c.Embedding != null)
                .Select(c => new LeidenChunk
                {
                    Id = c.Id,
                    Content = c.Content,
                    DocumentId = c.DocumentId,
                    Embedding = new EmbeddingVector(c.Embedding!, c.Id)
                });

            updatedHierarchy = await _leidenCommunityService.DetectHierarchicalCommunitiesAsync(
                leidenChunks,
                ResolveCommunityOptions(index.Options, index.Partition),
                cancellationToken);
        }
        else
        {
            var leidenChunks = chunkList
                .Where(c => c.Embedding != null)
                .Select(c => new LeidenChunk
                {
                    Id = c.Id,
                    Content = c.Content,
                    DocumentId = c.DocumentId,
                    Embedding = new EmbeddingVector(c.Embedding!, c.Id)
                });

            updatedHierarchy = await _leidenCommunityService.UpdateHierarchyAsync(
                index.CommunityHierarchy,
                leidenChunks,
                cancellationToken: cancellationToken);
        }

        // Update summaries if needed
        HierarchicalSummaryResult updatedSummaries;
        if (options.UpdateSummaries)
        {
            var affectedCommunityIds = updatedHierarchy.Levels
                .SelectMany(l => l.Communities)
                .Where(c => c.ChunkIds.Any(id => chunkList.Any(chunk => chunk.Id == id)))
                .Select(c => c.Id);

            updatedSummaries = await _summarizationService.UpdateSummariesAsync(
                index.Summaries,
                updatedHierarchy,
                chunkList,
                affectedCommunityIds,
                cancellationToken);
        }
        else
        {
            updatedSummaries = index.Summaries;
        }

        // Create updated chunk lookup
        var updatedChunks = new Dictionary<string, DocumentChunk>(index.Chunks);
        foreach (var chunk in chunkList)
        {
            updatedChunks[chunk.Id] = chunk;
        }

        return new GraphRAGIndex
        {
            Id = index.Id,
            Partition = index.Partition,
            EntityGraph = mergedEntityGraph,
            CommunityHierarchy = updatedHierarchy,
            Summaries = updatedSummaries,
            Chunks = updatedChunks,
            CreatedAt = index.CreatedAt,
            UpdatedAt = DateTime.UtcNow,
            Stats = new GraphRAGIndexStats
            {
                TotalChunks = updatedChunks.Count,
                TotalEntities = mergedEntityGraph.Entities.Count,
                TotalRelationships = mergedEntityGraph.Relations.Count,
                TotalCommunities = updatedHierarchy.Levels.Sum(l => l.CommunityCount),
                HierarchyLevels = updatedHierarchy.LevelCount,
                TotalSummaries = updatedSummaries.TotalCommunitiesSummarized
            },
            Options = index.Options
        };
    }

    #region Private Helper Methods

    private static GraphRAGDocument WithoutContent(GraphRAGDocument d) => new()
    {
        ChunkId = d.ChunkId,
        DocumentId = d.DocumentId,
        Content = string.Empty,
        Score = d.Score,
        Source = d.Source,
        RelatedEntityIds = d.RelatedEntityIds,
        CommunityId = d.CommunityId
    };

    private async Task<EntityGraphResult> BuildEntityGraphAsync(
        List<DocumentChunk> chunks,
        GraphRAGBuildOptions options,
        CancellationToken cancellationToken)
    {
        LogGraphRAG4(_logger, chunks.Count);

        return await _entityGraphService.BuildEntityGraphAsync(
            chunks,
            ResolveEntityGraphOptions(options, options.Partition),
            cancellationToken);
    }

    /// <summary>
    /// The entity graph options a build in <paramref name="partition"/> runs with.
    /// <see cref="GraphRAGBuildOptions.EntityOptions"/> is the consumer's extractor-side configuration; the entity graph
    /// build reads it through <see cref="EntityGraphBuildOptions.ExtractionOptions"/>. Carry it across when the consumer
    /// set it and did not already set the latter — otherwise a declared <c>Language</c>/<c>UseLlm</c>/<c>CustomPatterns</c>
    /// never reaches the extractor. The partition is carried the same way; entity graph options that name another
    /// partition are refused, since the entities and the communities of one build would otherwise land in two.
    /// </summary>
    internal static EntityGraphBuildOptions? ResolveEntityGraphOptions(GraphRAGBuildOptions options, string partition)
    {
        var graphOptions = options.EntityGraphOptions;
        if (graphOptions is not null && graphOptions.Partition != GraphPartition.Default && graphOptions.Partition != partition)
        {
            throw new ArgumentException(
                $"EntityGraphOptions.Partition is '{graphOptions.Partition}' but the GraphRAG build runs in partition '{partition}'. Set the partition once, on GraphRAGBuildOptions.Partition.",
                nameof(options));
        }

        var carryExtraction = options.EntityOptions is not null && graphOptions?.ExtractionOptions is null;
        var carryPartition = (graphOptions?.Partition ?? GraphPartition.Default) != partition;
        if (!carryExtraction && !carryPartition)
        {
            return graphOptions;
        }

        var source = graphOptions ?? new EntityGraphBuildOptions();
        var resolved = source.WithExtractionOptions(carryExtraction ? options.EntityOptions! : source.ExtractionOptions!);
        resolved.Partition = partition;
        return resolved;
    }

    /// <summary>
    /// The community detection options a build in <paramref name="partition"/> runs with — the consumer's
    /// <see cref="GraphRAGBuildOptions.CommunityOptions"/> in that graph partition, so community ids are derived inside it.
    /// </summary>
    internal static LeidenOptions? ResolveCommunityOptions(GraphRAGBuildOptions options, string partition)
    {
        var communityOptions = options.CommunityOptions;
        if (communityOptions is not null && communityOptions.GraphPartition != GraphPartition.Default && communityOptions.GraphPartition != partition)
        {
            throw new ArgumentException(
                $"CommunityOptions.GraphPartition is '{communityOptions.GraphPartition}' but the GraphRAG build runs in partition '{partition}'. Set the partition once, on GraphRAGBuildOptions.Partition.",
                nameof(options));
        }

        if ((communityOptions?.GraphPartition ?? GraphPartition.Default) == partition)
        {
            return communityOptions;
        }

        return (communityOptions ?? new LeidenOptions()).WithGraphPartition(partition);
    }

    private async Task<CommunityHierarchy> BuildCommunityHierarchyAsync(
        List<DocumentChunk> chunks,
        GraphRAGBuildOptions options,
        CancellationToken cancellationToken)
    {
        LogGraphRAG3(_logger, chunks.Count);

        // Ensure all chunks have embeddings
        var chunksWithEmbeddings = chunks.Where(c => c.Embedding != null).ToList();

        if (chunksWithEmbeddings.Count == 0)
        {
            // Generate embeddings if service is available
            if (_embeddingService != null && options.GenerateSummaryEmbeddings)
            {
                chunksWithEmbeddings = await GenerateChunkEmbeddingsAsync(chunks, cancellationToken);
            }
            else
            {
                LogGraphRAG2(_logger);
                return new CommunityHierarchy();
            }
        }

        var leidenChunks = chunksWithEmbeddings
            .Select(c => new LeidenChunk
            {
                Id = c.Id,
                Content = c.Content,
                DocumentId = c.DocumentId,
                Embedding = new EmbeddingVector(c.Embedding!, c.Id)
            });

        return await _leidenCommunityService.DetectHierarchicalCommunitiesAsync(
            leidenChunks,
            ResolveCommunityOptions(options, options.Partition),
            cancellationToken);
    }

    private async Task<HierarchicalSummaryResult> GenerateSummariesAsync(
        CommunityHierarchy hierarchy,
        List<DocumentChunk> chunks,
        GraphRAGBuildOptions options,
        CancellationToken cancellationToken)
    {
        if (_logger.IsEnabled(LogLevel.Information))
            LogGraphRAG1(_logger, hierarchy.LevelCount);

        // A community id is derived from its level and member chunks, and chunk ids from their content, so a stored
        // community with the same id and a summary describes exactly these chunks — rebuilding an unchanged document
        // must not pay for that summary again.
        var reused = await LoadStoredSummariesAsync(hierarchy, cancellationToken);
        if (reused.Count == 0)
        {
            return await _summarizationService.GenerateHierarchicalSummariesAsync(
                hierarchy, chunks, options.SummarizationOptions, cancellationToken);
        }

        var pending = new CommunityHierarchy
        {
            Id = hierarchy.Id,
            TotalChunks = hierarchy.TotalChunks,
            CreatedAt = hierarchy.CreatedAt,
            Statistics = hierarchy.Statistics,
            Options = hierarchy.Options,
            Levels = [.. hierarchy.Levels.Select(l => new CommunityLevel
            {
                LevelIndex = l.LevelIndex,
                Modularity = l.Modularity,
                Resolution = l.Resolution,
                Communities = [.. l.Communities.Where(c => !reused.ContainsKey(c.Id))]
            })]
        };

        var generated = pending.Levels.Any(l => l.CommunityCount > 0)
            ? await _summarizationService.GenerateHierarchicalSummariesAsync(pending, chunks, options.SummarizationOptions, cancellationToken)
            : new HierarchicalSummaryResult { HierarchyId = hierarchy.Id };

        var byLevel = new Dictionary<int, IReadOnlyList<CommunitySummary>>();
        foreach (var level in hierarchy.Levels)
        {
            var fresh = generated.SummariesByLevel.TryGetValue(level.LevelIndex, out var list) ? list : [];
            byLevel[level.LevelIndex] = [.. level.Communities
                .Select(c => reused.TryGetValue(c.Id, out var stored) ? stored : fresh.FirstOrDefault(s => s.CommunityId == c.Id))
                .Where(s => s is not null)
                .Select(s => s!)];
        }

        var summarized = byLevel.Values.Sum(l => l.Count);
        if (_logger.IsEnabled(LogLevel.Information))
            LogReusedStoredSummaries(_logger, reused.Count, summarized - reused.Count);

        return new HierarchicalSummaryResult
        {
            Id = generated.Id,
            HierarchyId = hierarchy.Id,
            SummariesByLevel = byLevel,
            TotalCommunitiesSummarized = summarized,
            GeneratedAt = generated.GeneratedAt,
            Options = generated.Options,
            Statistics = generated.Statistics
        };
    }

    private async Task<Dictionary<string, CommunitySummary>> LoadStoredSummariesAsync(CommunityHierarchy hierarchy, CancellationToken cancellationToken)
    {
        var reused = new Dictionary<string, CommunitySummary>(StringComparer.Ordinal);
        if (_graphStore == null)
            return reused;

        foreach (var level in hierarchy.Levels)
        {
            foreach (var community in level.Communities)
            {
                var stored = await _graphStore.GetCommunityByIdAsync(community.Id, cancellationToken);
                if (stored is null || string.IsNullOrWhiteSpace(stored.Summary))
                    continue;

                reused[community.Id] = new CommunitySummary
                {
                    CommunityId = community.Id,
                    Level = level.LevelIndex,
                    Title = stored.Name,
                    Summary = stored.Summary,
                    Themes = stored.Topics,
                    Embedding = stored.Embedding is { Length: > 0 } values ? new EmbeddingVector(values, community.Id) : null,
                    SourceChunkIds = community.ChunkIds,
                    SourceChunkCount = community.Size,
                    IsCached = true
                };
            }
        }

        return reused;
    }

    private async Task<List<DocumentChunk>> GenerateChunkEmbeddingsAsync(
        List<DocumentChunk> chunks,
        CancellationToken cancellationToken)
    {
        if (_embeddingService == null) return chunks;

        var result = new List<DocumentChunk>();
        foreach (var chunk in chunks)
        {
            if (chunk.Embedding != null)
            {
                result.Add(chunk);
                continue;
            }

            var embedding = await _embeddingService.GenerateEmbeddingAsync(_embeddingService.GetChunkText(chunk), cancellationToken);
            if (embedding != null && embedding.Length > 0)
            {
                // Update the existing chunk with the embedding
                chunk.Embedding = embedding;
                result.Add(chunk);
            }
            else
            {
                result.Add(chunk);
            }
        }

        return result;
    }

    private static List<GraphRAGDocument> FuseResults(
        IReadOnlyList<GraphRAGDocument> localDocs,
        List<GraphRAGDocument> globalDocs,
        HybridGraphSearchOptions options)
    {
        return options.FusionStrategy switch
        {
            GraphFusionStrategy.WeightedSum => FuseWeightedSum(localDocs, globalDocs, options),
            GraphFusionStrategy.ReciprocalRankFusion => FuseRRF(localDocs, globalDocs, options),
            GraphFusionStrategy.Interleaved => FuseInterleaved(localDocs, globalDocs, options),
            _ => FuseWeightedSum(localDocs, globalDocs, options)
        };
    }

    private static List<GraphRAGDocument> FuseWeightedSum(
        IReadOnlyList<GraphRAGDocument> localDocs,
        List<GraphRAGDocument> globalDocs,
        HybridGraphSearchOptions options)
    {
        var allDocs = new Dictionary<string, GraphRAGDocument>();

        foreach (var doc in localDocs)
        {
            var score = doc.Score * options.LocalWeight;
            allDocs[doc.ChunkId] = new GraphRAGDocument
            {
                ChunkId = doc.ChunkId,
                DocumentId = doc.DocumentId,
                Content = doc.Content,
                Score = score,
                Source = "local",
                RelatedEntityIds = doc.RelatedEntityIds,
                CommunityId = doc.CommunityId
            };
        }

        foreach (var doc in globalDocs)
        {
            var score = doc.Score * options.GlobalWeight;
            if (allDocs.TryGetValue(doc.ChunkId, out var existing))
            {
                // Combine scores
                allDocs[doc.ChunkId] = new GraphRAGDocument
                {
                    ChunkId = doc.ChunkId,
                    DocumentId = doc.DocumentId,
                    Content = doc.Content,
                    Score = existing.Score + score,
                    Source = "hybrid",
                    RelatedEntityIds = existing.RelatedEntityIds,
                    CommunityId = doc.CommunityId
                };
            }
            else
            {
                allDocs[doc.ChunkId] = new GraphRAGDocument
                {
                    ChunkId = doc.ChunkId,
                    DocumentId = doc.DocumentId,
                    Content = doc.Content,
                    Score = score,
                    Source = "global",
                    CommunityId = doc.CommunityId
                };
            }
        }

        return allDocs.Values
            .OrderByDescending(d => d.Score)
            .Take(options.MaxResults)
            .ToList();
    }

    private static List<GraphRAGDocument> FuseRRF(
        IReadOnlyList<GraphRAGDocument> localDocs,
        List<GraphRAGDocument> globalDocs,
        HybridGraphSearchOptions options)
    {
        const double k = 60.0; // RRF constant

        var scores = new Dictionary<string, (double score, GraphRAGDocument doc)>();

        // Add local documents with RRF scores
        for (int i = 0; i < localDocs.Count; i++)
        {
            var doc = localDocs[i];
            var rrfScore = options.LocalWeight / (k + i + 1);
            scores[doc.ChunkId] = (rrfScore, doc);
        }

        // Add global documents with RRF scores
        for (int i = 0; i < globalDocs.Count; i++)
        {
            var doc = globalDocs[i];
            var rrfScore = options.GlobalWeight / (k + i + 1);

            if (scores.TryGetValue(doc.ChunkId, out var existing))
            {
                scores[doc.ChunkId] = (existing.score + rrfScore, new GraphRAGDocument
                {
                    ChunkId = doc.ChunkId,
                    DocumentId = doc.DocumentId,
                    Content = doc.Content,
                    Score = existing.score + rrfScore,
                    Source = "hybrid",
                    RelatedEntityIds = existing.doc.RelatedEntityIds,
                    CommunityId = doc.CommunityId
                });
            }
            else
            {
                scores[doc.ChunkId] = (rrfScore, new GraphRAGDocument
                {
                    ChunkId = doc.ChunkId,
                    DocumentId = doc.DocumentId,
                    Content = doc.Content,
                    Score = rrfScore,
                    Source = "global",
                    CommunityId = doc.CommunityId
                });
            }
        }

        return scores.Values
            .OrderByDescending(x => x.score)
            .Take(options.MaxResults)
            .Select(x => new GraphRAGDocument
            {
                ChunkId = x.doc.ChunkId,
                DocumentId = x.doc.DocumentId,
                Content = x.doc.Content,
                Score = x.score,
                Source = x.doc.Source,
                RelatedEntityIds = x.doc.RelatedEntityIds,
                CommunityId = x.doc.CommunityId
            })
            .ToList();
    }

    private static List<GraphRAGDocument> FuseInterleaved(
        IReadOnlyList<GraphRAGDocument> localDocs,
        List<GraphRAGDocument> globalDocs,
        HybridGraphSearchOptions options)
    {
        var result = new List<GraphRAGDocument>();
        var seenIds = new HashSet<string>();

        int localIdx = 0, globalIdx = 0;
        bool pickLocal = true;

        while (result.Count < options.MaxResults &&
               (localIdx < localDocs.Count || globalIdx < globalDocs.Count))
        {
            if (pickLocal && localIdx < localDocs.Count)
            {
                var doc = localDocs[localIdx++];
                if (seenIds.Add(doc.ChunkId))
                {
                    result.Add(new GraphRAGDocument
                    {
                        ChunkId = doc.ChunkId,
                        DocumentId = doc.DocumentId,
                        Content = doc.Content,
                        Score = doc.Score,
                        Source = "local",
                        RelatedEntityIds = doc.RelatedEntityIds
                    });
                }
            }
            else if (!pickLocal && globalIdx < globalDocs.Count)
            {
                var doc = globalDocs[globalIdx++];
                if (seenIds.Add(doc.ChunkId))
                {
                    result.Add(new GraphRAGDocument
                    {
                        ChunkId = doc.ChunkId,
                        DocumentId = doc.DocumentId,
                        Content = doc.Content,
                        Score = doc.Score,
                        Source = "global",
                        CommunityId = doc.CommunityId
                    });
                }
            }
            else if (localIdx < localDocs.Count)
            {
                var doc = localDocs[localIdx++];
                if (seenIds.Add(doc.ChunkId))
                {
                    result.Add(new GraphRAGDocument
                    {
                        ChunkId = doc.ChunkId,
                        DocumentId = doc.DocumentId,
                        Content = doc.Content,
                        Score = doc.Score,
                        Source = "local",
                        RelatedEntityIds = doc.RelatedEntityIds
                    });
                }
            }
            else if (globalIdx < globalDocs.Count)
            {
                var doc = globalDocs[globalIdx++];
                if (seenIds.Add(doc.ChunkId))
                {
                    result.Add(new GraphRAGDocument
                    {
                        ChunkId = doc.ChunkId,
                        DocumentId = doc.DocumentId,
                        Content = doc.Content,
                        Score = doc.Score,
                        Source = "global",
                        CommunityId = doc.CommunityId
                    });
                }
            }

            pickLocal = !pickLocal;
        }

        return result;
    }

    private static List<GraphRAGDocument> ConvertGlobalToDocuments(GlobalSearchResult globalResult)
    {
        var documents = new List<GraphRAGDocument>();

        foreach (var match in globalResult.MatchedCommunities)
        {
            // Create a document from the community summary
            documents.Add(new GraphRAGDocument
            {
                ChunkId = $"community:{match.CommunityId}",
                DocumentId = match.CommunityId,
                Content = match.Summary?.Summary ?? "",
                Score = match.RelevanceScore,
                Source = "community",
                CommunityId = match.CommunityId
            });

            // Also add source chunks from the community summary
            if (match.Summary?.SourceChunkIds != null)
            {
                foreach (var chunkId in match.Summary.SourceChunkIds.Take(3))
                {
                    documents.Add(new GraphRAGDocument
                    {
                        ChunkId = chunkId,
                        Score = match.RelevanceScore * 0.8,
                        Source = "community-source",
                        CommunityId = match.CommunityId
                    });
                }
            }
        }

        return documents.OrderByDescending(d => d.Score).ToList();
    }

    private async Task<(string answer, List<AnswerCitation> citations)> GenerateAnswerAsync(
        string query,
        List<GraphRAGDocument> documents,
        List<GraphRAGCommunity> communities,
        GraphRAGQueryOptions options,
        CancellationToken cancellationToken)
    {
        if (_textCompletionService == null)
            return (ConstructFallbackAnswer(query, documents), new List<AnswerCitation>());

        var context = BuildAnswerContext(documents, communities);

        var prompt = $@"Based on the following context, answer the question comprehensively and accurately.
Include relevant citations by referencing [1], [2], etc.

Context:
{context}

Question: {query}

Answer:";

        var response = await _textCompletionService.CompleteAsync(
            prompt, new Flux.Abstractions.TextCompletionOptions { MaxTokens = options.MaxAnswerTokens, Temperature = options.Temperature }, cancellationToken);

        // Extract citations from the response
        var citations = ExtractCitations(response, documents, communities);

        return (response, citations);
    }

    private async Task<string> GenerateLocalAnswerAsync(
        string query,
        string context,
        CancellationToken cancellationToken)
    {
        if (_textCompletionService == null)
            return $"Based on entity analysis: Found relevant information for query '{query}'";

        var prompt = $@"Answer the following question based on the context. Be specific and factual.

Context:
{context}

Question: {query}

Answer:";

        return await _textCompletionService.CompleteAsync(
            prompt, new Flux.Abstractions.TextCompletionOptions { MaxTokens = 500, Temperature = 0.3f }, cancellationToken);
    }

    private async Task<string> GenerateHybridAnswerAsync(
        string query,
        LocalSearchResult localResult,
        GlobalSearchResult globalResult,
        CancellationToken cancellationToken)
    {
        if (_textCompletionService == null)
        {
            return localResult.Answer ?? globalResult.Answer.Text;
        }

        var localContext = string.Join("\n", localResult.Documents.Take(3).Select(d => d.Content));
        var globalContext = globalResult.Answer.Text;

        var prompt = $@"Combine insights from both specific entity information and broader thematic understanding to answer the question.

Specific Information:
{localContext}

Broader Context:
{globalContext}

Question: {query}

Provide a comprehensive answer that integrates both perspectives:";

        return await _textCompletionService.CompleteAsync(
            prompt, new Flux.Abstractions.TextCompletionOptions { MaxTokens = 1000, Temperature = 0.3f }, cancellationToken);
    }

    private static string BuildAnswerContext(List<GraphRAGDocument> documents, List<GraphRAGCommunity> communities)
    {
        var context = new System.Text.StringBuilder();

        for (int i = 0; i < Math.Min(documents.Count, 5); i++)
        {
            var doc = documents[i];
            context.AppendLine(CultureInfo.InvariantCulture, $"[{i + 1}] {doc.Content}");
            context.AppendLine();
        }

        if (communities.Count != 0)
        {
            context.AppendLine("Community Context:");
            foreach (var community in communities.Take(3))
            {
                context.AppendLine(CultureInfo.InvariantCulture, $"- {community.Title ?? community.Id}: {community.Summary}");
            }
        }

        return context.ToString();
    }

    private static List<AnswerCitation> ExtractCitations(
        string response,
        List<GraphRAGDocument> documents,
        List<GraphRAGCommunity> communities)
    {
        var citations = new List<AnswerCitation>();

        // Simple citation extraction by looking for [1], [2], etc.
        for (int i = 0; i < Math.Min(documents.Count, 10); i++)
        {
            if (response.Contains($"[{i + 1}]"))
            {
                var doc = documents[i];
                citations.Add(new AnswerCitation
                {
                    Index = i + 1,
                    CommunityId = doc.CommunityId ?? "",
                    CommunityTitle = communities.FirstOrDefault(c => c.Id == doc.CommunityId)?.Title,
                    Excerpt = doc.Content.Length > 200 ? string.Concat(doc.Content.AsSpan(0, 200), "...") : doc.Content,
                    Relevance = doc.Score
                });
            }
        }

        return citations;
    }

    private static string ConstructFallbackAnswer(string query, List<GraphRAGDocument> documents)
    {
        if (documents.Count == 0)
            return $"No relevant information found for: {query}";

        var topDoc = documents.First();
        return $"Based on available information: {topDoc.Content.Substring(0, Math.Min(500, topDoc.Content.Length))}...";
    }

    private static double CalculateAnswerConfidence(
        List<GraphRAGDocument> documents,
        List<GraphRAGEntity> entities,
        List<GraphRAGCommunity> communities)
    {
        if (documents.Count == 0) return 0;

        var docScore = documents.Average(d => d.Score);
        var entityScore = entities.Count != 0 ? entities.Average(e => e.Relevance) : 0.5;
        var communityScore = communities.Count != 0 ? communities.Average(c => c.Relevance) : 0.5;

        return (docScore * 0.5 + entityScore * 0.25 + communityScore * 0.25);
    }

    private static double CalculateHybridConfidence(
        LocalSearchResult localResult,
        GlobalSearchResult globalResult,
        List<GraphRAGDocument> fusedDocs)
    {
        var localConf = localResult.Confidence;
        var globalConf = globalResult.Answer.Confidence;
        var fusedConf = fusedDocs.Count != 0 ? fusedDocs.Average(d => d.Score) : 0;

        return (localConf * 0.3 + globalConf * 0.3 + fusedConf * 0.4);
    }

    private static double CalculateSpecificityScore(string query)
    {
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        // Shorter queries with specific terms are more specific
        double lengthFactor = Math.Max(0, 1 - (words.Length - 5) * 0.1);

        // Check for specific patterns
        bool hasQuotes = query.Contains('"');
        bool hasProperNoun = words.Any(w => char.IsUpper(w[0]) && w.Length > 1);

        return (lengthFactor * 0.5 + (hasQuotes ? 0.3 : 0) + (hasProperNoun ? 0.2 : 0));
    }

    private static double CalculateThematicScore(string query)
    {
        string[] thematicWords = { "theme", "topic", "concept", "idea", "trend", "pattern",
                                   "overall", "general", "main", "key", "summary", "overview" };

        var matchCount = thematicWords.Count(w => query.Contains(w));
        return Math.Min(matchCount * 0.2, 1.0);
    }

    private static List<string> DetectEntityMentions(string query)
    {
        var entities = new List<string>();
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        // Simple heuristic: capitalized words that are not at the start of sentences
        for (int i = 1; i < words.Length; i++)
        {
            var word = words[i].TrimEnd('.', ',', '?', '!');
            if (word.Length > 1 && char.IsUpper(word[0]) && !char.IsUpper(word[1]))
            {
                entities.Add(word);
            }
        }

        // Also check first word if it's not a question word
        if (words.Length > 0)
        {
            var first = words[0].TrimEnd('.', ',', '?', '!');
            if (!LocalQueryIndicators.Contains(first.ToLowerInvariant()) &&
                !GlobalQueryIndicators.Contains(first.ToLowerInvariant()) &&
                char.IsUpper(first[0]))
            {
                entities.Add(first);
            }
        }

        return entities.Distinct().ToList();
    }

    private static List<string> DetectThemes(string query)
    {
        var themes = new List<string>();

        // Simple theme detection based on common patterns
        string[] themePatterns = { "about", "regarding", "concerning", "related to", "in terms of" };

        foreach (var pattern in themePatterns)
        {
            var idx = query.IndexOf(pattern, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                var afterPattern = query.Substring(idx + pattern.Length).Trim();
                var words = afterPattern.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (words.Length > 0)
                {
                    themes.Add(string.Join(" ", words.Take(3)));
                }
            }
        }

        return themes;
    }

    private static string GetDocumentId(string chunkId, GraphRAGIndex index)
    {
        if (index.Chunks.TryGetValue(chunkId, out var chunk))
        {
            return chunk.DocumentId;
        }
        return chunkId.Split(':').FirstOrDefault() ?? chunkId;
    }

    #endregion

    #region LoggerMessage Definitions

    [LoggerMessage(Level = LogLevel.Information, Message = "Deleted {Count} superseded GraphRAG communities in partition '{Partition}'")]
    private static partial void LogSupersededCommunitiesDeleted(ILogger logger, int count, string partition);

    [LoggerMessage(Level = LogLevel.Information, Message = "Reassigned {ChunkCount} chunks in partition '{Partition}': rewrote {Entities} entities, {Relationships} relationships and {Communities} communities")]
    private static partial void LogChunksReassigned(ILogger logger, int chunkCount, string partition, int entities, int relationships, int communities);

    [LoggerMessage(Level = LogLevel.Information, Message = "Forgot {ChunkCount} chunks in partition '{Partition}': deleted {Communities} communities, {EntitiesDeleted} entities and {RelationshipsDeleted} relationships; trimmed {EntitiesTrimmed} entities and {RelationshipsTrimmed} relationships")]
    private static partial void LogChunksForgotten(ILogger logger, int chunkCount, string partition, int communities, int entitiesDeleted, int entitiesTrimmed, int relationshipsDeleted, int relationshipsTrimmed);

    [LoggerMessage(Level = LogLevel.Information, Message = "Building GraphRAG index for {ChunkCount} chunks")]
    private static partial void LogGraphRAG13(ILogger logger, int chunkCount);
    [LoggerMessage(Level = LogLevel.Information, Message = "GraphRAG index loaded from graph store: {Entities} entities, {Relations} relationships, {Communities} communities for {Chunks} chunks in {TimeMs:F0}ms")]
    private static partial void LogGraphRAGIndexLoaded(ILogger logger, int entities, int relations, int communities, int chunks, double timeMs);
    [LoggerMessage(Level = LogLevel.Warning, Message = "Loaded GraphRAG index has entities but no communities for its chunks; global search on it finds nothing until the index is (re)built with community detection")]
    private static partial void LogGraphRAGLoadedWithoutCommunities(ILogger logger);
    [LoggerMessage(Level = LogLevel.Warning, Message = "Global search on a GraphRAG index with no community summaries - nothing to rank; build the index in-process or wait for community round-trip support")]
    private static partial void LogGraphRAGGlobalSearchWithoutSummaries(ILogger logger);
    [LoggerMessage(Level = LogLevel.Information, Message = "GraphRAG index built: {Entities} entities, {Communities} communities, {Summaries} summaries in {TimeMs:F0}ms")]
    private static partial void LogGraphRAG12(ILogger logger, int entities, int communities, int summaries, double timeMs);
    [LoggerMessage(Level = LogLevel.Debug, Message = "Persisting communities to graph store")]
    private static partial void LogGraphRAG11(ILogger logger);
    [LoggerMessage(Level = LogLevel.Information, Message = "Persisted {CommunityCount} communities to graph store")]
    private static partial void LogGraphRAG10(ILogger logger, int communityCount);
    [LoggerMessage(Level = LogLevel.Debug, Message = "GraphRAG query: {Query}")]
    private static partial void LogGraphRAG9(ILogger logger, string query);
    [LoggerMessage(Level = LogLevel.Debug, Message = "Local search: {Query}")]
    private static partial void LogGraphRAG8(ILogger logger, string query);
    [LoggerMessage(Level = LogLevel.Debug, Message = "Global search: {Query}")]
    private static partial void LogGraphRAG7(ILogger logger, string query);
    [LoggerMessage(Level = LogLevel.Debug, Message = "Hybrid search: {Query}")]
    private static partial void LogGraphRAG6(ILogger logger, string query);
    [LoggerMessage(Level = LogLevel.Information, Message = "Updating GraphRAG index with {NewChunkCount} chunks")]
    private static partial void LogGraphRAG5(ILogger logger, int newChunkCount);
    [LoggerMessage(Level = LogLevel.Debug, Message = "Building entity graph from {Count} chunks")]
    private static partial void LogGraphRAG4(ILogger logger, int count);
    [LoggerMessage(Level = LogLevel.Debug, Message = "Building community hierarchy from {Count} chunks")]
    private static partial void LogGraphRAG3(ILogger logger, int count);
    [LoggerMessage(Level = LogLevel.Warning, Message = "No chunks with embeddings found and embedding service unavailable")]
    private static partial void LogGraphRAG2(ILogger logger);
    [LoggerMessage(Level = LogLevel.Debug, Message = "Generating hierarchical summaries for {LevelCount} levels")]
    private static partial void LogGraphRAG1(ILogger logger, int levelCount);

    [LoggerMessage(Level = LogLevel.Information, Message = "Reused {ReusedCount} stored community summaries; generated {GeneratedCount}")]
    private static partial void LogReusedStoredSummaries(ILogger logger, int reusedCount, int generatedCount);

    #endregion
}
