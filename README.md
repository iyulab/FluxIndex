# FluxIndex

[![CI/CD](https://github.com/iyulab/FluxIndex/actions/workflows/build-and-release.yml/badge.svg)](https://github.com/iyulab/FluxIndex/actions/workflows/build-and-release.yml)
[![NuGet](https://img.shields.io/nuget/v/FluxIndex.SDK.svg?label=FluxIndex.SDK)](https://www.nuget.org/packages/FluxIndex.SDK/)
[![License](https://img.shields.io/github/license/iyulab/FluxIndex)](LICENSE)

**RAG library for .NET 10.0** - Build semantic search and retrieval systems with vector + keyword hybrid search.

## Key Features

Each line: what it does · the entry point · how to turn it on. "Builder" is `FluxIndexContext.CreateBuilder()`.

- **Hybrid search** (vector + BM25) — `IHybridSearchService`; `SearchOptions.UseHybridSearch` (unset = on whenever the
  service is registered). The builder registers `HybridSearchService` by default; a storage package's persistent keyword
  index replaces the in-memory BM25 leg. Over a Qdrant store without the builder: `AddQdrantWithHybridSearch` registers the same service. Fusion: set
  `HybridSearchOptions.FusionMethod`/`VectorWeight`/`SparseWeight` (from the SDK: `SearchOptions.FusionMethod`/`VectorWeight`/
  `KeywordWeight`/`RrfK` on `Retriever.SearchAsync`) and they are used as given; leave any unset and the service chooses it per query (Dynamic Alpha Tuning with `EnableDynamicAlphaTuning`, otherwise a query heuristic).
  `IHybridSearchService.SearchAsync` returns a `HybridSearchResponse`: `Results`, `Fusion` (the method, weights and who
  chose them) and `Legs` — for each leg whether it answered (`Completed` / `Failed` / `NotAvailable`, or `IndexEmpty` for
  a keyword index that holds no document), how many rows it gave and the exception that stopped it. `KeywordQuery` gives the keyword
  leg a text of its own; `Retriever.HybridSearchAsync(keyword, query)` is the short form. A failed leg leaves the search running on the others with `IsDegraded` set;
  `LegFailure = LegFailureMode.Throw` makes it a `HybridSearchLegException` instead, and a search whose every weighted leg
  failed always throws. From the SDK, `Retriever.SearchAsync(query, new SearchOptions { … })` takes `LegFailure` and its
  `SearchResponse` carries `Legs` and `IsDegraded` (not `Fusion`).
  **Per-document priors**: `HybridSearchOptions.DocumentPriors` (document id → a value in [-1, 1], scaled by `PriorWeight`) adds
  your own signal about a document (feedback, freshness, a pin) before the `MaxResults` cut. +1 is worth one leg's top hit under
  whichever fusion method runs. A document with a positive prior that no leg found is searched for under the same scope and
  competes with its own similarity. Each hit reports `PriorContribution` (`IHybridSearchService` only). Whole-strategy choice:
  `context.AdaptiveSearchAsync(query)` (registered by the builder; `AdaptiveSearchWithStrategyAsync` forces a strategy).
  It runs `DirectVector`, `KeywordOnly`, `Hybrid`, `MultiQuery` or `TwoStage`; a forced strategy outside that set runs as
  `Hybrid`. `AdaptiveSearchResult.UsedStrategy` is the strategy that produced the results (after any fallback),
  `SelectedStrategy` the one chosen before it ran. When a strategy loses the leg it needs, a fallback answers and
  `IsDegraded` is `true`; the search throws only when no strategy can answer.
  `context.SmallToBigSearchAsync(query)` returns the hybrid search's hits, in its order and with its score as
  `RelevanceScore`, each with the chunks around it as `ContextChunks`.
- **Any `Microsoft.Extensions.AI` embedding generator** — builder `UseEmbeddingGenerator(documents, queries)` (or
  `services.AddEmbeddingGeneratorEmbedding(queriesServiceKey)` in DI) takes an `IEmbeddingGenerator<string, Embedding<float>>`
  — OpenAI, Azure OpenAI, Ollama, LMSupply, IronHive — with no `IEmbeddingService` to write. The query side of an
  asymmetric model is a second generator (omit it for a symmetric model). The index identity is the generator's provider,
  model id and dimension, read from its metadata each time it is used — so a host whose model is picked at run time can
  register it before a model is set. Using it while it reports no model id, or no dimension and none set
  (`EmbeddingGeneratorServiceOptions.Dimensions`), throws. The store is bound to the identity on each use: Qdrant refuses
  a model switched under its index, across restarts too (it records the identity in the collection metadata;
  `EmbeddingModelMismatchException` — re-index, or use `ModelFingerprint` collection naming), sqlite-vec gives a new model its own table; the PostgreSQL and plain SQLite stores record the identity in a
  `fluxindex_vector_identity` table and refuse another model from any later scope or process (on PostgreSQL the table is provisioned with the rest of the schema while `AutoMigrate` is on; with it off nothing is created, and the identity is not recorded until the table exists: `store_key text primary key, identity_record text not null`). Ask a store which identity
  its vectors were written with — `await vectorStore.GetRecordedIdentityAsync()` (provider, model, dimension, revision;
  null when nothing is recorded) — and compare it with your embedding service's `GetIdentity()` to tell whether the index
  was built with the configured model. sqlite-vec records the identity of its latest write until a database is switched
  with `SwitchEmbeddingAsync` (binding another model before that is not refused, so the record says which table is
  current), and the active space after; Qdrant answers for a `Fixed` collection.
- **Switching to another embedding model (opt-in; plain SQLite, sqlite-vec, PostgreSQL and Qdrant `ModelFingerprint` stores)** — `await context.Indexer.SwitchEmbeddingAsync(nextEmbeddingService, new EmbeddingSwitchOptions { BatchSize = 64 })`
  embeds the stored chunks with the next model into a new embedding space beside the active one (the existing `vectors`
  table stays the space of the model it was written with — no migration; a new space is a table of its own, on PostgreSQL
  with its own `vector(N)` column and the same indexes, created when `AutoMigrate` is on), resumes where an interrupted call stopped, and
  makes the new space active in one transaction once it holds every chunk (writes and deletes made meanwhile included).
  Until you call it, another model is refused as before; afterwards a process still on the previous model gets
  `EmbeddingModelMismatchException` — including the context that ran the switch, so rebuild it with the next embedding
  service. The previous space is kept until `Indexer.DropEmbeddingSpaceAsync(identity)` removes it.
  On sqlite-vec each space is its own `chunk_embeddings_<fingerprint>` vec0 table; refusing the previous model starts with
  the first switch (before it, binding another model still writes into that model's own table), and a next model that
  differs from the active one only in dimension is refused (both would be the same table). On Qdrant (`ModelFingerprint`
  naming) each space is its collection and the alias `{base}_active` names the active one; the same rule applies before
  the first switch, and each build pass reads both collections, so pass a large `BatchSize` there (3,000 chunks at 64 per
  batch took about 4 s). Qdrant has no transactions: a write that read the alias just before the switch can still land
  in the previous collection. Other stores report `IVectorStore.SupportsEmbeddingSpaces == false` and the call throws `NotSupportedException`.
  **Without the right to create tables** (PostgreSQL, a role with `SELECT, INSERT, UPDATE, DELETE`): when the index can be built
  again from its source and the next model has the same dimension, `await context.Indexer.ResetEmbeddingAsync(nextEmbeddingService)`
  discards the vectors and records the next model in one transaction, in the table that is there. Index the documents again afterwards.
- **Re-embedding into a new vector-space revision** — when the embedding library starts computing different vectors for the
  same model id (it reports a new `EmbeddingIdentity.VectorSpaceRevision`), each vector already carries the revision it was
  computed in (`DocumentChunk.VectorSpaceRevision`, set by the indexer). `await context.Indexer.CountVectorsOutsideCurrentSpaceAsync()`
  tells how many are not in the embedder's current revision — 0 means a re-embed finished, even after a restart — and
  `await context.Indexer.ReembedOutsideCurrentSpaceAsync(batchSize)` re-embeds only those, in place, writing each batch before
  the next so a call cut short continues where it stopped. Stores: in-memory, sqlite-vec, plain SQLite, PostgreSQL and Qdrant
  (`IVectorStore.CountVectorsOutsideSpaceAsync` / `GetChunkIdsOutsideSpaceAsync`; the quantized stores and a custom store
  that does not keep revisions answer null). Vectors written before a store kept
  revisions count as outside; an index whose consumer knows the revision it was built in takes it with
  `IVectorStore.AdoptUnrecordedVectorsAsync(revision)` — recorded on every vector without one, nothing re-embedded — so an
  upgrade does not re-embed everything. A writer other than the indexer records the revision with
  `embeddingService.StampVectorSpace(chunks)` after embedding and before its store write.
- **Batch indexing** — `Indexer.IndexBatchAsync(documents, progress, parallelism)`; chunk embeddings go through
  `IEmbeddingService.GenerateEmbeddingsBatchAsync`. A document that cannot be indexed does not stop the batch, and is not
  dropped silently: the others are written, then `BatchIndexingException` names each one left out (`Failures`) and the
  ids written (`IndexedIds`). Always available. Query embeddings are cached per `Retriever`
  (in-process, not configurable).
- **Search result cache** — on by default: `CacheOptions.CacheProvider` is `"Memory"` and
  `CacheOptions.EnableSearchCache` is `true`, so the builder registers an in-memory `ICacheService` and `Retriever`
  caches search results and document lookups; every `Indexer` write invalidates them. How long an entry lives is
  `RetrieverOptions.CacheDuration` (default 10 minutes), set with `WithCacheDuration`. The in-memory cache holds at
  most `CacheOptions.MaxCacheSize` entries (default 1000; `UseMemoryCache(maxCacheSize)`) in its own `MemoryCache`.
  `EnableSearchCache = false` turns the cache off.
- **Reranking** (cross-encoder) — `IReranker.RerankAsync`, registered by `AddLMSupplyReranker` (local, no API key) or
  `AddOpenAICompatibleReranker`. Opt-in per search: `Retriever.SearchAsync(query, new SearchOptions { UseReranker = true })`
  fetches `RerankCandidateCount` candidates (default `TopK × 3`), has the registered reranker order them and returns its
  top `TopK` — `SearchResult.Score` is the rerank score, `RetrievalScore` the one retrieval gave. A registered reranker
  does nothing for a search that does not ask; asking with none registered throws. `RerankOptions.ScoreThreshold`
  is `null` by default (no threshold) and is compared on the reranker's own scale — a logit-scale reranker scores
  relevant documents below zero, so pick the number for the reranker you registered. Both built-in registrations
  answer between 0 and 1: `AddOpenAICompatibleReranker` takes a `ScoreScale` (`Auto` by default — a response with any
  value outside [0, 1] is read as logits and mapped through a sigmoid; `Logit` / `Probability` say it outright), so a
  threshold keeps its meaning whether the endpoint is a hosted API or a llama.cpp server. The reranker reads the whole
  chunk; `SearchOptions.RerankMaxContentLength` (`RerankOptions.MaxContentLength`) cuts each candidate to that many
  characters when you want to bound latency or cost.
- **Graph traversal** — `IGraphTraversalService` (`TraverseBfsAsync`, `TraverseDfsAsync`, `FindShortestPathAsync` (BFS),
  `FindStrongestPathAsync` (Dijkstra), `ComputeChunkImportanceAsync` (PageRank-style)). Registered by the builder.
- **Graph retrieval** — `IGraphChunkRetriever.RetrieveAsync(query, GraphRetrievalOptions)` reads the persisted entity graph
  directly (no index loaded per query): the entities the query names (word runs, plus substrings of CJK/Hangul words, so a
  particle-suffixed «삼성전자의» finds «삼성전자»), the entities up to `MaxHops` around them, and the chunks they were extracted
  from — a chunk that mentions several of the query's entities ranks first. `Filters` scope it like the vector and keyword
  legs. Registered by every graph store registration (`AddSQLiteEntityGraphStore`, `AddPostgresEntityGraph`, `AddNeo4jGraphStore`, and the builder paths that call them).
  **As a hybrid-search leg**: `HybridSearchOptions.GraphOptions = new GraphLegOptions { Partition, MaxHops, Weight }` fuses
  it with the vector and keyword legs under the query's `Filters` (RRF / WeightedSum / RelativeScoreFusion / Maximum);
  rows carry `GraphScore` / `GraphRank`, and `SearchSource` is a flags enum (`Vector | Graph`). See
  [Advanced RAG](./docs/ADVANCED_RAG.md#the-graph-as-a-retrieval-leg-of-a-scoped-hybrid-search).
  **GraphRAG**: opt-in with `ConfigureServices(s => s.AddFullGraphRAG())`, which registers `IGraphRAGService` together
  with the entity graph, Leiden community detection and hierarchical summarization it needs — each a `TryAdd`, so an
  `IEntityGraphService` (or either of the others) you register first is the one it uses. Once the service is registered, `Indexer` builds the graph for
  every indexed document (`IndexingOptions.EnableGraphRAG`: unset = on when registered, `false` skips it).
  `IGraphRAGService.QueryAsync(query, index)` takes a `GraphRAGIndex`: build one with `BuildIndexAsync(chunks)` or
  read one back with `LoadIndexAsync(chunks)` (needs a registered `IGraphStore`). `Retriever.SearchAsync` does not run
  GraphRAG (`SearchOptions.UseGraphRAG = true` throws). A re-build replaces the communities the last build of those chunks persisted
  (`IGraphStore.DeleteCommunitiesAsync`); `IGraphRAGService.ForgetChunksAsync` removes what replaced or deleted chunks left in the graph. Both it and `ReassignChunksAsync` are
  safe beside a concurrent build of the same partition (the store's `RemoveEntityChunksAsync` / `RemapEntityChunksAsync`
  change each entity as one write).
- **Listing the documents a store holds** — `IVectorStore.GetDocumentIdsAsync()` streams each document id once, so a host
  with its own document table can delete what a failed delete left in the index (`docs/GUIDE.md`).
- **Moving a document without re-embedding** — `IVectorStore.ReassignDocumentAsync(oldDocumentId, newDocumentId,
  chunkIdMap, metadataUpdates)`, `IKeywordSearchService.ReassignDocumentAsync` (same arguments) and
  `IGraphRAGService.ReassignChunksAsync` move a document's chunks to a new document id and new chunk ids, keeping the
  stored vectors, for when the ids derive from something that changed (a file path). Always available on every shipped
  store; a stored chunk missing from the map, a non-empty target document or a taken chunk id throws before anything is
  written.
- **AI metadata on indexing** — register your `IMetadataExtractor` (`ConfigureServices`; FluxIndex ships none) and ask for it
  per call with `IndexingOptions.WithAIMetadataExtraction(schema)` (or as a builder default); the result lands in the
  document's `AIExtractedMetadata`. Asking without a registered extractor throws; `Indexer.SupportsAIMetadata` reports it.
- **Vector quantization** — `IVectorQuantizer` (`ScalarQuantizer`, `ProductQuantizer`, `BinaryQuantizer`); opt-in with
  `AddVectorQuantization` or `AddScalarQuantization` / `AddProductQuantization` / `AddBinaryQuantization`, stored by
  `AddSQLiteQuantizedVectorStore` / `AddPostgreSQLQuantizedVectorStore`; searched with `SearchQuantizedAsync`.
  `SearchQuantizedAsync` needs the context's `IVectorStore` to be one of those quantized stores
  (`IQuantizedVectorStore`; `SupportsQuantization` reports it) — register it as the vector store through
  `ConfigureServices(s => s.AddSQLiteQuantizedVectorStore("vectors.db"))` instead of `UseSQLite` + `AddSQLiteStorage`,
  which register the plain store; with a plain store the call throws `InvalidOperationException`.
- **Storage** — builder `Use*` + the package's `Add*Storage()` (`Build()` throws if one is missing): SQLite
  (`UseSQLite`, `AddSQLiteStorage`), PostgreSQL + pgvector (`UsePostgreSQL`, `AddPostgreSQLStorage`), Qdrant (`UseQdrant`,
  `AddQdrantStorage`), Neo4j graph (`UseNeo4j`, `AddNeo4jStorage`). Plain DI: `AddSQLiteVectorStore`,
  `AddPostgreSQLVectorStore`, `AddQdrantVectorStore`, `AddNeo4jGraphStore`. The SQLite store's vector extension ships natives for win-x64, linux-x64, linux-arm64, osx-x64 and osx-arm64; a build for another runtime identifier stops with a message (`FluxIndexSqliteVecPlatformCheck=false` overrides). `SQLiteVecOptions.FallbackToInMemoryOnError` (default on) covers a platform that never had the extension; a store that has already used it never switches to memory - if a later connection cannot load the file (removed by a temp-file cleanup, quarantined) the operation throws `SQLiteVecExtensionLostException` naming the file. Changing `SQLiteVecOptions.VectorDimension` for the same embedding model recreates its vector table when it is empty; when it holds vectors the store throws `SQLiteVecDimensionMismatchException` (both widths) and leaves it as it is. On the builder path the pgvector column size
  (vector store and PostgreSQL semantic cache) is the size of the bound embedding service; plain DI takes it from
  `PostgreSQLOptions.EmbeddingDimensions` (default 1536).
- **Redis cache** — builder `UseRedisCache(connection)` **plus** `AddRedisStorage()`; plain DI `AddRedisCacheStore` /
  `AddRedisSemanticCache`.
- **Semantic cache** (opt-in) — `FluxIndexContext.SearchAsync` answers a query similar to an earlier one from an
  `ISemanticCacheService` without reaching the store. Off unless you turn it on — no storage selector does:
  `WithSemanticCacheOptions(o => o.Provider = "SQLite")` (or `"PostgreSQL"`) with `AddSQLiteStorage()` /
  `AddPostgreSQLStorage()` puts it on the selected store's database; for Redis, `ConfigureServices(s =>
  s.AddRedisSemanticCache(...))` (Provider `"Redis"`, or `"None"` to use whatever is registered). Matching is approximate:
  a query at cosine similarity ≥ `SimilarityThreshold` (0.95 by default) to an earlier one gets that query's results, so
  two different questions can share an answer — within one scope only: a filtered search reads and fills the entries of
  its filter's scope (`FilterScope.Of`), so two tenants asking the same question never share an answer. Every indexer
  write empties it, and `Build()` refuses an opted-in provider nobody registered or two registered caches.
- **Document processing** — PDF/DOCX/TXT via FileFlux (`FluxIndex.Integrations.*`, opt-in):
  `AddFileFluxIntegration` (builder `UseFileFlux`) for parsing and chunking — `FileFluxOptions.EnableMetadataEnrichment` adds AI
  metadata (see «AI metadata on indexing») to each indexed file, and `FileFluxOptions.EnableLlmRefine` (off by default) lets
  FileFlux's LLM refine stage rewrite the text before chunking, here and in the pipeline — `AddDocumentProcessingPipeline` for the
  document processing pipeline — contextual enrichment, QA generation and metadata enrichment run on the services you
  register (`AddFluxIndexFluxImprover` provides the first two); asking for one whose service is missing throws before
  processing, and `GenerateEmbeddings` left unset embeds only when an embedder is configured. LLM chunk enhancement:
  `AddFluxIndexFluxImprover` (FluxImprover over your `ITextCompletionService`: enrichment, contextual enrichment, QA
  generation, RAG evaluation and chunk filtering). Web pages: crawl and chunk them with WebFlux and index the chunks.
- **RAG security** (opt-in) — add `FluxIndex.Integrations.FluxGuard`, register a `FluxGuard.Remote`
  `IRAGSecurityPipeline` and call `services.AddFluxGuardRetrievalGuard()` (or register your own `IRetrievalGuard`);
  every `Retriever` search
  (`SearchAsync` in both forms, `HybridSearchAsync`, `KeywordSearchAsync`, `FindSimilarAsync`, `SearchQuantizedAsync`,
  `SearchWithRerankAsync`) and every context search (`SearchAsync`, `HybridSearchAsync`, `HybridSearchV2Async`,
  `AdaptiveSearchAsync`, `AdaptiveSearchWithStrategyAsync`, `SmallToBigSearchAsync` — primary and context chunks alike)
  drops documents it blocks and hands out sanitized content for ones it sanitizes — cache hits included. Lookups by id
  (`GetDocumentAsync`, `GetChunkAsync`) are not searches and are not guarded.
- **Bring your own models** — `IEmbeddingService` / `ITextCompletionService` ports; `FluxIndex.Providers.LMSupply`
  (local) and `FluxIndex.Providers.OpenAI` (OpenAI-compatible) implement them. Searches embed their query with
  `GenerateQueryEmbeddingAsync` and stored text with `GenerateEmbeddingAsync`, so an asymmetric model can apply its query
  convention (see «Using Custom Embedding Service»). Local embedding, no API key:

  ```csharp
  using FluxIndex.Providers.LMSupply.Extensions;

  builder.ConfigureServices(s => s.AddLMSupplyEmbedding("default"));          // model id
  builder.ConfigureServices(s => s.AddLMSupplyEmbedding(o =>                  // LMSupplyEmbeddingOptions
  {
      o.ModelId = "default";
      o.WarmUpOnStart = true;    // load at host start instead of first use (Generic Host)
  }));
  ```
- **Vector-space revision** — `EmbeddingIdentity.VectorSpaceRevision` reports what the LMSupply loader actually did
  for the query and passage paths (`RetrievalVectorSpaceRevision`; a change to `EmbedAsync` alone does not move it)
  (store it next to your vectors, compare on the next load; informational by default); opt in with
  `LMSupplyEmbeddingOptions.UseVectorSpaceRevision` to fold it into the fingerprint that names the collection — the
  value is read from the cached model files at host start, so the model still loads lazily.
- **Query and passage prefixes (LMSupply)** — a model that declares them (E5 `entry`/`multilingual-e5-large`: `query: `/`passage: `;
  nomic: `search_query: `/`search_document: `) gets its passage prefix on stored text and its query prefix on searches.
  Such a model's identity revision carries `prefixed` (`LMSupplyEmbeddingService.PrefixedRevisionMarker`), so its
  vectors go to a new collection rather than mixing with unprefixed ones written before 0.69.0 — re-index once.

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
morphological analyzer. On Korean MIRACL (43,293 passages) it scores nDCG@10 0.408 against 0.290 for
whole words. `WordTextAnalyzer` keeps every whitespace-delimited word as one term (the default
before 0.93.0); register it, or your own analyzer, to change what a term is:

```csharp
services.AddSingleton<ITextAnalyzer>(WordTextAnalyzer.Instance);   // before AddSQLiteKeywordSearch / AddPostgreSQLKeywordSearch
```

The index records the analyzer's `Identity` (`fluxindex.cjk-bigram/1`, `fluxindex.word/1`). Opened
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
would produce different terms.
The in-memory `BM25SparseRetriever` fallback and the sqlite-vec store's native FTS5 leg have their
own tokenization and are not affected.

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
