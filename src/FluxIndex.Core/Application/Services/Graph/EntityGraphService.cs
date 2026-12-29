using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Application.Services.KeywordSearch;
using FluxIndex.Core.Application.Utilities;
using FluxIndex.Core.Domain.Entities;
using Microsoft.Extensions.Logging;

namespace FluxIndex.Core.Application.Services.Graph;

/// <summary>
/// Entity Graph Service implementation for entity-centric indexing and retrieval.
/// Provides GraphRAG capabilities through entity-based search and traversal.
/// </summary>
public partial class EntityGraphService : IEntityGraphService
{
    private readonly IAdvancedEntityExtractionService? _entityExtractionService;
    private readonly IEmbeddingService? _embeddingService;
    private readonly IGraphStore? _graphStore;
    private readonly ILogger<EntityGraphService> _logger;

    public EntityGraphService(
        IAdvancedEntityExtractionService? entityExtractionService = null,
        IEmbeddingService? embeddingService = null,
        IGraphStore? graphStore = null,
        ILogger<EntityGraphService>? logger = null)
    {
        _entityExtractionService = entityExtractionService;
        _embeddingService = embeddingService;
        _graphStore = graphStore;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<EntityGraphService>.Instance;
    }

    /// <inheritdoc/>
    public async Task<EntityGraphResult> BuildEntityGraphAsync(
        IEnumerable<DocumentChunk> chunks,
        EntityGraphBuildOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new EntityGraphBuildOptions();
        var stopwatch = Stopwatch.StartNew();

        var chunkList = chunks.ToList();
        LogEntityGraph8(_logger, chunkList.Count);

        var allEntities = new List<ExtractedEntity>();
        var allRelations = new List<EntityRelation>();
        var chunkMappings = new List<EntityChunkMapping>();
        var sourceChunkIds = new List<string>();
        var documentIdByChunkId = chunkList
            .GroupBy(c => c.Id)
            .ToDictionary(g => g.Key, g => g.First().DocumentId);

        // Chunks whose extraction is already in the graph store are reconstituted from it rather
        // than sent to the extractor again (options.ReuseStoredExtractions). Chunk ids are the join:
        // a consumer that keys its chunks deterministically pays for extraction once per passage.
        var reused = await LoadStoredExtractionsAsync(chunkList, options, cancellationToken);
        var chunksToExtract = reused.CoveredChunkIds.Count == 0
            ? chunkList
            : chunkList.Where(c => !reused.CoveredChunkIds.Contains(c.Id)).ToList();
        if (reused.CoveredChunkIds.Count > 0)
        {
            LogEntityGraphReuse(_logger, reused.CoveredChunkIds.Count, chunkList.Count, chunksToExtract.Count);
        }

        // Process chunks in batches
        var batches = chunksToExtract
            .Select((chunk, index) => new { chunk, index })
            .GroupBy(x => x.index / options.BatchSize)
            .Select(g => g.Select(x => x.chunk).ToList());

        foreach (var batch in batches)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var batchResults = await ProcessChunkBatchAsync(batch, options, cancellationToken);

            foreach (var result in batchResults)
            {
                sourceChunkIds.Add(result.ChunkId);

                // Filter by confidence
                var filteredEntities = result.Entities
                    .Where(e => e.Confidence >= options.MinEntityConfidence)
                    .Take(options.MaxEntitiesPerChunk)
                    .ToList();

                allEntities.AddRange(filteredEntities);

                // Create chunk mappings
                foreach (var entity in filteredEntities)
                {
                    chunkMappings.Add(new EntityChunkMapping
                    {
                        EntityId = entity.Id,
                        ChunkId = result.ChunkId,
                        DocumentId = documentIdByChunkId.GetValueOrDefault(result.ChunkId, string.Empty),
                        MentionCount = entity.OccurrenceCount,
                        Positions = entity.Occurrences
                            .Select(o => (o.StartPosition, o.EndPosition))
                            .ToList(),
                        RelevanceScore = entity.Confidence
                    });
                }

                if (options.ExtractRelations)
                {
                    var filteredRelations = result.Relations
                        .Where(r => r.Confidence >= options.MinRelationConfidence)
                        .ToList();
                    allRelations.AddRange(filteredRelations);
                }
            }
        }

        // Link entities across chunks if enabled
        var entityNodes = new List<EntityNode>();
        var entityEdges = new List<EntityEdge>();

        if (options.LinkEntitiesAcrossChunks)
        {
            var (linkedNodes, updatedMappings, linkedIds) = LinkEntitiesAcrossChunks(allEntities, chunkMappings, options.Partition);
            entityNodes = linkedNodes;
            chunkMappings = updatedMappings;

            // Relations were extracted against the per-chunk entity ids; linking replaced those ids,
            // so the edges must follow or every one of them dangles (unreachable in traversal, and
            // rejected by stores that enforce referential integrity). A relation whose two ends
            // merged into the same entity is no longer a relation.
            allRelations = allRelations
                .Select(r => new EntityRelation
                {
                    Id = r.Id,
                    SourceEntityId = linkedIds.GetValueOrDefault(r.SourceEntityId, r.SourceEntityId),
                    TargetEntityId = linkedIds.GetValueOrDefault(r.TargetEntityId, r.TargetEntityId),
                    Type = r.Type,
                    Label = r.Label,
                    Confidence = r.Confidence,
                    IsDirectional = r.IsDirectional,
                    SourceId = r.SourceId,
                    Evidence = r.Evidence
                })
                .Where(r => r.SourceEntityId != r.TargetEntityId)
                .ToList();
        }
        else
        {
            entityNodes = allEntities.Select(e => ConvertToEntityNode(e)).ToList();
        }

        // Convert relations to edges
        entityEdges = allRelations.Select(r => ConvertToEntityEdge(r)).ToList();

        // Fold the reconstituted graph in: a freshly extracted entity that the store already knows
        // (same identity, same partition) joins the stored one under its id, so provenance
        // accumulates on one entity instead of a new one being persisted per build. The chunk-scoped
        // load above only finds entities this build's chunks already carry; a stored entity another
        // document produced is found by identity here.
        reused = await JoinStoredIdentitiesAsync(entityNodes, chunkList, reused, options, cancellationToken);
        var (mergedNodes, mergedEdges, mergedMappings, changedNodeIds) =
            MergeWithStored(entityNodes, entityEdges, chunkMappings, reused);
        entityNodes = mergedNodes;
        entityEdges = mergedEdges;
        chunkMappings = mergedMappings;
        sourceChunkIds.AddRange(chunkList.Select(c => c.Id).Where(reused.CoveredChunkIds.Contains).Distinct());

        // Compute entity embeddings if enabled — only for nodes that do not carry one already.
        if (options.ComputeEntityEmbeddings && _embeddingService != null)
        {
            await ComputeEntityEmbeddingsAsync(entityNodes, cancellationToken);
        }

        // Compute statistics
        var stats = ComputeGraphStats(
            entityNodes, entityEdges, stopwatch.Elapsed.TotalMilliseconds,
            chunksExtracted: chunksToExtract.Count, chunksReused: reused.CoveredChunkIds.Count);

        var entityGraphResult = new EntityGraphResult
        {
            Partition = options.Partition,
            Entities = entityNodes,
            Relations = entityEdges,
            ChunkMappings = chunkMappings,
            SourceChunkIds = sourceChunkIds,
            Stats = stats
        };

        // Persist to graph store if available — only the entities this build created or joined and
        // the relations it extracted; what was merely reconstituted is already there.
        if (_graphStore != null && options.PersistToGraphStore)
        {
            await PersistCoreAsync(
                entityNodes.Where(n => changedNodeIds.Contains(n.Id)).ToList(),
                entityEdges.Where(e => !reused.EdgeIds.Contains(e.Id)).ToList(),
                chunkMappings,
                reused.EntitiesById,
                options.Partition,
                cancellationToken);
        }

        stopwatch.Stop();
        LogEntityGraph7(_logger, entityNodes.Count, entityEdges.Count, stopwatch.Elapsed.TotalMilliseconds);

        return entityGraphResult;
    }

    /// <summary>
    /// Persists the entity graph to the configured graph store (Neo4j, etc.).
    /// </summary>
    /// <param name="graph">The entity graph to persist.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public Task PersistGraphAsync(EntityGraphResult graph, CancellationToken cancellationToken = default)
        => PersistCoreAsync(graph.Entities, graph.Relations, graph.ChunkMappings, EmptyStoredEntities, graph.Partition, cancellationToken);

    private static readonly IReadOnlyDictionary<string, GraphEntity> EmptyStoredEntities = new Dictionary<string, GraphEntity>();

    /// <summary>
    /// Writes entities and relations to the graph store. <paramref name="storedById"/> holds the
    /// entities that were reconstituted from the store for this build: a node that is one of them is
    /// written back with its stored provenance kept — this build only knows the chunks in its own
    /// scope, and replacing the stored lists with that would drop every other document the entity
    /// appears in.
    /// </summary>
    private async Task PersistCoreAsync(
        IReadOnlyList<EntityNode> entities,
        IReadOnlyList<EntityEdge> relations,
        IReadOnlyList<EntityChunkMapping> chunkMappings,
        IReadOnlyDictionary<string, GraphEntity> storedById,
        string partition,
        CancellationToken cancellationToken)
    {
        if (_graphStore == null)
        {
            LogEntityGraph6(_logger);
            return;
        }

        LogEntityGraph5(_logger, entities.Count, relations.Count);

        // Provenance rides on the chunk mappings; the store's scoped queries
        // (GetEntitiesByChunkIdsAsync, document scoping) match on these two lists,
        // so an entity stored without them can never be found by scope.
        var provenanceByEntity = chunkMappings
            .GroupBy(m => m.EntityId)
            .ToDictionary(
                g => g.Key,
                g => (
                    ChunkIds: (IReadOnlyList<string>)g.Select(m => m.ChunkId).Where(id => id.Length > 0).Distinct().ToList(),
                    DocumentIds: (IReadOnlyList<string>)g.Select(m => m.DocumentId).Where(id => id.Length > 0).Distinct().ToList()));

        // Convert EntityNodes to GraphEntities and store
        var graphEntities = entities.Select(e =>
        {
            var provenance = provenanceByEntity.GetValueOrDefault(e.Id);
            var stored = storedById.GetValueOrDefault(e.Id);
            IReadOnlyList<string> chunkIds = provenance.ChunkIds ?? [];
            IReadOnlyList<string> documentIds = provenance.DocumentIds ?? [];
            if (stored != null)
            {
                chunkIds = chunkIds.Union(stored.ChunkIds).ToList();
                documentIds = documentIds.Union(stored.DocumentIds).ToList();
            }

            return new GraphEntity
            {
                Id = e.Id,
                Name = e.Name,
                NormalizedName = e.NormalizedName,
                Partition = partition,
                Type = e.Type,
                SurfaceForms = e.SurfaceForms,
                Description = stored?.Description,
                Confidence = e.Confidence,
                ImportanceScore = e.ImportanceScore,
                MentionCount = e.MentionCount,
                Embedding = e.Embedding ?? stored?.Embedding,
                ChunkIds = chunkIds,
                DocumentIds = documentIds,
                ExternalLinks = e.ExternalLinks,
                Properties = e.Properties,
                CreatedAt = stored?.CreatedAt ?? DateTimeOffset.UtcNow
            };
        }).ToList();

        if (graphEntities.Count > 0)
        {
            await _graphStore.StoreEntitiesBatchAsync(graphEntities, cancellationToken);
        }

        // Convert EntityEdges to GraphRelationships and store
        var relationships = relations.Select(r => new GraphRelationship
        {
            Id = r.Id,
            SourceEntityId = r.SourceEntityId,
            TargetEntityId = r.TargetEntityId,
            Type = r.RelationType,
            Label = r.Label,
            Confidence = r.Confidence,
            Weight = r.Weight,
            IsDirectional = r.IsDirectional,
            EvidenceChunkIds = r.EvidenceChunkIds,
            EvidenceTexts = r.EvidenceTexts,
            Properties = r.Properties
        }).ToList();

        if (relationships.Count > 0)
        {
            await _graphStore.StoreRelationshipsBatchAsync(relationships, cancellationToken);
        }

        LogEntityGraph4(_logger);
    }

    /// <inheritdoc/>
    public async Task<EntitySearchResult> SearchByEntitiesAsync(
        string query,
        EntityGraphResult entityGraph,
        EntitySearchOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new EntitySearchOptions();
        var stopwatch = Stopwatch.StartNew();

        if (_logger.IsEnabled(LogLevel.Information))
            LogEntityGraph3(_logger, query);

        // Extract entities from query
        var queryEntities = await ExtractQueryEntitiesAsync(query, entityGraph, cancellationToken);

        if (queryEntities.Count == 0)
        {
            LogEntityGraph2(_logger);
            return new EntitySearchResult
            {
                Query = query,
                QueryEntities = Array.Empty<EntityNode>(),
                Hits = Array.Empty<EntitySearchHit>(),
                Stats = new EntitySearchStats
                {
                    SearchTimeMs = stopwatch.Elapsed.TotalMilliseconds
                }
            };
        }

        // Compute importance scores using PPR
        IReadOnlyDictionary<string, double> importanceScores;
        var pprIterations = 0;

        if (options.UsePersonalizedPageRank)
        {
            var pprOptions = new PersonalizedPageRankOptions
            {
                DampingFactor = options.DampingFactor,
                MaxIterations = options.MaxIterations
            };

            var pprResult = await ComputePersonalizedPageRankInternalAsync(
                entityGraph,
                queryEntities.Select(e => e.Id),
                pprOptions,
                cancellationToken);

            importanceScores = pprResult.Scores;
            pprIterations = pprResult.Iterations;
        }
        else
        {
            // Simple entity match scoring
            importanceScores = ComputeSimpleEntityScores(queryEntities, entityGraph);
        }

        // Score chunks based on entity importance
        var chunkScores = new Dictionary<string, (double Score, List<EntityNode> Entities)>();

        foreach (var mapping in entityGraph.ChunkMappings)
        {
            if (!importanceScores.TryGetValue(mapping.EntityId, out var entityScore))
                continue;

            var entity = entityGraph.Entities.FirstOrDefault(e => e.Id == mapping.EntityId);
            if (entity == null) continue;

            if (!chunkScores.TryGetValue(mapping.ChunkId, out var chunkData))
            {
                chunkData = (0, new List<EntityNode>());
            }

            chunkData.Score += entityScore * mapping.RelevanceScore;
            chunkData.Entities.Add(entity);
            chunkScores[mapping.ChunkId] = chunkData;
        }

        // Build search hits
        var hits = chunkScores
            .Where(kvp => kvp.Value.Score >= options.MinScore)
            .OrderByDescending(kvp => kvp.Value.Score)
            .Take(options.TopK)
            .Select(kvp => new EntitySearchHit
            {
                ChunkId = kvp.Key,
                Score = kvp.Value.Score,
                PprScore = kvp.Value.Score,
                EntityMatchScore = kvp.Value.Entities.Count(e =>
                    queryEntities.Any(qe => qe.Id == e.Id)) / (double)Math.Max(1, queryEntities.Count),
                Entities = kvp.Value.Entities,
                Explanation = options.IncludeExplanation
                    ? GenerateExplanation(kvp.Value.Entities, queryEntities)
                    : null
            })
            .ToList();

        // Find related entities
        var relatedEntities = FindRelatedEntities(queryEntities, entityGraph, 5);

        stopwatch.Stop();

        return new EntitySearchResult
        {
            Query = query,
            QueryEntities = queryEntities,
            Hits = hits,
            RelatedEntities = relatedEntities,
            Stats = new EntitySearchStats
            {
                EntitiesConsidered = entityGraph.Entities.Count,
                ChunksEvaluated = chunkScores.Count,
                PprIterations = pprIterations,
                SearchTimeMs = stopwatch.Elapsed.TotalMilliseconds
            }
        };
    }

    /// <inheritdoc/>
    public async Task<EntityTraversalResult> TraverseEntityRelationsAsync(
        IEnumerable<string> startEntities,
        EntityGraphResult entityGraph,
        EntityTraversalOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new EntityTraversalOptions();
        var stopwatch = Stopwatch.StartNew();

        var startEntityIds = startEntities.ToHashSet();
        var startNodes = entityGraph.Entities
            .Where(e => startEntityIds.Contains(e.Id) || startEntityIds.Contains(e.Name))
            .ToList();

        if (startNodes.Count == 0)
        {
            return new EntityTraversalResult
            {
                StartEntities = Array.Empty<EntityNode>(),
                Stats = new EntityTraversalStats { TraversalTimeMs = stopwatch.Elapsed.TotalMilliseconds }
            };
        }

        // Build adjacency list
        var adjacency = BuildAdjacencyList(entityGraph, options);

        // BFS traversal
        var visited = new HashSet<string>();
        var entitiesByHop = new Dictionary<int, List<EntityNode>>();
        var paths = new List<EntityPath>();
        var queue = new Queue<(EntityNode Entity, int Hop, List<EntityNode> Path, List<EntityEdge> Edges)>();

        // Initialize with start entities
        entitiesByHop[0] = startNodes.ToList();
        foreach (var startNode in startNodes)
        {
            visited.Add(startNode.Id);
            queue.Enqueue((startNode, 0, new List<EntityNode> { startNode }, new List<EntityEdge>()));
        }

        while (queue.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var (current, hop, path, edges) = queue.Dequeue();

            if (hop >= options.MaxHops)
            {
                if (path.Count > 1)
                {
                    paths.Add(new EntityPath
                    {
                        Entities = path.ToList(),
                        Relations = edges.ToList(),
                        Strength = edges.Count != 0 ? edges.Average(e => e.Weight) : 1.0
                    });
                }
                continue;
            }

            if (!adjacency.TryGetValue(current.Id, out var neighbors))
                continue;

            var hopEntities = entitiesByHop.GetValueOrDefault(hop + 1, new List<EntityNode>());
            var addedCount = 0;

            foreach (var (neighborId, edge) in neighbors)
            {
                if (visited.Contains(neighborId))
                    continue;

                if (addedCount >= options.MaxEntitiesPerHop)
                    break;

                var neighbor = entityGraph.Entities.FirstOrDefault(e => e.Id == neighborId);
                if (neighbor == null) continue;

                visited.Add(neighborId);
                hopEntities.Add(neighbor);
                addedCount++;

                var newPath = path.ToList();
                newPath.Add(neighbor);
                var newEdges = edges.ToList();
                newEdges.Add(edge);

                queue.Enqueue((neighbor, hop + 1, newPath, newEdges));
            }

            entitiesByHop[hop + 1] = hopEntities;
        }

        // Get relevant chunks if enabled
        var relevantChunks = new List<EntitySearchHit>();
        if (options.IncludeChunks)
        {
            var allVisitedEntityIds = visited.ToList();
            relevantChunks = GetChunksForEntityIds(allVisitedEntityIds, entityGraph);
        }

        stopwatch.Stop();

        return new EntityTraversalResult
        {
            StartEntities = startNodes,
            EntitiesByHop = entitiesByHop.ToDictionary(
                kvp => kvp.Key,
                kvp => (IReadOnlyList<EntityNode>)kvp.Value),
            Paths = paths,
            RelevantChunks = relevantChunks,
            Stats = new EntityTraversalStats
            {
                EntitiesVisited = visited.Count,
                MaxHopReached = entitiesByHop.Keys.DefaultIfEmpty(0).Max(),
                PathsDiscovered = paths.Count,
                TraversalTimeMs = stopwatch.Elapsed.TotalMilliseconds
            }
        };
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyDictionary<string, double>> ComputeEntityImportanceAsync(
        EntityGraphResult entityGraph,
        IEnumerable<string>? seedEntities = null,
        PersonalizedPageRankOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new PersonalizedPageRankOptions();
        var result = await ComputePersonalizedPageRankInternalAsync(
            entityGraph, seedEntities, options, cancellationToken);
        return result.Scores;
    }

    /// <inheritdoc/>
    public async Task<EntityGraphResult> MergeEntityGraphsAsync(
        IEnumerable<EntityGraphResult> graphs,
        EntityGraphMergeOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new EntityGraphMergeOptions();
        var stopwatch = Stopwatch.StartNew();

        var graphList = graphs.ToList();
        if (graphList.Count == 0)
        {
            return new EntityGraphResult();
        }

        if (graphList.Count == 1)
        {
            return graphList[0];
        }

        // Graphs of two partitions describe two tenants' entities; merging them is the cross-partition join a partition
        // exists to prevent.
        var partitions = graphList.Select(g => g.Partition).Distinct(StringComparer.Ordinal).ToList();
        if (partitions.Count > 1)
        {
            throw new ArgumentException(
                $"Cannot merge entity graphs of different partitions ({string.Join(", ", partitions.Select(p => $"'{p}'"))}).",
                nameof(graphs));
        }

        var mergedEntities = new Dictionary<string, EntityNode>();
        var mergedEdges = new List<EntityEdge>();
        var mergedMappings = new List<EntityChunkMapping>();
        var allSourceChunkIds = new List<string>();

        // Entity ID mapping: original ID -> merged ID
        var entityIdMapping = new Dictionary<string, string>();

        foreach (var graph in graphList)
        {
            cancellationToken.ThrowIfCancellationRequested();
            allSourceChunkIds.AddRange(graph.SourceChunkIds);

            foreach (var entity in graph.Entities)
            {
                var matchedEntity = FindMatchingEntity(entity, mergedEntities.Values, options);

                if (matchedEntity != null)
                {
                    // Merge into existing entity
                    entityIdMapping[entity.Id] = matchedEntity.Id;
                    var merged = MergeEntityNodes(matchedEntity, entity);
                    mergedEntities[matchedEntity.Id] = merged;
                }
                else
                {
                    // Add as new entity
                    entityIdMapping[entity.Id] = entity.Id;
                    mergedEntities[entity.Id] = entity;
                }
            }

            // Update mappings with new entity IDs
            foreach (var mapping in graph.ChunkMappings)
            {
                var newEntityId = entityIdMapping.GetValueOrDefault(mapping.EntityId, mapping.EntityId);
                mergedMappings.Add(new EntityChunkMapping
                {
                    EntityId = newEntityId,
                    ChunkId = mapping.ChunkId,
                    DocumentId = mapping.DocumentId,
                    MentionCount = mapping.MentionCount,
                    Positions = mapping.Positions,
                    RelevanceScore = mapping.RelevanceScore
                });
            }

            // Update edges with new entity IDs
            foreach (var edge in graph.Relations)
            {
                var newSourceId = entityIdMapping.GetValueOrDefault(edge.SourceEntityId, edge.SourceEntityId);
                var newTargetId = entityIdMapping.GetValueOrDefault(edge.TargetEntityId, edge.TargetEntityId);

                // Check for duplicate edges
                var existingEdge = mergedEdges.FirstOrDefault(e =>
                    e.SourceEntityId == newSourceId &&
                    e.TargetEntityId == newTargetId &&
                    e.RelationType == edge.RelationType);

                if (existingEdge != null && options.MergeRelationEvidence)
                {
                    // Merge evidence
                    var mergedEvidence = existingEdge.EvidenceChunkIds.Concat(edge.EvidenceChunkIds).Distinct().ToList();
                    var mergedTexts = existingEdge.EvidenceTexts.Concat(edge.EvidenceTexts).Distinct().ToList();

                    var index = mergedEdges.IndexOf(existingEdge);
                    mergedEdges[index] = new EntityEdge
                    {
                        Id = existingEdge.Id,
                        SourceEntityId = newSourceId,
                        TargetEntityId = newTargetId,
                        RelationType = existingEdge.RelationType,
                        Label = existingEdge.Label,
                        Confidence = Math.Max(existingEdge.Confidence, edge.Confidence),
                        Weight = Math.Max(existingEdge.Weight, edge.Weight),
                        IsDirectional = existingEdge.IsDirectional,
                        EvidenceChunkIds = mergedEvidence,
                        EvidenceTexts = mergedTexts
                    };
                }
                else
                {
                    mergedEdges.Add(new EntityEdge
                    {
                        Id = edge.Id,
                        SourceEntityId = newSourceId,
                        TargetEntityId = newTargetId,
                        RelationType = edge.RelationType,
                        Label = edge.Label,
                        Confidence = edge.Confidence,
                        Weight = edge.Weight,
                        IsDirectional = edge.IsDirectional,
                        EvidenceChunkIds = edge.EvidenceChunkIds.ToList(),
                        EvidenceTexts = edge.EvidenceTexts.ToList()
                    });
                }
            }
        }

        stopwatch.Stop();
        var entities = mergedEntities.Values.ToList();
        var stats = ComputeGraphStats(entities, mergedEdges, stopwatch.Elapsed.TotalMilliseconds);

        return new EntityGraphResult
        {
            Partition = partitions[0],
            Entities = entities,
            Relations = mergedEdges,
            ChunkMappings = mergedMappings,
            SourceChunkIds = allSourceChunkIds.Distinct().ToList(),
            Stats = stats
        };
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<EntityChunkMapping>> GetChunksForEntitiesAsync(
        IEnumerable<string> entityIds,
        EntityGraphResult entityGraph,
        CancellationToken cancellationToken = default)
    {
        var entityIdSet = entityIds.ToHashSet();
        var mappings = entityGraph.ChunkMappings
            .Where(m => entityIdSet.Contains(m.EntityId))
            .ToList();

        return Task.FromResult<IReadOnlyList<EntityChunkMapping>>(mappings);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<BridgeEntity>> FindBridgeEntitiesAsync(
        EntityGraphResult entityGraph,
        BridgeEntityOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new BridgeEntityOptions();

        var bridgeEntities = new List<BridgeEntity>();
        var adjacency = BuildSimpleAdjacencyList(entityGraph);

        // Compute degree centrality
        var degreeCentrality = new Dictionary<string, int>();
        foreach (var entity in entityGraph.Entities)
        {
            var degree = adjacency.GetValueOrDefault(entity.Id, new List<string>()).Count;
            degreeCentrality[entity.Id] = degree;
        }

        // Compute betweenness centrality if enabled
        var betweennessCentrality = new Dictionary<string, double>();
        if (options.ComputeBetweennessCentrality)
        {
            betweennessCentrality = await ComputeBetweennessCentralityAsync(
                entityGraph, adjacency, cancellationToken);
        }

        // Find bridge entities
        foreach (var entity in entityGraph.Entities)
        {
            var connections = adjacency.GetValueOrDefault(entity.Id, new List<string>());

            if (connections.Count < options.MinConnections)
                continue;

            var betweenness = betweennessCentrality.GetValueOrDefault(entity.Id, 0.0);
            var bridgeScore = (connections.Count / (double)entityGraph.Entities.Count) + betweenness;

            bridgeEntities.Add(new BridgeEntity
            {
                Entity = entity,
                BridgeScore = bridgeScore,
                BetweennessCentrality = betweenness,
                ClustersConnected = EstimateClustersConnected(entity.Id, adjacency, entityGraph),
                ConnectedEntityIds = connections
            });
        }

        return bridgeEntities
            .OrderByDescending(b => b.BridgeScore)
            .Take(options.TopN)
            .ToList();
    }

    #region Private Methods

    /// <summary>What the store already holds for a build's chunks, in the shapes the build produces.</summary>
    private sealed record StoredExtractions(
        HashSet<string> CoveredChunkIds,
        List<EntityNode> Nodes,
        List<EntityChunkMapping> Mappings,
        List<EntityEdge> Edges,
        HashSet<string> EdgeIds,
        IReadOnlyDictionary<string, GraphEntity> EntitiesById)
    {
        public static readonly StoredExtractions None = new([], [], [], [], [], new Dictionary<string, GraphEntity>());
    }

    private async Task<StoredExtractions> LoadStoredExtractionsAsync(
        List<DocumentChunk> chunkList,
        EntityGraphBuildOptions options,
        CancellationToken cancellationToken)
    {
        if (_graphStore == null || !options.ReuseStoredExtractions || chunkList.Count == 0)
        {
            return StoredExtractions.None;
        }

        var chunkLookup = chunkList
            .GroupBy(c => c.Id)
            .ToDictionary(g => g.Key, g => g.First());
        var stored = await _graphStore.GetEntitiesByChunkIdsAsync(chunkLookup.Keys, options.Partition, cancellationToken);
        if (stored.Count == 0)
        {
            return StoredExtractions.None;
        }

        var entitiesById = new Dictionary<string, GraphEntity>();
        foreach (var entity in stored)
        {
            entitiesById.TryAdd(entity.Id, entity);
        }

        var covered = entitiesById.Values
            .SelectMany(e => e.ChunkIds)
            .Where(chunkLookup.ContainsKey)
            .ToHashSet();
        var nodes = entitiesById.Values.Select(StoredGraphConversions.ToEntityNode).ToList();
        var mappings = entitiesById.Values
            .SelectMany(e => StoredGraphConversions.ToChunkMappings(e, chunkLookup))
            .ToList();

        var edges = new List<EntityEdge>();
        var edgeIds = new HashSet<string>();
        if (options.ExtractRelations)
        {
            foreach (var entityId in entitiesById.Keys)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var relationships = await _graphStore.GetRelationshipsAsync(entityId, TraversalDirection.Both, cancellationToken);
                foreach (var relationship in relationships)
                {
                    if (!entitiesById.ContainsKey(relationship.SourceEntityId) || !entitiesById.ContainsKey(relationship.TargetEntityId))
                        continue;
                    if (edgeIds.Add(relationship.Id))
                        edges.Add(StoredGraphConversions.ToEntityEdge(relationship));
                }
            }
        }

        return new StoredExtractions(covered, nodes, mappings, edges, edgeIds, entitiesById);
    }

    /// <summary>
    /// Adds to <paramref name="reused"/> the stored entity, in the build's partition, of every freshly built node's
    /// identity that <paramref name="reused"/> does not already hold — whether or not it shares a chunk with this build.
    /// Without it, a document that mentions an entity another document already stored creates a second entity of the
    /// same identity, and the graph grows one duplicate per document. One stored entity per identity is joined; stored
    /// duplicates written before this join existed stay as they are.
    /// </summary>
    private async Task<StoredExtractions> JoinStoredIdentitiesAsync(
        List<EntityNode> builtNodes,
        List<DocumentChunk> chunkList,
        StoredExtractions reused,
        EntityGraphBuildOptions options,
        CancellationToken cancellationToken)
    {
        if (_graphStore == null || !options.PersistToGraphStore || builtNodes.Count == 0)
        {
            return reused;
        }

        var known = reused.Nodes.Select(IdentityOf).ToHashSet();
        var wanted = builtNodes.Select(IdentityOf).Where(identity => !known.Contains(identity)).ToHashSet();
        if (wanted.Count == 0)
        {
            return reused;
        }

        // The folded names, plus each wanted node's surface forms as written and lower-cased: a graph stored before names were
        // brought to form KC holds a decomposed or full-width name lower-cased only, and one stored before 0.97.0 keys a rule-extracted entity under its own casing («Apple Inc»), and the build must join that node rather
        // than add a second one beside it. The join itself compares folded identities (StoredGraphConversions folds the
        // stored name), and the merged node is written back folded, so the old spelling heals on the next build.
        var wantedNames = wanted.Select(identity => identity.NormalizedName).ToHashSet(StringComparer.Ordinal);
        var lookupNames = new HashSet<string>(wantedNames, StringComparer.Ordinal);
        foreach (var node in builtNodes)
        {
            if (!wantedNames.Contains(node.NormalizedName))
                continue;
            foreach (var form in node.SurfaceForms)
            {
                if (string.IsNullOrWhiteSpace(form))
                    continue;
                lookupNames.Add(form.Trim());
                lookupNames.Add(form.Trim().ToLowerInvariant());
            }
        }

        var stored = await _graphStore.GetEntitiesByNormalizedNamesAsync(
            lookupNames.ToList(),
            options.Partition,
            cancellationToken);

        var chunkLookup = chunkList
            .GroupBy(c => c.Id)
            .ToDictionary(g => g.Key, g => g.First());
        var entitiesById = new Dictionary<string, GraphEntity>(reused.EntitiesById);
        var nodes = new List<EntityNode>(reused.Nodes);
        var mappings = new List<EntityChunkMapping>(reused.Mappings);
        foreach (var entity in stored)
        {
            if (entitiesById.ContainsKey(entity.Id))
                continue;
            var node = StoredGraphConversions.ToEntityNode(entity);
            if (!wanted.Remove(IdentityOf(node)))
                continue;
            entitiesById[entity.Id] = entity;
            nodes.Add(node);
            mappings.AddRange(StoredGraphConversions.ToChunkMappings(entity, chunkLookup));
        }

        return nodes.Count == reused.Nodes.Count
            ? reused
            : reused with { Nodes = nodes, Mappings = mappings, EntitiesById = entitiesById };
    }

    /// <summary>
    /// Joins the freshly built graph to the reconstituted one. A new node whose identity (normalized
    /// name, type family, subtype) matches a stored node takes the stored id (its mappings and edges follow); every other node
    /// is kept as built. Returns the ids of the nodes this build created or changed — what has to be
    /// written back.
    /// </summary>
    private static (List<EntityNode> Nodes, List<EntityEdge> Edges, List<EntityChunkMapping> Mappings, HashSet<string> ChangedNodeIds)
        MergeWithStored(
            List<EntityNode> newNodes,
            List<EntityEdge> newEdges,
            List<EntityChunkMapping> newMappings,
            StoredExtractions reused)
    {
        if (reused.Nodes.Count == 0)
        {
            return (newNodes, newEdges, newMappings, newNodes.Select(n => n.Id).ToHashSet());
        }

        var storedByKey = new Dictionary<EntityIdentity, EntityNode>();
        foreach (var storedNode in reused.Nodes)
        {
            storedByKey.TryAdd(IdentityOf(storedNode), storedNode);
        }

        var merged = new Dictionary<string, EntityNode>();
        foreach (var storedNode in reused.Nodes)
        {
            merged[storedNode.Id] = storedNode;
        }

        var idMap = new Dictionary<string, string>();
        var changed = new HashSet<string>();
        foreach (var node in newNodes)
        {
            if (storedByKey.TryGetValue(IdentityOf(node), out var storedNode))
            {
                idMap[node.Id] = storedNode.Id;
                var current = merged[storedNode.Id];
                merged[storedNode.Id] = new EntityNode
                {
                    Id = current.Id,
                    Name = current.Name,
                    NormalizedName = current.NormalizedName,
                    Type = current.Type,
                    SurfaceForms = current.SurfaceForms.Union(node.SurfaceForms).Distinct().ToList(),
                    Confidence = Math.Max(current.Confidence, node.Confidence),
                    ImportanceScore = current.ImportanceScore,
                    MentionCount = current.MentionCount + node.MentionCount,
                    Embedding = current.Embedding,
                    ExternalLinks = current.ExternalLinks.Count > 0 ? current.ExternalLinks : node.ExternalLinks,
                    Properties = current.Properties
                };
                changed.Add(storedNode.Id);
            }
            else
            {
                merged[node.Id] = node;
                changed.Add(node.Id);
            }
        }

        var mappings = new List<EntityChunkMapping>(reused.Mappings);
        foreach (var mapping in newMappings)
        {
            mappings.Add(idMap.TryGetValue(mapping.EntityId, out var mappedId)
                ? new EntityChunkMapping
                {
                    EntityId = mappedId,
                    ChunkId = mapping.ChunkId,
                    DocumentId = mapping.DocumentId,
                    MentionCount = mapping.MentionCount,
                    Positions = mapping.Positions,
                    RelevanceScore = mapping.RelevanceScore
                }
                : mapping);
        }

        var edges = new List<EntityEdge>(reused.Edges);
        foreach (var edge in newEdges)
        {
            var source = idMap.GetValueOrDefault(edge.SourceEntityId, edge.SourceEntityId);
            var target = idMap.GetValueOrDefault(edge.TargetEntityId, edge.TargetEntityId);
            if (source == target)
                continue;
            edges.Add(source == edge.SourceEntityId && target == edge.TargetEntityId
                ? edge
                : new EntityEdge
                {
                    Id = edge.Id,
                    SourceEntityId = source,
                    TargetEntityId = target,
                    RelationType = edge.RelationType,
                    Label = edge.Label,
                    Confidence = edge.Confidence,
                    Weight = edge.Weight,
                    IsDirectional = edge.IsDirectional,
                    EvidenceChunkIds = edge.EvidenceChunkIds,
                    EvidenceTexts = edge.EvidenceTexts,
                    Properties = edge.Properties
                });
        }

        return (merged.Values.ToList(), edges, mappings, changed);
    }

    private async Task<List<(string ChunkId, List<ExtractedEntity> Entities, List<EntityRelation> Relations)>>
        ProcessChunkBatchAsync(
            List<DocumentChunk> chunks,
            EntityGraphBuildOptions options,
            CancellationToken cancellationToken)
    {
        var results = new List<(string ChunkId, List<ExtractedEntity> Entities, List<EntityRelation> Relations)>();

        if (_entityExtractionService == null)
        {
            LogEntityGraph1(_logger);
            foreach (var chunk in chunks)
            {
                results.Add((chunk.Id, new List<ExtractedEntity>(), new List<EntityRelation>()));
            }
            return results;
        }

        var extractionOptions = ResolveExtractionOptions(options);

        var contents = chunks.Select(c => c.Content).ToList();
        var graphs = await _entityExtractionService.ExtractBatchAsync(contents, extractionOptions, cancellationToken);

        // The seam's contract is one graph per input, in input order (IAdvancedEntityExtractionService
        // .ExtractBatchAsync remarks). Provenance is joined by position, so a short result would silently
        // leave the tail chunks without entities — reject it instead.
        if (graphs.Count != chunks.Count)
        {
            throw new InvalidOperationException(
                $"Entity extractor returned {graphs.Count} graph(s) for {chunks.Count} chunk(s); " +
                "ExtractBatchAsync must return exactly one EntityGraph per input, in input order.");
        }

        for (var i = 0; i < chunks.Count; i++)
        {
            results.Add((chunks[i].Id, graphs[i].Entities.ToList(), graphs[i].Relations.ToList()));
        }

        return results;
    }

    /// <summary>
    /// The options a batch is extracted with: the consumer's extractor-side options
    /// (<see cref="EntityGraphBuildOptions.ExtractionOptions"/>) as the base, with the knobs this
    /// pipeline declares itself laid over them — confidence floor, per-chunk cap and relation switch
    /// always, the type filter when set.
    /// </summary>
    internal static EntityExtractionOptions ResolveExtractionOptions(EntityGraphBuildOptions options)
    {
        var resolved = options.ExtractionOptions?.Copy() ?? new EntityExtractionOptions();
        resolved.MinConfidence = options.MinEntityConfidence;
        resolved.MaxEntities = options.MaxEntitiesPerChunk;
        resolved.ExtractRelations = options.ExtractRelations;
        if (options.EntityTypes is { Count: > 0 } types)
        {
            resolved.EntityTypes = types.ToList();
        }
        return resolved;
    }

    /// <summary>
    /// What the extractor said about an entity beyond name/type/confidence, kept on the node so it
    /// reaches <c>GraphEntity.Properties</c> and the store: the extractor's <c>Metadata</c> entries plus
    /// <c>Subtype</c> under <c>"subtype"</c>. When several extracted entities merge into one node the
    /// canonical entity's values win and the others fill in keys it lacks.
    /// </summary>
    private static Dictionary<string, object> ToNodeProperties(IEnumerable<ExtractedEntity> entitiesCanonicalFirst)
    {
        var properties = new Dictionary<string, object>();
        foreach (var entity in entitiesCanonicalFirst)
        {
            if (!string.IsNullOrEmpty(entity.Subtype))
            {
                properties.TryAdd("subtype", entity.Subtype);
            }
            foreach (var (key, value) in entity.Metadata)
            {
                if (value is not null)
                {
                    properties.TryAdd(key, value);
                }
            }
        }
        return properties;
    }

    private static (List<EntityNode> Nodes, List<EntityChunkMapping> Mappings, Dictionary<string, string> LinkedIds) LinkEntitiesAcrossChunks(
        List<ExtractedEntity> entities,
        List<EntityChunkMapping> mappings,
        string partition)
    {
        // Group entities by normalized text for linking
        var entityGroups = entities
            .GroupBy(IdentityOf)
            .ToList();

        var linkedNodes = new List<EntityNode>();
        var updatedMappings = new List<EntityChunkMapping>();
        var oldToNewIdMap = new Dictionary<string, string>();

        foreach (var group in entityGroups)
        {
            var groupList = group.ToList();
            var canonicalEntity = groupList.OrderByDescending(e => e.Confidence).First();
            var newId = NodeIdOf(partition, group.Key);

            // Map all old IDs to new ID
            foreach (var entity in groupList)
            {
                oldToNewIdMap[entity.Id] = newId;
            }

            // Create linked node
            linkedNodes.Add(new EntityNode
            {
                Id = newId,
                Name = canonicalEntity.Text,
                NormalizedName = group.Key.NormalizedName,
                // The family keyed the group; the node carries the type its most confident mention gave.
                Type = canonicalEntity.Type,
                SurfaceForms = groupList.Select(e => e.Text).Distinct().ToList(),
                Confidence = groupList.Average(e => e.Confidence),
                MentionCount = groupList.Sum(e => e.OccurrenceCount),
                ExternalLinks = canonicalEntity.ExternalLink != null
                    ? new Dictionary<string, string> { ["default"] = canonicalEntity.ExternalLink }
                    : new Dictionary<string, string>(),
                Properties = ToNodeProperties(groupList.OrderByDescending(e => e.Confidence))
            });
        }

        // Update mappings with new entity IDs
        foreach (var mapping in mappings)
        {
            if (oldToNewIdMap.TryGetValue(mapping.EntityId, out var newId))
            {
                updatedMappings.Add(new EntityChunkMapping
                {
                    EntityId = newId,
                    ChunkId = mapping.ChunkId,
                    DocumentId = mapping.DocumentId,
                    MentionCount = mapping.MentionCount,
                    Positions = mapping.Positions,
                    RelevanceScore = mapping.RelevanceScore
                });
            }
        }

        return (linkedNodes, updatedMappings, oldToNewIdMap);
    }

    /// <summary>
    /// What makes two entities the same entity. Defined once, on purpose.
    /// </summary>
    /// <remarks>
    /// Entity identity used to be spelled out at each site that needed it, and the spellings had
    /// drifted apart: the in-build linking grouped by the normalized text alone (so one name carried
    /// by two types collapsed into a single node whose type was whichever member scored highest),
    /// the merge against stored extractions keyed on (normalized name, type), and whether the
    /// extractor's own <see cref="ExtractedEntity.NormalizedText"/> was honoured depended on which of
    /// the two node-building paths ran - that is, on an option. The consequence was silent: the same
    /// corpus could produce a different set of nodes on a first index than on a re-index, and nothing
    /// failed. Keeping the definition in one place is also what lets a change to identity be one edit
    /// rather than three that must not be forgotten - which is how <see cref="Subtype"/> joined it.
    /// </remarks>
    /// <param name="NormalizedName">The name as <see cref="NormalizedNameOf"/> spells it.</param>
    /// <param name="Family">
    /// The type family of the extractor's type (<see cref="FamilyOf"/>), not the type itself. A model
    /// types one thing differently when two documents frame it differently - a product in one, a
    /// technology in the other described as an architecture - and keyed on the exact type the same
    /// thing became two nodes of one partition. Measured on the model a consumer runs, two homonyms
    /// (a company and a river, a person and a car brand) came out under types of different families,
    /// so the family keeps true homonyms apart where the name alone would merge them. A node still
    /// carries one <see cref="EntityNode.Type"/>.
    /// </param>
    /// <param name="Subtype">
    /// The extractor's declared subtype, or null when it declared none. A consumer that extracts with
    /// a domain vocabulary (two <see cref="NamedEntityType.Custom"/> subtypes sharing a name, say)
    /// needs the vocabulary to survive to the store as separate nodes; keyed on name and type alone,
    /// the second subtype merged into the first and its label was dropped. The value is the declared
    /// key as written - trimmed, compared ordinally, never lower-cased - because it is a vocabulary
    /// term the consumer chose, not free text this class knows how to normalize.
    /// </param>
    private readonly record struct EntityIdentity(string NormalizedName, NamedEntityType Family, string? Subtype)
    {
        /// <summary>
        /// Whether a node of this identity answers a query entity of <paramref name="query"/>'s. A
        /// query entity is extracted from a few words without the vocabulary the index was built with,
        /// so a query that declares no subtype matches every subtype of that name and type family; a
        /// query that does declare one matches only its own.
        /// </summary>
        public bool Answers(EntityIdentity query) =>
            NormalizedName == query.NormalizedName
            && Family == query.Family
            && (query.Subtype is null || Subtype == query.Subtype);
    }

    /// <summary>
    /// The type family a type keys under: <see cref="NamedEntityType.Product"/>,
    /// <see cref="NamedEntityType.Technology"/>, <see cref="NamedEntityType.Software"/> and
    /// <see cref="NamedEntityType.TechnicalConcept"/> are one (keyed as <c>Product</c>);
    /// <see cref="NamedEntityType.Location"/>, <see cref="NamedEntityType.GeopoliticalEntity"/> and
    /// <see cref="NamedEntityType.Facility"/> are one (keyed as <c>Location</c>); every other type is its own.
    /// </summary>
    private static NamedEntityType FamilyOf(NamedEntityType type) => type switch
    {
        NamedEntityType.Product or NamedEntityType.Technology or NamedEntityType.Software
            or NamedEntityType.TechnicalConcept => NamedEntityType.Product,
        NamedEntityType.Location or NamedEntityType.GeopoliticalEntity or NamedEntityType.Facility => NamedEntityType.Location,
        _ => type,
    };

    private static EntityIdentity IdentityOf(ExtractedEntity entity) =>
        new(NormalizedNameOf(entity), FamilyOf(entity.Type), SubtypeOf(entity.Subtype));

    /// <remarks>
    /// Reads the subtype the build stored under <c>"subtype"</c> (<see cref="ToNodeProperties"/>). A
    /// node reconstituted from a store passes through <see cref="StoredGraphConversions.ToEntityNode"/>,
    /// which unwraps the JSON element every store hands back - so the value here is the string the
    /// build wrote, and a stored node keys the same as the build that wrote it.
    /// </remarks>
    private static EntityIdentity IdentityOf(EntityNode node) =>
        new(node.NormalizedName, FamilyOf(node.Type),
            SubtypeOf(node.Properties.TryGetValue("subtype", out var subtype) ? subtype as string : null));

    private static string? SubtypeOf(string? declared) =>
        string.IsNullOrWhiteSpace(declared) ? null : declared.Trim();

    /// <summary>
    /// The id a new node of <paramref name="identity"/> gets in <paramref name="partition"/>: the same for every build.
    /// Two builds of one partition that run at the same time each look the identity up before either writes; with a
    /// fresh id per build both missed the other and stored two nodes of one entity. With this id both write the same
    /// node. A node already stored keeps the id it has — the join adopts the stored id, so graphs written with random
    /// ids are unchanged. The family and subtype are hashed by name (not the enum's number), so reordering
    /// <see cref="NamedEntityType"/> does not move ids.
    /// </summary>
    private static string NodeIdOf(string partition, EntityIdentity identity)
    {
        var key = string.Join('\u001f', partition, identity.NormalizedName, identity.Family.ToString(), identity.Subtype ?? string.Empty);
        return new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 16)).ToString();
    }

    /// <summary>
    /// The normalized name a node carries, whichever path builds it. The extractor's own
    /// <see cref="ExtractedEntity.NormalizedText"/> wins when it supplies one: it knows more about its
    /// own output than this class's heuristics do.
    /// </summary>
    /// <remarks>
    /// "Supplies one" has to mean non-empty, not non-null. <see cref="ExtractedEntity.NormalizedText"/>
    /// is a non-nullable string that defaults to <see cref="string.Empty"/>, so the `??` this code used
    /// to be written with could never take its right-hand side - every node built through the
    /// non-linking path was named the empty string, and since the merge against stored extractions keys
    /// on that name, all entities of one type collapsed onto a single stored node. Nothing failed: the
    /// suite only exercised the linking path, which computed the name a different way.
    /// </remarks>
    /// <remarks>
    /// Always folded (<see cref="MatchingText.FoldName"/>), whatever the extractor supplies: the rule-based extractor and custom patterns hand back
    /// <see cref="ExtractedEntity.NormalizedText"/> in the text's own casing, while every reader of the stored name (the
    /// stores' name lookups, query-entity matching, <see cref="IGraphChunkRetriever"/>) compares lower-case. Before 0.97.0
    /// such an entity was stored as «Apple Inc» and no lookup of «apple inc» found it. Form KC on top of case: a name in
    /// decomposed Hangul (macOS file names, some PDFs) or full-width letters is the entity the usual spelling names.
    /// </remarks>
    private static string NormalizedNameOf(ExtractedEntity entity) =>
        !string.IsNullOrWhiteSpace(entity.NormalizedText)
            ? MatchingText.FoldName(entity.NormalizedText)
            : NormalizeEntityText(entity.Text, entity.Type);

    private static string NormalizeEntityText(string text, NamedEntityType type)
    {
        var normalized = MatchingText.FoldName(text);

        // Remove common prefixes/suffixes based on type
        if (type == NamedEntityType.Person)
        {
            normalized = normalized
                .Replace("mr. ", "")
                .Replace("mrs. ", "")
                .Replace("ms. ", "")
                .Replace("dr. ", "");
        }

        return normalized;
    }

    private static EntityNode ConvertToEntityNode(ExtractedEntity entity)
    {
        return new EntityNode
        {
            Id = entity.Id,
            Name = entity.Text,
            NormalizedName = NormalizedNameOf(entity),
            Type = entity.Type,
            SurfaceForms = new List<string> { entity.Text },
            Confidence = entity.Confidence,
            MentionCount = entity.OccurrenceCount,
            ExternalLinks = entity.ExternalLink != null
                ? new Dictionary<string, string> { ["default"] = entity.ExternalLink }
                : new Dictionary<string, string>(),
            Properties = ToNodeProperties([entity])
        };
    }

    private static EntityEdge ConvertToEntityEdge(EntityRelation relation)
    {
        return new EntityEdge
        {
            Id = relation.Id,
            SourceEntityId = relation.SourceEntityId,
            TargetEntityId = relation.TargetEntityId,
            RelationType = relation.Type,
            Label = relation.Label,
            Confidence = relation.Confidence,
            Weight = relation.Confidence,
            IsDirectional = relation.IsDirectional,
            EvidenceChunkIds = relation.SourceId != null
                ? new List<string> { relation.SourceId }
                : Array.Empty<string>(),
            EvidenceTexts = relation.Evidence != null
                ? new List<string> { relation.Evidence }
                : Array.Empty<string>()
        };
    }

    private async Task ComputeEntityEmbeddingsAsync(
        List<EntityNode> entities,
        CancellationToken cancellationToken)
    {
        if (_embeddingService == null) return;

        // Only nodes without an embedding: a node reconstituted from the store already carries one.
        var targets = entities
            .Select((entity, index) => (Entity: entity, Index: index))
            .Where(t => t.Entity.Embedding == null)
            .ToList();
        if (targets.Count == 0) return;

        var texts = targets.Select(t => t.Entity.Name).ToList();
        var embeddings = (await _embeddingService.GenerateEmbeddingsBatchAsync(texts, cancellationToken)).ToList();

        for (var k = 0; k < targets.Count && k < embeddings.Count; k++)
        {
            var (entity, index) = targets[k];
            entities[index] = new EntityNode
            {
                Id = entity.Id,
                Name = entity.Name,
                NormalizedName = entity.NormalizedName,
                Type = entity.Type,
                SurfaceForms = entity.SurfaceForms,
                Confidence = entity.Confidence,
                ImportanceScore = entity.ImportanceScore,
                MentionCount = entity.MentionCount,
                Embedding = embeddings[k],
                ExternalLinks = entity.ExternalLinks,
                Properties = entity.Properties
            };
        }
    }

    private static EntityGraphStats ComputeGraphStats(
        List<EntityNode> entities,
        List<EntityEdge> edges,
        double processingTimeMs,
        int chunksExtracted = 0,
        int chunksReused = 0)
    {
        var n = entities.Count;
        var e = edges.Count;
        var maxEdges = n > 1 ? n * (n - 1) : 1;

        var entitiesByType = entities
            .GroupBy(entity => entity.Type)
            .ToDictionary(g => g.Key, g => g.Count());

        var relationsByType = edges
            .GroupBy(edge => edge.RelationType)
            .ToDictionary(g => g.Key, g => g.Count());

        // Count connected components using union-find
        var components = CountConnectedComponents(entities, edges);

        return new EntityGraphStats
        {
            TotalEntities = n,
            TotalRelations = e,
            EntitiesByType = entitiesByType,
            RelationsByType = relationsByType,
            ConnectedComponents = components,
            Density = e / (double)maxEdges,
            AverageDegree = n > 0 ? 2.0 * e / n : 0,
            ProcessingTimeMs = processingTimeMs,
            ChunksExtracted = chunksExtracted,
            ChunksReused = chunksReused
        };
    }

    private static int CountConnectedComponents(List<EntityNode> entities, List<EntityEdge> edges)
    {
        if (entities.Count == 0) return 0;

        var parent = entities.ToDictionary(e => e.Id, e => e.Id);

        string Find(string x)
        {
            if (parent[x] != x)
                parent[x] = Find(parent[x]);
            return parent[x];
        }

        void Union(string x, string y)
        {
            var px = Find(x);
            var py = Find(y);
            if (px != py)
                parent[px] = py;
        }

        foreach (var edge in edges)
        {
            if (parent.ContainsKey(edge.SourceEntityId) && parent.ContainsKey(edge.TargetEntityId))
            {
                Union(edge.SourceEntityId, edge.TargetEntityId);
            }
        }

        return entities.Select(e => Find(e.Id)).Distinct().Count();
    }

    private async Task<List<EntityNode>> ExtractQueryEntitiesAsync(
        string query,
        EntityGraphResult entityGraph,
        CancellationToken cancellationToken)
    {
        var matchedEntities = new List<EntityNode>();

        // First, try to extract entities from query if extraction service is available
        if (_entityExtractionService != null)
        {
            var extracted = await _entityExtractionService.ExtractEntitiesAsync(
                query,
                new EntityExtractionOptions { MaxEntities = 10, UseLlm = false },
                cancellationToken);

            foreach (var entity in extracted)
            {
                // Matched through the same identity the index was built with: a query entity that
                // resolves to a different key than the stored one would search for something the
                // writer never wrote. A query entity carries no subtype unless the extractor declared
                // one, and then it answers every subtype of that name and type family - the index may hold
                // several, and picking the first would drop the rest. Surface forms stay a secondary,
                // name-only fallback - they are aliases of a node whose type is already known.
                var identity = IdentityOf(entity);
                var matches = entityGraph.Entities.Where(e =>
                    IdentityOf(e).Answers(identity) ||
                    (FamilyOf(e.Type) == identity.Family &&
                     e.SurfaceForms.Any(sf => NormalizeEntityText(sf, e.Type) == identity.NormalizedName)));

                foreach (var match in matches)
                {
                    if (!matchedEntities.Contains(match))
                    {
                        matchedEntities.Add(match);
                    }
                }
            }
        }

        // Fallback: simple text matching
        if (matchedEntities.Count == 0)
        {
            var foldedQuery = MatchingText.Fold(query);
            foreach (var entity in entityGraph.Entities)
            {
                if (foldedQuery.Contains(entity.NormalizedName, StringComparison.Ordinal) ||
                    entity.SurfaceForms.Any(sf => foldedQuery.Contains(MatchingText.Fold(sf), StringComparison.Ordinal)))
                {
                    matchedEntities.Add(entity);
                }
            }
        }

        return matchedEntities;
    }

    private static async Task<(IReadOnlyDictionary<string, double> Scores, int Iterations)>
        ComputePersonalizedPageRankInternalAsync(
            EntityGraphResult entityGraph,
            IEnumerable<string>? seedEntities,
            PersonalizedPageRankOptions options,
            CancellationToken cancellationToken)
    {
        var entities = entityGraph.Entities;
        var edges = entityGraph.Relations;
        var n = entities.Count;

        if (n == 0)
            return (new Dictionary<string, double>(), 0);

        // Initialize scores
        var scores = entities.ToDictionary(e => e.Id, _ => 1.0 / n);

        // Build adjacency with weights
        var inLinks = new Dictionary<string, List<(string SourceId, double Weight)>>();
        var outDegree = new Dictionary<string, double>();

        foreach (var entity in entities)
        {
            inLinks[entity.Id] = new List<(string, double)>();
            outDegree[entity.Id] = 0;
        }

        foreach (var edge in edges)
        {
            var weight = options.UseEdgeWeights ? edge.Weight : 1.0;

            if (inLinks.TryGetValue(edge.TargetEntityId, out var targetInLinks))
            {
                targetInLinks.Add((edge.SourceEntityId, weight));
            }

            if (outDegree.TryGetValue(edge.SourceEntityId, out var sourceOutDegree))
            {
                outDegree[edge.SourceEntityId] = sourceOutDegree + weight;
            }

            // Handle bidirectional edges
            if (!edge.IsDirectional)
            {
                if (inLinks.TryGetValue(edge.SourceEntityId, out var sourceInLinks))
                {
                    sourceInLinks.Add((edge.TargetEntityId, weight));
                }
                if (outDegree.TryGetValue(edge.TargetEntityId, out var targetOutDegree))
                {
                    outDegree[edge.TargetEntityId] = targetOutDegree + weight;
                }
            }
        }

        // Personalization vector
        var seedSet = seedEntities?.ToHashSet() ?? new HashSet<string>();
        var personalization = entities.ToDictionary(
            e => e.Id,
            e => seedSet.Contains(e.Id) ? options.PersonalizationWeight : (1.0 - options.PersonalizationWeight) / n);

        // Normalize personalization
        var pSum = personalization.Values.Sum();
        if (pSum > 0)
        {
            personalization = personalization.ToDictionary(kvp => kvp.Key, kvp => kvp.Value / pSum);
        }

        // Power iteration
        var dampingFactor = options.DampingFactor;
        var iterations = 0;

        for (iterations = 0; iterations < options.MaxIterations; iterations++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var newScores = new Dictionary<string, double>();
            var diff = 0.0;

            foreach (var entity in entities)
            {
                var sum = 0.0;
                foreach (var (sourceId, weight) in inLinks[entity.Id])
                {
                    var sourceOut = outDegree.GetValueOrDefault(sourceId, 1.0);
                    if (sourceOut > 0)
                    {
                        sum += scores[sourceId] * weight / sourceOut;
                    }
                }

                var teleport = personalization.GetValueOrDefault(entity.Id, 1.0 / n);
                newScores[entity.Id] = (1 - dampingFactor) * teleport + dampingFactor * sum;
                diff += Math.Abs(newScores[entity.Id] - scores[entity.Id]);
            }

            scores = newScores;

            if (diff < options.ConvergenceThreshold)
            {
                iterations++;
                break;
            }
        }

        return (scores, iterations);
    }

    private static Dictionary<string, double> ComputeSimpleEntityScores(
        List<EntityNode> queryEntities,
        EntityGraphResult entityGraph)
    {
        var scores = new Dictionary<string, double>();
        var queryEntityIds = queryEntities.Select(e => e.Id).ToHashSet();

        foreach (var entity in entityGraph.Entities)
        {
            scores[entity.Id] = queryEntityIds.Contains(entity.Id) ? 1.0 : 0.1;
        }

        return scores;
    }

    private static Dictionary<string, List<(string NeighborId, EntityEdge Edge)>> BuildAdjacencyList(
        EntityGraphResult entityGraph,
        EntityTraversalOptions options)
    {
        var adjacency = new Dictionary<string, List<(string, EntityEdge)>>();

        foreach (var entity in entityGraph.Entities)
        {
            adjacency[entity.Id] = new List<(string, EntityEdge)>();
        }

        foreach (var edge in entityGraph.Relations)
        {
            // Filter by relation type
            if (options.RelationTypes != null && !options.RelationTypes.Contains(edge.RelationType))
                continue;

            // Filter by strength
            if (edge.Weight < options.MinRelationStrength)
                continue;

            if (adjacency.TryGetValue(edge.SourceEntityId, out var sourceAdj))
            {
                sourceAdj.Add((edge.TargetEntityId, edge));
            }

            if (options.BidirectionalTraversal && adjacency.TryGetValue(edge.TargetEntityId, out var targetAdj))
            {
                targetAdj.Add((edge.SourceEntityId, edge));
            }
        }

        return adjacency;
    }

    private static Dictionary<string, List<string>> BuildSimpleAdjacencyList(EntityGraphResult entityGraph)
    {
        var adjacency = new Dictionary<string, List<string>>();

        foreach (var entity in entityGraph.Entities)
        {
            adjacency[entity.Id] = new List<string>();
        }

        foreach (var edge in entityGraph.Relations)
        {
            if (adjacency.TryGetValue(edge.SourceEntityId, out var sourceAdj))
            {
                sourceAdj.Add(edge.TargetEntityId);
            }
            if (!edge.IsDirectional && adjacency.TryGetValue(edge.TargetEntityId, out var targetAdj))
            {
                targetAdj.Add(edge.SourceEntityId);
            }
        }

        return adjacency;
    }

    private static List<EntitySearchHit> GetChunksForEntityIds(
        List<string> entityIds,
        EntityGraphResult entityGraph)
    {
        var entityIdSet = entityIds.ToHashSet();
        var chunkScores = new Dictionary<string, (double Score, List<EntityNode> Entities)>();

        foreach (var mapping in entityGraph.ChunkMappings)
        {
            if (!entityIdSet.Contains(mapping.EntityId))
                continue;

            var entity = entityGraph.Entities.FirstOrDefault(e => e.Id == mapping.EntityId);
            if (entity == null) continue;

            if (!chunkScores.TryGetValue(mapping.ChunkId, out var data))
            {
                data = (0, new List<EntityNode>());
            }

            data.Score += mapping.RelevanceScore;
            data.Entities.Add(entity);
            chunkScores[mapping.ChunkId] = data;
        }

        return chunkScores
            .OrderByDescending(kvp => kvp.Value.Score)
            .Take(10)
            .Select(kvp => new EntitySearchHit
            {
                ChunkId = kvp.Key,
                Score = kvp.Value.Score,
                Entities = kvp.Value.Entities
            })
            .ToList();
    }

    private static List<EntityNode> FindRelatedEntities(
        List<EntityNode> queryEntities,
        EntityGraphResult entityGraph,
        int maxRelated)
    {
        var queryIds = queryEntities.Select(e => e.Id).ToHashSet();
        var relatedIds = new HashSet<string>();

        foreach (var edge in entityGraph.Relations)
        {
            if (queryIds.Contains(edge.SourceEntityId) && !queryIds.Contains(edge.TargetEntityId))
            {
                relatedIds.Add(edge.TargetEntityId);
            }
            if (queryIds.Contains(edge.TargetEntityId) && !queryIds.Contains(edge.SourceEntityId))
            {
                relatedIds.Add(edge.SourceEntityId);
            }
        }

        return entityGraph.Entities
            .Where(e => relatedIds.Contains(e.Id))
            .OrderByDescending(e => e.MentionCount)
            .Take(maxRelated)
            .ToList();
    }

    private static string GenerateExplanation(List<EntityNode> chunkEntities, List<EntityNode> queryEntities)
    {
        var matchedNames = chunkEntities
            .Where(ce => queryEntities.Any(qe => qe.Id == ce.Id))
            .Select(e => e.Name)
            .ToList();

        if (matchedNames.Count != 0)
        {
            return $"Contains query entities: {string.Join(", ", matchedNames)}";
        }

        var relatedNames = chunkEntities.Take(3).Select(e => e.Name);
        return $"Contains related entities: {string.Join(", ", relatedNames)}";
    }

    private static EntityNode? FindMatchingEntity(
        EntityNode entity,
        IEnumerable<EntityNode> existingEntities,
        EntityGraphMergeOptions options)
    {
        foreach (var existing in existingEntities)
        {
            if (existing.Type != entity.Type)
                continue;

            // Exact match
            if (existing.NormalizedName == entity.NormalizedName)
                return existing;

            // Surface form match
            if (existing.SurfaceForms.Any(sf =>
                NormalizeEntityText(sf, existing.Type) == entity.NormalizedName))
                return existing;

            if (entity.SurfaceForms.Any(sf =>
                NormalizeEntityText(sf, entity.Type) == existing.NormalizedName))
                return existing;

            // Fuzzy match
            if (options.UseFuzzyMatching)
            {
                var similarity = ComputeStringSimilarity(existing.NormalizedName, entity.NormalizedName);
                if (similarity >= options.EntitySimilarityThreshold)
                    return existing;
            }

            // Embedding match
            if (options.UseEmbeddingsForMatching
                && existing.Embedding is { Length: > 0 } existingEmbedding
                && entity.Embedding is { Length: > 0 } entityEmbedding
                && existingEmbedding.Length == entityEmbedding.Length
                && VectorMathUtilities.CosineSimilarity(existingEmbedding, entityEmbedding) >= options.EntitySimilarityThreshold)
                return existing;
        }

        return null;
    }

    private static EntityNode MergeEntityNodes(EntityNode existing, EntityNode newEntity)
    {
        var mergedSurfaceForms = existing.SurfaceForms
            .Concat(newEntity.SurfaceForms)
            .Distinct()
            .ToList();

        var mergedProperties = new Dictionary<string, object>(existing.Properties);
        foreach (var prop in newEntity.Properties)
        {
            mergedProperties[prop.Key] = prop.Value;
        }

        var mergedLinks = new Dictionary<string, string>(existing.ExternalLinks);
        foreach (var link in newEntity.ExternalLinks)
        {
            mergedLinks[link.Key] = link.Value;
        }

        return new EntityNode
        {
            Id = existing.Id,
            Name = existing.Name,
            NormalizedName = existing.NormalizedName,
            Type = existing.Type,
            SurfaceForms = mergedSurfaceForms,
            Confidence = Math.Max(existing.Confidence, newEntity.Confidence),
            MentionCount = existing.MentionCount + newEntity.MentionCount,
            Embedding = existing.Embedding ?? newEntity.Embedding,
            ExternalLinks = mergedLinks,
            Properties = mergedProperties
        };
    }

    private static double ComputeStringSimilarity(string a, string b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b))
            return 0;

        var longer = a.Length >= b.Length ? a : b;
        var shorter = a.Length < b.Length ? a : b;

        if (longer.Length == 0)
            return 1.0;

        var editDistance = ComputeLevenshteinDistance(longer, shorter);
        return (longer.Length - editDistance) / (double)longer.Length;
    }

    private static int ComputeLevenshteinDistance(string s, string t)
    {
        var n = s.Length;
        var m = t.Length;
        var d = new int[n + 1, m + 1];

        for (var i = 0; i <= n; i++)
            d[i, 0] = i;
        for (var j = 0; j <= m; j++)
            d[0, j] = j;

        for (var j = 1; j <= m; j++)
        {
            for (var i = 1; i <= n; i++)
            {
                var cost = s[i - 1] == t[j - 1] ? 0 : 1;
                d[i, j] = Math.Min(Math.Min(
                    d[i - 1, j] + 1,
                    d[i, j - 1] + 1),
                    d[i - 1, j - 1] + cost);
            }
        }

        return d[n, m];
    }

    private static async Task<Dictionary<string, double>> ComputeBetweennessCentralityAsync(
        EntityGraphResult entityGraph,
        Dictionary<string, List<string>> adjacency,
        CancellationToken cancellationToken)
    {
        var betweenness = entityGraph.Entities.ToDictionary(e => e.Id, _ => 0.0);
        var n = entityGraph.Entities.Count;

        foreach (var source in entityGraph.Entities)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // BFS from source
            var dist = new Dictionary<string, int> { [source.Id] = 0 };
            var pred = new Dictionary<string, List<string>>();
            var sigma = new Dictionary<string, int> { [source.Id] = 1 };
            var queue = new Queue<string>();
            var stack = new Stack<string>();

            queue.Enqueue(source.Id);

            while (queue.Count > 0)
            {
                var v = queue.Dequeue();
                stack.Push(v);

                foreach (var w in adjacency.GetValueOrDefault(v, new List<string>()))
                {
                    if (!dist.TryGetValue(w, out _))
                    {
                        dist[w] = dist[v] + 1;
                        queue.Enqueue(w);
                    }

                    if (dist[w] == dist[v] + 1)
                    {
                        if (!sigma.ContainsKey(w)) sigma[w] = 0;
                        sigma[w] += sigma[v];

                        if (!pred.ContainsKey(w)) pred[w] = new List<string>();
                        pred[w].Add(v);
                    }
                }
            }

            // Accumulation
            var delta = entityGraph.Entities.ToDictionary(e => e.Id, _ => 0.0);

            while (stack.Count > 0)
            {
                var w = stack.Pop();
                foreach (var v in pred.GetValueOrDefault(w, new List<string>()))
                {
                    delta[v] += (sigma[v] / (double)sigma.GetValueOrDefault(w, 1)) * (1 + delta[w]);
                }

                if (w != source.Id)
                {
                    betweenness[w] += delta[w];
                }
            }
        }

        // Normalize
        if (n > 2)
        {
            var norm = 2.0 / ((n - 1) * (n - 2));
            betweenness = betweenness.ToDictionary(kvp => kvp.Key, kvp => kvp.Value * norm);
        }

        return betweenness;
    }

    private static int EstimateClustersConnected(
        string entityId,
        Dictionary<string, List<string>> adjacency,
        EntityGraphResult entityGraph)
    {
        var neighbors = adjacency.GetValueOrDefault(entityId, new List<string>());
        if (neighbors.Count <= 1) return 1;

        // Check how many neighbor groups are not connected to each other
        var visited = new HashSet<string>();
        var clusters = 0;

        foreach (var neighbor in neighbors)
        {
            if (visited.Contains(neighbor)) continue;

            // BFS to find cluster
            var queue = new Queue<string>();
            queue.Enqueue(neighbor);
            visited.Add(neighbor);

            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                foreach (var next in adjacency.GetValueOrDefault(current, new List<string>()))
                {
                    if (next == entityId) continue; // Skip the bridge entity
                    if (neighbors.Contains(next) && !visited.Contains(next))
                    {
                        visited.Add(next);
                        queue.Enqueue(next);
                    }
                }
            }

            clusters++;
        }

        return clusters;
    }

    #endregion

    #region LoggerMessage Definitions

    [LoggerMessage(Level = LogLevel.Information, Message = "Building entity graph from {ChunkCount} chunks")]
    private static partial void LogEntityGraph8(ILogger logger, int chunkCount);
    [LoggerMessage(Level = LogLevel.Information, Message = "Reusing stored extractions for {ReusedCount} of {ChunkCount} chunks; extracting {ExtractedCount}")]
    private static partial void LogEntityGraphReuse(ILogger logger, int reusedCount, int chunkCount, int extractedCount);
    [LoggerMessage(Level = LogLevel.Information, Message = "Built entity graph with {EntityCount} entities and {RelationCount} relations in {ElapsedMs:F2}ms")]
    private static partial void LogEntityGraph7(ILogger logger, int entityCount, int relationCount, double elapsedMs);
    [LoggerMessage(Level = LogLevel.Warning, Message = "No graph store configured, skipping persistence")]
    private static partial void LogEntityGraph6(ILogger logger);
    [LoggerMessage(Level = LogLevel.Information, Message = "Persisting entity graph to graph store: {EntityCount} entities, {RelationCount} relations")]
    private static partial void LogEntityGraph5(ILogger logger, int entityCount, int relationCount);
    [LoggerMessage(Level = LogLevel.Information, Message = "Entity graph persisted to graph store successfully")]
    private static partial void LogEntityGraph4(ILogger logger);
    [LoggerMessage(Level = LogLevel.Debug, Message = "Searching by entities for query: {Query}")]
    private static partial void LogEntityGraph3(ILogger logger, string query);
    [LoggerMessage(Level = LogLevel.Debug, Message = "No entities found in query, returning empty results")]
    private static partial void LogEntityGraph2(ILogger logger);
    [LoggerMessage(Level = LogLevel.Warning, Message = "Entity extraction service not available, returning empty results")]
    private static partial void LogEntityGraph1(ILogger logger);

    #endregion
}
