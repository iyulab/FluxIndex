# FluxIndex

[![CI/CD](https://github.com/iyulab/FluxIndex/actions/workflows/build-and-release.yml/badge.svg)](https://github.com/iyulab/FluxIndex/actions/workflows/build-and-release.yml)
[![NuGet](https://img.shields.io/nuget/v/FluxIndex.SDK.svg?label=FluxIndex.SDK)](https://www.nuget.org/packages/FluxIndex.SDK/)
[![License](https://img.shields.io/github/license/iyulab/FluxIndex)](LICENSE)

**RAG library for .NET 10.0** - Build semantic search and retrieval systems with vector + keyword hybrid search.

Background article: [Finding by meaning and by words, to choose what an AI answers from](https://research.iyulab.com/en/technology/fluxindex/) ([한국어](https://research.iyulab.com/technology/fluxindex/))

## Key Features

Each line: what it does and how to reach it. The link goes to the details in [docs/FEATURES.md](docs/FEATURES.md).

- **[Hybrid search](docs/FEATURES.md#hybrid-search)**: vector + BM25, fused; each leg reports how it answered. `Retriever.SearchAsync(query, new SearchOptions { … })`. On by default with the builder.
- **[Any `Microsoft.Extensions.AI` embedding generator](docs/FEATURES.md#any-microsoftextensionsai-embedding-generator)**: builder `UseEmbeddingGenerator(documents, queries)`; the store refuses a model switched under its index.
- **[Bring your own models](docs/FEATURES.md#bring-your-own-models)**: `IEmbeddingService` / `ITextCompletionService` ports, with `FluxIndex.Providers.LMSupply` (local, no API key) and `FluxIndex.Providers.OpenAI` (OpenAI-compatible).
- **[Embedding a chunk with its headings](docs/FEATURES.md#embedding-a-chunk-with-its-headings)**: the vector is computed from the title, the heading path and the chunk; the stored text stays the chunk. Opt-in: builder `EmbedHeadings()`.
- **[Query and passage prefixes](docs/FEATURES.md#query-and-passage-prefixes)**: applied for the local models that declare them. Automatic with `FluxIndex.Providers.LMSupply`.
- **[Storage](docs/FEATURES.md#storage)**: builder `Use*` **plus** the package's `Add*Storage()`: SQLite, PostgreSQL + pgvector, Qdrant, Neo4j (graph).
- **[Batch indexing](docs/FEATURES.md#batch-indexing)**: `Indexer.IndexBatchAsync(documents, progress, parallelism)`; a document that fails is named and does not stop the rest.
- **[Reranking](docs/FEATURES.md#reranking)**: `AddLMSupplyReranker` or `AddOpenAICompatibleReranker`, then `SearchOptions.UseReranker = true` per search.
- **[Adaptive and small-to-big search](docs/FEATURES.md#hybrid-search)**: `context.AdaptiveSearchAsync(query)` picks a strategy; `context.SmallToBigSearchAsync(query)` returns each hit with the chunks around it. Registered by the builder.
- **[Graph retrieval and GraphRAG](docs/FEATURES.md#graph-retrieval)**: `IGraphChunkRetriever`, or a graph leg in hybrid search (`HybridSearchOptions.GraphOptions`), over a graph store; `AddFullGraphRAG()` for communities and summaries. Opt-in.
- **[Graph traversal](docs/FEATURES.md#graph-traversal)**: `IGraphTraversalService`: BFS, DFS, shortest and strongest path, chunk importance. Registered by the builder.
- **[Search result cache](docs/FEATURES.md#search-result-cache)**: in memory, on by default; `WithCacheDuration` sets how long an entry lives, `CacheOptions.EnableSearchCache = false` turns it off.
- **[Semantic cache](docs/FEATURES.md#semantic-cache)**: answers a query close to an earlier one without reaching the store. Opt-in: `WithSemanticCacheOptions(…)`.
- **[Redis cache](docs/FEATURES.md#redis-cache)**: builder `UseRedisCache(connection)` **plus** `AddRedisStorage()`.
- **[Vector quantization](docs/FEATURES.md#vector-quantization)**: scalar, product or binary; `AddVectorQuantization` with a quantized store, searched with `SearchQuantizedAsync`. Opt-in.
- **[Document processing](docs/FEATURES.md#document-processing)**: PDF/DOCX/TXT through FileFlux (`AddFileFluxIntegration`) and LLM chunk enhancement through FluxImprover (`AddFluxIndexFluxImprover`). Opt-in.
- **[AI metadata on indexing](docs/FEATURES.md#ai-metadata-on-indexing)**: register your `IMetadataExtractor` and ask with `IndexingOptions.WithAIMetadataExtraction(schema)`.
- **[RAG security](docs/FEATURES.md#rag-security)**: blocks or sanitizes retrieved documents: `FluxIndex.Integrations.FluxGuard` and `AddFluxGuardRetrievalGuard()`. Opt-in.
- **[Switching to another embedding model](docs/FEATURES.md#switching-to-another-embedding-model)**: `Indexer.SwitchEmbeddingAsync(next, options)` builds the new vectors beside the old ones and switches in one step.
- **[Re-embedding into a new vector-space revision](docs/FEATURES.md#re-embedding-into-a-new-vector-space-revision)**: `Indexer.ReembedOutsideCurrentSpaceAsync(batchSize)` re-embeds only what the embedder would now compute differently.
- **[Vector-space revision](docs/FEATURES.md#vector-space-revision)**: `EmbeddingIdentity.VectorSpaceRevision` says which vectors a local model computes; `LMSupplyEmbeddingOptions.UseVectorSpaceRevision` names the collection after it.
- **[Moving a document without re-embedding](docs/FEATURES.md#moving-a-document-without-re-embedding)**: `IVectorStore.ReassignDocumentAsync`, with the same on the keyword index and the graph.
- **[Listing the documents a store holds](docs/FEATURES.md#listing-the-documents-a-store-holds)**: `IVectorStore.GetDocumentIdsAsync()`.

## Quick Start

```bash
dotnet add package FluxIndex.SDK
dotnet add package FluxIndex.Storage.SQLite
```

```csharp
using FluxIndex.SDK;
using FluxIndex.Storage.SQLite;

// 1. Setup. With no embedding service registered the context is keyword-only (see below).
// UseSQLite() selects the provider; AddSQLiteStorage() registers it. Both are required —
// Build() throws if you name a store without registering it.
// Build() also creates the schema for every component it enables (vector store, graph store,
// entity graph, semantic cache), touching only the tables those components own — see
// docs/GUIDE.md "What Build() provisions" to opt out and manage the schema yourself.
// Dispose with `await using` (the context is IAsyncDisposable): a service you register through
// ConfigureServices that implements only IAsyncDisposable cannot be released by a synchronous Dispose().
await using var context = FluxIndexContext.CreateBuilder()
    .UseSQLite("fluxindex.db")
    .AddSQLiteStorage()
    .Build();

// 2. Index — the string overload splits the text into chunks of IndexerOptions.ChunkSize
//    characters (default 512, at sentence/paragraph/word boundaries); pass a pre-chunked
//    Document instead when FileFlux/FluxCurator already did the splitting.
//    Indexing the same id again replaces the document (old chunks leave both indexes);
//    AddChunksAsync appends instead.
await context.Indexer.IndexDocumentAsync(
    "FluxIndex is a RAG library for .NET", "doc-001");

// 3. Search. Keyword (BM25) search needs no model; vector and hybrid search need an embedder (below)
var results = await context.Retriever.KeywordSearchAsync("RAG library", maxResults: 5);
```

### Keyword-only by default

Without a registered `IEmbeddingService` the context is **keyword-only** (`context.Indexer.IsKeywordOnly`):

- Chunks are stored without vectors. Nothing writes a placeholder vector.
- The keyword index is the search index. `KeywordSearchAsync` and filters work as usual, and hybrid search runs its
  keyword leg alone.
- Vector search (`SearchAsync`) throws `InvalidOperationException` and names how to add an embedder.
- A keyword-only context needs a store that keeps chunks without vectors: SQLite or sqlite-vec (no vector table is
  created until an embedder is bound), or in-memory. Qdrant and PostgreSQL keep vectors only and refuse such chunks.
- Register an embedder with `UseEmbeddingGenerator(...)`, `UseEmbeddingService(...)`, a provider package, or `ConfigureServices`. For tests,
  `UseInMemoryEmbedding()` gives deterministic vectors that are **not semantically meaningful**.
- An embedder added later fills the vectors of chunks indexed without one: `await context.Indexer.BackfillEmbeddingsAsync(documentId)`
  embeds only the chunks that have no vector and leaves their content and keyword entries as they are.

«Documents like this one» works in both modes: `context.Retriever.FindSimilarAsync(documentId, maxResults, minScore, filter)`
returns one result per document (its best chunk), the source excluded. With an embedder, the query is the mean of the
document's chunk vectors, and `minScore` is the similarity floor. Keyword-only, the query is the document's most
frequent terms, ranked by BM25. `filter` scopes the candidates the way it scopes a search.

### Using Custom Embedding Service

FluxIndex is AI provider-agnostic. Extend `EmbeddingServiceBase` for your preferred provider. FluxIndex embeds stored
text with `GenerateEmbeddingAsync` and every search query with `GenerateQueryEmbeddingAsync` (defaults to the former), so
an asymmetric model can apply its query convention — on the stored side too, or the two conventions mix:

```csharp
// Example: LMSupply embedding (local ONNX-based, no API key)
public class LMSupplyEmbedder : EmbeddingServiceBase, IAsyncDisposable
{
    private readonly IEmbeddingModel _model;
    private LMSupplyEmbedder(IEmbeddingModel model) => _model = model;

    public static async Task<LMSupplyEmbedder> CreateAsync(string modelId = "default")
    {
        var model = await LocalEmbedder.LoadAsync(modelId);
        return new LMSupplyEmbedder(model);
    }

    // Stored text and search queries are two roles. An asymmetric model (E5 "query: "/"passage: ",
    // Qwen3-Embedding's query instruction) applies its convention on both sides; a symmetric model
    // overrides only EmbedCoreAsync and the query role falls back to it.
    protected override async Task<float[]> EmbedCoreAsync(string text, CancellationToken ct)
        => await _model.EmbedPassageAsync(text, ct);
    protected override async Task<float[]> EmbedQueryCoreAsync(string query, CancellationToken ct)
        => await _model.EmbedQueryAsync(query, ct);

    public override int GetEmbeddingDimension() => _model.Dimensions;
    public override string GetModelName() => _model.ModelId;
    protected override string GetProviderName() => "LMSupply";
    public ValueTask DisposeAsync() => _model.DisposeAsync();
}

// Register and use
var context = FluxIndexContext.CreateBuilder()
    .UseSQLite("fluxindex.db")
    .AddSQLiteStorage()
    .ConfigureServices(s => s.AddSingleton<IEmbeddingService>(
        LMSupplyEmbedder.CreateAsync().GetAwaiter().GetResult()))
    .Build();
```

## Command-line tool

`FluxIndex.CLI` (`fluxindex`) runs the extract → chunk → embed pipeline on a single file. It needs
**no API key and no server**: with nothing configured it embeds locally through
`LMSupply.Embedder` (the model is downloaded on first use and cached; on a machine with a GPU the
first run may fall back from DirectML to CPU automatically — that is expected and logged).

```bash
# from the repo — or `dotnet tool install -g FluxIndex.CLI` once published
dotnet run --project cli/FluxIndex.CLI -- ./document.pdf -o ./out

# extract and chunk only (no embedding, no model download)
fluxindex ./document.pdf --no-embeddings

# use a remote OpenAI-compatible embedding server instead of the local model
fluxindex set GPUSTACK_ENDPOINT http://localhost:80
fluxindex set GPUSTACK_API_KEY sk-xxx
fluxindex set GPUSTACK_EMBEDDING_MODEL_NAME bge-m3
```

Output goes to `<file>_output/` (or `-o`): `extract.md`, `metadata.json`, `chunks/`, and
`qa_pairs.json` when `--generate-qa` is set. The command exits with code 1 on any failure, and
failures raised by local embedding print the options above as a hint. Settings live in
`~/.fluxindex/settings.json` (`fluxindex set` lists them).

## Package Structure

| Package | NuGet | Description |
|---------|-------|-------------|
| **FluxIndex.Core** | [![NuGet](https://img.shields.io/nuget/v/FluxIndex.Core.svg)](https://www.nuget.org/packages/FluxIndex.Core/) | Interfaces, abstract base classes, and core logic |
| **FluxIndex.SDK** | [![NuGet](https://img.shields.io/nuget/v/FluxIndex.SDK.svg)](https://www.nuget.org/packages/FluxIndex.SDK/) | RAG orchestration core — context, indexer, retriever, DI helpers. No pipeline dependencies |
| **FluxIndex.Storage.SQLite** | [![NuGet](https://img.shields.io/nuget/v/FluxIndex.Storage.SQLite.svg)](https://www.nuget.org/packages/FluxIndex.Storage.SQLite/) | SQLite vector store |
| **FluxIndex.Storage.PostgreSQL** | [![NuGet](https://img.shields.io/nuget/v/FluxIndex.Storage.PostgreSQL.svg)](https://www.nuget.org/packages/FluxIndex.Storage.PostgreSQL/) | PostgreSQL with pgvector |
| **FluxIndex.Storage.Neo4j** | [![NuGet](https://img.shields.io/nuget/v/FluxIndex.Storage.Neo4j.svg)](https://www.nuget.org/packages/FluxIndex.Storage.Neo4j/) | Neo4j graph database |
| **FluxIndex.Storage.Qdrant** | [![NuGet](https://img.shields.io/nuget/v/FluxIndex.Storage.Qdrant.svg)](https://www.nuget.org/packages/FluxIndex.Storage.Qdrant/) | Qdrant vector database |
| **FluxIndex.Cache.Redis** | [![NuGet](https://img.shields.io/nuget/v/FluxIndex.Cache.Redis.svg)](https://www.nuget.org/packages/FluxIndex.Cache.Redis/) | Redis semantic cache |
| **FluxIndex.Integrations.FileFlux** | [![NuGet](https://img.shields.io/nuget/v/FluxIndex.Integrations.FileFlux.svg)](https://www.nuget.org/packages/FluxIndex.Integrations.FileFlux/) | Document parsing/chunking (`AddFileFluxIntegration`) + the document processing pipeline (`AddDocumentProcessingPipeline`) |
| **FluxIndex.Providers.LMSupply** | [![NuGet](https://img.shields.io/nuget/v/FluxIndex.Providers.LMSupply.svg)](https://www.nuget.org/packages/FluxIndex.Providers.LMSupply/) | Local embedding, reranking and text completion (LMSupply — no API key) |
| **FluxIndex.Providers.OpenAI** | [![NuGet](https://img.shields.io/nuget/v/FluxIndex.Providers.OpenAI.svg)](https://www.nuget.org/packages/FluxIndex.Providers.OpenAI/) | OpenAI-compatible embedding and reranking |
| **FluxIndex.Integrations.FluxImprover** | [![NuGet](https://img.shields.io/nuget/v/FluxIndex.Integrations.FluxImprover.svg)](https://www.nuget.org/packages/FluxIndex.Integrations.FluxImprover/) | LLM-based chunk quality enhancement (`AddFluxIndexFluxImprover`) |
| **FluxIndex.Integrations.FluxGuard** | [![NuGet](https://img.shields.io/nuget/v/FluxIndex.Integrations.FluxGuard.svg)](https://www.nuget.org/packages/FluxIndex.Integrations.FluxGuard/) | RAG security — search results checked by a FluxGuard `IRAGSecurityPipeline` (`AddFluxGuardRetrievalGuard`) |

> **Moved:** File-to-vector synchronization (formerly `FluxIndex.Extensions.FileVault`) was extracted to the **[FluxFeed](https://github.com/iyulab/FluxFeed)** repository in 0.16.0. Install `FluxFeed` for git-like file tracking / folder-monitoring document ingestion; it feeds into FluxIndex.

### Why FluxIndex has its own store contract

`IVectorStore` is document-aware: it replaces a document's chunks with a new version (in one transaction where the backend
has one), moves chunks to another document id without re-embedding, deletes by metadata filter,
and records the embedding space each vector was written in (`CountVectorsOutsideSpaceAsync`, `AdoptUnrecordedVectorsAsync`).
`Microsoft.Extensions.VectorData` collections cover upsert, get, delete and filtered vector search, which is the layer below
that. FluxIndex therefore ships its own stores (SQLite, sqlite-vec, PostgreSQL, Qdrant) rather than building on VectorData
connectors. A backend FluxIndex does not ship is added by implementing `IVectorStore` (or deriving from `VectorStoreBase`).

### Storage capability matrix

`AddSQLiteStorage()` registers the full-scan SQLite store (`SQLiteVectorStore`, the "in-memory scan" row below); the
sqlite-vec store is registered with `services.AddSQLiteVecVectorStore(databasePath, vectorDimension)` (or the
`SQLiteVecOptions` overload).

Measured search latency over 43,293 passage vectors (1024-d, top 10, the same vectors in both stores, one query at a
time on a desktop CPU): the full-scan store **p50 6.6 s** (it reads and compares every vector in .NET, so time grows with
the corpus — 1.5 s at 8,704 vectors), sqlite-vec **p50 45 ms** (p95 73 ms) with the identical top 10. Use sqlite-vec
for anything past a few thousand chunks; the full-scan store is for small or test indexes.

Metadata filtering (`SearchAsync(..., filter:)`) is honored by **every** store — stores without
native pushdown fall back to a correctness backstop applied before the topK trim. Native pushdown
matters for recall/performance at scale:

| Store | Search metadata filter | `DeleteByFilterAsync` | Notes |
|-------|------------------------|------------------------|-------|
| PostgreSQL | ✅ native (jsonb `@>`, multi-value = per-element OR) | ✅ single SQL DELETE | Add a GIN index on `Metadata` for large collections: `CREATE INDEX ON vectors USING gin (metadata jsonb_path_ops);` |
| Qdrant | ✅ native (payload filter, multi-value = MatchAny) | ✅ | Payload indexes created on startup. Since 0.35.0, serving an *empty* collection while a sibling of the same base name holds data logs a warning — a naming-strategy or embedding-identity change leaves the old data behind (`FailOnCollectionMismatch` makes it a startup failure). See [GUIDE](docs/GUIDE.md#storage-backends) |
| SQLite (sqlite-vec) | ✅ exact | ✅ | An equality or any-of filter that allows at most half the store is resolved to its chunks first, through an index the store keeps (`vector_chunk_metadata`), and only those are measured: the smaller the scope, the cheaper the search. A wider filter is matched on the KNN's results |
| SQLite (in-memory scan) | ✅ pre-trim | ✅ | Full scan store |
| InMemory (SDK) | ✅ pre-trim | ✅ | |

Every store above also implements `ReassignDocumentAsync` (move a document to a new id, keeping its vectors): in one
transaction on PostgreSQL and SQLite; on Qdrant by copying each point with its stored vector to the new point id and
then deleting the old point, so an interrupted move leaves the document duplicated, never missing.

**Concurrent callers.** One context can be shared by overlapping callers — a DI singleton serving HTTP requests
alongside a background indexer. Every EF-backed store (PostgreSQL and SQLite vector stores including sqlite-vec and the
quantized stores, the graph stores, the semantic caches) opens an EF Core context per operation (0.63.0), and the
in-memory vector store keeps its per-document index consistent under overlapping writes, so no caller needs to
serialize calls into the context.

Filter semantics (identical across every store):

- **Keys combine with AND** — a chunk must satisfy every filter entry.
- **`document_id`** (`FilterKeys.DocumentId`) matches the chunk's own document id — in every vector
  store and in the keyword leg — so a chunk is inside its document's scope whether or not its metadata
  repeats the id. Every other key is a metadata key. Prefer it for a scope of documents. A
  custom `IVectorStore` that can look rows up by one key can read what a match must hold from
  `MetadataFilterMatcher.Compile(filters).RequiredValues` (or `.DocumentIds`), resolve that scope first and match only its rows.
- **Scalar value** → equality. Values compare by their JSON text representation (`"true"`,
  invariant-culture numbers, ordinal strings), so a value that round-trips through a JSON column
  still matches the raw value you filter on. The same semantics apply in the SDK's `Retriever`.
- **Collection value** (`List<string>`, arrays, JSON arrays …) → **match ANY element** (OR within
  the key — Qdrant MatchAny, PostgreSQL per-element jsonb containment). One query replaces an
  N-way fan-out: `filter: new() { ["document_id"] = fileHashes }`.
- **A chunk whose metadata holds a collection** (`["tags"] = new[] { "api", "sdk" }`) matches when any of its elements
  does, in every vector store and in the keyword leg.
- **Unsupported values** (arbitrary objects, nested/empty collections) **throw
  `ArgumentException`** — never a silent zero-result.

On PostgreSQL the filter runs in SQL, and an HNSW index returns only the candidates it holds (`hnsw.ef_search`, 40 by default), so
a filter that matches a small share of the table used to come back short or empty while more rows matched. The store now has
pgvector keep scanning until the limit is met (`PostgreSQLOptions.HnswIterativeScan`, default `RelaxedOrder`, which the store puts in distance
order afterwards; `StrictOrder` drops the rows a later scan round finds nearer than one already returned, so a large `topK` loses near neighbours; `Off` stops at `hnsw.ef_search` candidates and is set explicitly, since pgvector 1.0 scans iteratively by default). This needs pgvector 0.8.0; an older one is searched as before and
the store logs one warning for that database. `HnswEfSearch` and `HnswMaxScanTuples` set `hnsw.ef_search` and `hnsw.max_scan_tuples`
for each search (a filter matching a tiny share of a very large table can still hit the scan's row limit).

Filters match **chunk** metadata. The `metadata` argument of `Indexer.IndexDocumentAsync(content,
documentId, metadata)` and `IndexChunksAsync(chunks, documentId, metadata)` is copied onto that
document's chunks for exactly this reason — a chunk's own metadata wins on key collision:

```csharp
await context.Indexer.IndexDocumentAsync(
    "tenant content", "doc-001", new() { ["workspace_id"] = "ws-a" });

var scoped = await context.Retriever.SearchAsync(
    "content", filter: new() { ["workspace_id"] = "ws-a" });

await vectorStore.DeleteByFilterAsync(new() { ["workspace_id"] = "ws-a" });
```

> **Keyword leg (since 0.22.0)**: indexing populates the BM25 keyword index, and both
> `AddSQLiteStorage()` and `AddPostgreSQLStorage()` persist it in the same database as the vectors — so
> `KeywordSearchAsync`/`HybridSearchAsync` keep working after a restart.
> `WithIndexerOptions(o => o.IndexKeyword = false)` stops the indexer adding to it — which means
> keyword and hybrid search have nothing to match against, so use it only if you do not use them.
>
> | Storage | Keyword index | Survives restart |
> |---------|---------------|------------------|
> | SQLite (`AddSQLiteStorage`) | same database as the vectors | ✅ |
> | PostgreSQL (`AddPostgreSQLStorage`) | same database as the vectors (**new in 0.23.0**) | ✅ |
> | Qdrant, other stores | process memory — unless the leg is placed explicitly (**new in 0.26.0**, below) | ❌ by default; hybrid degrades to vector-only and a warning is logged |
>
> Ranking is identical on every SQL backend: the BM25 scoring and the index schema are shared, and only
> SQL dialect differs per store. Vector search and metadata filtering are unaffected by the keyword leg.
> Documents indexed before the keyword index existed need one reindex to appear in it.

#### Placing the keyword leg (since 0.26.0)

The keyword leg has options of its own, so it no longer has to live wherever the vectors live. This
matters for the split deployment — vectors in Qdrant, metadata in PostgreSQL — which previously had
no way to express a persistent keyword index at all:

```csharp
var builder = FluxIndexContext.CreateBuilder()
    .UseQdrant("localhost")
    .AddQdrantStorage()
    .ConfigureServices(s => s.AddOpenAICompatibleEmbedding(
        "https://api.openai.com/v1", apiKey, "text-embedding-3-small"));

// Name the provider explicitly. Left unset, the leg follows the vector store — here that means
// Qdrant, which has no keyword backend, so AddPostgreSQLStorage() below would contribute nothing.
builder.Options.KeywordSearch.Provider = "PostgreSQL";
builder.Options.KeywordSearch.UseVectorStoreConnection = false;   // the vectors are not in PostgreSQL
builder.Options.KeywordSearch.ConnectionString = metadataConnectionString;

var context = builder
    .AddPostgreSQLStorage()          // contributes the keyword leg only
    .Build();
```

`Options.KeywordSearch`:

| | |
|---|---|
| `Provider` | unset = follow the vector store (the behavior before this option existed) |
| `ConnectionString` | used when `UseVectorStoreConnection` is false; required in that case |
| `UseVectorStoreConnection` | default true — for the common case where both live in one database |
| `EnableAutoMigration` | unset = each backend keeps its previous provisioning rule |

Naming a provider whose package is not registered throws at `Build()` with the call you are missing
— an unregistered leg would otherwise fall back to the in-memory index, and hybrid search would go
on returning vector-only results with nothing to signal the loss.

Consumers that resolve `IKeywordSearchService` from their own container — pipelines built on top of
FluxIndex rather than inside `FluxIndexContext` — can register the leg directly:

```csharp
services.AddPostgreSQLKeywordSearch(connectionString);   // autoMigrate: true by default; false = creates nothing, needs no DDL privilege
services.AddSQLiteKeywordSearch();                        // in the registered SQLite vector store's database
services.AddSQLiteKeywordSearch("Data Source=keyword.db"); // or in a database of its own
```

Both pick up a registered `ITextAnalyzer` and `KeywordFieldOptions` from the container. `AddSQLiteKeywordSearch` keeps
a keyword service registered earlier (`TryAdd`); `AddPostgreSQLKeywordSearch` replaces it.

A term's rarity comes from the index's own statistics in one call:
`IKeywordSearchService.GetDocumentFrequenciesAsync(terms)` returns how many chunks hold each term (0 when none), and
`GetStatisticsAsync().TotalDocuments` gives the corpus size.

#### Choosing the analyzer (since 0.33.0)

What counts as a term is an `ITextAnalyzer` — tokenization, stop words and minimum token length as
one unit — and the relational keyword backends use the same instance on the index path and the
query path, so the two cannot drift apart. Nothing registered means `CjkBigramTextAnalyzer` (since
0.93.0): Latin text is split on non-word characters, lower-cased, with one-character tokens and
English stop words dropped; a Korean, Japanese or Chinese run becomes overlapping character bigrams,
so a bare stem in the query matches its inflected forms in the index (`규정` ⊂ `규정에`) without a
morphological analyzer. On Korean MIRACL (43,293 passages) it scored nDCG@10 0.437 (0.120.0); whole words scored 0.290
(measured before the question weights below). In a question the pairs of a word count 1/√n each, and a term with a digit or a word of another script (three letters or more) three times when Korean, Japanese or
Chinese stands beside it, so a number in a Korean sentence finds its passage. `WordTextAnalyzer` keeps every whitespace-delimited word as one term (the default
before 0.93.0); register it, or your own analyzer, to change what a term is:

```csharp
services.AddSingleton<ITextAnalyzer>(WordTextAnalyzer.Instance);   // before AddSQLiteKeywordSearch / AddPostgreSQLKeywordSearch
```

Both analyzers first bring the text to Unicode form KC (since 0.120.0), so what looks the same is the same term: decomposed
Hangul (`생산` as macOS file names and some PDFs hold it) is found by the composed form and the other way round, and `ＡＢＣ－１２３４` by
`ABC-1234`. The stored text is not changed. .NET cannot compose text under `InvariantGlobalization`, which the Alpine images turn on:
install ICU there (`icu-libs`, `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=false`), or keyword search compares the characters as they come.

Signs separate words and one-character tokens are dropped, so `C#`, `C++` and `9.0.1` find nothing by keyword (`net9` and `CS0103`
do). Register an analyzer of your own if your documents are asked about by such names.

The index records the analyzer's `Identity` (`fluxindex.cjk-bigram/2`, `fluxindex.word/2`; `/1` before 0.120.0 and where text
cannot be composed). Opened
with an analyzer of another identity it re-tokenizes its stored chunks from their stored text (a
warning names the change; nothing is re-embedded), so switching needs no manual re-index. An index
written before 0.93.0 records no analyzer: on its first open a sample of up to 1,024 chunks is
re-analyzed and compared with the stored terms, and if they match the analyzer is recorded without
re-tokenizing (an information line says so); if any sampled chunk differs, the index is re-tokenized.

The re-tokenization runs in the background (since 0.96.0): opening returns once the schema is ready,
and searches and writes meanwhile run against the index as it stands, so keyword recall is partial
until it completes. It works a batch per transaction and records its progress in the index, so a
host stopped part-way continues on its next open instead of starting over. A chunk whose stored
postings already equal what the configured analyzer and fields produce is read, not rewritten. Batches start at 50
chunks and grow or shrink with how long they take against the connection's command timeout; a batch
that fails (a timeout, a dropped connection) is retried in the process from the last committed batch
after a growing delay (1 s, doubling, at most 5 min) until the rebuild finishes. `IKeywordSearchService`
reports it and lets a host wait:

- `GetStatisticsAsync()` → `Rebuild`: null when none runs; otherwise `Change`, `Completed` / `Total`
  chunks, `BatchSize`, and `Status` (`Running`, `Retrying` with the last `Error`,
  `ConsecutiveFailures` and `NextAttemptAt`, or `Interrupted` by disposal).
- `WaitForMaintenanceAsync()` completes when it has finished — await it before serving when partial
  keyword recall is not acceptable, for example in a readiness check. It keeps waiting while batches
  are retried; pass a cancellation token to bound the wait.

A custom `ITextAnalyzer` names itself through `Identity`: change the name whenever the same text
would produce different terms. `AnalyzeQuery` may give the terms of a question their own weights (each
counts 1 unless you implement it); an analyzer that wraps another one passes the call on.
The in-memory `BM25SparseRetriever` fallback and the sqlite-vec store's native FTS5 leg have their
own tokenization and are not affected; the fallback composes text the same way, FTS5 does not.

#### Scoring metadata fields (since 0.42.0)

The keyword index scores chunk **metadata fields** beside the body with BM25F. A query term that
appears only in a document's title or file name retrieves the chunk; how much a field counts is a
weight. The default scores the `title` and `file_name` keys (the ones the SDK `Indexer` and FluxFeed
write) at weight 1.0 — a short field already ranks well through length normalization, so raise the
weight only when a field match should outrank body matches outright:

```csharp
services.AddSingleton(new KeywordFieldOptions
{
    Fields = [new KeywordField("title", Weight: 2.0), new KeywordField("file_name")]
});                                                   // before AddSQLiteKeywordSearch / AddPostgreSQLKeywordSearch
services.AddSingleton(KeywordFieldOptions.None);      // body-only, the behavior before 0.42.0
```

When documents share one shape (a report for each week), only the first chunk of each says which one it is. Score the headings
a chunk sits under too, which FluxFeed and the FileFlux integration write as `heading_path`:

```csharp
services.AddSingleton(new KeywordFieldOptions
{
    Fields = [new KeywordField("title"), new KeywordField("file_name"), new KeywordField(KeywordFieldOptions.HeadingPathKey)]
});
```

It is not in the default set because adding a field re-tokenizes an existing index on its next open.

The index path and the query path share one instance, and fields are analyzed by the same
`ITextAnalyzer` as the body. Field postings live in their own relation, created on first use, so an
existing database needs no migration and ranks exactly as before until its chunks are re-indexed;
changing the field set later re-tokenizes the stored chunks on the next open, like changing the
analyzer (since 0.93.0). Document
frequency counts a chunk once however many fields carry the term. The in-memory `BM25SparseRetriever`
and the sqlite-vec FTS5 leg are not affected.

#### Scoping the keyword leg (since 0.25.0)

The keyword index takes the same filter vocabulary as the vector store, so one filter object scopes
both legs of a hybrid index:

```csharp
var scoped = await keywordSearch.SearchAsync("quarterly report", new KeywordSearchOptions
{
    MaxResults = 10,
    MetadataFilter = new Dictionary<string, object> { ["workspace_id"] = "ws-a" }
});

// Symmetric with IVectorStore.DeleteByFilterAsync - one call clears a scope from both legs.
int removed = await keywordSearch.DeleteByFilterAsync(
    new Dictionary<string, object> { ["workspace_id"] = "ws-a" });
```

- **The filter is pushed into the query, not applied to the results.** `MaxResults` selects the top N
  *within* the scope. Filtering after truncation would return nothing whenever another scope's
  documents fill the global top N — a false negative that grows with the size of the shared index.
- **Semantics match the vector store's**: keys AND together, a collection value matches any element,
  and an unfilterable value throws `ArgumentException` rather than silently widening the filter.
- **Only scalar metadata is filterable** (strings, numbers, booleans, dates, GUIDs, and collections of
  those). Object-valued metadata stays readable on the returned chunk but cannot be filtered on.
- Values are compared by the same text form on every backend, so a number indexed as `7` matches a
  filter supplied as `7` without the caller knowing the index stores text. Chunks indexed before
  0.25.0 need one reindex to gain the filter dimension.

#### Scoping a hybrid query

A scope belongs to the query, so declare it once and both legs take it:

```csharp
var results = await context.Retriever.SearchAsync("quarterly report", new SearchOptions
{
    TopK = 10,
    UseHybridSearch = true,
    MetadataFilters = { ["workspace_id"] = "ws-a" }   // applies to the vector AND keyword legs
});
```

A collection value matches **any** of its elements — «only these files», «any of these tags» — and
`FilterKeys.DocumentId` scopes to documents by their own id:

```csharp
var selected = await context.Retriever.SearchAsync("quarterly report", new SearchOptions
{
    TopK = 10,
    UseReranker = true,
    MetadataFilters =
    {
        ["workspace_id"] = "ws-a",
        [FilterKeys.DocumentId] = new[] { "doc-1", "doc-7", "doc-9" }
    }
});
```

With a cache registered, `Retriever.SearchAsync` caches the fused results per scope on the hybrid path as on the
vector path (`WithCacheDuration`; every indexer write invalidates them); the reranker and the retrieval guard run on
every call.

> ⚠️ **Changed in 0.25.0.** Before this, `MetadataFilters` was honoured by vector-only search and
> **dropped on the hybrid path** — turning hybrid search on silently widened results to the whole
> index. If you worked around it, the workaround is no longer needed. The same applies to Qdrant's
> hybrid service, which passed no filter on either leg.

At the Core layer the equivalent is `HybridSearchOptions.Filters`. A leg that carries its own
non-empty filter (`VectorOptions.Filters` / `SparseOptions.Filters`) keeps it, so you can still
differ per leg deliberately; `EffectiveVectorFilters` / `EffectiveSparseFilters` report what will
actually be applied.

A filter value the keyword index cannot match throws `ArgumentException` — the sparse leg degrades
to empty on a *backend* failure, but a malformed filter is a caller error and reaches you rather
than quietly returning unscoped results.

### Which package do I need?

| Scenario | Packages |
|----------|---------|
| Embeddings + vector search only (no native deps, no document parsing) | `FluxIndex.Core` + storage |
| RAG orchestration (context, indexer, retriever) | `FluxIndex.SDK` + storage |
| Document parsing (PDF, DOCX, HWP) | add `FluxIndex.Integrations.FileFlux` |
| File system monitoring + auto-indexing (document ingestion) | [`FluxFeed`](https://github.com/iyulab/FluxFeed) (feeds into FluxIndex) |
| Local AI embedding (ONNX, no API key required) | `FluxIndex.Providers.LMSupply` |

**Minimal setup** — bring your own embedding service, no native binaries:

```bash
dotnet add package FluxIndex.Core
dotnet add package FluxIndex.Storage.SQLite
```

**Full SDK** — context, indexer and retriever; document processing is a separate integration package:

```bash
dotnet add package FluxIndex.SDK
dotnet add package FluxIndex.Storage.SQLite
dotnet add package FluxIndex.Integrations.FileFlux   # PDF, DOCX, HWP parsing (optional)
```

## Documentation

- [Guide](./docs/GUIDE.md) - Quick start and configuration
- [Reference](./docs/REFERENCE.md) - Architecture and API reference
- [Advanced RAG](./docs/ADVANCED_RAG.md) - GraphRAG (including graph store partitions for several tenants in one store), Self-RAG, Corrective RAG, Contextual Retrieval
- [Philosophy](./docs/FLUXINDEX_PHILOSOPHY.md) - Core principles and design philosophy
- [Quality Benchmarks](./docs/QUALITY-BENCHMARKS.md) - The public benchmarks that measure retrieval quality (Korean: MTEB(kor), MIRACL-ko)

## Examples

- [RealQualityTest](./samples/RealQualityTest/) - LMSupply + SQLite integration

## Requirements

- .NET 10.0 or later. The SQLite and PostgreSQL storage packages use EF Core 10 on .NET 10 and EF Core 11 on .NET 11
- SQLite or PostgreSQL

## License

MIT License - see [LICENSE](LICENSE) file.

## Contributing

Contributions are welcome! Please feel free to submit issues and pull requests.
