# FluxIndex features

What each feature does, the entry point and how to turn it on. The [README](../README.md#key-features) has the one-line list.
"Builder" is `FluxIndexContext.CreateBuilder()`.

## Hybrid search

`IHybridSearchService`; `SearchOptions.UseHybridSearch` (unset = on whenever the
service is registered). The builder registers `HybridSearchService` by default; a storage package's persistent keyword
index replaces the in-memory BM25 leg. Over a Qdrant store without the builder: `AddQdrantWithHybridSearch` registers the same service. Fusion: set
`HybridSearchOptions.FusionMethod`/`VectorWeight`/`SparseWeight` (from the SDK: `SearchOptions.FusionMethod`/`VectorWeight`/
`KeywordWeight`/`RrfK` on `Retriever.SearchAsync`) and they are used as given; leave any unset and the service chooses it per query (Dynamic Alpha Tuning with `EnableDynamicAlphaTuning`, otherwise a query heuristic).
Each leg brings `CandidateCount` candidates to the fusion (default 100; `SearchOptions.HybridCandidateCount` from the SDK) whatever
`MaxResults`/`TopK` asks for, so a longer list keeps the order of a shorter one; asking for more than that widens the legs and can
change it. The sqlite-vec store's own fusion (`INativeHybridSearch`) brings 100 too, without an option.
Neither leg's own hits fall far: a leg's hit of rank r stands at position 5 × r at the latest, so an exact keyword match the vector leg missed
is among the first five. `KeepLegHitsWithin` (on `HybridSearchOptions` and the SDK's `SearchOptions`) changes the 5; 0 orders by the fused score
alone. A leg of weight 0 has no such claim, and the sqlite-vec store's own fusion always uses 5.
**Asking for fewer than five results**: with `MaxResults`/`TopK` below `KeepLegHitsWithin` the promised position lies past the end of the list, and the
exact match can be missing from it. Lower `KeepLegHitsWithin` to the number of results or less (`TopK = 3, KeepLegHitsWithin = 3`). It is not lowered for you,
because that would change the order of the first results with their number, and a lower value costs prose ([measured](QUALITY-BENCHMARKS.md)). A
single result cannot hold the first hit of both legs, whatever the value: ask for two or more.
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

## Any `Microsoft.Extensions.AI` embedding generator

Builder `UseEmbeddingGenerator(documents, queries)` (or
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

## Embedding a chunk with its headings

Opt-in: `FluxIndexContext.CreateBuilder().EmbedHeadings()`, or `services.AddHeadingEmbedding()` after the embedding service is
registered. Each chunk is embedded as its title and heading path (metadata `title`, `heading_path`), an empty line, then the chunk; what
the chunk already holds is left out, and so is a title that is the file name. The stored and returned text stays the chunk alone, and
queries are embedded as before. It helps where many documents have one shape (a leaflet for each product, a report for each
week): their later chunks do not say which document they are from, so their vectors are all but the same.
On 480 made-up chunks of such leaflets, vector search alone had the right chunk among the first five for 5 % of the questions without it and for all of them
with it; on Korean Wikipedia passages (MIRACL-ko, 4,473 passages) nDCG@10 went from 0.791 to 0.785, which is within chance. Hence off by default.

- **An existing index** is another vector space: `GetIdentity()` carries the revision `headings-1`, so a store refuses or separates the
  two as it does two models. On a context built without the setting,
  `await context.Indexer.SwitchEmbeddingAsync(new HeadingEmbeddingService(embedder))` moves the index in place from the stored chunks
  (stores as in the next section); then build the context with `EmbedHeadings()`.
- **Metadata changed later** does not change a vector: index a document again when its title or headings change.
- **A writer that embeds chunks itself** has to embed `embeddingService.GetChunkText(chunk)` instead of `chunk.Content`. The indexer, the
  FileFlux pipeline and GraphRAG do. Do not turn the setting on together with a writer that does not: its vectors would be recorded as
  something they are not.
- **Wrap last**: a service of your own around `HeadingEmbeddingService` hides it from `GetChunkText`.

## Switching to another embedding model

Opt-in, on the plain SQLite, sqlite-vec, PostgreSQL and Qdrant (`ModelFingerprint` naming) stores.
`await context.Indexer.SwitchEmbeddingAsync(nextEmbeddingService, new EmbeddingSwitchOptions { BatchSize = 64 })`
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

## Re-embedding into a new vector-space revision

When the embedding library starts computing different vectors for the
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

## Batch indexing

`Indexer.IndexBatchAsync(documents, progress, parallelism)`; chunk embeddings go through
`IEmbeddingService.GenerateEmbeddingsBatchAsync`. A document that cannot be indexed does not stop the batch, and is not
dropped silently: the others are written, then `BatchIndexingException` names each one left out (`Failures`) and the
ids written (`IndexedIds`). Always available. Query embeddings are cached per `Retriever`
(in-process, not configurable).

## Search result cache

On by default: `CacheOptions.CacheProvider` is `"Memory"` and
`CacheOptions.EnableSearchCache` is `true`, so the builder registers an in-memory `ICacheService` and `Retriever`
caches search results and document lookups; every `Indexer` write invalidates them. How long an entry lives is
`RetrieverOptions.CacheDuration` (default 10 minutes), set with `WithCacheDuration`. The in-memory cache holds at
most `CacheOptions.MaxCacheSize` entries (default 1000; `UseMemoryCache(maxCacheSize)`) in its own `MemoryCache`.
`EnableSearchCache = false` turns the cache off.

## Reranking

`IReranker.RerankAsync`, registered by `AddLMSupplyReranker` (local, no API key) or
`AddOpenAICompatibleReranker`. Opt-in per search: `Retriever.SearchAsync(query, new SearchOptions { UseReranker = true })`
fetches `RerankCandidateCount` candidates (default `TopK × 3`), has the registered reranker order them and returns its
top `TopK` — `SearchResult.Score` is the rerank score, `RetrievalScore` the one retrieval gave. A registered reranker
does nothing for a search that does not ask; asking with none registered throws. `RerankOptions.ScoreThreshold`
is `null` by default (no threshold) and is compared on the reranker's own scale — a logit-scale reranker scores
relevant documents below zero, so pick the number for the reranker you registered. Both built-in registrations
answer between 0 and 1: `AddOpenAICompatibleReranker` takes a `ScoreScale` (`Auto` by default — a response with any
value outside [0, 1] is read as logits and mapped through a sigmoid; `Logit` / `Probability` say it outright), so a
threshold keeps its meaning whether the endpoint is a hosted API or a llama.cpp server. The reranker reads the headings
the chunk sits under (`heading_path` in its metadata, those the chunk already holds left out) and then the whole chunk, because later
chunks carry no title or date of their own; the returned content is unchanged and `SearchOptions.RerankIncludeHeadings = false`
(`RerankOptions.IncludeHeadings`) turns it off. A reranker of your own that does not extend `RerankerBase` gets the same text from
`RankText.Compose(content, metadata)`. `SearchOptions.RerankMaxContentLength` (`RerankOptions.MaxContentLength`) cuts each candidate to that many
characters when you want to bound latency or cost.

## Graph traversal

`IGraphTraversalService` (`TraverseBfsAsync`, `TraverseDfsAsync`, `FindShortestPathAsync` (BFS),
`FindStrongestPathAsync` (Dijkstra), `ComputeChunkImportanceAsync` (PageRank-style)). Registered by the builder.

## Graph retrieval

`IGraphChunkRetriever.RetrieveAsync(query, GraphRetrievalOptions)` reads the persisted entity graph
directly (no index loaded per query): the entities the query names (word runs, plus substrings of CJK/Hangul words, so a
particle-suffixed «삼성전자의» finds «삼성전자»), the entities up to `MaxHops` around them, and the chunks they were extracted
from — a chunk that mentions several of the query's entities ranks first. `Filters` scope it like the vector and keyword
legs. Registered by every graph store registration (`AddSQLiteEntityGraphStore`, `AddPostgresEntityGraph`, `AddNeo4jGraphStore`, and the builder paths that call them).
**As a hybrid-search leg**: `HybridSearchOptions.GraphOptions = new GraphLegOptions { Partition, MaxHops, Weight }` fuses
it with the vector and keyword legs under the query's `Filters` (RRF / WeightedSum / RelativeScoreFusion / Maximum);
rows carry `GraphScore` / `GraphRank`, and `SearchSource` is a flags enum (`Vector | Graph`). See
[Advanced RAG](ADVANCED_RAG.md#the-graph-as-a-retrieval-leg-of-a-scoped-hybrid-search).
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

## Listing the documents a store holds

`IVectorStore.GetDocumentIdsAsync()` streams each document id once, so a host
with its own document table can delete what a failed delete left in the index (`docs/GUIDE.md`).

## Moving a document without re-embedding

`IVectorStore.ReassignDocumentAsync(oldDocumentId, newDocumentId,
chunkIdMap, metadataUpdates)`, `IKeywordSearchService.ReassignDocumentAsync` (same arguments) and
`IGraphRAGService.ReassignChunksAsync` move a document's chunks to a new document id and new chunk ids, keeping the
stored vectors, for when the ids derive from something that changed (a file path). Always available on every shipped
store; a stored chunk missing from the map, a non-empty target document or a taken chunk id throws before anything is
written.

## AI metadata on indexing

Register your `IMetadataExtractor` (`ConfigureServices`; FluxIndex ships none) and ask for it
per call with `IndexingOptions.WithAIMetadataExtraction(schema)` (or as a builder default); the result lands in the
document's `AIExtractedMetadata`. Asking without a registered extractor throws; `Indexer.SupportsAIMetadata` reports it.

## Vector quantization

`IVectorQuantizer` (`ScalarQuantizer`, `ProductQuantizer`, `BinaryQuantizer`); opt-in with
`AddVectorQuantization` or `AddScalarQuantization` / `AddProductQuantization` / `AddBinaryQuantization`, stored by
`AddSQLiteQuantizedVectorStore` / `AddPostgreSQLQuantizedVectorStore`; searched with `SearchQuantizedAsync`.
`SearchQuantizedAsync` needs the context's `IVectorStore` to be one of those quantized stores
(`IQuantizedVectorStore`; `SupportsQuantization` reports it) — register it as the vector store through
`ConfigureServices(s => s.AddSQLiteQuantizedVectorStore("vectors.db"))` instead of `UseSQLite` + `AddSQLiteStorage`,
which register the plain store; with a plain store the call throws `InvalidOperationException`. A product quantizer
is trained once: the quantized stores keep its codebook (`IQuantizedVectorStore.LoadQuantizerAsync`).

## Storage

Builder `Use*` + the package's `Add*Storage()` (`Build()` throws if one is missing): SQLite
(`UseSQLite`, `AddSQLiteStorage`), PostgreSQL + pgvector (`UsePostgreSQL`, `AddPostgreSQLStorage`), Qdrant (`UseQdrant`,
`AddQdrantStorage`), Neo4j graph (`UseNeo4j`, `AddNeo4jStorage`). Plain DI: `AddSQLiteVectorStore`,
`AddPostgreSQLVectorStore`, `AddQdrantVectorStore`, `AddNeo4jGraphStore`. The SQLite store's vector extension ships natives for win-x64, linux-x64, linux-arm64, osx-x64 and osx-arm64; a build for another runtime identifier stops with a message (`FluxIndexSqliteVecPlatformCheck=false` overrides). `SQLiteVecOptions.FallbackToInMemoryOnError` (default on) covers a platform that never had the extension; a store that has already used it never switches to memory - if a later connection cannot load the file (removed by a temp-file cleanup, quarantined) the operation throws `SQLiteVecExtensionLostException` naming the file. Changing `SQLiteVecOptions.VectorDimension` for the same embedding model recreates its vector table when it is empty; when it holds vectors the store throws `SQLiteVecDimensionMismatchException` (both widths) and leaves it as it is. On the builder path the pgvector column size
(vector store and PostgreSQL semantic cache) is the size of the bound embedding service; plain DI takes it from
`PostgreSQLOptions.EmbeddingDimensions` (default 1536).

**Deleted text on SQLite.** A delete or a replace overwrites the text, the words in the keyword and full-text indexes and
the vector it removes (`SQLiteOptions.SecureDelete`, on by default; `false` makes small deletes on sqlite-vec faster and leaves
the text readable in the file). Two things are left to the application, because they take time: `SQLiteMaintenance.CheckpointAsync(connectionString)`
empties the `-wal` file, where recent pages stay until SQLite reuses it, and `SQLiteMaintenance.PurgeDeletedContentAsync(connectionString)`
rewrites a database once to remove what versions before 0.118 left in it. Both cover everything in that file; the entity graph
of `UseSQLite` has a file of its own (`<name>-entitygraph.db`).

## Redis cache

Builder `UseRedisCache(connection)` **plus** `AddRedisStorage()`; plain DI `AddRedisCacheStore` /
`AddRedisSemanticCache`.

## Semantic cache

Opt-in. `FluxIndexContext.SearchAsync` answers a query similar to an earlier one from an
`ISemanticCacheService` without reaching the store. Off unless you turn it on — no storage selector does:
`WithSemanticCacheOptions(o => o.Provider = "SQLite")` (or `"PostgreSQL"`) with `AddSQLiteStorage()` /
`AddPostgreSQLStorage()` puts it on the selected store's database; for Redis, `ConfigureServices(s =>
s.AddRedisSemanticCache(...))` (Provider `"Redis"`, or `"None"` to use whatever is registered). Matching is approximate:
a query at cosine similarity ≥ `SimilarityThreshold` (0.95 by default) to an earlier one gets that query's results, so
two different questions can share an answer — within one scope only: a filtered search reads and fills the entries of
its filter's scope (`FilterScope.Of`), so two tenants asking the same question never share an answer. Every indexer
write empties it, and `Build()` refuses an opted-in provider nobody registered or two registered caches.

## Document processing

PDF/DOCX/TXT via FileFlux (`FluxIndex.Integrations.*`, opt-in):
`AddFileFluxIntegration` (builder `UseFileFlux`) for parsing and chunking — `FileFluxOptions.EnableMetadataEnrichment` adds AI
metadata (see [AI metadata on indexing](#ai-metadata-on-indexing)) to each indexed file, and `FileFluxOptions.EnableLlmRefine` (off by default) lets
FileFlux's LLM refine stage rewrite the text before chunking, here and in the pipeline — `AddDocumentProcessingPipeline` for the
document processing pipeline — contextual enrichment, QA generation and metadata enrichment run on the services you
register (`AddFluxIndexFluxImprover` provides the first two); asking for one whose service is missing throws before
processing, and `GenerateEmbeddings` left unset embeds only when an embedder is configured. LLM chunk enhancement:
`AddFluxIndexFluxImprover` (FluxImprover over your `ITextCompletionService`: enrichment, contextual enrichment, QA
generation, RAG evaluation and chunk filtering). Web pages: crawl and chunk them with WebFlux and index the chunks.

## RAG security

Opt-in: add `FluxIndex.Integrations.FluxGuard`, register a `FluxGuard.Remote`
`IRAGSecurityPipeline` and call `services.AddFluxGuardRetrievalGuard()` (or register your own `IRetrievalGuard`);
every `Retriever` search
(`SearchAsync` in both forms, `HybridSearchAsync`, `KeywordSearchAsync`, `FindSimilarAsync`, `SearchQuantizedAsync`,
`SearchWithRerankAsync`) and every context search (`SearchAsync`, `HybridSearchAsync`, `HybridSearchV2Async`,
`AdaptiveSearchAsync`, `AdaptiveSearchWithStrategyAsync`, `SmallToBigSearchAsync` — primary and context chunks alike)
drops documents it blocks and hands out sanitized content for ones it sanitizes — cache hits included. Lookups by id
(`GetDocumentAsync`, `GetChunkAsync`) are not searches and are not guarded.

## Bring your own models

`IEmbeddingService` / `ITextCompletionService` ports; `FluxIndex.Providers.LMSupply`
(local) and `FluxIndex.Providers.OpenAI` (OpenAI-compatible) implement them. Searches embed their query with
`GenerateQueryEmbeddingAsync` and stored text with `GenerateEmbeddingAsync`, so an asymmetric model can apply its query
convention (see [Using Custom Embedding Service](../README.md#using-custom-embedding-service)). Local embedding, no API key:

```csharp
using FluxIndex.Providers.LMSupply.Extensions;

builder.ConfigureServices(s => s.AddLMSupplyEmbedding("default"));          // model id
builder.ConfigureServices(s => s.AddLMSupplyEmbedding(o =>                  // LMSupplyEmbeddingOptions
{
    o.ModelId = "default";
    o.WarmUpOnStart = true;    // load at host start instead of first use (Generic Host)
}));
```

## Vector-space revision

`EmbeddingIdentity.VectorSpaceRevision` reports what the LMSupply loader actually did
for the query and passage paths (`RetrievalVectorSpaceRevision`; a change to `EmbedAsync` alone does not move it)
(store it next to your vectors, compare on the next load; informational by default); opt in with
`LMSupplyEmbeddingOptions.UseVectorSpaceRevision` to fold it into the fingerprint that names the collection — the
value is read from the cached model files at host start, so the model still loads lazily.

## Query and passage prefixes

A model that declares them (E5 `entry`/`multilingual-e5-large`: `query: `/`passage: `;
nomic: `search_query: `/`search_document: `) gets its passage prefix on stored text and its query prefix on searches.
Such a model's identity revision carries `prefixed` (`LMSupplyEmbeddingService.PrefixedRevisionMarker`), so its
vectors go to a new collection rather than mixing with unprefixed ones written before 0.69.0 — re-index once.
