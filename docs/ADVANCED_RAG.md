# Advanced RAG Services Guide

FluxIndex provides advanced RAG (Retrieval-Augmented Generation) capabilities for enhanced search quality, intelligent result fusion, entity extraction, and community-based document organization.

## Overview

Advanced RAG features include:

| Feature | Description | Performance Gain |
|---------|-------------|------------------|
| **Dynamic Alpha Tuning (DAT)** | Query-adaptive fusion weights | ~6.6% improvement |
| **Listwise Reranking** | LLM-based global result ordering | ~8-12% improvement |
| **Entity Extraction** | Named entity recognition & linking | Semantic enrichment |
| **Community Detection** | Leiden-based document clustering | Hierarchical navigation |

---

## Quick Start

### Basic Setup

```csharp
using FluxIndex.Core.Application.Interfaces;
using FluxIndex.Core.Application.Services;
using FluxIndex.Core.Application.Services.Reranking;  // ListwiseReranker
using FluxIndex.Core.Application.Services;                        // QueryComplexityAnalyzer, DynamicFusionService
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();

// Register core services
services.AddSingleton<IQueryComplexityAnalyzer, QueryComplexityAnalyzer>();
services.AddSingleton<IDynamicFusionService, DynamicFusionService>();
services.AddSingleton<IListwiseReranker, ListwiseReranker>();
services.AddSingleton<IAdvancedEntityExtractionService, EntityExtractionService>();
services.AddSingleton<ILeidenCommunityService, LeidenCommunityService>();
```

### With the registration extensions

```csharp
// Everything above in one call: GraphRAG core (entity extraction, Leiden communities),
// listwise reranking, iterative retrieval, and the entity graph service
services.AddAdvancedRAG();

// ...or piece by piece
services.AddDynamicAlphaTuning();                      // IQueryComplexityAnalyzer + IDynamicFusionService
services.AddListwiseReranking(o => o.TopN = 20);       // IListwiseReranker (+ its options)
services.AddGraphRAGCore();                            // extraction + Leiden community detection
```

---

## Dynamic Alpha Tuning (DAT)

DAT automatically adjusts the balance between keyword (BM25) and vector search based on query characteristics.

### How It Works

```
Simple Query: "machine learning"
→ Keyword-biased: base weights 65% keyword, 35% vector

Complex Query: "How does transformer attention mechanism work in NLP?"
→ Semantic-biased: base weights 30% keyword, 70% vector (natural-language question)
```

### Usage

```csharp
// Get dynamic weights for a query
var fusionService = serviceProvider.GetRequiredService<IDynamicFusionService>();

var config = await fusionService.CalculateDynamicWeightsAsync(
    query: "What are the benefits of microservices architecture?",
    cancellationToken: ct);

Console.WriteLine($"Keyword Weight: {config.SparseWeight:P1}");
Console.WriteLine($"Vector Weight: {config.VectorWeight:P1}");
Console.WriteLine($"Fusion Method: {config.RecommendedFusion}");
Console.WriteLine($"Reason: {config.Reasoning}");
```

### Configuration Options

DAT has no options of its own. `IQueryComplexityAnalyzer` classifies the query, and the service starts
from the base weights of that query type, shifts them for the technical domains the analyzer detects
(programming, database and DevOps toward keyword; AI/ML and Korean toward vector) and for the query's complexity,
then normalizes the pair to sum to 1:

| Query type | Vector | Keyword |
|------------|--------|---------|
| `SimpleKeyword` | 0.35 | 0.65 |
| `NaturalQuestion` | 0.70 | 0.30 |
| `ComplexSearch` | 0.45 | 0.55 |
| `ReasoningQuery` | 0.80 | 0.20 |
| `ComparisonQuery` | 0.55 | 0.45 |
| `TemporalQuery` | 0.60 | 0.40 |
| `MultiHopQuery` | 0.75 | 0.25 |

To fix the weights instead, set `VectorWeight`/`SparseWeight` on the hybrid search options — values you set
are used as given (see [REFERENCE.md](./REFERENCE.md#configuration)).

### Query Analysis Factors

| Factor | Effect on Alpha |
|--------|-----------------|
| Short query (1-3 words) | ↑ Keyword weight |
| Long query (10+ words) | ↑ Vector weight |
| Technical terms present (a term from a known technical domain; a long word alone is not one) | ↑ Keyword weight |
| Question format | ↑ Vector weight |
| Named entities detected | ↑ Keyword weight |

---

## Listwise Reranking

Unlike pointwise rerankers that score documents individually, listwise reranking considers the global context of all results simultaneously.

### Available Methods

| Method | Description | Best For |
|--------|-------------|----------|
| `AttentionBased` | Cross-attention between query and results | General purpose |
| `SlidingWindow` | Processes results in overlapping windows | Large result sets |
| `Tournament` | Pairwise comparison tournament | Precision-critical |
| `DirectLlm` | Direct LLM ranking prompt | Highest quality |
| `Hybrid` | Combines multiple methods | Best accuracy |

### Usage

```csharp
var reranker = serviceProvider.GetRequiredService<IListwiseReranker>();

var options = new ListwiseRerankOptions
{
    Method = ListwiseMethod.AttentionBased,
    TopN = 10,
    WindowSize = 5           // for SlidingWindow
};

IReadOnlyList<ListwiseRerankResult> reranked = await reranker.RerankAsync(
    query: "machine learning frameworks",
    candidates: searchResults,   // IEnumerable<RetrievalCandidate>
    options: options,
    cancellationToken: ct);

foreach (var result in reranked)
{
    Console.WriteLine($"[{result.ListwiseScore:F3}] {result.Content}");
    Console.WriteLine($"  Initial Rank: {result.InitialRank}  New Rank: {result.NewRank}  ({result.RankChange:+#;-#;0})");
    Console.WriteLine($"  Confidence: {result.Confidence:P1}");
}
```

### Performance Considerations

```csharp
// For high-throughput scenarios
var throughputOptions = new ListwiseRerankOptions
{
    Method = ListwiseMethod.SlidingWindow,
    WindowSize = 10,
    WindowStep = 5,
    TopN = 20
};

// For maximum quality
var qualityOptions = new ListwiseRerankOptions
{
    Method = ListwiseMethod.Hybrid,
    TopN = 10
};
```

---

## Entity Extraction

Extract named entities (persons, organizations, locations, technologies, etc.) from documents with optional LLM enhancement.

### Supported Entity Types

| Type | Example |
|------|---------|
| `Person` | "John Smith", "Dr. Jane Doe" |
| `Organization` | "Microsoft", "OpenAI Inc." |
| `Location` | "San Francisco", "United States" |
| `Technology` | "Python", "Kubernetes", "PostgreSQL" |
| `DateTime` | "January 2025", "2024-12-01" |
| `Money` | "$1,000", "50 euros" |
| `Email` | "user@example.com" |
| `Url` | "https://example.com" |
| `PhoneNumber` | "+1-555-123-4567" |
| `Percentage` | "25%", "50 percent" |

### Basic Usage

```csharp
var extractor = serviceProvider.GetRequiredService<IAdvancedEntityExtractionService>();

var entities = await extractor.ExtractEntitiesAsync(
    content: "Microsoft CEO Satya Nadella announced new AI features in Seattle.",
    options: new EntityExtractionOptions
    {
        MinConfidence = 0.7,
        MaxEntities = 50,
        IncludeContext = true,
        UseLlm = false  // Pattern-only, no LLM
    },
    cancellationToken: ct);

foreach (var entity in entities)
{
    Console.WriteLine($"{entity.Type}: {entity.Text} ({entity.Confidence:P0})");
    Console.WriteLine($"  Normalized: {entity.NormalizedText}");
    Console.WriteLine($"  Occurrences: {entity.OccurrenceCount}");
}
```

### Entity Graph Extraction

Extract entities with their relationships:

```csharp
var graph = await extractor.ExtractEntityGraphAsync(
    content: documentContent,
    options: new EntityExtractionOptions
    {
        ExtractRelations = true,
        UseLlm = true  // LLM for relation extraction
    },
    cancellationToken: ct);

Console.WriteLine($"Entities: {graph.Entities.Count}");
Console.WriteLine($"Relations: {graph.Relations.Count}");

foreach (var relation in graph.Relations)
{
    var source = graph.Entities.First(e => e.Id == relation.SourceEntityId);
    var target = graph.Entities.First(e => e.Id == relation.TargetEntityId);
    Console.WriteLine($"{source.Text} --[{relation.Type}]--> {target.Text}");
}
```

> **Pattern-only extraction is Latin-only for named entities.** Without a registered
> `ITextCompletionService` (or with `UseLlm = false`) the extractor relies on built-in patterns;
> organisations and people are recognised from capitalised Latin sequences, so a Korean, Japanese
> or Chinese corpus yields none. The service logs a warning once when it runs pattern-only. Register
> a completion service, or plug your own extractor through `IAdvancedEntityExtractionService`.

### Entity provenance and scoped graph reads

`IEntityGraphService.BuildEntityGraphAsync` records where each entity came from: every
`EntityGraphResult.ChunkMappings` entry carries the chunk id **and** its `DocumentId`, and the
entities persisted to the graph store (`AddFullGraphRAG()` + a registered `IGraphStore`) carry the
distinct `ChunkIds` / `DocumentIds` they were extracted from. Scoped reads stand on those lists:

```csharp
// Entities that appear in the chunks of one document
var scoped = await graphStore.GetEntitiesByChunkIdsAsync(documentChunkIds, ct: ct);
```

An entity linked across chunks keeps every source, so a document that mentions an entity also
mentioned elsewhere still finds it under its own scope. A build joins a freshly extracted entity to
the stored entity of the same identity (normalized name, type family, declared subtype) even when the two
documents share no chunk, so the graph holds one node per entity, not one per document.

The identity keys on the type **family**, not the exact type: `Product`, `Technology`, `Software` and
`TechnicalConcept` are one family, `Location`, `GeopoliticalEntity` and `Facility` another, and every other type is its
own. A model types one thing differently when documents frame it differently (a product in one, a technology described
as an architecture in another); within a family those mentions stay one node, which keeps the type of its most confident
mention (or the stored node's type when it joins one). Same-name entities of different families — a company and a river,
a person and a brand — stay separate.

### Partitions — several tenants in one graph store

One graph store instance can hold several tenants' graphs. Give each tenant a **partition**: entities
merge only with entities of their own partition, communities are identified inside it, and every
multi-result `IGraphStore` read returns one partition.

```csharp
// Build and persist into partition "tenant-7"
var index = await graphRag.BuildIndexAsync(chunks, new GraphRAGBuildOptions { Partition = "tenant-7" }, ct);

// Load it back — only tenant-7's entities and communities, even if another partition holds the same chunk ids
var loaded = await graphRag.LoadIndexAsync(chunks, new GraphRAGLoadOptions { Partition = "tenant-7" }, ct);

// Read the store directly
var acme = await graphStore.GetEntitiesByNameAsync("Acme", partition: "tenant-7", ct: ct);
```

`GraphRAGBuildOptions.Partition` is the one place to set it for a build; it reaches the entity graph
(`EntityGraphBuildOptions.Partition`) and community detection (`LeidenOptions.GraphPartition`), and
sub-options that name a different partition are refused. `UpdateIndexAsync` writes into the index's
own partition. Reads take `partition = GraphPartition.Default` (the empty string) — **the default
partition, not every partition**: a caller that forgets its partition sees an empty graph rather
than another tenant's. A consumer that does not partition never sets one and keeps working as before;
rows written before partitions existed (and the SQLite/PostgreSQL columns start-up provisioning adds
for them) read as the default partition.

### The graph as a retrieval leg of a scoped hybrid search

`LoadIndexAsync` and the GraphRAG searches answer from an index held in memory. To use the persisted graph inside an
ordinary scoped search — one query, one scope, graph candidates fused with the vector and keyword candidates, then your
reranker — turn on the graph leg of `IHybridSearchService`. It reads the graph store directly; nothing is loaded per query.

```csharp
using FluxIndex.Core.Domain.Models;   // HybridSearchOptions, GraphLegOptions, SearchSource

var response = await hybridSearch.SearchAsync("which suppliers does Acme share with Globex?", new HybridSearchOptions
{
    MaxResults = 20,
    Filters = new Dictionary<string, object> { ["tenant"] = "tenant-7" },   // scopes all three legs
    GraphOptions = new GraphLegOptions
    {
        Partition = "tenant-7",   // the graph partition the build wrote
        MaxHops = 1,              // the named entities and their direct neighbours
        Weight = 0.3,             // added on top of the vector and keyword weights
    },
}, ct);

foreach (var row in response.Results.Where(r => r.Source.HasFlag(SearchSource.Graph)))
    Console.WriteLine($"{row.Chunk.Id}: graph rank {row.GraphRank}, score {row.GraphScore}");
```

How the leg finds chunks (`IGraphChunkRetriever`, usable on its own):

- **Seeds** — every run of one to four words of the query, and every substring of a word written in Hangul or CJK, is
  looked up exactly against the stored entity names in one round trip, so «삼성전자의» finds «삼성전자». A match all of
  whose occurrences sit inside a longer match is dropped; at most `MaxSeedEntities` remain, longer names first.
- **Walk** — up to `MaxHops` relationships from each seed in both directions, at most `MaxNodesPerSeed` entities; an
  entity `n` hops away weighs `HopDecay^n`.
- **Score** — a chunk scores the sum of the weights of the entities it mentions, so a chunk that mentions two of the
  query's entities ranks above one that mentions one.
- **Scope** — the leg takes `GraphOptions.Filters`, or the query's `Filters` when that is empty, with the vector store's
  filter semantics. A `document_id` scope removes out-of-scope entities before any chunk is fetched.

Fusion: RRF, WeightedSum, RelativeScoreFusion and Maximum take a third leg. Product and HarmonicMean keep only rows both
text legs found, so setting either with the graph leg throws, and when the service picks the method it picks RRF instead.
`SearchSource` is a flags enum: a row the graph also found is `Vector | Graph`, `Both | Graph`, …; test it with `HasFlag`.
Without a registered graph store (which registers the retriever) a search that asks for the leg throws.

### Loading a persisted index after a restart

`IGraphRAGService.BuildIndexAsync` returns an in-memory `GraphRAGIndex`; the SDK `Indexer` and the
FluxFeed vault pipeline persist what it extracts to the graph store but do not keep the instance.
To query that graph later — in another process, or after a restart — load it back for the chunks
you care about:

```csharp
// The chunks define the scope (typically one document's chunks, fetched from your vector store).
var index = await graphRag.LoadIndexAsync(documentChunks, cancellationToken: ct);

var local = await graphRag.LocalSearchAsync("who are Acme's partners?", index, cancellationToken: ct);
foreach (var doc in local.Documents)
    Console.WriteLine($"{doc.DocumentId}/{doc.ChunkId}: {doc.Content}");

// Incremental: extend the loaded index with new chunks instead of rebuilding.
index = await graphRag.UpdateIndexAsync(index, newChunks, cancellationToken: ct);
```

`LoadIndexAsync` needs an `IGraphStore` and reads, by the scope's chunk ids, the entities, the
relationships between them, and every persisted community that groups one of those chunks — with
its summary, so `GlobalSearchAsync` works on the loaded index too. Per-chunk mention counts and
positions are not persisted and come back as defaults. A community's chunk membership lives on the
community itself on every store (a node property on Neo4j, a `chunk_ids` column on PostgreSQL and
SQLite that start-up provisioning adds to databases created before it existed).

**Re-building replaces what the last build persisted** (0.58.0+). `BuildIndexAsync` stores the new hierarchy, then deletes every
stored community that groups one of the build's chunks and is not in that hierarchy (`IGraphStore.DeleteCommunitiesAsync`). So
after a document is edited and re-built, `LoadIndexAsync` returns only its new communities. A community that also groups other
documents' chunks is deleted as well (it was clustered from content that changed), and comes back when those documents are built
again. The build cannot see a community none of whose chunks are in it, such as one left by chunks the edit replaced
entirely — for those, and for deleted documents, call `ForgetChunksAsync` (0.59.0+) with the chunk ids that are gone:

```csharp
// After deleting chunks from the vector store (a re-index's superseded chunks, or a deleted document's):
var forgot = await graphRag.ForgetChunksAsync(removedChunkIds, partition, ct);
// Communities grouping them are deleted; entities lose those chunk ids (and go when none remain);
// relationships evidenced only by them go.
```

FluxFeed's vault pipeline calls it for superseded chunks and for removed documents.

Both run while other documents of the same partition are being built: the store changes each entity as one write against
what is stored (`IGraphStore.RemoveEntityChunksAsync` / `RemapEntityChunksAsync`, 0.76.0+), so a chunk a concurrent build
adds to the same entity is kept — and an entity it has just given a chunk is trimmed rather than deleted. A custom
`IGraphStore` inherits defaults that read and write back (correct only without concurrent writers); override them.

When chunks are renamed rather than removed — their document moved to a new id with its content unchanged — call
`ReassignChunksAsync(chunkIdMap, oldDocumentId, newDocumentId, partition)` (0.64.0+) instead: entities, relationship
evidence and communities point at the new chunk ids, and nothing is extracted or summarized again.

`UpdateIndexAsync` returns the extended index **in memory**; it does not write the updated communities back to the graph store
(only `BuildIndexAsync` persists communities). With `RebuildCommunities = true` (the default) communities are detected again over
the old and new chunks; with `false` each new chunk joins its most similar existing community (when at least `SimilarityThreshold` similar) and that community's ancestors, and
chunks that fit none form their own communities. Either way a community that gained chunks gets a new id (ids follow chunk
membership) and, with `UpdateSummaries = true` (the default), a new summary; summaries of unchanged communities are kept.

---

## Community Detection (Leiden Algorithm)

Organize documents into hierarchical communities based on semantic similarity.

### What is Leiden?

The Leiden algorithm is a graph-based community detection method that:
- Groups semantically similar chunks into communities
- Creates hierarchical structure (multiple levels)
- Optimizes for modularity (intra-community cohesion)

### Basic Usage

```csharp
using FluxIndex.Core.Domain.ValueObjects;  // EmbeddingVector

var communityService = serviceProvider.GetRequiredService<ILeidenCommunityService>();

// Prepare chunks with embeddings (the vectors your embedding service produced for them)
var modelName = embeddingService.GetModelName();
var leidenChunks = documents.SelectMany(d => d.Chunks)
    .Where(c => c.Embedding is not null)
    .Select(c => new LeidenChunk
    {
        Id = c.Id,
        Content = c.Content,
        Embedding = new EmbeddingVector(c.Embedding!, modelName),
        DocumentId = c.DocumentId
    })
    .ToList();

// Detect communities
var hierarchy = await communityService.DetectHierarchicalCommunitiesAsync(
    leidenChunks,
    options: new LeidenOptions
    {
        Resolution = 1.0,           // Higher = more communities
        MaxHierarchyLevels = 3,     // Hierarchy depth
        MinCommunitySize = 2,       // Minimum chunks per community
        SimilarityThreshold = 0.5,  // Edge creation threshold
        MaxNeighbors = 15,          // k-NN graph parameter
        GenerateSummariesOnDetection = true  // LLM summaries
    },
    cancellationToken: ct);

Console.WriteLine($"Levels: {hierarchy.LevelCount}");
Console.WriteLine($"Total chunks: {hierarchy.TotalChunks}");
Console.WriteLine($"Final modularity: {hierarchy.Statistics.FinalModularity:F4}");
```

Each level above 0 is made of whole communities of the level below: a coarser community holds exactly the chunks of its
children, `LeidenCommunity.ParentCommunityId` names the coarser community a community belongs to, and `ChildCommunityIds` lists
a community's children. `MinCommunitySize` counts chunks at every level; a community below it is not reported, but its chunks
still take part in the coarser levels. Detection stops at the last level that merged something.

### Navigating the Hierarchy

```csharp
// Get communities at a specific level
foreach (var level in hierarchy.Levels)
{
    Console.WriteLine($"\n=== Level {level.LevelIndex} ===");
    Console.WriteLine($"Communities: {level.CommunityCount}");
    Console.WriteLine($"Modularity: {level.Modularity:F4}");

    foreach (var community in level.Communities)
    {
        Console.WriteLine($"\n  Community {community.Index}:");
        Console.WriteLine($"    Size: {community.Size} chunks");
        Console.WriteLine($"    Cohesion: {community.Cohesion:F3}");
        Console.WriteLine($"    Keywords: {string.Join(", ", community.Keywords.Take(5))}");
    }
}
```

### Community-Based Search

```csharp
using FluxIndex.Core.Domain.ValueObjects;  // EmbeddingVector

// Find relevant communities for a query (embedded in the query role, in the chunks' vector space)
var queryEmbedding = new EmbeddingVector(
    await embeddingService.GenerateQueryEmbeddingAsync(query, ct),
    embeddingService.GetModelName());

var matches = await communityService.FindRelevantCommunitiesAsync(
    queryEmbedding: queryEmbedding,
    hierarchy: hierarchy,
    level: 0,      // Finest level (most specific)
    topK: 5,
    cancellationToken: ct);

foreach (var match in matches)
{
    Console.WriteLine($"Community {match.Community.Index}:");
    Console.WriteLine($"  Similarity: {match.Similarity:F3}");
    Console.WriteLine($"  Keywords: {string.Join(", ", match.Community.Keywords.Take(5))}");
    Console.WriteLine($"  Chunks: {match.Community.Size}");
}

// Search within relevant communities only
var relevantChunkIds = matches
    .SelectMany(m => m.Community.ChunkIds)
    .ToHashSet();

var filteredResults = searchResults
    .Where(r => relevantChunkIds.Contains(r.ChunkId))
    .ToList();
```

### Community Summaries

```csharp
// Generate summaries for a level (requires ITextCompletionService)
var summaries = await communityService.GenerateSummariesAsync(
    hierarchy,
    level: 0,
    cancellationToken: ct);

foreach (var summary in summaries)
{
    Console.WriteLine($"Community {summary.CommunityId}:");
    Console.WriteLine($"  {summary.Summary}");
    Console.WriteLine($"  Confidence: {summary.Confidence:P0}");
}
```

---

## Integration with Stack API

The Stack API provides a unified endpoint for advanced search:

### API Endpoint

```
POST /api/v1/search/advanced
```

### Request

```json
{
  "query": "How do microservices communicate?",
  "collectionId": "3fa85f64-5717-4562-b3fc-2c963f66afa6",
  "topK": 10,
  "enableDynamicFusion": true,
  "enableListwiseReranking": true,
  "listWiseMethod": "AttentionBased",
  "enableEntityExtraction": true,
  "enableCommunitySearch": false,
  "includeQueryAnalysis": true,
  "includeFusionDetails": true
}
```

### Response

```json
{
  "success": true,
  "data": {
    "query": "How do microservices communicate?",
    "results": [
      {
        "chunkId": "...",
        "documentId": "...",
        "documentTitle": "Microservices Architecture",
        "content": "...",
        "score": 0.92,
        "vectorScore": 0.88,
        "keywordScore": 0.75,
        "fusionScore": 0.85,
        "rerankScore": 0.92,
        "listwiseDetails": {
          "originalRank": 3,
          "newRank": 1,
          "listwiseScore": 0.92,
          "confidence": 0.87
        }
      }
    ],
    "queryAnalysis": {
      "queryType": "NaturalQuestion",
      "complexityLevel": "Moderate",
      "containsTechnicalTerms": true,
      "tokenCount": 5
    },
    "fusionDetails": {
      "fusionMethod": "RRF",
      "keywordWeight": 0.35,
      "vectorWeight": 0.65,
      "wasDynamicallyTuned": true,
      "tuningReason": "Question format detected, increased semantic weight"
    },
    "entities": [
      {
        "name": "microservices",
        "type": "Technology",
        "confidence": 0.95,
        "mentionCount": 3
      }
    ],
    "totalResults": 10,
    "executionTimeMs": 145
  }
}
```

### Additional Endpoints

```bash
# Analyze query characteristics
GET /api/v1/search/advanced/analyze?query=your+query

# Extract entities from a collection
GET /api/v1/search/advanced/entities/{collectionId}?maxEntities=100

# Build community hierarchy
POST /api/v1/search/advanced/communities/{collectionId}/build?maxLevels=3

# Get existing communities
GET /api/v1/search/advanced/communities/{collectionId}?level=0
```

---

## Performance Tuning

### Batch Processing

```csharp
// Parallel entity extraction
var tasks = documents.Select(async doc =>
{
    return await extractor.ExtractEntityGraphAsync(doc.Content);
});
var graphs = await Task.WhenAll(tasks);
```

### Caching Recommendations

| Service | Cache Strategy |
|---------|---------------|
| Query Analysis | In-memory, short TTL (5 min) |
| Entity Extraction | Persistent, document-based |
| Community Hierarchy | Persistent, rebuild on document changes |
| Dynamic Fusion Config | No cache (fast computation) |

### Resource Usage

| Service | CPU | Memory | LLM Calls |
|---------|-----|--------|-----------|
| Dynamic Fusion | Low | Low | 0 |
| Listwise (Attention) | Medium | Medium | 0 |
| Listwise (DirectLLM) | Low | Low | 1 per batch |
| Entity Extraction | Medium | Medium | 0-1 per doc |
| Community Detection | High | High | 0-N per community |

---

## Best Practices

### 1. Start Simple

```csharp
// Start with DAT only (lowest overhead)
services.AddSingleton<IDynamicFusionService, DynamicFusionService>();
```

### 2. Add Reranking for Quality

```csharp
// Add listwise reranking for improved precision
services.AddSingleton<IListwiseReranker, ListwiseReranker>();

// Use AttentionBased for balance, DirectLLM for maximum quality
```

### 3. Entity Extraction for Semantic Enrichment

```csharp
// Extract entities while preparing documents for indexing
foreach (var doc in documents)
{
    var entities = await extractor.ExtractEntitiesAsync(doc.Content, cancellationToken: ct);
    doc.Metadata["entities"] = entities.Select(e => e.NormalizedText).ToList();
}

// Use for faceted search / filtering
```

### 4. Community Detection for Large Collections

```csharp
// Build communities once a corpus has 100+ documents
if (documents.Count() >= 100)
{
    var hierarchy = await communityService.DetectHierarchicalCommunitiesAsync(leidenChunks, cancellationToken: ct);
    // Store hierarchy for navigation
}
```

### 5. Monitor and Tune

```csharp
// Log fusion decisions
_logger.LogInformation(
    "Query: {Query}, Alpha: {Alpha}, Reason: {Reason}",
    query, config.SparseWeight, config.Reasoning);

// Track reranking impact
var deltaSum = reranked.Sum(r => Math.Abs(r.InitialRank - r.NewRank));
_logger.LogInformation("rerank_delta_avg {Value}", deltaSum / (double)reranked.Count);
```

---

## Troubleshooting

### Low Entity Extraction Quality

```csharp
// Enable LLM for better accuracy
var options = new EntityExtractionOptions
{
    UseLlm = true,
    MinConfidence = 0.6  // Lower threshold
};
```

### Community Detection Too Slow

```csharp
// Reduce complexity
var options = new LeidenOptions
{
    MaxNeighbors = 10,     // Reduce from 15
    MaxIterations = 50,    // Reduce from 100
    MaxHierarchyLevels = 2 // Reduce from 3
};
```

### Fusion Not Improving Results

```csharp
// Check query analysis
var analyzer = serviceProvider.GetRequiredService<IQueryComplexityAnalyzer>();
var analysis = await analyzer.AnalyzeAsync(query);
Console.WriteLine($"Type: {analysis.Type}, Complexity: {analysis.Complexity}");

// Verify base search quality first
// DAT works best when both keyword and vector search have reasonable quality
```

---

## See Also

- [GUIDE.md](./GUIDE.md) - Basic FluxIndex usage
- [REFERENCE.md](./REFERENCE.md) - API reference
