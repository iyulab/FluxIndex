# FluxIndex Guide

RAG infrastructure library for .NET - Complete setup and usage guide.

**Related Guides:**
- [AI Provider Integration](./AI_PROVIDER_INTEGRATION.md) - OpenAI, Azure, LMSupply, custom embedding/LLM/reranker
- [Advanced RAG Services](./ADVANCED_RAG.md) - GraphRAG, Self-RAG, Corrective RAG
- [API Reference](./REFERENCE.md) - Architecture and API documentation
- [FluxFeed](https://github.com/iyulab/FluxFeed) - Git-like file tracking / document ingestion pipeline (extracted from FluxIndex in 0.16.0; see [FILEVAULT_GUIDE.md](./FILEVAULT_GUIDE.md) for the migration note)

---

## Installation

```bash
# Core SDK (always required)
dotnet add package FluxIndex.SDK

# Storage (choose one or more)
dotnet add package FluxIndex.Storage.SQLite      # Local mode
dotnet add package FluxIndex.Storage.PostgreSQL  # Production RDB
dotnet add package FluxIndex.Storage.Qdrant      # Production vector DB
dotnet add package FluxIndex.Storage.Neo4j       # Production graph DB

# Optional
dotnet add package FluxIndex.Cache.Redis         # Distributed semantic cache

# File tracking / document ingestion moved to FluxFeed in 0.16.0:
#   dotnet add package FluxFeed                   # https://github.com/iyulab/FluxFeed
```

---

## Storage Modes

FluxIndex supports three storage modes. RDB, VectorDB, and GraphDB are not features to toggle - they **automatically activate based on your configuration**.

| Mode | Description | Use Case |
|------|-------------|----------|
| **Local** | SQLite handles all (Vector + Graph + RDB + Cache) | Development, testing, edge deployment |
| **Full** | PostgreSQL + Qdrant + Neo4j | Large-scale production |
| **Custom** | Mix-and-match or custom providers | Special requirements |

### Auto-Maximize Principle

FluxIndex automatically uses all available capabilities from your configured storage:
- **No feature toggles**: No `WithoutGraph()` or `VectorOnly()` methods
- **Specialized DB priority**: Qdrant (vector) > PostgreSQL's pgvector
- **Fallback to general**: If no specialized DB, uses the general-purpose one

---

## Local Mode (SQLite)

**SQLite handles everything**: Vector search, keyword search, graph relations, and — when you opt in — the semantic cache.

Best for:
- Development and testing
- Edge AI deployment
- Single-machine applications
- A few thousand chunks with `AddSQLiteStorage()`, which compares the query with every vector (p50 6.6 s at 43,293 chunks);
  beyond that use the sqlite-vec store (`services.AddSQLiteVecVectorStore(…)`), measured in the [README](../README.md)

### Quick Start

```csharp
using FluxIndex.SDK;
using FluxIndex.Storage.SQLite;

// Minimal setup - all features enabled automatically
var context = FluxIndexContext.CreateBuilder()
    .UseLocalStorage("fluxindex.db")  // or .UseSQLite("fluxindex.db")
    .AddSQLiteStorage()
    .Build();

// Index documents
await context.Indexer.IndexDocumentAsync(
    content: "FluxIndex is a .NET RAG library.",
    documentId: "doc-001"
);

// Search — keyword search needs no model; SearchAsync/HybridSearchAsync need an embedder
// (see "With Production Embedding" below), and without one they throw
var results = await context.Retriever.KeywordSearchAsync("RAG library", maxResults: 5);
```

> **Select the provider, then register it.** `Use*` only sets options — the matching `Add*Storage()`
> comes from the storage package (here `FluxIndex.Storage.SQLite`) and is what actually registers the
> store. `Build()` throws if you select a provider without registering it.

### Local Mode Storage Structure

`UseSQLite("fluxindex.db")` points the vector store, the chunk hierarchy and (when opted into with
`WithSemanticCacheOptions(o => o.Provider = "SQLite")`) the semantic cache at the **same** database file; only the entity graph gets a file of its own, derived from the path you
passed:

```
fluxindex.db              # Vector store (vectors) + metadata
                          #   + bm25_terms / bm25_postings / bm25_chunks (keyword index)
                          #   + chunk_hierarchies / chunk_relationships (Small-to-Big)
                          #   + semantic_cache (semantic cache, when opted into)
fluxindex-entitygraph.db  # Entity graph (GraphRAG)
```

(Registering `AddSQLiteGraphStore` / `AddSQLiteSemanticCache` yourself lets you point them at
separate files — `fluxindex-graph.db`, `fluxindex-cache.db` — which is what their defaults do outside
the builder.)

### What Build() provisions

`Build()` creates the schema for **every component the builder enabled** — vector store, keyword
index, graph store, entity graph and semantic cache — before it returns. You do not call
`EnsureCreated` or run migrations yourself.

Provisioning creates only the tables each component owns and leaves everything else in the database
alone, so pointing FluxIndex at a database that already holds your application's tables is supported
(a dedicated database is still the tidier choice for derived data). If some — but not all — of a
component's tables already exist, `Build()` fails with an actionable error rather than half-repairing
the schema.

When every table is present, provisioning also adds columns the current model declares that the
database lacks — a database created by an earlier version picks up new columns on the next start.
Only columns that can be added without inventing data for existing rows are added (nullable, or with
a default); a required column with no default is refused with the same actionable error. Columns your
database has that the model does not, and type differences, are left alone.

On PostgreSQL the tables go where the connection's `search_path` says. To keep a store in its own schema, create the
schema and connect with `Search Path=<schema>,<schema of the vector extension>`. A component that creates its
own tables (the default) uses the first schema on the path only, so the later ones may hold another store's tables; it
logs a warning when they do. With auto-migration off, the tables are used wherever the path finds them.

Opt out per component when you manage the schema externally:

```csharp
var builder = FluxIndexContext.CreateBuilder().UsePostgreSQL(conn);
builder.Options.VectorStore.EnableAutoMigration = false;  // vector store + keyword index
builder.Options.GraphStore.AutoMigrate = false;           // graph store
builder.Options.SemanticCache.AutoMigrate = false;        // semantic cache
var context = builder.AddPostgreSQLStorage().Build();
```

When you register components directly instead of through the builder, the same switch is the option on
each registration: `AddPostgreSQLVectorStore(o => o.AutoMigrate = false)`, `AddSQLiteGraphStore(o =>
o.AutoMigrate = false)`, `AddSQLiteEntityGraphStore(o => o.AutoMigrate = false)`,
`AddPostgresEntityGraph(conn, o => o.AutoMigrate = false)` — a direct registration provisions at host start. (Before 0.38.0 the
PostgreSQL vector store took a separate `enableAutoMigration` parameter and the SQLite graph stores did
not read the option at all — `GraphStore.AutoMigrate = false` on SQLite provisioned the schema anyway. Before 0.72.0
`AddPostgresEntityGraph` provisioned nothing whatever `AutoMigrate` said; `EnsureEntityGraphSchemaAsync` was the only way.)

`EnableAutoMigration` covers the keyword index as well, since it lives in the vector store's database
(`Options.KeywordSearch.EnableAutoMigration` overrides it for the keyword index alone). On PostgreSQL the
opt-out is total: no FluxIndex component creates or alters anything, so the application can connect with a
role that only reads and writes rows:

1. The role that owns the schema runs the same configuration once with migration on — `Build()` creates
   every table, including `fluxindex_vector_identity`.
2. Grant the application role `USAGE` on the schema and `SELECT, INSERT, UPDATE, DELETE` on the tables
   (`SELECT` is enough for a process that only searches).
3. The application runs with migration off. If the keyword tables are missing, or the role lacks a
   privilege, searching and indexing throw `KeywordIndexUnavailableException`, which names what is missing.
   A missing index is a warning in the log: searches still work, only slower.

Run step 1 again after upgrading FluxIndex. A process that never uses the keyword index can turn it off with
`WithIndexerOptions(o => o.IndexKeyword = false)`.

On SQLite the keyword service still creates its tables on first use; the flag only delays that.

### PostgreSQL connection pool

All PostgreSQL stores of one context (or one service provider) that are given the same connection string draw from
one Npgsql pool, so `Maximum Pool Size` in that string is the ceiling for the whole context; a store with another
connection string has its own pool. Indexing, deleting and searching never hold one connection while waiting for another, so a small pool is safe: callers
beyond its size wait their turn, up to `Timeout` (Npgsql default 15 seconds).

## The keyword (BM25) index

Hybrid search has two legs. The vector leg is the store you configured; the keyword leg is a BM25
inverted index that FluxIndex maintains itself in four relations — `bm25_terms`, `bm25_postings`,
`bm25_chunks`, `bm25_statistics`.

**Indexing populates it.** Every mutating path on `Indexer` keeps it in step with the vector store,
deletions included. Opt out with `WithIndexerOptions(o => o.IndexKeyword = false)` — but that only
makes sense if you never call `KeywordSearchAsync`/`HybridSearchAsync`, because an index nothing adds
to has nothing to match.

**Where it lives depends on the store:**

| Storage | Backend | Survives restart |
|---------|---------|------------------|
| SQLite (`AddSQLiteStorage`) | same database file as the vectors | ✅ |
| PostgreSQL (`AddPostgreSQLStorage`) | same database as the vectors (since 0.23.0) | ✅ |
| Qdrant / other vector stores | process memory | ❌ |

On the in-memory path the index holds only what the current process indexed, so after a restart the
keyword leg contributes nothing and hybrid search ranks by vectors alone. The response says so: the
keyword leg reports `HybridLegStatus.IndexEmpty`, and a warning is logged.

**A large PostgreSQL index made before 0.122.0 can search faster.** Ranking reads a common word's postings from the primary key
alone; the key of an older index lacks two columns, so each posting costs a page of the table too. On an index of 3 million
passages the median search took about 0.7 s with such a key and 2 s without. New indexes have it. For an existing one, run this as the owner of the tables,
outside a transaction. Searching and indexing go on during the build; the swap takes a moment:

```sql
CREATE UNIQUE INDEX CONCURRENTLY bm25_postings_cover ON bm25_postings (term_id, chunk_id) INCLUDE (term_frequency, document_length);
ALTER TABLE bm25_postings DROP CONSTRAINT bm25_postings_pkey, ADD CONSTRAINT bm25_postings_pkey PRIMARY KEY USING INDEX bm25_postings_cover;

CREATE UNIQUE INDEX CONCURRENTLY bm25_field_postings_cover ON bm25_field_postings (term_id, chunk_id, field) INCLUDE (term_frequency, field_length, document_length);
ALTER TABLE bm25_field_postings DROP CONSTRAINT bm25_field_postings_pkey, ADD CONSTRAINT bm25_field_postings_pkey PRIMARY KEY USING INDEX bm25_field_postings_cover;

VACUUM ANALYZE bm25_postings, bm25_field_postings;
```

The build needs free space for a second key (about 13 % larger than the old one, which goes away with the swap).

**Ranking is identical across the SQL backends.** The scoring, the tokenizer and the schema are one
shared implementation; each backend supplies only its SQL dialect. Scores are therefore comparable
between SQLite and PostgreSQL, and a defect fixed in one is fixed in both.

**Tokenization** splits on non-word characters, drops single characters and English stop words, and
lower-cases. A Hangul or Han run is indexed as overlapping pairs of characters by the default analyzer
(`CjkBigramTextAnalyzer`), so `착수계` finds `착수계약서`. How to choose another analyzer, and what each one
trades, is under «Choosing the analyzer» in the README.

**Replacing the backend** is a `TryAdd`-friendly registration — register your own
`IKeywordSearchService` before `Build()` and it wins over the built-in one.

> Documents indexed before the keyword index existed are not in it. One reindex per document adds them;
> vector search is unaffected in the meantime.

> Before 0.21.2 (PostgreSQL) and 0.21.3 (SQLite) only the vector store was provisioned on this path;
> the other components' schemas were never created and their first operation failed on a missing
> table. Upgrade if you use graph, GraphRAG or the semantic cache. The SQLite **vector store** itself
> kept using `EnsureCreated()` here until 0.22.0, so before that version pointing it at a database
> that already held any table left `vectors` uncreated and the first write failed.

### In-Memory Testing

```csharp
// Perfect for unit tests - all data in memory
var context = FluxIndexContext.CreateBuilder()
    .UseSQLiteInMemory()
    .AddSQLiteStorage()
    .Build();
```

### With Production Embedding

```csharp
using FluxIndex.Providers.LMSupply.Extensions;  // package FluxIndex.Providers.LMSupply

// Local storage + local embedding model (downloaded on first use)
var context = FluxIndexContext.CreateBuilder()
    .UseLocalStorage("fluxindex.db")
    .AddSQLiteStorage()
    .ConfigureServices(s => s.AddLMSupplyEmbedding())  // model alias or id; "default" when omitted
    .Build();
```

---

## Full Mode (Best-in-Class)

**Specialized databases for each role**: PostgreSQL (RDB/Cache), Qdrant (Vector), Neo4j (Graph).

Best for:
- Large-scale production
- Millions of vectors
- Complex graph queries
- High availability requirements

### Quick Start

```csharp
using FluxIndex.Providers.OpenAI.Extensions;  // package FluxIndex.Providers.OpenAI

var context = FluxIndexContext.CreateBuilder()
    .UseBestInClass(
        postgresConnectionString: "Host=localhost;Database=fluxindex;...",
        qdrantHost: "localhost",
        qdrantPort: 6334,
        qdrantCollection: "chunks",
        vectorSize: 1536,
        neo4jUri: "bolt://localhost:7687",
        neo4jUsername: "neo4j",
        neo4jPassword: "password")
    .AddQdrantStorage()      // Vector
    .AddPostgreSQLStorage()  // RDB + Cache
    .AddNeo4jStorage()       // Graph
    .ConfigureServices(s => s.AddOpenAICompatibleEmbedding(
        "https://api.openai.com/v1", apiKey, "text-embedding-3-small"))
    .Build();
```

### Storage Role Distribution

| Role | Provider | Purpose |
|------|----------|---------|
| **Vector Search** | Qdrant | High-performance similarity search |
| **Keyword Search** | in-process BM25 | Populated by indexing; **not persisted** here because the vectors live in Qdrant — the persistent backends follow the vector store's database. See [The keyword (BM25) index](#the-keyword-bm25-index) |
| **Graph Relations** | Neo4j | Entity graph, community detection |
| **Metadata** | PostgreSQL | Document and chunk metadata |
| **Semantic Cache** | PostgreSQL | Query result caching (opt-in: `WithSemanticCacheOptions(o => o.Provider = "PostgreSQL")`) |

### Docker Compose for Full Mode

```yaml
# docker-compose.yml
services:
  postgres:
    image: pgvector/pgvector:pg16
    environment:
      POSTGRES_DB: fluxindex
      POSTGRES_PASSWORD: postgres
    ports:
      - "5432:5432"

  qdrant:
    image: qdrant/qdrant:latest
    ports:
      - "6333:6333"  # REST
      - "6334:6334"  # gRPC

  neo4j:
    image: neo4j:5-community
    environment:
      NEO4J_AUTH: neo4j/password
    ports:
      - "7474:7474"  # Browser
      - "7687:7687"  # Bolt
```

---

## Custom Mode

Mix and match providers or implement your own.

### PostgreSQL + Qdrant (No Graph)

```csharp
var context = FluxIndexContext.CreateBuilder()
    .UsePostgreSQL(connStr)       // RDB + Cache
    .UseQdrantFixed("localhost", 6334, "chunks", 1536)  // Vector (overrides PostgreSQL)
    .AddPostgreSQLStorage()
    .AddQdrantStorage()
    // No UseNeo4j() → PostgreSQL handles graph (basic support)
    .Build();
```

### PostgreSQL + Neo4j (No Qdrant)

```csharp
var context = FluxIndexContext.CreateBuilder()
    .UsePostgreSQL(connStr)       // RDB + Cache + Vector (pgvector)
    .UseNeo4j(uri, user, pass)    // Graph (overrides PostgreSQL)
    .AddPostgreSQLStorage()
    .AddNeo4jStorage()
    .Build();
```

### Custom Provider Implementation

```csharp
// 1. Your IVectorStore implementation — deriving from VectorStoreBase leaves nine core methods
//    (see REFERENCE.md «Custom Vector Store»)
var chroma = new YourVectorStore("http://localhost:8000");

// 2. Register it via ConfigureServices — the builder falls back to its in-memory store
//    only when no IVectorStore is registered
var context = FluxIndexContext.CreateBuilder()
    .ConfigureServices(s => s.AddSingleton<IVectorStore>(chroma))
    .Build();
```

The store is registered as the service itself; nothing else is needed for a custom store.

### Which store serves what

Each `Add*Storage()` registers the stores it implements. When two of them register the same store — PostgreSQL and
Qdrant both register `IVectorStore` — the one added **last** serves it, so add the specialized store after the
general-purpose one:

```csharp
// Example: Qdrant handles Vector, PostgreSQL handles everything else
var context = FluxIndexContext.CreateBuilder()
    .UsePostgreSQL(connStr)                  // RDB + Cache + Vector + Graph
    .UseQdrant("localhost", 6334, "chunks")  // Takes over Vector
    .AddPostgreSQLStorage()
    .AddQdrantStorage()
    .Build();
// Result: Qdrant serves IVectorStore; PostgreSQL serves the rest it registers
```

---

## Configuration Reference

### Builder Methods

| Method | Storage | Features |
|--------|---------|----------|
| `UseLocalStorage(path)` | SQLite | All (Vector, Graph, RDB, Cache) |
| `UseSQLite(path)` | SQLite | All (same as UseLocalStorage) |
| `UseSQLiteInMemory()` | SQLite (memory) | All (testing) |
| `UsePostgreSQL(conn)` | PostgreSQL | All (Vector via pgvector) |
| `UseQdrant(...)` | Qdrant | Vector only |
| `UseNeo4j(...)` | Neo4j | Graph only |
| `UseBestInClass(...)` | PG + Qdrant + Neo4j | Optimal distribution |

> **Advanced Qdrant options.** `UseQdrant(...)` only exposes host/port/collection. To configure
> the full `QdrantOptions` surface (`CreateCollectionOnStartup`, `DistanceMetric`, `HnswM`,
> `OnDiskPayload`, `TimeoutSeconds`, ...), use the `AddQdrantStorage` lambda overload instead:
>
> ```csharp
> builder.AddQdrantStorage(o =>
> {
>     o.Host = "localhost"; o.GrpcPort = 6334; o.BaseCollectionName = "chunks";
>     o.CreateCollectionOnStartup = true; // default is already true → auto-creates collections
>     o.FailOnCollectionMismatch = false;  // default; see below
>     o.ScrollPageSize = 256;              // default; points per scroll response, see below
> });
> ```

> **`ScrollPageSize` bounds how much a single scroll response carries.** Reading a whole document or
> counting distinct documents pages through the collection rather than fetching it in one call, so
> the response size follows this setting instead of the size of the data. That matters because a gRPC
> channel refuses any message over its receive limit (4 MB by default) with `ResourceExhausted` —
> which is what an unpaged read of a few-MB document used to hit. Lower it when individual chunks
> carry unusually large payloads; raise it to trade memory for round trips on small chunks.
>
> If you only need to know *which* chunks belong to a document — to delete a generation, or to check
> what is indexed — use `GetChunkIdsByDocumentIdAsync` rather than `GetByDocumentIdAsync`. It fetches
> ids alone, without content, metadata or embeddings:
>
> ```csharp
> var chunkIds = await vectorStore.GetChunkIdsByDocumentIdAsync(documentId, ct);
> ```

> 🔴 **Changing the naming strategy on an existing deployment means re-indexing.**
> `NamingStrategy` (and the bound embedding identity) decides the actual collection name —
> `{BaseCollectionName}_{fingerprint}` under `ModelFingerprint`, the bare base name under `Fixed`.
> Change either one and the store resolves a *different* collection: the data already written stays
> where it was and is not migrated. Since 0.35.0 the store detects this at startup and logs a warning
> naming the collections that still hold points:
>
> ```
> Qdrant collection 'chunks_a1b2c3d4' is empty, but these collections share base name 'chunks'
> and hold data: chunks_1024 (14950 points). If the naming strategy or the embedding identity
> changed, that data is not visible here and every search will return nothing - re-index or
> migrate it.
> ```
>
> What it tests is that **the collection being served is empty**, not merely that siblings exist. So
> several collections coexisting (one per embedding model — exactly what `ModelFingerprint` is for)
> never warns; the warning survives a restart, unlike a one-shot check at creation; and it stops on
> its own once the new collection has been indexed, with nobody having to suppress it. Set
> `FailOnCollectionMismatch = true` to make it a startup failure instead — a created collection is
> left in place either way, since deleting it would put a destructive call on the startup path.

### Finding documents a failed delete left behind

When your own table is the source of truth for documents, a delete that failed half-way leaves chunks in the
index. `GetDocumentIdsAsync` lists the document ids the store holds (each once, in no promised order, from the
active embedding space), and documents may be deleted while the list is being read:

```csharp
await foreach (var id in vectorStore.GetDocumentIdsAsync(ct))
{
    if (!await existsInMyTable(id, ct))
        await context.Indexer.DeleteByDocumentIdAsync(id, ct);
}
```

A store that does not implement it throws `NotSupportedException` rather than returning an empty list.

### AI Services

```csharp
// Choose one, on the builder from FluxIndexContext.CreateBuilder():

// No embedder registered: a keyword-only context (no vectors stored; vector search throws)
builder.Build();

// Deterministic test vectors (not semantically meaningful)
builder.UseInMemoryEmbedding();

// Custom embedding (production)
builder.ConfigureServices(s => s.AddSingleton<IEmbeddingService>(myEmbedder));

// Direct instance
builder.UseEmbeddingService(myEmbeddingInstance);
```

### Caching

```csharp
// In-memory embedding cache (always enabled)
builder.Build();

// Redis for distributed cache (package FluxIndex.Cache.Redis registers it)
builder.UseRedisCache("localhost:6379").AddRedisStorage();

// Memory cache with custom size
builder.UseMemoryCache(maxCacheSize: 5000);
```

### Search Options

```csharp
builder.WithSearchOptions(
    defaultMaxResults: 10,     // used by SearchAsync/HybridSearchAsync/KeywordSearchAsync/FindSimilarAsync
    defaultMinScore: 0.5f);    // when the call omits maxResults / minScore (SearchAsync only for minScore);
                               // an argument you omit here keeps its default: 10 / 0.2

builder.WithChunking(
    chunkSize: 512,        // characters, not tokens — applies to Indexer.IndexDocumentAsync(string content, ...)
    chunkOverlap: 64);     // must be smaller than chunkSize
// The SDK splitter has one algorithm (fixed size at the nearest sentence/paragraph/word boundary).
// Documents split by FileFlux/FluxCurator are indexed as given — pass them as a pre-chunked Document,
// or use UseFileFlux() / AddFileFluxIntegration().

builder.WithCacheDuration(TimeSpan.FromHours(1));
```

The default floor 0.2 is deliberately low: it removes almost nothing. Cosine scores live on a different scale for each
embedding model and even for each corpus: one 1024-dimension model puts relevant hits around 0.45–0.75, while a small
384-dimension model puts every hit, relevant or not, between 0.79 and 0.91. A floor of 0.5 drops many relevant hits with the
first model on short queries and removes nothing with the second. If you raise the floor, pick it from your own labelled queries
for the model you index with, and pick it again when you change the model.

---

## Indexing

### Single Document

```csharp
await context.Indexer.IndexDocumentAsync(
    content: "Document content here...",
    documentId: "doc-001",
    metadata: new Dictionary<string, object>
    {
        ["category"] = "technical",
        ["author"] = "John Doe",
        ["date"] = DateTime.UtcNow
    }
);
```

### Batch Indexing

```csharp
var documents = files.Select(f => (
    DocumentId: Path.GetFileNameWithoutExtension(f),
    Content: File.ReadAllText(f),
    Metadata: new Dictionary<string, object> { ["file"] = f }));

// Each document is split and embedded on its own, then the batch is written once per store
var result = await context.Indexer.IndexDocumentsBatchAsync(documents);
Console.WriteLine($"{result.SuccessfulDocuments}/{result.TotalDocuments} indexed");
```

### File Processing (PDF, DOCX)

```csharp
using FileFlux.Core;                         // ChunkingStrategies
using FluxIndex.Integrations.FileFlux;       // package FluxIndex.Integrations.FileFlux

// Register FileFlux integration
services.AddFileFluxIntegration(options =>
{
    options.DefaultChunkingStrategy = ChunkingStrategies.Auto;  // or Semantic, Paragraph, Sentence, Hierarchical, Token
    options.DefaultMaxChunkSize = 1024;
    options.DefaultOverlapSize = 128;
    options.DefaultLanguage = "en";
});

// Process and index files
var fileFlux = provider.GetRequiredService<FileFluxIntegration>();
await fileFlux.ProcessAndIndexAsync("document.pdf");
```

No `ITextCompletionService` is needed: with one registered, FileFlux can also run its LLM steps (`options.EnableLlmRefine`).
Each chunk carries `title`, `file_name` and `heading_path`, the names `KeywordFieldOptions` reads; page and time positions are in
`pageNumber`, `ff_start_page`/`ff_end_page` and `ff_start_seconds`/`ff_end_seconds`.

---

## Search

### Basic Search

```csharp
// Vector search with a score floor (this overload is vector-only; omitted values come from RetrieverOptions — minScore 0.2).
// Hybrid: SearchAsync(query, new SearchOptions { UseHybridSearch = true }). Strategy choice: context.AdaptiveSearchAsync(query).
var results = await context.Retriever.SearchAsync(
    query: "How does machine learning work?",
    maxResults: 10,
    minScore: 0.5f
);

foreach (var result in results)
{
    Console.WriteLine($"[{result.Score:F2}] {result.DocumentChunk.Content}");
}
```

### Search Modes

```csharp
// Vector only
var vectorResults = await context.Retriever.SearchAsync(query, maxResults: 10);

// Keyword only (BM25). Reads the keyword index that indexing populates — on the SQLite path that
// index is persisted next to the vectors, so this keeps working after a restart.
var keywordResults = await context.Retriever.KeywordSearchAsync(keyword, maxResults: 10);

// Hybrid (vector + BM25): the keyword leg searches `keyword`, the vector leg embeds `query`.
// Same fusion as a SearchOptions.UseHybridSearch search with these weights.
var hybridResults = await context.Retriever.HybridSearchAsync(
    keyword: "machine learning",
    query: "How does machine learning work?",
    maxResults: 10,
    vectorWeight: 0.7  // 70% vector, 30% keyword
);
```

### Advanced Search Options

```csharp
var options = new SearchOptions
{
    TopK = 10,
    MinSimilarity = 0.5f,
    UseHybridSearch = true,
    MetadataFilters = new Dictionary<string, object>
    {
        ["category"] = "technical",
        ["tag"] = new[] { "api", "sdk" }   // a collection matches any of its elements (and so does a collection stored in the metadata)
    }
};

var results = await context.Retriever.SearchAsync(query, options);

Console.WriteLine($"Total: {results.TotalResults}");
Console.WriteLine($"Time: {results.SearchTime.TotalMilliseconds}ms");
```

#### How stores apply a metadata filter

A filter narrows *which* chunks can be returned. Every store returns the nearest chunks that match, however narrow the
scope is; what differs is where the filter runs and what it costs:

| Store | Where the filter runs |
|---|---|
| `FluxIndex.Storage.Qdrant` | Server-side, as part of the search |
| `FluxIndex.Storage.PostgreSQL` (both stores) | In the SQL query |
| `FluxIndex.Storage.SQLite` (`SQLiteVecVectorStore`) | A filter that allows at most half the store is resolved to its chunks first, and only those are measured; a wider one is matched on the nearest-neighbour results |
| `FluxIndex.Storage.SQLite` (non-vec stores) | In memory, over every row |

---

## GraphRAG

GraphRAG enables entity-aware retrieval for relational queries.

### Enable GraphRAG

```csharp
// Local mode - SQLite handles entity graph
var localContext = FluxIndexContext.CreateBuilder()
    .UseLocalStorage("fluxindex.db")  // Includes SQLiteEntityGraphStore
    .AddSQLiteStorage()
    .Build();

// Full mode - Neo4j for optimal graph performance
var fullContext = FluxIndexContext.CreateBuilder()
    .UseBestInClass(pgConn, qdrantHost, 6334, "chunks", 1536, neo4jUri, neo4jUser, neo4jPassword)
    .AddQdrantStorage()
    .AddPostgreSQLStorage()
    .AddNeo4jStorage()
    .Build();
```

### GraphRAG Search

```csharp
var graphRag = serviceProvider.GetRequiredService<IGraphRAGService>();

// The index is built once from the chunks (the SDK indexer does this when EnableGraphRAG is on)
var index = await graphRag.BuildIndexAsync(chunks);

var result = await graphRag.QueryAsync(
    "How are Machine Learning and Neural Networks related?",
    index,
    new GraphRAGQueryOptions
    {
        ForceScope = QueryScope.Hybrid,   // Local (entity-centric) + Global (community-based)
        IncludeRelationships = true
    }
);
```

### Entity Graph Operations

The entity graph is built from chunks once and then handed to every query — build, search and
traverse all take the `EntityGraphResult` explicitly.

```csharp
var entityGraph = serviceProvider.GetRequiredService<IEntityGraphService>();

// Build the graph from chunks (extracts entities and relations, maps entities to chunks)
EntityGraphResult graph = await entityGraph.BuildEntityGraphAsync(chunks);

// Entity-centric search: the query's entities seed a Personalized PageRank over the graph
EntitySearchResult search = await entityGraph.SearchByEntitiesAsync(
    "How are Machine Learning and Neural Networks related?",
    graph,
    new EntitySearchOptions { TopK = 10, DampingFactor = 0.85 });

foreach (var hit in search.Hits)
{
    Console.WriteLine($"{hit.Score:F3}  {hit.ChunkId}  ({hit.Entities.Count} entities)");
}

// Multi-hop traversal from named entities, e.g. to answer "what connects A to B?"
EntityTraversalResult traversal = await entityGraph.TraverseEntityRelationsAsync(
    ["Machine Learning"],
    graph,
    new EntityTraversalOptions { MaxHops = 3, MinRelationStrength = 0.3 });

// Importance of every entity in the graph (optionally personalised to seed entities)
IReadOnlyDictionary<string, double> importance =
    await entityGraph.ComputeEntityImportanceAsync(graph, seedEntities: ["Machine Learning"]);
```

---

## Performance Tips

| Optimization | Benefit |
|-------------|---------|
| Embedding cache (built-in) | 100% improvement for repeated queries |
| Semantic cache (SQLite/PostgreSQL/Redis) | ~95% improvement for similar queries |
| Batch indexing (8 threads) | 50K chunks/second throughput |
| Vector quantization | 4-32x memory reduction |
| LocalReranker | +15-25% precision improvement |

### Enable Caching

```csharp
using FluxIndex.Providers.LMSupply.Extensions;

var context = FluxIndexContext.CreateBuilder()
    .UseLocalStorage("fluxindex.db")
    .AddSQLiteStorage()
    .ConfigureServices(s => s.AddLMSupplyEmbedding())
    .WithSemanticCacheOptions(o => o.Provider = "SQLite")  // Semantic cache: opt-in
    .UseRedisCache("localhost:6379")  // Distributed result cache (Redis)
    .AddRedisStorage()
    .Build();
// The semantic cache is approximate: a query at least 0.95 similar (SimilarityThreshold) to an earlier one gets that
// query's results, so two different questions can share an answer. For a Redis semantic cache, register
// AddRedisSemanticCache through ConfigureServices and set Provider = "Redis" instead.

// First query: ~50ms (embedding + search)
// Same query: <1ms (embedding cache hit)
// Similar query: <5ms (semantic cache hit)
```

### Enable Quantization

```csharp
using FluxIndex.Core.Application.Services;

// 4x compression with Int8 quantization
services.AddScalarQuantization();
services.AddQuantizedVectorStoreDecorator(autoQuantize: true);
```

---

## Troubleshooting

| Issue | Solution |
|-------|----------|
| Slow search | Enable Redis caching, check embedding cache |
| Database locked (SQLite) | Use singleton pattern, check concurrent access |
| Poor relevance | Adjust chunk size (512-1024), try hybrid search |
| Out of memory | Use batch processing, enable quantization |
| Graph features not working | Ensure Graph provider is registered |

---

## Example: Complete RAG Pipeline

```csharp
using Flux.Abstractions;  // ITextCompletionService

public class RAGService
{
    private readonly IFluxIndexContext _context;
    private readonly ITextCompletionService _llm;

    public RAGService(IFluxIndexContext context, ITextCompletionService llm)
    {
        _context = context;
        _llm = llm;
    }

    public async Task<string> AnswerAsync(string question)
    {
        // 1. Retrieve relevant documents
        var results = await _context.Retriever.SearchAsync(question, maxResults: 5);

        // 2. Build context from retrieved chunks
        var context = string.Join("\n\n", results.Select(r =>
            $"[Source: {r.DocumentChunk.Metadata?["title"]}]\n{r.DocumentChunk.Content}"));

        // 3. Generate answer with LLM
        var prompt = $"""
            Based on the following context, answer the question.

            Context:
            {context}

            Question: {question}

            Answer:
            """;

        return await _llm.CompleteAsync(prompt);
    }
}
```

---

## Next Steps

- [AI Provider Integration](./AI_PROVIDER_INTEGRATION.md) - Implement custom embedding/LLM services
- [Technical Reference](./REFERENCE.md) - Architecture details
- [Samples](../samples/) - Working code examples
