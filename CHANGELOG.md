# Changelog

All notable changes to FluxIndex packages are documented here.
Follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) conventions.

---

## [Unreleased]

### Changed
- **Breaking (observed result): `RAGEvaluationResult.PassesThreshold` is false when the answer holds an unsupported claim**, as the faithfulness check itself is
  since FluxImprover 0.28. It judged by the share of supported claims, so an answer with one wrong sentence in four passed 0.7. Migration: allow some with
  `EvaluationOptions.MaxUnsupportedClaims`, or set it to null to judge by the share alone.
- **`KeepLegHitsWithin` says what it does not promise: with fewer results than its value (default 5) an exact keyword match can be missing from them.** For
  `TopK = 3` set it to 3 or less. Documentation only; the order of results is as before.

### Dependencies
- Re-pinned sibling package(s) `FluxGuard.Remote` 0.33.0 -> 0.34.0.
- Re-pinned sibling package(s) `FluxImprover` 0.27.0 -> 0.28.0.
- Re-pinned sibling package(s) `FileFlux` 0.80.0 -> 0.81.0.
- Re-pinned sibling package(s) `FileFlux` 0.81.0 -> 0.82.0, `LMSupply.Embedder` 0.148.0 -> 0.149.0, `LMSupply.Generator` 0.148.0 -> 0.149.0, `LMSupply.Reranker` 0.148.0 -> 0.149.0.

---

## [0.124.0] - 2027-01-01

### Added
- **A chunk can be embedded with its title and headings while its stored text stays the chunk**: builder `EmbedHeadings()`, `services.AddHeadingEmbedding()` or
  `HeadingEmbeddingService` around an embedder. Off by default. For documents of one shape, whose chunks do not say which document they are from. The
  embedding identity records it, so an index built without it is refused or kept apart; `Indexer.SwitchEmbeddingAsync` moves one in place. A writer that embeds
  chunks itself asks `embeddingService.GetChunkText(chunk)` for the text.

### Changed
- **Breaking by observation: chunks indexed through the FileFlux integration carry `file_name` and `heading_path`**, the names the keyword leg reads
  (`KeywordFieldOptions.FileNameKey`, `HeadingPathKey`), in place of `fileName` and `ff_heading_path`. A search on the file name found nothing in such chunks, and
  a heading field added to `KeywordFieldOptions` stayed empty. `MetadataHelper.StandardKeys.FileName` is `file_name` too. **Migration**: read and filter by the new
  names, and index the files again.

### Fixed
- **`UseFileFlux()` and `AddFileFluxIntegration()` work without an `ITextCompletionService`.** Indexing a file failed because the adapter to that service was
  registered whether or not there was one. Files are now parsed, chunked and indexed, with no LLM step.

### Dependencies
- Re-pinned sibling package(s) `FileFlux` 0.79.0 -> 0.80.0. It cuts chunks at word boundaries and gives `title` the document's own title, not the
  file name: index files again to get both.

---

## [0.123.0] - 2027-01-01

### Added
- **`HybridSearchOptions.KeepLegHitsWithin`** (`SearchOptions.KeepLegHitsWithin` from the SDK) says how far down a leg's own hits may fall in a hybrid
  search; default 5, 0 turns it off. `HybridFusion.Rank` applies it to rows you fused yourself.

### Changed
- **Breaking by observation: a hybrid search keeps the first hits of each leg near the top.** A leg's hit of rank r now stands at position 5 × r at the
  latest. Where rows read alike (table rows, records, part numbers) the exact keyword match that the vector leg missed sank under rows both legs held, since
  0.118 brought 100 candidates a leg: in a made-up set of 2,400 table rows the row asked for by its number was among the first five for 51 % of the
  questions and is now for all of them. On prose nDCG@10 changes by −0.006 (MIRACL-ko) to +0.002 (SciFact). A row moved up reports the fused score of
  the best row it now stands before. The sqlite-vec store's own fusion does the same. **Migration**: none needed; set `KeepLegHitsWithin` to 0 for the
  former order. `HybridFusion.Fuse` with priors has one more optional parameter, so code that calls it must be compiled again.

### Dependencies
- Re-pinned sibling package(s) `FileFlux` 0.78.0 -> 0.79.0.
- Re-pinned sibling package(s) `LMSupply.Embedder` 0.147.0 -> 0.148.0, `LMSupply.Generator` 0.147.0 -> 0.148.0, `LMSupply.Reranker` 0.147.0 -> 0.148.0.

---

## [0.122.0] - 2026-12-31

### Added
- **`KeywordFieldOptions.HeadingPathKey`** names the metadata key of the headings a chunk sits under, to score beside `title` and `file_name` when documents
  share one shape; the README shows the set.

### Changed
- **Breaking by observation: a reranker reads the headings a chunk sits under before the chunk.** Later chunks carry no title or date, so the chunks of
  documents of one shape read alike and the right one could not be put first. Headings the chunk already holds are left out, chunks without
  `heading_path` and the returned content are unchanged. **Migration**: rerank scores of chunks with headings change, so set a score threshold again, or set
  `SearchOptions.RerankIncludeHeadings` (`RerankOptions.IncludeHeadings`) to `false`. A reranker that does not extend `RerankerBase` can use `RankText.Compose`.
- **A keyword search in a large PostgreSQL index reads a common word's postings without visiting the table.** The primary keys of `bm25_postings` and
  `bm25_field_postings` now hold the columns the ranking reads. On 3 million passages the median search took about 0.7 s instead of 2 s; writing took the same
  time in our measurement and the key is about 13 % larger. New indexes get it. An existing index keeps its key and works as before, with one
  information line in the log; the guide has the statements that rebuild it while the index stays in use.

### Dependencies
- Re-pinned sibling package(s) `LMSupply.Embedder` 0.146.0 -> 0.147.0, `LMSupply.Generator` 0.146.0 -> 0.147.0, `LMSupply.Reranker` 0.146.0 -> 0.147.0.
- Re-pinned `StackExchange.Redis` 3.4.35 -> 3.6.0, `Qdrant.Client` 1.20.0 -> 1.21.0, `Spectre.Console` 0.57.2 -> 0.58.0 (`FluxIndex.CLI`).
- Re-pinned sibling package(s) `FileFlux` 0.77.0 -> 0.78.0.

---

## [0.121.0] - 2026-12-30

### Changed
- **Breaking by observation: a name in Latin letters counts in a Korean, Japanese or Chinese question.** `Lovell은 어디에 쓰나요` put passages that say
  `어디에 쓰나요` before the one that holds the name. A word of another script of three letters or more now counts three times beside Korean, Japanese or
  Chinese, as a term with a digit already did. A name that stands in one passage came first in 5 to 58 % of questions and now does in 93 to 100 %, on seven public
  sets in the three languages; the ranking of their ordinary questions did not measurably fall. Keyword scores of such questions change, so set a `MinScore` of
  your own again; indexes stay as they are.

### Fixed
- **Keyword search on a large PostgreSQL store takes a third of the time, with or without a metadata filter.** A search read every posting of every query term
  into the application, or tested each against a filter that accepted most of the store. The database now ranks and sends only the best chunks; the results and
  their scores are the same. 216,465 chunks, 40 questions, 50 results: median 441 to 145 ms without a filter, 568 to 145 ms with one that accepts nearly
  everything and 126 to 55 ms with a narrow one; the application's processor time from 354 to 75 ms and from 428 to 30 ms
  on the first two. A search for more than 5,000 results reads the postings as before.
- **Graph search finds an entity whose name is spelled with other forms of the same characters.** An entity from a text with decomposed Hangul (macOS file names,
  some PDFs) or full-width letters was stored under that spelling: a question in the usual spelling did not find it, and a second document in the usual spelling
  added a second entity. `EntityGraphService` and `DocumentEnrichmentPipeline` now store `NormalizedName` in Unicode form KC, lower-cased, and `IGraphChunkRetriever`
  and `IGraphStore.GetEntitiesByNameAsync` look a name up in that form too. A graph already stored keeps its names: each is still found by its own spelling, and an
  entity takes the new form, with its id, when a build meets it again in the spelling it was stored from.
- **`DocumentEnrichmentPipeline.BuildGraphDataAsync` keeps every chunk of an entity.** Two chunks that spelled one name with different casing became one entity that
  listed only the chunks of one spelling.

## [0.120.0] - 2026-12-29

### Changed
- **Breaking by observation: an index the built-in analyzers made is re-tokenized once.** Their `Identity` is now `fluxindex.cjk-bigram/2` and
  `fluxindex.word/2`. The first open starts it in the background, from the stored text and without embedding anything; a chunk whose terms stay the same is read
  and not written. Until it completes an index finds only part by keyword: await `IKeywordSearchService.WaitForMaintenanceAsync()` where that matters.
  43,293 passages took about a minute on SQLite.

### Fixed
- **Keyword search finds decomposed Hangul and full-width letters.** `생산 계획` did not find a text that held the same word decomposed, as macOS file names and
  some PDFs do; a decomposed question could find an unrelated text, and `ABC-1234` did not find `ＡＢＣ－１２３４`. `CjkBigramTextAnalyzer`, `WordTextAnalyzer` and the
  in-memory `BM25SparseRetriever` bring text and question to Unicode form KC first. Stored text is unchanged. An index `BM25SparseRetriever` saved to a file keeps
  its old terms until its chunks are indexed again. Under `InvariantGlobalization` (the default of Alpine images) .NET cannot compose text and nothing changes.
- **Text cut in the middle of a character** (half a surrogate pair) is indexed by the words around it.

### Dependencies
- Re-pinned sibling package `FileFlux` 0.76.0 -> 0.77.0.

## [0.119.0] - 2026-12-29

### Changed
- **Breaking by observation: a Korean question is weighed by its words, and a number in it counts.** The default analyzer cuts a word into pairs of
  characters, and each pair counted in full: in `A-1234가 뜨면 어떻게 하나요` the words around the number outweighed it, and the passage with the number was
  not found. The pairs of a word now count 1/√n each, and beside Korean, Japanese or Chinese a term with a digit counts three times. Keyword scores of such
  questions change, so a `MinScore` chosen on them has to be looked at again; questions in Latin script score as before. The index stays as it is.
- **Breaking: `ChunkAssessmentResult` carries one `Score`, with `ScoreSource` (the model, or text rules) and `ModelFailure`** (`FluxIndex.Integrations.FluxImprover`).
  FluxImprover 0.27.0 has no self-reflection and critic stages any more; they never called a model. Migration: read `Score` instead of `InitialScore`,
  `ReflectionScore`, `CriticScore` and `FinalScore`; `Confidence`, `Suggestions` and `Reasoning` have no successor. A bar tuned on the old scores has to be set anew.
- **Breaking: `RAGEvaluationResult.OverallScore` is `double?`**: the average of the metrics that were judged, `null` when none was. A metric the model did not
  judge counted as 0. `IsEvaluated` says whether all three are in it; `PassesThreshold` is false when one is missing. Migration: leave results with
  `IsEvaluated == false` out of an average over a test set, or ask again.

### Added
- **`ITextAnalyzer.AnalyzeQuery`** gives the terms of a question with their weights (`QueryTerm`). An analyzer that does not implement it weighs every term 1;
  one that wraps `CjkBigramTextAnalyzer` has to pass the call on to keep the weights.

### Fixed
- **A local reranker model reads as much of a long passage as it can.** A passage over the model's limit was cut by characters and the whole list was scored
  again, the other passages cut to the same length with it. LMSupply 0.146.0 cuts only the passage that is too long, counted in tokens, and a GGUF reranker
  reads up to 8,192 tokens instead of 512. Scores of long passages change.

### Dependencies
- `LMSupply.Embedder`, `LMSupply.Generator`, `LMSupply.Reranker` 0.145.0 -> 0.146.0.
- Re-pinned sibling package(s) `FluxGuard.Remote` 0.32.0 -> 0.33.0, `FluxImprover` 0.26.1 -> 0.27.0.

## [0.118.0] - 2026-12-28

### Added
- **A product quantizer is trained once.** The SQLite and PostgreSQL quantized stores keep its codebook beside the copies made with it, and a restarted app takes it for its searches and writes; before, quantized search did not work until the quantizer was trained again, and then compared new codes with old ones that meant something else. `IQuantizedVectorStore.LoadQuantizerAsync` loads it explicitly and says whether training is needed; `ICodebookQuantizer` is the interface for a quantizer of your own. With `AutoMigrate` off on PostgreSQL, create `fluxindex_quantizer_codebooks` (see `docs/REFERENCE.md`).

- **`SQLiteMaintenance` clears a database file of deleted content.** `CheckpointAsync` empties the write-ahead log, when the application chooses to; `PurgeDeletedContentAsync` rewrites the file once and removes what earlier versions left in it. Both say whether another connection kept the log from being emptied.

- **`HybridSearchOptions.CandidateCount` and `SearchOptions.HybridCandidateCount`** set how many candidates each leg of a hybrid search brings to the fusion, apart from how many results are returned.

### Changed
- **Breaking by observation: a hybrid search ranks 100 candidates a leg, whatever number of results is asked for.** The number of results was also the number of candidates, so `TopK = 10` and `TopK = 50` gave the first ten in a different order, and the usual `TopK = 10` ranked worst. nDCG@10 for ten results goes from 0.678 to 0.726 on MIRACL-ko and rises on the three other sets measured (`docs/QUALITY-BENCHMARKS.md`). Scores change, and `Legs` reports up to 100 rows a leg. More than 100 results still widens the legs. The sqlite-vec store's own fusion (`INativeHybridSearch`) does the same. A search takes longer for it: about 11 to 16 % at the median on sqlite-vec and 27 ms on PostgreSQL, over 43,293 passages. **Migration**: none needed; `CandidateCount = 10` (`HybridCandidateCount` in the SDK) gives the ranking of before for ten results.
- **Breaking by observation: product-quantized copies made with another codebook are not searched.** After training again, and for copies written by an earlier version, run `VectorQuantizationMigrationService.MigrateAllAsync` once; until then a search with rerank answers from the full vectors and a warning names how many copies were left out. Scalar and binary quantization are not affected.

### Fixed
- **Deleted text no longer stays in a SQLite database file.** A deleted or replaced chunk was gone from every search, but its text, its words in the full-text index and its vector could still be read from the file. They are overwritten now, in every SQLite store, the keyword index, the graph and the semantic cache. **An existing database keeps what it has until `SQLiteMaintenance.PurgeDeletedContentAsync` has run once.** On sqlite-vec, deleting one document of 20 chunks takes about 0.3 s instead of 0.05 s; large deletes take about what they did. `SQLiteOptions.SecureDelete = false` gives the old behavior. The full-text index of a store that this version has opened needs SQLite 3.42 or later to be read by other tools.
- **Storing a chunk again with the same text, or changing only its metadata, no longer re-indexes its words** in the sqlite-vec store's full-text index.

### Documentation
- **The README lists each feature in one line; the details are in `docs/FEATURES.md`.**
- **`docs/QUALITY-BENCHMARKS.md` compares keyword search with Lucene on the same passages and gives Recall@100, and `benchmarks/retrieval` holds the programs that produce the numbers.** With a Korean morphological analyzer Lucene ranks better than the built-in keyword index.

### Dependencies
- Re-pinned sibling package(s) `FileFlux` 0.74.0 -> 0.76.0.

## [0.117.1] - 2026-12-24

### Fixed
- **Deleting many chunks from a SQLite (sqlite-vec) store costs what is deleted, not its square.** Since 0.117.0 every deleted chunk read the whole metadata index, and a delete inside a transaction slowed down further as it went on, so clearing 20,000 chunks took a minute or more while every other write waited. It takes about 11 s on a machine where 5,000 take 4 s. Updates that change metadata gain the same way. A store that 0.117.0 opened gets the corrected triggers when it is opened; the index is not rebuilt.

## [0.117.0] - 2026-12-24

### Added
- **`FluxIndex.Storage.SQLite` and `FluxIndex.Storage.PostgreSQL` have a `net11.0` target that brings EF Core 11.** EF Core 11 exists for .NET 11 only, and the packages listed the EF Core 10 providers for every app. A .NET 11 app that used EF Core 11 itself got a mix of the two, and the SQLite store failed on first use with a `MissingMethodException`. Apps on .NET 10 keep EF Core 10. **Breaking for a `net11.0` app that stays on EF Core 10**: these packages now move it to 11. **Migration**: update the EF Core packages you reference to 11; a direct reference to `Microsoft.EntityFrameworkCore.Sqlite` 11 that worked around this can go.
- **`MetadataFilterMatcher.RequiredValues`** gives, for each filter entry, the key and the values a match must hold, so a custom `IVectorStore` can resolve a scope by one key before it compares any row.

### Changed
- **A vector search with a narrow metadata filter on SQLite (sqlite-vec) costs what its scope costs, not what the store costs.** An equality or any-of filter that allows at most half the store is resolved to its chunks through an index before any vector is measured. Over 60,000 chunks of 384 dimensions, a scope of 30 went from 1.6 s to 2 ms, one of 1,000 from 1.4 s to 0.1 s, one of 12,000 from 1.4 s to 0.2 s; a `document_id` scope gains the same way. Results are the same. The index is a table, `vector_chunk_metadata`, that triggers on `vector_chunks` keep current. An existing store builds it when it is opened (about 4 s for 60,000 chunks, once); it added about a fifth to the size of that database and to the time a batch takes to store.
- **New sqlite-vec tables keep 64 vectors per block instead of 1,024**, which makes reading a vector by its id about six times cheaper. Existing tables keep theirs and need no change; `chunk_size=…` in `SQLiteVecOptions.VecTableOptions` sets another value.
- **Breaking: a quantizer needs no dimension, and product quantization cuts a vector into parts of 8 dimensions.** `QuantizationOptions.Dimension` was 1536 unless set, so a quantizer refused the embeddings of any model of another size. It is now `int?` and unset: scalar and binary quantization take the length of each vector, product quantization that of its training vectors. A dimension you set still refuses every other length. `NumSubvectors` was 8, which keeps 0.24 of the exact top 10 at 1024 dimensions; unset, it is now one part per 8 dimensions (128 at 1024 dimensions, 0.72), and codes grow to match. `IVectorQuantizer.OriginalDimension`, `QuantizedSizeBytes` and `CompressionRatio` are nullable: `null` while nothing fixes the dimension. **Migration**: a quantizer of your own returns the nullable types; pass `numSubvectors: 8` to keep the old size, or index again.
- **Breaking by observation: an image of the document pipeline is named after its format.** BMP, TIFF, EMF, WMF, JPEG 2000 and JPEG XR images, and any unknown type, were named `.jpg`. They are now `.bmp`, `.tiff`, `.emf`, `.wmf`, `.jp2`/`.j2c`, `.wdp`, and `.bin` for an unknown type. `ExtractedImage.GetExtensionFromMimeType` knows the new ones too.

### Fixed
- **`AddSQLiteQuantizedVectorStore` alone answers a quantized search at any dimension.** Its default quantizer refused every embedding that was not 1536 long, so chunks were stored with a warning and without a quantized copy, and a quantized search found nothing. Chunks stored that way get their copy from `VectorQuantizationMigrationService` or when they are indexed again.
- **`VectorQuantizationMigrationService.MigrateAllAsync` ends.** It read the store through a search that returned the same chunks for every batch, so it never finished on a store with data. It now reads every document once, and `MigrateByDocumentIdsAsync` reads the documents it is given instead of the 1,000 chunks nearest an arbitrary vector. A store that cannot list its documents throws `NotSupportedException`; a store that failed used to look empty.
- **`StoreWithQuantizedAsync` and `StoreBatchWithQuantizedAsync` replace a stored chunk** in the SQLite and PostgreSQL quantized stores, as `StoreAsync` does. A chunk already in the store failed on its key, which also failed every chunk of a migration.
- **Two quantized vectors of different dimensions are refused** where their codes happened to have the same size.

### Dependencies
- Re-pinned sibling package(s) `FileFlux` 0.73.0 -> 0.74.0.

## [0.116.0] - 2026-12-23

### Added
- **Hybrid search says when its keyword index is empty.** The keyword leg reports `HybridLegStatus.IndexEmpty` instead of `Completed` with a count of 0 when the index holds no document, so "nothing matches" and "there was nothing to search" no longer look alike. The warning in the log is written only for that case and no longer blames an in-process index when a persisted one simply had no match. A keyword backend of your own can override `IKeywordSearchService.IsEmptyAsync`; the default reads its statistics.
- **`Indexer.ResetEmbeddingAsync` changes the embedding model without creating a table (PostgreSQL).** It discards the vectors of the active space and records the next model in one transaction, so a role with only `SELECT, INSERT, UPDATE, DELETE` can change the model of an index it builds again from its source. The next model needs the dimension of the current table. Stores implement `IVectorStore.ResetActiveSpaceAsync`; the others throw `NotSupportedException`.
- **`HybridSearchOptions.KeywordQuery`** gives the keyword leg its own text while the vector leg embeds the query.

### Changed
- **Breaking by observation: the OpenAI-compatible embedding service sends a batch as one request.** `GenerateEmbeddingsBatchAsync` sent one request per text, one after the other, so indexing spent most of its time on round trips. It now sends up to 32 texts as an array and places the vectors by the `index` of each. A text the server refuses fails the request it is in, with the status code. **Migration**: set `MaxBatchSize` (`maxBatchSize` of `AddOpenAICompatibleEmbedding`) to 1 for a server that takes no array, or higher for one that takes more.
- **A keyword search with a metadata filter no longer slows down with the size of the scope on SQLite.** The filter was resolved to its chunks again for every query term. It is resolved once per search now: over 40,000 chunks, all in the scope, a 12-term query went from 843 ms to 67 ms, and one scoped to a tenth of them from 216 ms to 24 ms. Results and scores are the same.
- **Breaking by observation: `HybridSearchAsync(keyword, query, …)` fuses like every other hybrid search.** The retriever and context method had a fusion of its own: RRF at a `vectorWeight` within 0.01 of 0.5, a weighted sum elsewhere, so a small step of the weight changed the method. It now runs `IHybridSearchService` with the weights you give and its per-query choice of method; scores and order can differ, and rows carry the stored chunk's index and token count. A leg that fails throws `HybridSearchLegException` with the cause inside. **Migration**: to fix the method, call `IHybridSearchService` with `KeywordQuery`, `FusionMethod` and the weights.
- **Breaking by observation: a hybrid search whose vector leg failed beside an empty keyword index throws** `HybridSearchLegException` instead of returning no rows.

### Removed
- **Breaking: `IRankFusionService` and `RankFusionService`**, the second fusion, and the `rankFusionService` parameter of the `Retriever` constructor. **Migration**: `HybridFusion.Fuse` or `IHybridSearchService`.

### Fixed
- **A PostgreSQL role without the TRUNCATE privilege can clear its store.** `ClearAsync` of the vector stores and the semantic cache uses `DELETE` when `TRUNCATE` is not allowed, and with `AutoMigrate` off it empties the tables of other embedding spaces instead of dropping them.
- **An embedding switch that cannot create its table leaves no record of it.** With `AutoMigrate` off, `SwitchEmbeddingAsync` recorded the new space before it found the table missing.
- **The reference gives measured recall for vector quantization.** The table said about 73 % for int8, a figure from a test that compared a cosine ranking with an L2 one; on 43,293 real embeddings int8 keeps 99 % of the exact top 10. It also shows that product quantization with the default 8 subvectors is too coarse for 1024 dimensions.
- **Removed from the documentation**: an HTTP API this library does not have, and timings without version, date or method.
- **The guide describes the current behaviour**: Korean text is matched by character pairs, `AddSQLiteStorage()` suits a few thousand chunks, and the hybrid example is not RRF.

## [0.115.0] - 2026-12-23

### Changed
- **Breaking: a small-to-big search keeps every hit its hybrid search found.** `RelevanceScore` was the share of the query's words that appear letter for letter in the chunk, and the default `MinRelevanceScore` of 0.1 dropped the rest: a chunk found by meaning alone, a word next to punctuation, a Korean noun with a particle. It is now the hybrid search's fused score, the results are in that order, and `MinRelevanceScore` defaults to 0. Adaptive search's `TwoStage` strategy and the agentic router's `SmallToBig` strategy answer with those hits too. **Migration**: remove a `MinRelevanceScore` tuned to the old score, and expect more results.
- **Breaking by observation: a small-to-big search leaves the fusion to the hybrid search** instead of fixing RRF at 0.7/0.3, so its primary chunks are the ones a hybrid search with the same `MaxResults` returns.
- **Breaking: hybrid search over Qdrant is the same service as over every other store.** `AddQdrantWithHybridSearch` registers `HybridSearchService`, so `TimeoutMs`, `DocumentPriors`, `PriorWeight` and `EnableDynamicAlphaTuning` now take effect; the Qdrant service ignored them. A search that leaves fusion unset now gets the per-query choice (relative score fusion) instead of RRF 0.7/0.3. **Migration**: set `FusionMethod = RRF`, `VectorWeight = 0.7` and `SparseWeight = 0.3` to keep the old ranking.
- **Breaking by observation: re-indexing a document in a quantized store is atomic.** `SQLiteQuantizedVectorStore` and `PostgreSQLQuantizedVectorStore` replace the old chunks, the new ones and their quantized copies in one transaction, so a search sees one version of the document and overlapping calls leave one. They stored the new chunks first and deleted the old ones one by one; a call that fails now changes nothing.
- **Breaking by observation: a PostgreSQL store that creates its own tables uses the first schema of the `search_path` only.** With `Search Path=mine,public` and another store's `vectors` in `public`, it created nothing and read and wrote that store. It now creates its tables in `mine` and logs a warning naming the ones it left alone. The graph, entity graph and semantic cache tables follow the same rule. **Migration**: if your tables are in a later schema of the path, put that schema first, or set `AutoMigrate = false`, which keeps finding them anywhere on the path; otherwise the store starts empty.

### Fixed
- **A search of a quantized store reports how similar each chunk is.** `SearchAsync` of `SQLiteQuantizedVectorStore` and `PostgreSQLQuantizedVectorStore` left `Score` empty, so results came back with a score of 0 and hybrid search ranked its vector leg without its scores.
- **`AddPostgreSQLQuantizedVectorStore` sizes its default quantizer for the store's `EmbeddingDimensions`.** It kept the default of 1536, so embeddings of any other size were stored with a warning and without a quantized copy, and a quantized search found nothing. **Migration**: chunks stored that way get their quantized copy when they are indexed again.

### Removed
- **Breaking: `QdrantHybridSearchService`.** **Migration**: construct `HybridSearchService` (namespace `FluxIndex.Core.Application.Services`) with the `QdrantVectorStore`, or resolve `IHybridSearchService`.

### Dependencies
- Re-pinned sibling package(s) `FileFlux` 0.72.1 -> 0.73.0.

## [0.114.0] - 2026-12-22

### Added
- **Hybrid search says which legs answered.** `HybridSearchResponse.Legs` reports each leg as `Completed`, `Failed` (with its exception) or `NotAvailable` and how many rows it gave; `IsDegraded` is `true` when one failed. The SDK's `SearchResponse` and `BatchHybridSearchResult` carry the same, and `AdaptiveSearchResult.IsDegraded` says it for adaptive search, which falls back to another strategy when the selected one loses its leg.
- **`LegFailure = LegFailureMode.Throw`** on `HybridSearchOptions`, `SmallToBigOptions` and the SDK's `SearchOptions` fails the search with `HybridSearchLegException` when any leg fails. The default, `Degrade`, answers from the other legs.
- **`SearchOptions.RerankMaxContentLength`** sets how many characters of each candidate the reranker reads.

### Changed
- **Breaking: `IHybridSearchService.SearchAsync` returns `HybridSearchResponse` instead of a list**, and so does `FluxIndexContext.HybridSearchV2Async`; `HybridGraphLeg.RunAsync` returns the leg's report with its rows. **Migration**: read `.Results`; an implementation or test double returns `new HybridSearchResponse { Results = … }`.
- **Breaking: a hybrid search throws `HybridSearchLegException` when no leg that carries weight could answer.** It returned an empty list, which read as "nothing matches". **Migration**: catch it where an outage was treated as no results.
- **Breaking: an `ArgumentException` from the vector leg reaches the caller**, as one from the keyword leg already did.
- **Breaking: the Qdrant hybrid service degrades when one leg fails**, like the default one; it threw before. **Migration**: set `LegFailure = LegFailureMode.Throw` to keep that.
- **Breaking: a reranker reads the whole chunk.** `RerankOptions.MaxContentLength` is `int?` and unset by default; it was 512 characters, so everything after that never counted. Scores and order change for longer chunks, a hosted reranker bills for the longer input, and a server that rejects long input instead of cutting it fails the search. **Migration**: set `RerankMaxContentLength` (or `MaxContentLength`) to 512 to keep the old behaviour, or to what your server accepts.
- **Breaking by observation: `PostgreSQLOptions.HnswIterativeScan` defaults to `RelaxedOrder`.** The previous default, `StrictOrder`, drops every row a later scan round finds nearer than one already returned: with `topK` 50 over 3,000 vectors it returned 867 of the 1,000 nearest rows, and `RelaxedOrder` returns 996. Results are still in distance order. **Migration**: none needed; set `StrictOrder` to keep the old result sets.
- **Breaking by observation: a metadata filter matches a chunk whose metadata holds a list when any element of the list matches.** A filter `["tags"] = "sdk"` now finds a chunk stored with `["tags"] = new[] { "api", "sdk" }` in every vector store; only the keyword leg did, so hybrid search returned such a chunk from one leg and dropped it from the other. **Migration**: `DeleteByFilterAsync` follows the same rule and deletes those chunks too - review a filter you delete by if its key can hold a list. On Qdrant, store the chunks again: a list was written as the name of its .NET type.
- **Breaking: the SQLite store throws when its text search fails** (`HybridSearchAsync`, `TextSearchAsync`). It returned no text matches, so vector rows alone passed for the whole hybrid answer. A query without words still finds nothing.

### Removed
- **Breaking: `EnablePhraseSearch`** on `KeywordSearchOptions` and `SparseSearchOptions`. Nothing read it: setting it changed no result. **Migration**: delete the assignment.

### Fixed
- **A hybrid answer with a failed leg is not cached**, so the results of an outage are not served after it ends.
- **The local reranker no longer fails a search when a candidate is longer than its model reads**; it cuts the candidates until they fit and logs a warning.
- **Qdrant filters match boolean metadata.** `true` was stored as `True` and compared with `true`, so such a filter found nothing. Points written before need to be stored again. Metadata lists also read back as lists of strings.
- **The keyword index sees the elements of a list that comes back from a store as JSON**, in metadata and in filters.
- **A PostgreSQL store in a schema other than `public` starts again.** The tables were created through the connection's `search_path` and looked up in `public`, so the second start failed with `42P07: relation "vectors" already exists`, and columns added by a later version were not.
- **`ReplaceDocumentsAsync` on PostgreSQL is one transaction.** A reader could see the old and the new chunks together, an interrupted call left both, and overlapping calls for one document kept the chunks of each. Readers see one whole version now and overlapping calls wait for each other, so re-indexing a document is atomic in the vector store.
- **Overlapping deletes of the same chunk or document no longer throw `DbUpdateConcurrencyException`** in the PostgreSQL stores; the later call returns `false`.

### Dependencies
- Re-pinned sibling package(s) `FluxGuard.Remote` 0.30.0 -> 0.32.0, `LMSupply.Embedder` 0.144.0 -> 0.145.0, `LMSupply.Generator` 0.144.0 -> 0.145.0, `LMSupply.Reranker` 0.144.0 -> 0.145.0.
  LMSupply 0.145.0 retired the model aliases `fast`, `quality`, `large` and `xlarge`: a `ModelId` that names one now fails to
  load with a message naming its replacement (`fast` is `entry`, the reranker's `quality` is `balanced`, the embedder's
  `large` is `multilingual-e5-large`). The README and reference examples use the new names.

---

## [0.113.0] - 2026-12-17

### Added
- **`IVectorStore.GetDocumentIdsAsync`** lists the ids of the documents a store holds, so a host with its own document table can find and delete what a failed delete left in the index. Implemented by every FluxIndex store; a store of your own throws `NotSupportedException` until it implements it.
- **`KeywordIndexUnavailableException`**: the keyword index cannot be used until someone changes the database (missing tables while automatic migration is off, or a privilege the role lacks). The message names what is missing.
- **The PostgreSQL schema can be built by one role and used by another that only reads and writes rows.** `PostgresKeywordSearchService` takes `autoMigrate` (the options constructor reads `PostgreSQLOptions.AutoMigrate`), and provisioning also creates the `fluxindex_vector_identity` table. See "Opt out per component" in `docs/GUIDE.md`.

### Changed
- **Breaking: with automatic migration off, the PostgreSQL keyword index creates nothing.** It used to create its tables on first use regardless of the switch. Searching or indexing without the tables now throws `KeywordIndexUnavailableException`. **Migration**: run the same configuration once with migration on, under the role that owns the schema; or set `Options.KeywordSearch.EnableAutoMigration = true` (`autoMigrate: true` on `AddPostgreSQLKeywordSearch`) to let the service create them; or turn the keyword index off with `IndexerOptions.IndexKeyword = false`.
- **Breaking by observation: indexing throws `KeywordIndexUnavailableException` when the PostgreSQL keyword index refuses the write for good** (missing privilege, table or column, read-only server), instead of logging it and returning with the document missing from the keyword leg. Other keyword failures are still logged while the vector leg carries on. **Migration**: grant the privilege or provision the schema; indexing the document again is safe.
- **Breaking by observation: `Indexer.DeleteByDocumentIdAsync` throws when the keyword index cannot remove the document**, and leaves the vector store untouched. It used to log the failure, delete the vectors and report success, so the deleted document went on matching by keyword with nothing to say so. `DeleteChunkAsync` already threw. **Migration**: treat the exception as "not deleted" and call again; repeating the call is safe.
- **Breaking by observation: the PostgreSQL stores of one service provider share one connection pool per connection string.** The vector store, keyword index, graph, entity graph and semantic cache each opened their own, so `Maximum Pool Size=N` allowed N connections per store. N is now the ceiling of them all, and the pool is closed with the provider. **Migration**: if you had sized N for one store, raise it to the number of connections the whole context should use.

### Fixed
- **Keyword search on PostgreSQL works for a role without DDL privileges.** The schema script ran on the first use of every process, and PostgreSQL checks the CREATE privilege before "if not exists", so a complete schema still failed with `42501: permission denied for schema public`. The schema is now read first and the script runs only when something is missing.
- **Start-up works on Azure Database for PostgreSQL for a role outside its administrators when pgvector is already installed.** Provisioning sent `CREATE EXTENSION IF NOT EXISTS vector` every time, which that service refuses with `42501` before it looks whether the extension exists. The installed extensions are read first and the statement is sent only when `vector` is missing, for the vector, quantized and entity graph stores and the semantic cache.
- **The first use of a new PostgreSQL database works with a small connection pool.** Creating the schema took two pooled connections per caller, one for the lock and one for the statements, so more overlapping first calls than `Maximum Pool Size` failed with `The connection pool has been exhausted`. It takes one now, for the vector store, the keyword index, the graph and the cache.
- **Overlapping writes to the PostgreSQL keyword index no longer exhaust the connection pool.** A write that met a new word opened a second connection inside its transaction, so as many overlapping writers as `Maximum Pool Size` waited for each other until the pool timed out - and with a pool of one, a single write did. Deleting a stored document or deleting by filter held two connections too. `Indexer` logged that failure and returned, which left the document missing from keyword search. A write or a delete uses one connection now. Documents indexed while this happened need to be indexed again.

## [0.112.0] - 2026-12-15

### Added
- **The plain SQLite, sqlite-vec and PostgreSQL stores can switch to another embedding model without re-indexing from scratch.** `Indexer.SwitchEmbeddingAsync(nextEmbedding, EmbeddingSwitchOptions)` probes the next model with one sentence (a failure or a dimension that does not match throws and changes nothing), embeds the stored chunks into a new embedding space beside the active one in batches of `BatchSize`, and makes it active in one transaction once it holds every chunk. Chunks written or rewritten meanwhile are embedded in another pass (at most `MaxPasses`, then `EmbeddingSwitchIncompleteException`); chunks deleted meanwhile are left out. An interrupted or cancelled call leaves the active space unchanged, and the next call embeds only what is missing. It returns `EmbeddingSwitchResult` (`AlreadyCurrent`, or `Switched` with `Embedded` / `Skipped` counts). The existing `vectors` table is the space of the model it was written with, so an existing database switches without migration; a new space is the table `vectors_<fingerprint>_<dimension>` (on PostgreSQL with its own `vector(N)` column and the same indexes as `vectors`, created when `AutoMigrate` is on). The previous space is kept until `Indexer.DropEmbeddingSpaceAsync(identity)` removes it; the active space cannot be dropped. Without the call, another model is refused exactly as before.
- **The sqlite-vec store keeps embedding spaces**: a space is the vec0 table `chunk_embeddings_<fingerprint>` (the table each model already gets), built beside the active one by `SwitchEmbeddingAsync`. After the first switch a store bound to another model gets `EmbeddingModelMismatchException` on its next write, delete or search, and `DeleteCollectionAsync` refuses the active space's table; a database that never switched keeps the earlier behaviour, where binding another model writes into that model's own table. A next model with the active model's fingerprint (same provider, model and revision, another dimension) is refused with `InvalidOperationException`, since both would be the same table. `ClearAsync` removes every space a switch built or left behind (the clearing store's own table is emptied and kept). A store running without the extension (`UseSQLiteVec` off, or the fallback in use) keeps no spaces: `SupportsEmbeddingSpaces` is false with `UseSQLiteVec` off, and the space members throw `NotSupportedException` on the fallback.
- **The Qdrant store keeps embedding spaces with `ModelFingerprint` naming**: a space is the collection `{base}_{fingerprint}` (the collection each model already gets), and the alias `{base}_active` points at the active one, moved by one atomic alias update once the new collection holds every chunk with the same text. After the first switch a store bound to another model gets `EmbeddingModelMismatchException` on its next write, delete or search; a deployment that never switched keeps one collection per model, unrefused. `Fixed` naming keeps no spaces (`SupportsEmbeddingSpaces` is false). Each build pass reads both collections, so the cost grows with the square of the chunk count at a fixed `BatchSize` - pass a large one. Qdrant has no transactions: a write that read the alias just before the switch can still land in the previous collection.
- **`IVectorStore` space members**: `SupportsEmbeddingSpaces`, `GetChunkIdsMissingFromSpaceAsync`, `StoreInSpaceAsync`, `TryActivateSpaceAsync`, `DropEmbeddingSpaceAsync`. Default implementations (and every store other than the plain SQLite, sqlite-vec, PostgreSQL and Qdrant stores, for now) report `false` / throw `NotSupportedException`. `QuantizedVectorStoreDecorator` forwards them to the store it wraps and drops its quantized copies when another space becomes active.

### Changed
- **Breaking by observation: a Qdrant collection named by `ModelFingerprint` records the embedding identity in its metadata**, as a `Fixed` collection already did. `GetRecordedIdentityAsync` now returns that identity instead of null, and a store bound to an identity whose fingerprint matches but whose dimension differs is refused with `EmbeddingModelMismatchException` when the collection opens instead of failing on its first upsert. An existing collection without a record adopts the bound identity silently. **Migration**: none, unless you relied on `GetRecordedIdentityAsync` returning null for a fingerprint-named collection.
- **Breaking by observation: on the sqlite-vec store, `StoreAsync` of an existing chunk and `UpdateAsync` that changes a chunk's text or vector delete that chunk's vector from every vec0 table, not only the bound model's** - as `StoreBatchAsync` and `ReplaceDocumentsAsync` already did. A table another model wrote keeps no vector of text the chunk no longer has. **Migration**: none, unless a process still bound to another model searches that model's table while chunks are rewritten; re-embed those chunks for it (or switch with `SwitchEmbeddingAsync`).
- **Breaking by observation: a sqlite-vec write or delete whose vector delete fails now throws and rolls back** instead of logging the failure and committing the rest, which left a vector in place for a chunk that was deleted or rewritten. **Migration**: none; a caller that saw such a write succeed now gets the database error.
- **Breaking by observation: a plain SQLite or PostgreSQL store instance re-reads the active embedding space on every operation.** An instance bound to one model, which has already written or searched, now gets `EmbeddingModelMismatchException` on its next write or search once another instance has switched the store to another model; before, it kept the result of its first identity check. Each write reads the active space again inside its own write transaction (on PostgreSQL it also holds a shared transaction-level advisory lock that a switch takes exclusively), so a write racing a switch either commits before it (and is embedded by it) or is refused; none lands in the previous space after the switch. **Migration**: none for a store whose model is never switched; after a switch, rebuild the context with the next embedding service.
- **Breaking by observation: `ClearAsync` on the plain SQLite and PostgreSQL stores removes every embedding space**, including spaces a switch left behind, and forgets their identities. **Migration**: none unless you rely on an old space surviving a clear.
- **Breaking by observation: the PostgreSQL start-up dimension check measures the active embedding space's table, and its message points to `Indexer.SwitchEmbeddingAsync`** instead of re-indexing into a new database or table. **Migration**: none; a test that matched the old message text matches the new one.
- **Breaking: `WithSearchOptions` changes only the values you pass.** Its parameters are now `int? defaultMaxResults = null, float? defaultMinScore = null`. Previously an omitted `defaultMinScore` was written as 0.5, while a builder that never called `WithSearchOptions` used 0.2 - so `WithSearchOptions(defaultMaxResults: 5)` also raised the score floor. An omitted argument now keeps the `RetrieverOptions` default (10 / 0.2). Migration: a caller that relied on the 0.5 floor passes `defaultMinScore: 0.5f`; code compiled against the old signature must be rebuilt.

### Dependencies
- Re-pinned sibling package(s) `FileFlux` 0.72.0 -> 0.72.1, `FluxGuard.Remote` 0.28.0 -> 0.30.0, `FluxImprover` 0.26.0 -> 0.26.1.

## [0.111.0] - 2026-12-13

### Added
- **A hybrid search can take a signed prior per document and apply it before the top-N cut.** `HybridSearchOptions.DocumentPriors` maps a document id to a value in [-1, 1], scaled by `PriorWeight` (default 1). The prior is added to every row of that document after fusion and before `MinFusedScore` and `MaxResults`. +1 is worth one leg's first-ranked hit under the method that ran: `1/(RrfK+1)` for RRF, 1 for the normalised methods. A negative prior can therefore free a slot instead of only moving a row down. A document with a positive prior that no leg found is searched for once more on the vector leg, with the same query and the same scope narrowed to those documents. The best chunk of each such document is merged into the leg by its real similarity, at most `MaxResults` documents, largest prior first. A filter, or your own `document_id` scope, still decides what can appear. `HybridSearchResult.PriorContribution` reports what was added; the fused score before the prior is `FusedScore - PriorContribution`. A value outside [-1, 1], a non-finite value, or a negative `PriorWeight` throws `ArgumentOutOfRangeException`. `HybridFusion.Fuse` has an overload that takes the priors, and `HybridFusion.ValidatePriors` checks them.

### Fixed
- **Breaking by observation: `PostgreSQLOptions.HnswIterativeScan = Off` turns iterative HNSW scans off on pgvector 1.0.** pgvector 1.0.0 enables iterative index scans by default. `Off` used to leave the setting to the server, so on 1.0 it meant "on": a filtered search kept scanning past `hnsw.ef_search` candidates. FluxIndex now sets `hnsw.iterative_scan = off` explicitly on pgvector 0.8.0 and later, so `Off` means the same on every version. The default (`StrictOrder`) and the other values are unchanged. On pgvector older than 0.8.0 nothing is set, and choosing `Off` still silences the "iterative scans unavailable" warning. **Migration**: a store that chose `Off` on pgvector 1.0 now gets the shorter filtered results `Off` describes. To keep scanning, choose `RelaxedOrder` or `StrictOrder`.

## [0.110.1] - 2026-12-10

### Dependencies
- `Microsoft.Extensions.AI.Abstractions` 11.0.0 -> 11.0.1.
- Re-pinned third-party packages: `Microsoft.Extensions.AI.Abstractions` 11.0.1 -> 11.1.0, `Microsoft.Extensions.Caching.Memory` 11.0.0 -> 11.0.1, `Microsoft.Extensions.Caching.StackExchangeRedis` 11.0.0 -> 11.0.1, `Microsoft.Extensions.Configuration.Binder` 11.0.0 -> 11.0.1, `Microsoft.Extensions.DependencyInjection` 11.0.0 -> 11.0.1, `Microsoft.Extensions.DependencyInjection.Abstractions` 11.0.0 -> 11.0.1, `Microsoft.Extensions.Hosting` 11.0.0 -> 11.0.1, `Microsoft.Extensions.Hosting.Abstractions` 11.0.0 -> 11.0.1, `Microsoft.Extensions.Logging` 11.0.0 -> 11.0.1, `Microsoft.Extensions.Logging.Abstractions` 11.0.0 -> 11.0.1, `Microsoft.Extensions.Options` 11.0.0 -> 11.0.1.

## [0.110.0] - 2026-12-04

### Fixed
- **Breaking by observation: the relational keyword indexes (SQLite, PostgreSQL) keep a row for a chunk whose text analyzes to no terms.** Such a chunk is a rule line or a row of table separators. Before, `IndexChunksAsync` and `ReplaceDocumentsAsync` stored no row for it, so `GetChunkIdsByDocumentIdAsync` left it out while the vector store listed it. A caller comparing the two legs by id then saw the document as drifted on every check, and rewriting the keyword leg from the vector leg could not clear it. The chunk is now held under its id; it still gets no postings, never matches a search and does not count in the statistics. `IKeywordSearchService.GetChunkIdsByDocumentIdAsync` states this for every implementation, and the in-memory index already behaved this way. **Migration**: none in code. `GetChunkIdsByDocumentIdAsync` can now return more ids than a search could ever hit. Rows missing from an existing index come back the next time their document is indexed or its keyword leg is rewritten.

## [0.109.0] - 2026-12-02

### Added
- **`PostgreSQLOptions.HnswIterativeScan` · `HnswEfSearch` · `HnswMaxScanTuples`** - the pgvector search settings the store applies to every vector search (see Fixed).

### Fixed
- **Breaking by observation: `IndexChunksAsync` stores each chunk under the `Id` you gave it.** The conversion from `DocumentChunkModel` to the stored chunk dropped the id, so every chunk got a new generated one and a caller could not find its own chunk by the id it had assigned (the stores already keep a given id, "Chunk identity" in `docs/REFERENCE.md`). A chunk with no `Id` still gets a generated one. **Migration**: chunks that share an `Id` now share one stored row (the last one written wins) - give each chunk its own id, or leave it empty; the PostgreSQL store keeps an id that is not a UUID in the row's metadata and maps it to a deterministic UUID key, so the id you read back is the one you gave.
- **Breaking by observation: with `AutoMigrate` off the PostgreSQL store no longer creates the `fluxindex_vector_identity` table.** The table that records which embedding model wrote the vectors was created on first use whatever `AutoMigrate` said, so a schema kept by an external tool, with an application role that may not create tables, failed or got a table nobody planned. With `AutoMigrate` off nothing is created: reads find no record, writes proceed, and one warning says the identity is not recorded (a store bound to another model is then not refused). **Migration**: add `CREATE TABLE fluxindex_vector_identity (store_key text PRIMARY KEY, identity_record text NOT NULL)` to the schema you manage to turn the check back on.
- **A metadata-filtered vector search on PostgreSQL returns `topK` rows when that many match.** Once the planner picked the HNSW index the filter was applied to the candidates the scan returned (`hnsw.ef_search`, 40 by default), so a filter matching a small share of the table came back short or empty while thousands of rows matched (an unfiltered `topK` of 50 returned 40). The plain and the quantized store now run each search with pgvector's iterative scan on (`hnsw.iterative_scan`, set for that search only), so the scan continues until the limit is met. `PostgreSQLOptions.HnswIterativeScan` chooses `StrictOrder` (default), `RelaxedOrder` or `Off` (pgvector's own behaviour), `HnswEfSearch` and `HnswMaxScanTuples` set the scan's candidate and row limits. **Needs pgvector 0.8.0**: an older one is searched as before and one warning names it. **Migration**: none to keep the new result; set `HnswIterativeScan = HnswIterativeScan.Off` to keep the old behaviour.

### Dependencies
- **Breaking: the `Microsoft.Extensions.*` 11 line.** Re-pinned `Microsoft.Extensions.Caching.Memory` 10.0.14 -> 11.0.0, `Microsoft.Extensions.Caching.StackExchangeRedis` 10.0.14 -> 11.0.0, `Microsoft.Extensions.Configuration.Binder` 10.0.14 -> 11.0.0, `Microsoft.Extensions.AI.Abstractions` 10.11.0 -> 11.0.0, `Microsoft.Extensions.DependencyInjection` 10.0.14 -> 11.0.0, `Microsoft.Extensions.DependencyInjection.Abstractions` 10.0.14 -> 11.0.0, `Microsoft.Extensions.Hosting` 10.0.14 -> 11.0.0, `Microsoft.Extensions.Hosting.Abstractions` 10.0.14 -> 11.0.0, `Microsoft.Extensions.Logging` 10.0.14 -> 11.0.0, `Microsoft.Extensions.Logging.Abstractions` 10.0.14 -> 11.0.0, `Microsoft.Extensions.Options` 10.0.14 -> 11.0.0. The packages keep their `net10.0` target; on a .NET 10 runtime an app now loads the 11.0 builds of `System.Text.Json`, `System.Diagnostics.DiagnosticSource` and the other packages these depend on, app-local over the runtime's own. Migration: a consumer that pins any of these at 10.x directly gets NU1605 on restore - move those pins to 11.0.0 in the same change.
- Re-pinned sibling package(s) `FileFlux` 0.71.0 -> 0.72.0, `FluxGuard.Remote` 0.27.0 -> 0.28.0, `FluxImprover` 0.25.0 -> 0.26.0, `LMSupply.Embedder` 0.143.0 -> 0.144.0, `LMSupply.Generator` 0.143.0 -> 0.144.0, `LMSupply.Reranker` 0.143.0 -> 0.144.0.

### Changed
- **With `Microsoft.Extensions.DependencyInjection` 11, a synchronous `Dispose()` of a container that holds an async-only service still throws, but now disposes the rest first.** DI 10 stopped at the async-only service and left the services after it undisposed. `DisposeAsync` stays the only way to release an async-only service.

---

## [0.108.0] - 2026-11-23

### Fixed
- **Breaking by observation: a sqlite-vec store that has used the extension no longer turns into an in-memory store when a later connection cannot load it - the operation throws `SQLiteVecExtensionLostException`.** With `FallbackToInMemoryOnError = true` (the default) a native file removed after the first load (a temporary-file cleanup, an antivirus quarantine, an update that swaps files) made the next connection fail, and the store silently moved to memory for the rest of the process: searches read a store that held none of what was on disk and writes were lost at exit while the caller was told they succeeded. The option keeps its meaning for a platform that never had the extension (the store runs without persistent vectors from its first operation). The exception names the file the extension was loaded from; with the option off the same failure now arrives as the same typed exception (the load error is its `InnerException`).
- **Breaking by observation: a sqlite-vec store that is using the extension no longer switches to the in-memory fallback after a failed operation - the operation throws and the store keeps reading and writing the database.** Three places flipped the store for the rest of the process: a search that failed for any reason (a locked database, an I/O error, a query vector of the wrong size) answered from the empty in-memory store, a batch whose vector insert and table rebuild both failed was handed to the in-memory store and reported as stored, and a health check whose rebuild failed made every later check report healthy («nothing to verify»). The search now throws the original error (a caller's cancellation is no longer turned into an empty result), `StoreBatchAsync` throws, and `VerifyHealthAsync` keeps returning `false`. Migration: callers that relied on a failed search returning an empty list must handle the exception. `FallbackToInMemoryOnError` keeps covering a store that never loaded the extension.
- **`Breaking` (by observation): a SQLite vector store configured at a new `VectorDimension` no longer keeps the vec0 table of the old width.** The table name carries the embedding fingerprint (provider, model, revision) but not the width, so `CREATE ... IF NOT EXISTS` kept the old table and every insert, and the start-up health check, failed with sqlite-vec's «Dimension mismatch». An empty table of another width is now recreated at the configured width; a table that holds vectors is left untouched and opening the store throws `SQLiteVecDimensionMismatchException` (table, both widths, vector count). Migration: catch `SQLiteVecDimensionMismatchException` where you handled the `SqliteException`, and drop any start-up step that recreated an empty table of another width.
- **`CustomExtensionPath` is honoured by every store of a process.** The loader remembered one extension path for the whole process, so a second store naming a different file loaded the first store's file instead.
- **A remembered extension path whose file has vanished is forgotten, so the next load looks again** (another extraction folder, `CustomExtensionPath`) instead of failing on the same file for the rest of the process, and the failure log names the file that was tried - it named the package-cache location of the default resolver, which an installed app does not have.

### Dependencies
- Re-pinned sibling package(s) `FileFlux` 0.69.0 -> 0.70.0.
- Re-pinned third-party packages: `StackExchange.Redis` 3.4.31 -> 3.4.35.
- Re-pinned sibling package(s) `FileFlux` 0.70.0 -> 0.71.0, `FluxImprover` 0.24.1 -> 0.25.0.

## [0.107.0] - 2026-11-16

### Fixed
- **The FileFlux integration reads a source file that another program holds open for writing on Windows.** `ExtractionResult.ComputeFileHash` (also behind `HasSourceChanged` and the pipeline's source hash) and the PDF extraction opened the file asking to deny writers, so a document its editor had open was refused with «being used by another process»; they share the file for read, write and delete now. Nothing changes on macOS or Linux, which do not enforce share modes.
- **`UsePostgreSQL(...).AddPostgreSQLStorage()` with an embedding service that is not 1536-dimensional now works: the pgvector column of the vector store and of the PostgreSQL semantic cache is the size of the bound embedding service.** Until now the builder left both at 1536 and offered no setting, so a 384-, 768-, 1024- or 3072-dimensional service created `vector(1536)` tables and its first write and every search failed with `22000: expected 1536 dimensions, not N`. A service that cannot say its size yet (an embedder whose model is not loaded and whose size was never declared) keeps the configured size, as before. A store already created at 1536 under a service of another size never worked, so there is nothing to migrate; a `PostConfigure<PostgreSQLOptions>` workaround that sets the size keeps working and still wins.
- **An executable that references `FluxIndex.Storage.SQLite` now builds and publishes for `osx-arm64` and `linux-arm64`.** The `sqlite-vec` package refuses any executable whose platform target is not x64 or x86 (`sqlite-vec currently supports 'x64' and 'x86' processor architectures`), and a self-contained publish for an ARM runtime identifier targets arm64, although the package ships native libraries for both; it passed `win-x86`, for which it ships none. `FluxIndex.Storage.SQLite` now carries a `buildTransitive` props/targets pair that turns the package's check off and applies its own: a build for `win-x86`, `win-arm64`, `win-arm`, `linux-arm`, `linux-musl-arm` or `linux-musl-arm64` stops with a message naming the five platforms that have a native library (`win-x64`, `linux-x64`, `linux-arm64`, `osx-x64`, `osx-arm64`); a build without a runtime identifier is not checked. Remove a project-level `EnableUnsupportedPlatformTargetCheck=false` workaround when you take this version (it is harmless if left); set `FluxIndexSqliteVecPlatformCheck=false` to build for another identifier with a native library of your own.

### Removed
- **Breaking: `FluxIndex.Integrations.FileFlux.LlmRefinerAdapter` is removed.** `AddFileFluxIntegration` never used it: `AddFileFlux()` registers FileFlux's own `ILlmRefiner` first and the adapter was a `TryAdd` behind it, so a container resolved FileFlux's `LlmRefiner` (which reads the same completion service through the integration's `IDocumentAnalysisService`). Only code that constructed the adapter by hand is affected: use `new LlmRefiner(documentAnalysisService)` from FileFlux, or resolve `ILlmRefiner`. FileFlux's refiner checks every answer and keeps fenced code as written; the adapter sent the whole document, code included, in one unchecked prompt.

### Dependencies
- Re-pinned sibling package(s) `FluxImprover` 0.24.0 -> 0.24.1.
- Re-pinned sibling package(s) `LMSupply.Embedder` 0.141.0 -> 0.142.0, `LMSupply.Generator` 0.141.0 -> 0.142.0, `LMSupply.Reranker` 0.141.0 -> 0.142.0.
- Re-pinned sibling package(s) `FileFlux` 0.68.0 -> 0.69.0, `LMSupply.Embedder` 0.142.0 -> 0.143.0, `LMSupply.Generator` 0.142.0 -> 0.143.0, `LMSupply.Reranker` 0.142.0 -> 0.143.0.

---

## [0.106.1] - 2026-11-12

### Fixed
- **Many first writes at once on a new PostgreSQL database no longer fail one or more callers with `23505 duplicate key value violates unique constraint "pg_type_typname_nsp_index"`.** The table that records the vectors' embedding identity is created on first use, and concurrent `CREATE TABLE IF NOT EXISTS` of one name is not safe in PostgreSQL. Creation now runs under the schema lock every other FluxIndex DDL already takes; once the table exists no lock is taken. A failure while opening the table no longer leaks the context it opened.

### Dependencies
- Re-pinned sibling package(s) `LMSupply.Embedder` 0.139.0 -> 0.140.0, `LMSupply.Generator` 0.139.0 -> 0.140.0, `LMSupply.Reranker` 0.139.0 -> 0.140.0.
- Re-pinned sibling package(s) `LMSupply.Embedder` 0.140.0 -> 0.141.0, `LMSupply.Generator` 0.140.0 -> 0.141.0, `LMSupply.Reranker` 0.140.0 -> 0.141.0.

---

## [0.106.0] - 2026-11-09

### Removed
- **`FluxIndex.SDK` and `FluxIndex.Providers.OpenAI` no longer depend on `Microsoft.Extensions.Http`**: neither used `AddHttpClient` or `IHttpClientFactory`. `FluxIndex.SDK` called `AddLogging` and `BuildServiceProvider` and had been getting `Microsoft.Extensions.Logging` and `Microsoft.Extensions.DependencyInjection` only through Http, so it now references those two directly - a consumer's resolved graph keeps both. A consumer that relied on Http itself must reference it.

### Changed
- **Breaking by observation: `ChunkMetadata.Language` is empty until someone sets it, not `"ko"`.** The default was `"ko"` for every chunk nobody labelled, and a store wrote it next to any other rich metadata the caller had set (keywords, topics), so an English chunk came back marked Korean; nothing in the library ever assigned the field. A chunk whose only rich metadata is an explicit `Language` (including `"ko"`) is now stored, and a chunk with none of it still stores nothing. Chunks already stored keep the label they were written with: re-index them, or treat a stored `"ko"` as unknown unless you set it yourself.
- Nine private cosine-similarity copies (the Redis caches, the SQLite semantic cache, corrective / self-reflective RAG, the listwise
  reranker, the retrieval verifier, the Leiden and hierarchical-summary services) now call `VectorMathUtilities.CosineSimilarity`.
  Same formula and the same answer for a null, empty, mismatched or zero vector (0); the copies that accumulated in `double` now accumulate
  in `float` like the shared one, so a similarity can differ in the last digits (at most about 1.3e-6 on 1,024-dimensional vectors).

### Dependencies
- Re-pinned sibling package(s) `LMSupply.Embedder` 0.138.0 -> 0.139.0, `LMSupply.Generator` 0.138.0 -> 0.139.0, `LMSupply.Reranker` 0.138.0 -> 0.139.0.
- Re-pinned third-party packages: `StackExchange.Redis` 3.4.20 -> 3.4.29.
- Re-pinned sibling package(s) `FluxGuard.Remote` 0.26.0 -> 0.27.0.
- Re-pinned sibling package(s) `FileFlux` 0.66.0 -> 0.67.0.
- Re-pinned third-party packages: `Neo4j.Driver` 6.4.0 -> 6.5.0, `StackExchange.Redis` 3.4.29 -> 3.4.31.
- Re-pinned third-party packages: `Neo4j.Driver` 6.5.0 -> 6.5.1.
- Re-pinned sibling package(s) `FileFlux` 0.67.0 -> 0.68.0, `FluxImprover` 0.23.0 -> 0.24.0.

## [0.105.0] - 2026-10-28

### Changed
- **Token estimates count Korean, code and JSON at their real weight.** `SimpleTokenCounter` (the registered `ITokenCounter`),
  chunk `TokenCount`, the indexer's oversized-chunk check and the FileFlux adapters' fallback now charge each kind of character
  at its own ratio fitted to o200k_base (Hangul 1.35 characters per token, Latin letters 7, punctuation 1.25 …). Before, Korean
  was counted at 2–4 characters per token — about 0.4–0.65 of the real count — so a Korean chunk passed the 8,000-token check
  at about 2.5 times that, and English prose was over-counted by a fifth. **Breaking** (observable counts): stored and reported
  `TokenCount` values and where an oversized chunk is split change for non-English text. The split is now sized at about
  2,000 tokens of the chunk's own text rather than 8,000 characters.

### Dependencies
- `StackExchange.Redis` 3.4.5 -> 3.4.20.
- Re-pinned sibling package(s) `FileFlux` 0.65.2 -> 0.65.3.
- Re-pinned sibling package(s) `FileFlux` 0.65.3 -> 0.66.0.
- Re-pinned sibling package(s) `LMSupply.Embedder` 0.136.0 -> 0.137.0, `LMSupply.Generator` 0.136.0 -> 0.137.0, `LMSupply.Reranker` 0.136.0 -> 0.137.0. LMSupply 0.137.0 changes the token estimate it falls back to when a local server reports no usage: Korean text now counts about 2.5x more tokens than before, English slightly fewer, digits more.
- Re-pinned third-party packages: 19 .NET servicing pins (Microsoft.EntityFrameworkCore, Microsoft.Extensions) 10.0.13 -> 10.0.14 (the 10.0.14 security servicing release); `System.CommandLine` 2.0.13 -> 2.0.14.
- Re-pinned sibling package(s) `LMSupply.Embedder` 0.137.0 -> 0.138.0, `LMSupply.Generator` 0.137.0 -> 0.138.0, `LMSupply.Reranker` 0.137.0 -> 0.138.0.

## [0.104.0] - 2026-10-24

### Removed
- **Breaking: `FluxIndex.Integrations.FluxCurator`, `FluxIndex.Integrations.WebFlux` and `FluxIndex.MCP` are no longer published.**
  Their last versions stay on nuget.org, marked deprecated. Migration: register FluxCurator's `IFluxCurator` yourself
  (`services.AddFluxCurator(...)`) where you used `AddFluxIndexFluxCurator`; crawl and chunk web pages with WebFlux and index the
  chunks with `IFluxIndexContext` (or FluxFeed) where you used `AddWebFluxIntegration`/`UseWebFlux`; host your own MCP server over the
  SDK where you used `FluxIndexMcpServer`/`AddFluxIndexMcp`. FluxIndex no longer depends on FluxCurator, WebFlux or ModelContextProtocol.

### Dependencies
- Re-pinned sibling package(s) `LMSupply.Embedder` 0.134.0 -> 0.136.0, `LMSupply.Generator` 0.134.0 -> 0.136.0, `LMSupply.Reranker` 0.134.0 -> 0.136.0.
- Re-pinned sibling package(s) `FileFlux` 0.65.1 -> 0.65.2, `FluxImprover` 0.22.0 -> 0.23.0.
- Re-pinned sibling package(s) `FluxGuard.Remote` 0.25.1 -> 0.26.0.
- `Neo4j.Driver` 6.3.0 -> 6.4.0, `Qdrant.Client` 1.19.0 -> 1.20.0.

## [0.103.1] - 2026-10-21

### Fixed
- **A hybrid hit that only one leg found — or a leg whose hits all scored the same — no longer counts as zero under relative score
  fusion.** Min-max normalisation of a leg without spread (one keyword match, a tie) gave every hit 0, so a document matched only by
  its keyword leg ranked below every vector hit; such hits are now their leg's best (1). RelativeScoreFusion is the default when the
  service chooses the fusion (0.103.0), so plain hybrid queries with a single keyword match were affected. The confidence of a row from
  such a leg rises the same way, and a graph leg with tied scores is treated alike.

## [0.103.0] - 2026-10-21

### Changed
- **Breaking: hybrid search fuses by relative score when the service chooses the fusion.** With `FusionMethod`,
  `VectorWeight` or `SparseWeight` left unset (and no Dynamic Alpha Tuning), `IHybridSearchService` now min-max normalizes
  each leg's scores and combines them — vector weight 0.6 for a CJK query or one of six or more words, 0.5 for three to five,
  0.4 for one or two — instead of RRF 0.8 / 0.6 / 0.3 (and weighted sum for technical terms). Ranking quality, nDCG@10 against
  the former default: MIRACL-ko +0.017, AutoRAG-ko +0.058, SciFact +0.031, NFCorpus −0.003. Two things a caller sees:
  the order of results changes, and `FusedScore` (the SDK's hybrid `Score`) is now on a 0–1 scale where RRF gave about
  0.01–0.03 — a `MinFusedScore` or a threshold you apply to hybrid scores needs a new value. Migration (to keep the old
  ranking and scale): set `FusionMethod = FusionMethod.RRF`, `VectorWeight = 0.8`, `SparseWeight = 0.2` (or the SDK's
  `SearchOptions` equivalents). `QueryCharacteristics.ContainsTechnicalTerms` is still reported; it no longer picks the
  method.

### Fixed
- **`FluxIndex.Cache.Redis` has a package description** — its nuget.org page showed the SDK default «Package Description».

### Dependencies
- Re-pinned sibling package(s) `LMSupply.Embedder` 0.123.0 -> 0.124.0, `LMSupply.Generator` 0.123.0 -> 0.124.0, `LMSupply.Reranker` 0.123.0 -> 0.124.0.
- Re-pinned sibling package(s) `LMSupply.Embedder` 0.124.0 -> 0.125.0, `LMSupply.Generator` 0.124.0 -> 0.125.0, `LMSupply.Reranker` 0.124.0 -> 0.125.0.
- Re-pinned sibling package(s) `LMSupply.Embedder` 0.125.0 -> 0.126.0, `LMSupply.Generator` 0.125.0 -> 0.126.0, `LMSupply.Reranker` 0.125.0 -> 0.126.0.
- Re-pinned sibling package(s) `LMSupply.Embedder` 0.126.0 -> 0.127.0, `LMSupply.Generator` 0.126.0 -> 0.127.0, `LMSupply.Reranker` 0.126.0 -> 0.127.0.
- Re-pinned sibling package(s) `LMSupply.Embedder` 0.127.0 -> 0.128.0, `LMSupply.Generator` 0.127.0 -> 0.128.0, `LMSupply.Reranker` 0.127.0 -> 0.128.0.
- Re-pinned sibling package(s) `FluxGuard.Remote` 0.24.0 -> 0.25.0.
- Re-pinned sibling package(s) `FluxCurator` 0.17.0 -> 0.18.0, `FluxImprover` 0.20.0 -> 0.21.0.
- Re-pinned sibling package(s) `LMSupply.Embedder` 0.128.0 -> 0.129.0, `LMSupply.Generator` 0.128.0 -> 0.129.0, `LMSupply.Reranker` 0.128.0 -> 0.129.0.
- Re-pinned sibling package(s) `LMSupply.Embedder` 0.129.0 -> 0.131.0, `LMSupply.Generator` 0.129.0 -> 0.131.0, `LMSupply.Reranker` 0.129.0 -> 0.131.0.
- Re-pinned sibling package(s) `FileFlux` 0.65.0 -> 0.65.1, `FluxImprover` 0.21.0 -> 0.22.0.
- Re-pinned sibling package(s) `FluxCurator` 0.18.0 -> 0.18.1, `FluxGuard.Remote` 0.25.0 -> 0.25.1, `LMSupply.Embedder` 0.131.0 -> 0.132.0, `LMSupply.Generator` 0.131.0 -> 0.132.0, `LMSupply.Reranker` 0.131.0 -> 0.132.0.
- Re-pinned sibling package(s) `LMSupply.Embedder` 0.132.0 -> 0.133.0, `LMSupply.Generator` 0.132.0 -> 0.133.0, `LMSupply.Reranker` 0.132.0 -> 0.133.0.
- Re-pinned sibling package(s) `LMSupply.Embedder` 0.133.0 -> 0.134.0, `LMSupply.Generator` 0.133.0 -> 0.134.0, `LMSupply.Reranker` 0.133.0 -> 0.134.0.

---

## [0.102.0] - 2026-10-17

### Added
- **An index built before 0.101.0 can take the revision it was built in, without re-embedding.** Vectors written before a
  store kept revisions have none and count as outside every space, so the first start on 0.101.0 read every existing index
  as an unfinished re-embed. `IVectorStore.AdoptUnrecordedVectorsAsync(revision)` records `revision` on every stored vector
  that has none and returns how many (vectors with a recorded revision are not changed; null from a store that keeps no
  revisions — the interface default). In-memory (persisted with the store), sqlite-vec, plain SQLite, PostgreSQL and Qdrant.
- **Any writer of vectors records the revision they were computed in.** `IEmbeddingService.StampVectorSpace(chunks)` (an
  extension in `FluxIndex.Core`) sets `DocumentChunk.VectorSpaceRevision` on every chunk with a vector to the revision the
  service reports now; the indexer uses it, and a pipeline that embeds and calls `IVectorStore.StoreBatchAsync` itself calls
  it after embedding — otherwise its vectors are stored without a revision.

---

## [0.101.0] - 2026-10-17

### Added
- **A store can say which vectors a new vector-space revision has not re-embedded yet — after a restart too.** When the
  embedding library computes different vectors for the same model id (a new `EmbeddingIdentity.VectorSpaceRevision`), a
  consumer re-embeds in place; until now no store kept the revision a vector was computed in, so an interrupted re-embed
  could not be told from a finished one without a side file. `DocumentChunk.VectorSpaceRevision` is now set by the indexer
  right after embedding and kept by the in-memory, sqlite-vec (a sibling table `fluxindex_vector_space`, so existing vec0
  tables need no change), plain SQLite and PostgreSQL (a nullable `VectorSpaceRevision` column, added to an existing table
  in place) and Qdrant (payload `vector_space_revision`) stores. `IVectorStore.CountVectorsOutsideSpaceAsync(revision)` and
  `GetChunkIdsOutsideSpaceAsync(revision, limit)` answer from the store (null from a store that does not keep revisions —
  the interface default); `Indexer.CountVectorsOutsideCurrentSpaceAsync()` and `Indexer.ReembedOutsideCurrentSpaceAsync(batchSize)`
  use the embedder's current revision, and the re-embed writes batch by batch so calling it again continues. A vector written
  before its store kept revisions counts as outside.

### Fixed
- **`InMemoryVectorStore.LoadFromFileAsync` restores chunks under their saved ids.** It rebuilt each chunk with a new id
  (so `GetAsync(id)` returned a chunk whose `Id` differed from the one asked for), dropped metadata, token count and
  creation time, and threw for any document with more than one chunk (it rebuilt every chunk as «1 of 1»). Files now carry
  those fields (and each vector's revision); a file saved by an earlier version still loads, with the missing fields at
  their defaults.

### Dependencies
- Re-pinned sibling package(s) `FluxCurator` 0.16.0 -> 0.17.0.
- Re-pinned sibling package(s) `FluxGuard.Remote` 0.23.1 -> 0.24.0, `LMSupply.Embedder` 0.122.0 -> 0.123.0, `LMSupply.Generator` 0.122.0 -> 0.123.0, `LMSupply.Reranker` 0.122.0 -> 0.123.0.

---

## [0.100.0] - 2026-10-16

### Added
- **Read which embedding identity a vector store's index was written with: `IVectorStore.GetRecordedIdentityAsync()`.**
  It returns the recorded provider, model, dimension and revision from the store itself, so a fresh instance — a restarted
  process, a copied data folder, a restored backup — answers too, and a consumer no longer needs a side file to know
  whether the index matches its configured model. The PostgreSQL, plain SQLite and Qdrant (`Fixed`) stores return the
  record they already keep. `SQLiteVecVectorStore` now records the identity of its latest vector write (single or batch)
  in the same `fluxindex_vector_identity` table (row `vec0`), and `ClearAsync` removes it; a switched model is still given
  its own fingerprinted table, not refused. The in-memory store and stores that record nothing return null, which is also
  the interface default.

### Fixed
- **Large keyword-index batches on SQLite are fast again.** Since 0.96.0 the SQLite keyword index wrote chunks, postings
  and filter rows as multi-row `VALUES` statements with up to 8,000 named parameters each, and SQLite resolves a
  parameter name by scanning the statement's names, so binding cost the square of the parameter count: indexing 10,000
  short documents in one batch (as `IndexDocumentsBatchAsync` does) took 12–28 s where 0.95.0 took 2 s. Rows now go
  through one prepared statement rebound per row, and existing terms are looked up with one JSON array parameter
  (`json_each`) instead of one parameter per term. The same batch takes about 1.5 s; one with a large vocabulary
  (117,000 distinct terms) went from 4.7 s to 2.1 s. PostgreSQL is unchanged (it sends arrays).

### Dependencies
- Re-pinned sibling package(s) `FluxGuard.Remote` 0.22.1 -> 0.23.0.
- Re-pinned sibling package(s) `FluxGuard.Remote` 0.23.0 -> 0.23.1.

---

## [0.99.0] - 2026-10-16

### Changed
- **Breaking: the PostgreSQL, plain SQLite and in-memory vector stores refuse a model other than the one their vectors
  were written with.** `VectorStoreBase` now implements `BindIdentity`/`BoundIdentity`: binding a different identity on
  the same instance throws `EmbeddingModelMismatchException`, and the PostgreSQL and SQLite stores record the identity in
  a `fluxindex_vector_identity` table (created on first use) and compare it at the next write or search — so a later
  request scope (both stores are registered Scoped) or process bound to another model is refused instead of mixing two
  models' vectors in one table. A store that holds vectors but no record (written before this release) adopts the bound
  identity with a warning; `ClearAsync` removes the record. A custom `VectorStoreBase` store gets the in-instance check
  and can persist the record by overriding `ReadRecordedIdentityAsync` / `WriteRecordedIdentityAsync` /
  `ForgetRecordedIdentityAsync`. `EmbeddingIdentityRecord` (Core) is the shared record format. `BindIdentity(null)`
  throws `ArgumentNullException`: a test double for `IEmbeddingService` used with one of these stores (directly, or through
  a pipeline that binds the pair, as FluxFeed does) must return an identity from `GetIdentity()`.

### Documentation
- **The README states the SQLite stores' measured search latency**: full scan p50 6.6 s vs sqlite-vec 45 ms over 43,293
  vectors (identical top 10), with the guidance to use sqlite-vec past a few thousand chunks.

### Fixed
- **Breaking: a Qdrant collection named without the model refuses a switched model after a restart too.** With
  `CollectionNamingStrategy.Fixed`, the store records the bound embedding identity (provider, model, dimension, revision)
  in the collection metadata and compares it when a later instance — another process, a restart — binds an identity:
  a different one throws `EmbeddingModelMismatchException` instead of storing and searching vectors of two models in
  one collection. A collection that holds points but no record (written before this release) adopts the bound identity
  with a warning; recording leaves the collection's other settings (quantization) as they are. `ModelFingerprint`
  collections already carry the model in their name and are unchanged. A Qdrant server that keeps no collection metadata
  falls back to the in-process check.
- **Breaking: `QdrantVectorStore.ClearAsync` clears the store's collection on a new instance too.** It used to return
  without deleting anything until the instance had stored or searched once, so a startup clear (a reset command, a test
  fixture) left the data an earlier process wrote. It now clears the collection the naming strategy names — the base name
  (`Fixed`), or the base name plus the bound identity's fingerprint (`ModelFingerprint`) — and a missing collection is
  nothing to clear. With `ModelFingerprint`, no bound identity and nothing resolved yet it throws
  `InvalidOperationException` instead of guessing; a failed delete now propagates instead of being logged and treated as
  done. Migration: bind the identity before clearing a `ModelFingerprint` store directly, and handle the delete failure
  where you call it.

### Dependencies
- Re-pinned sibling package(s) `FileFlux` 0.63.1 -> 0.64.0, `FluxCurator` 0.15.0 -> 0.16.0.
- Re-pinned sibling package(s) `FileFlux` 0.64.0 -> 0.65.0.

---

## [0.98.0] - 2026-10-15

### Changed
- **Breaking: a keyword-index rebuild no longer stops on a failed batch — it retries in the process until it finishes.**
  A batch that fails (a statement past the command timeout, a dropped connection) rolls back and is tried again from the
  last committed batch after a growing delay (1 s, doubling, at most 5 min). Batches start at 50 chunks (was a fixed
  500) and double while they finish within a quarter of the connection's command timeout, halve above half of it, and
  halve on each failure, down to one chunk — so a large PostgreSQL index on a cold page cache no longer times out
  batch after batch and waits for the next restart. `KeywordIndexRebuild` gains `ConsecutiveFailures`,
  `NextAttemptAt` and `BatchSize`; `Error` now carries the last failure while retrying.
  `KeywordIndexRebuildStatus.Failed` is replaced by `Retrying = 4` (3 is left unused), and
  `WaitForMaintenanceAsync()` no longer throws for a failed batch — it keeps waiting. Migration: read
  `Status == Retrying` and `Error` where you read `Failed`; bound a readiness wait with a cancellation token.
- **A keyword-index rebuild writes only the chunks whose postings change.** Each batch compares the postings the
  configured analyzer and fields produce with the stored ones (body terms with frequency and length; field terms of any
  field, so rows of a field no longer configured count as a change) and rewrites only the chunks that differ. Rebuilding
  an index that already holds the right terms — its recorded analyzer was lost, or a sampled chunk differed — is now a
  read pass plus a few writes instead of rewriting every posting. The completion log line reports how many chunks were
  rewritten.
- **Breaking: `EmbeddingGeneratorEmbeddingService` reads the generator's identity when it is used, not at
  construction.** Provider, model id and dimension come from `EmbeddingGeneratorMetadata` on each `GetIdentity()`,
  `GetModelName()`, `GetEmbeddingDimension()` and embed call, so a host whose model is picked at run time (a settings
  screen, a fallback chain) can register the service — and build a `FluxIndexContext` — before a model is set. A missing
  model id or dimension, or an `EmbeddingGeneratorServiceOptions.Dimensions` that contradicts the generator, now throws
  `InvalidOperationException` at that use instead of `ArgumentException` from the constructor (a non-positive
  `Dimensions` is still refused at construction). `Retriever` and `Indexer` bind the vector store to the identity on
  each vector operation rather than in their constructors, so the store sees the model that embeds each request: the
  Qdrant store refuses a model switched under its index with `EmbeddingModelMismatchException`, and the sqlite-vec store
  names its vector table by the model's fingerprint, so a new model writes and searches its own table. (The PostgreSQL
  and plain SQLite stores do not check the identity yet.) Migration: catch
  `InvalidOperationException` where you caught the constructor's `ArgumentException`.

### Dependencies
- Re-pinned sibling package(s) `FluxGuard.Remote` 0.22.0 -> 0.22.1.

---

## [0.97.0] - 2026-10-15

### Added
- **Graph retrieval without loading an index: `IGraphChunkRetriever`.** `RetrieveAsync(query, GraphRetrievalOptions)` returns the
  chunks the persisted entity graph connects to the entities a query names — seeds looked up by exact name in one store round
  trip (word runs, possessives, and substrings of CJK/Hangul words so particles do not hide a name), a bounded walk of
  `MaxHops` around them (`HopDecay` per hop), scored per chunk by the entities it mentions — within the same metadata
  `Filters` the vector and keyword legs take (a document scope also cuts entities before chunks are fetched). Every graph
  store registration registers it (`AddGraphChunkRetrieval`).
- **The persisted graph as a third leg of a scoped hybrid search: `HybridSearchOptions.GraphOptions`.** Set a
  `GraphLegOptions` (the retriever's options plus `Weight`, default 0.3, added on top of the vector and keyword weights) and
  `IHybridSearchService` — the core service and the Qdrant service alike — fuses the graph's chunks with the other two
  legs under the same `Filters` (the leg's own `Filters` win when set). Rows carry `GraphScore` and `GraphRank`
  (`int.MaxValue` when the graph did not find the row) and `AppliedFusion.GraphWeight`. RRF, WeightedSum,
  RelativeScoreFusion and Maximum take the third leg; Product or HarmonicMean set with it throws `ArgumentException`, and a
  service-chosen one becomes RRF. Asking for the leg without a registered graph store throws `InvalidOperationException`.
  A failing graph backend empties the leg like the other two; leaving `GraphOptions` null changes nothing.

### Changed
- **Breaking:** `SearchSource` is a `[Flags]` enum with explicit values — `None = 0`, `Vector = 1`, `Sparse = 2`,
  `Both = 3`, `Graph = 4` (before: `Vector = 0`, `Sparse = 1`, `Both = 2`). A row the graph leg also found is
  `Vector | Graph` and so on. Migration: compare with `HasFlag` (or `& SearchSource.Both`) where the graph leg can be on,
  and re-read any stored numeric value.
- **SQLite graph traversal reads what it visited in two queries** instead of one per entity and one per relationship
  (`IGraphStore.TraverseAsync`), which the graph leg calls once per seed.
- **The Qdrant hybrid search service is registered Scoped** (was Singleton), like the core service: it now takes the graph
  leg's retriever, which takes a scoped graph store on SQLite and PostgreSQL.
- **PostgreSQL: indexing new vocabulary is several times faster.** `bm25_terms.term` now uses the `"C"` collation (byte
  order). Terms are only compared for equality and sorted to give writers one insert order, so the database's
  linguistic collation bought nothing and cost every term insert and document-frequency update a locale comparison per
  index level — measured on Korean text under `en_US.utf8`, indexing 2,000 chunks with a fresh vocabulary went from
  107 s to 31–33 s. A table created by an earlier release is converted once on first open (the column type does not
  change; its unique index is rebuilt under a short exclusive lock). Search results are unchanged.

### Fixed
- **A rule-extracted or custom-pattern entity is found by a lower-case name.** `GraphEntity.NormalizedName` is now always
  case-folded; the rule-based extractor and custom patterns used to store it as written («Apple Inc»), so the SQLite and
  PostgreSQL name lookups (which compare lower-case) and query-entity matching never found it. A graph stored by an earlier
  release keeps working: the next build that extracts such an entity joins the stored node (it also looks the name up as
  written) and writes it back folded; nodes read back from the store key folded.

### Dependencies
- Re-pinned sibling package(s) `FluxCurator` 0.14.0 -> 0.15.0.
- Re-pinned sibling package(s) `FluxGuard.Remote` 0.21.0 -> 0.22.0.

## [0.96.0] - 2026-10-15

### Added
- **A keyword index rebuild can be watched and waited for.** `KeywordIndexStatistics.Rebuild` (from
  `GetStatisticsAsync()`) reports the re-tokenization an index started on opening under a different analyzer or field
  set — `Change`, `Completed` / `Total` chunks, `Status` (`Running`, `Interrupted`, `Failed`) — and
  `IKeywordSearchService.WaitForMaintenanceAsync()` completes when it has finished (default implementation: completes at
  once, so other implementations keep compiling).
- **An interrupted rebuild continues where it stopped.** Each batch commits a cursor with its rows; a host stopped
  part-way (deploy, restart, health-check kill) continues after the last committed batch on its next open. A cursor
  recorded toward a different analyzer or field set is dropped. Processes sharing one PostgreSQL index take turns batch
  by batch instead of each rewriting it.

### Changed
- **Breaking**: opening a relational keyword index no longer waits for the rebuild a changed analyzer or field set
  needs. `EnsureSchemaAsync` and the first keyword call return once the schema is ready; the rebuild runs in the
  background, and searches meanwhile see the index as it stands (partial keyword recall until it completes). Writes
  are not blocked. A rebuild batch reads its chunks after locking them, so a chunk rewritten or deleted during the
  rebuild ends as the writer left it. Migration: if your host must not serve partial keyword recall, await
  `WaitForMaintenanceAsync()` on the keyword service before serving.
- **Keyword-index writes cost a few statements per batch instead of one per posting.** Indexing, re-indexing, document
  replacement and the definition rebuild now delete a batch's postings in one statement per relation and write its
  chunks, postings, field postings and filter rows as set inserts (PostgreSQL: one `unnest` insert per relation;
  SQLite: multi-row `VALUES`). Terms that already have a row are looked up instead of re-inserted, and only the term
  rows whose document frequency moves are locked and checked for cleanup. Measured on PostgreSQL in Docker, rebuilding
  2,000 stored chunks whose terms did not change went from 220 s to 17 s.
- The plain index `idx_bm25_terms_term` is dropped on first open: `bm25_terms.term` is `UNIQUE`, which already indexes
  it, and the second index doubled the cost of every term insert and document-frequency update.
- **Breaking** (custom keyword backends only): `RelationalKeywordSearchService` no longer has the abstract
  `UpsertChunkSql`, `UpsertPostingSql` and `UpsertFieldPostingSql`; rows are written through the new protected virtual
  `InsertRowsAsync(connection, table, columns, values, conflictClause, cancellationToken)`, whose default writes
  multi-row `VALUES`. Migration: delete those three overrides from a subclass; override `InsertRowsAsync` only if your
  database has a faster array-valued insert.

### Fixed
- **A keyword index written before 0.93.0 under the analyzer you still register is no longer re-tokenized on first
  open.** Such an index records no analyzer; the first open now re-analyzes an evenly spaced sample of up to 1,024 stored
  chunks and compares the result with their stored body and field postings. When every sampled chunk matches, the
  analyzer is recorded as it stands (one information line, no rewrite); when one differs, the index is re-tokenized
  once as before, and the warning names the differing chunk.
- **Spellings an analyzer emits in different case now count as one term.** A custom analyzer that keeps case (`Index`,
  `index`) wrote one posting whose frequency was the last spelling's count instead of their sum; the frequency is now
  the sum, so BM25 ranks such a chunk as it ranks the lower-cased text.

### Dependencies
- Re-pinned sibling package(s) `FileFlux` 0.63.0 -> 0.63.1, `LMSupply.Embedder` 0.121.0 -> 0.122.0, `LMSupply.Generator` 0.121.0 -> 0.122.0, `LMSupply.Reranker` 0.121.0 -> 0.122.0. `FluxIndex.Providers.LMSupply` 0.96.0 is built against LMSupply 0.122.0, which renamed the embedder's `ModelInfo` to `EmbedderModelInfo`: move `LMSupply.*` and `FluxIndex.Providers.LMSupply` together (0.95.0 with LMSupply 0.122.0 fails at run time).

## [0.95.0] - 2026-10-15

### Added
- **FluxIndex takes a `Microsoft.Extensions.AI` embedding generator directly.** `FluxIndexContext.CreateBuilder()
  .UseEmbeddingGenerator(documents, queries)` — or `services.AddEmbeddingGeneratorEmbedding(queriesServiceKey)` over the
  container's generator — embeds with any `IEmbeddingGenerator<string, Embedding<float>>` (OpenAI, Azure OpenAI, Ollama,
  LMSupply, IronHive) without an `IEmbeddingService` implementation. An asymmetric model's query side is a second
  generator; without it the documents generator embeds queries. Batches are one generator call. The index identity is the
  generator's provider, model id and dimension: a generator that reports no model id, or no dimension when
  `EmbeddingGeneratorServiceOptions.Dimensions` is unset, throws at construction, and a vector of another size throws
  when it arrives. `FluxIndex.Core` now references `Microsoft.Extensions.AI.Abstractions`.

### Removed
- **Breaking**: `IEmbeddingService.GetMaxTokens` and `CountTokensAsync` (and their `EmbeddingServiceBase` defaults) —
  nothing in FluxIndex read them. Migration: delete those members from your implementations; an `override` of either no
  longer compiles.

### Changed
- **Breaking**: the enrichment pipeline's `EmbeddingGenerationOptions` record is now `MultiRepresentationEmbeddingOptions`
  (`IDocumentEnrichmentPipeline.GenerateEmbeddingsAsync`), so it no longer collides with `Microsoft.Extensions.AI`'s type
  of that name in files importing both. Migration: rename the type where you construct it.

## [0.94.0] - 2026-10-15

### Added
- **`SearchOptions.MetadataFilters` takes a collection, matching any of its elements.** A search scoped to «these
  documents» or «any of these tags» runs through `Retriever.SearchAsync` — with its reranker and cache — instead of a
  direct `IHybridSearchService` call: `MetadataFilters = { [FilterKeys.DocumentId] = new[] { "doc-1", "doc-7" } }`. A scalar
  matches as before; a value outside the filter contract (an object, an empty or nested collection) throws
  `ArgumentException` when the search starts. **Breaking**: the property is `Dictionary<string, object>` (was
  `Dictionary<string, string>`) — migration: write `new Dictionary<string, object>` where you built the dictionary, and
  cast where you read values back.
- **`Retriever.SearchAsync(query, SearchOptions)` caches hybrid results per scope**, as it already did on the vector path:
  the search cache (on by default, `RetrieverOptions.CacheDuration`, `CacheOptions.EnableSearchCache`) now keys the fused
  results by query, scope and fusion settings, and every write through the indexer invalidates them. The reranker and the
  retrieval guard still run on every call. As on the vector path, a write that bypasses the indexer is not seen until the
  entry expires — turn the cache off with `EnableSearchCache = false` if you write to the store directly.
- **A filtered `FluxIndexContext.SearchAsync` uses the semantic cache, within its scope.** It used to bypass the cache
  whenever a filter was set — the cache entry did not record the filter — so a tenant- or collection-scoped app never had
  a semantic cache. Entries now carry their scope: a lookup only matches entries stored under the same filter scope, so
  two tenants asking the same question never share an answer, and the unfiltered entries stay where they were.
  **Breaking** (implementers and direct callers of `ISemanticCacheService`): `GetCachedResultAsync` and
  `SetCachedResultAsync` take a `scope` after the query — `FilterScope.Of(filters)`, or `FilterScope.Unscoped` for a
  search without one. The SQLite and PostgreSQL caches add a `Scope` column to an existing `semantic_cache` table on
  start-up (its rows are unscoped); Redis names a scoped entry by its scope and query and keeps unscoped keys as they were.
- **`FilterScope.Of(filters)` names the scope a metadata filter selects** — the same name however the filter is written
  (key order, a scalar or a one-element list, duplicates), a different name for a different scope. The search cache keys
  by it; use it to key anything you cache per scope.

### Fixed
- **Breaking** — **A hybrid search with `UseQuantizedSearch` keeps its filter.** The quantized vector leg took no filter,
  so a scoped search returned chunks from outside its scope (another tenant's, another workspace's). `IQuantizedVectorStore
  .SearchQuantizedAsync` and `.SearchWithRerankAsync` take `filters` (before the token) and apply them before ranking, in
  the SQLite and PostgreSQL quantized stores and the quantized decorator alike; the hybrid service passes the vector leg's
  filter. Migration: an `IQuantizedVectorStore` implementation adds the parameter and applies it; a caller that passed the
  token by position names it (`cancellationToken: ct`).
- **Two searches whose filters held different collections under one key no longer share a cache entry.** The search cache
  key printed each filter value, and every `List<string>` prints as the same type name, so the filter overload of
  `Retriever.SearchAsync` answered the second scope with the first scope's cached results.
- **`QdrantOptions.OnDiskPayload` stores the payload on disk, as documented.** It set the collection's vectors to be served
  from disk instead (`VectorParams.OnDisk`) and left the payload where the server put it. Collections this store creates
  now get `on_disk_payload`; an existing collection keeps the settings it was created with — recreate it to change them.

### Dependencies
- Microsoft.Extensions.* and Entity Framework Core 10.0.13 (.NET servicing), Npgsql.EntityFrameworkCore.PostgreSQL 10.0.3,
  StackExchange.Redis 3.4.5, Neo4j.Driver 6.3.0, Qdrant.Client 1.19.0.

## [0.93.0] - 2026-10-15

### Changed
- **Breaking** — **The keyword index splits Korean, Japanese and Chinese text into character bigrams by default.**
  With no `ITextAnalyzer` registered it used to keep every whitespace-delimited word as one term, so a query's bare stem
  (`규정`) never matched its inflected forms (`규정에`, `규정을`); on Korean MIRACL that default scored nDCG@10 0.290
  against 0.408 for the bigram analyzer. The default is now `CjkBigramTextAnalyzer`; Latin text is tokenized as before.
  `DefaultTextAnalyzer` is renamed `WordTextAnalyzer` — migration: register `WordTextAnalyzer.Instance` to keep whole
  words.
- **Breaking** — **The keyword index rebuilds its terms when it is opened with another analyzer or field set.** It stored
  terms analyzed at write time and queried with whatever analyzer was registered now, so changing the analyzer (or
  `KeywordFieldOptions`) on an existing index left old chunks unmatchable by the new terms, with no error. The index now
  records its analyzer and field set; opened with different ones it re-tokenizes its stored chunks from their stored
  text before first use (logged as a warning; nothing is re-embedded). An index written by an earlier release records no
  analyzer and is rebuilt once on first open. `ITextAnalyzer` gains `Identity` — migration: a custom analyzer returns a
  stable name and changes it whenever its output would change.

- **Breaking** — **Hybrid search reads a Korean, Japanese or Chinese query as a natural-language query, not a keyword
  lookup.** The default fusion heuristic counted whitespace tokens, so a two-word Korean question («중국의 수도는?») was
  weighted 0.7 toward the keyword leg; and Dynamic Alpha Tuning recognized a question only by whole English or Korean
  question words, so Korean questions («…어디인가?», «…누군가요») were typed as keyword searches. A query with CJK text is
  now vector-first (RRF 0.8 / 0.2) at any length, and a query that ends with a question mark or holds a question word
  (Korean ones as the start of a word) is a natural question. Measured on Korean MIRACL: the default hybrid goes from
  nDCG@10 0.729 to 0.761 (vector alone 0.765); English queries are unchanged (BEIR NFCorpus, where the heuristic beats
  every fixed weighting). Queries that set the fusion themselves are unaffected.

### Added
- **`AddLMSupplyEmbedding` logs where the embedding model runs when it loads**, through the container's logger: the
  active providers at Information, and a Warning when a GPU provider was asked for by name and the model runs without
  one. LMSupply reports a fallback to the CPU only through `Trace`, which a host logging through
  `Microsoft.Extensions.Logging` does not see. `LMSupplyEmbeddingService.ActiveProviders` gives the same list.

### Fixed
- **`Indexer.IndexBatchAsync` embeds across documents.** Each document was embedded in its own call, so a batch of
  one-chunk documents (passages, messages, records) made one embedding call per document however large the batch. The
  chunks of a batch now go to the embedder in calls of up to 64, whole documents per call, groups running up to the
  batch's parallelism. A call the embedder fails falls back to embedding its documents one by one, so a document it
  refuses still fails alone (`BatchIndexingException`).
- **`HybridSearchOptions.EnableDynamicAlphaTuning` runs Dynamic Alpha Tuning in an SDK context.** The builder did not
  register the tuning service, and with one constructor per combination of optional collaborators a container picked the
  quantizer-only constructor whenever no tuning service was registered — so the option fell back to the query heuristic,
  and `AppliedFusion.SelectedBy` said `QueryHeuristic`. The builder now registers it, the service has one constructor
  whose quantizer and tuning service are optional, and a service without a tuning service throws
  `InvalidOperationException` when the option is on instead of ignoring it. **Breaking** (direct construction): the
  constructor overloads that took the quantizer before the logger are replaced by
  `HybridSearchService(vectorStore, keywordSearch, embedding, logger, quantizer = null, dynamicFusion = null)`;
  migration: move the logger before them. The four-argument constructor is unchanged.

### Dependencies
- Re-pinned sibling package(s) `LMSupply.Embedder` 0.120.0 -> 0.121.0, `LMSupply.Generator` 0.120.0 -> 0.121.0, `LMSupply.Reranker` 0.120.0 -> 0.121.0.
- Re-pinned sibling package(s) `FileFlux` 0.62.0 -> 0.63.0.

## [0.92.0] - 2026-10-14

### Changed
- **Breaking** — **`Indexer.IndexBatchAsync` no longer drops a document it could not index without telling the caller.**
  When a document's preparation or embedding failed (an embedding server refusing a long passage, say), the batch logged
  it and returned the ids that were written — a caller learned of the gap only by comparing that list with its input. The
  batch still writes every other document, then throws `BatchIndexingException`: `IndexedIds` (what was written, in input
  order) and `Failures` (each document left out, with its exception). Migration: a caller that tolerates partial batches
  catches `BatchIndexingException` and reads `IndexedIds`; progress reports and `BatchCompleted` are unchanged.

### Added
- **`BatchIndexingException`** (see above).

### Documentation
- **The guide's «Basic Search» example says what it is**: `Retriever.SearchAsync(query, maxResults, minScore)` is vector-only
  (it was labelled adaptive); hybrid and strategy choice are named next to it. The README says `Fusion` is on
  `IHybridSearchService` results, not on the SDK's `SearchAsync` results.
- **`docs/QUALITY-BENCHMARKS.md` names the public benchmarks for retrieval quality**: MTEB(kor, v2) led by MIRACL-ko
  (nDCG@10, Recall@100 against the BM25 baseline), MIRACLReranking for the reranker, BEIR for English.
- **Every C# example in `docs/` compiles as its guide assembles it** — the design document and the documentation index
  are now compiled too. The «Storage Modes» example in `docs/README.md` declared `var ctx` twice in one block, so a reader
  who copied it got a compile error; the two contexts are now `local` and `production`.

### Dependencies
- Re-pinned sibling package(s) `LMSupply.Embedder` 0.118.0 -> 0.119.0, `LMSupply.Generator` 0.118.0 -> 0.119.0, `LMSupply.Reranker` 0.118.0 -> 0.119.0.
- Re-pinned sibling package(s) `FileFlux` 0.59.2 -> 0.59.3, `Iyu.Conventions.Testing` 0.9.0 -> 0.10.0, `Iyu.Conventions.Testing.Snippets` 0.9.0 -> 0.10.0, `LMSupply.Embedder` 0.119.0 -> 0.120.0, `LMSupply.Generator` 0.119.0 -> 0.120.0, `LMSupply.Reranker` 0.119.0 -> 0.120.0.
- Re-pinned sibling package(s) `FileFlux` 0.59.3 -> 0.60.0.
- Re-pinned sibling package(s) `FileFlux` 0.60.0 -> 0.61.0.
- Re-pinned sibling package(s) `WebFlux` 0.26.0 -> 0.26.1.
- Re-pinned sibling package(s) `FileFlux` 0.61.0 -> 0.62.0.

---

## [0.91.1] - 2026-10-12

### Changed
- **The SQLite vector store (`SQLiteVectorStore`) and the quantized store load only a document scope's vectors.** Both read
  every stored vector into memory for each search. Under a `FilterKeys.DocumentId` scope they now ask the `DocumentId`
  index for the scope's rows only. The quantized store also matches the filter before scoring, so it no longer scores
  chunks the filter drops. Answers are unchanged.

### Dependencies
- Re-pinned sibling package(s) `FileFlux` 0.59.0 -> 0.59.1.
- Re-pinned sibling package(s) `FileFlux` 0.59.1 -> 0.59.2.

## [0.91.0] - 2026-10-12

### Added
- **`MetadataFilterMatcher.DocumentIds`: the document ids a filter's `FilterKeys.DocumentId` entry allows** (null when the
  filter has none, or admits a missing id). A store that can look rows up by document id resolves the scope first, so a
  scoped search costs what the scope costs.

### Changed
- **A folder or file scope on the SQLite vector store no longer scans every stored vector.** When the KNN window cannot
  fill `topK` under a `FilterKeys.DocumentId` scope, the exact scan now reads only the scope's vectors (resolved through
  the `DocumentId` index) instead of all of them. Measured over 6,000 chunks, `topK` 10: a 100-document scope went from
  ~65 ms to ~19 ms (unscoped ~6 ms). The answer is unchanged. A scope written as another metadata key still scans
  everything.
- **The nuget.org «Release Notes» of every package link to the GitHub release of its version**, whose notes are this CHANGELOG's section for that version.

### Dependencies
- Re-pinned sibling package(s) `FluxImprover` 0.19.0 -> 0.20.0, `LMSupply.Embedder` 0.116.0 -> 0.117.0, `LMSupply.Generator` 0.116.0 -> 0.117.0, `LMSupply.Reranker` 0.116.0 -> 0.117.0, `WebFlux` 0.25.0 -> 0.26.0.
- Re-pinned sibling package(s) `FileFlux` 0.58.0 -> 0.59.0.
- Re-pinned sibling package(s) `LMSupply.Embedder` 0.117.0 -> 0.117.1, `LMSupply.Generator` 0.117.0 -> 0.117.1, `LMSupply.Reranker` 0.117.0 -> 0.117.1.
- Re-pinned sibling package(s) `LMSupply.Embedder` 0.117.1 -> 0.118.0, `LMSupply.Generator` 0.117.1 -> 0.118.0, `LMSupply.Reranker` 0.117.1 -> 0.118.0.

---

## [0.90.0] - 2026-10-11

### Removed
- **Breaking: `SelfRAGOptions.MinResults` is removed.** Self-RAG never read it: an iteration stops on `QualityThreshold` and
  returns at most `MaxResults`. Setting it had no effect. Migration: delete the assignment; to require more results, raise
  `QualityThreshold` or check the count of `SelfRAGResult.FinalResults`.

### Dependencies
- Re-pinned sibling package(s) `LMSupply.Embedder` 0.115.1 -> 0.116.0, `LMSupply.Generator` 0.115.1 -> 0.116.0, `LMSupply.Reranker` 0.115.1 -> 0.116.0.
- Re-pinned sibling package(s) `FileFlux` 0.57.0 -> 0.58.0.

---

## [0.89.0] - 2026-10-11

### Removed
- **Breaking: `AIMetadataExtractionOptions` keeps only what the indexer hands your `IMetadataExtractor`** — `Strategy`,
  `MinConfidence` and `CustomPrompt` (set through `IndexingOptions.WithAIMetadataExtraction`). `EnableAdaptiveSampling`,
  `MaxTokens`, `ContinueOnFailure`, `MaxRetries`, `RetryDelayMs`, `TimeoutMs`, `EnableCaching` and `CacheTTL` are removed: no
  setting reached them on the indexing path, and FluxIndex ships no extractor that read them. Timeouts, retries and caching
  belong to your implementation; a failed extraction is logged and indexing continues, as before. Migration: if your extractor
  read one of them, take the value from your own configuration.
- **Breaking: more settings nothing read** — `AdaptiveSearchOptions.EnableDetailedLogging` (the log level decides) and
  `UserContext` (no personalisation step), `AgenticRetrievalOptions.EnableAdaptivePlanning` (the loop always re-plans from the
  previous actions), `ContextualHeaderOptions.UsePromptCaching` (no completion option carries it), `GlobalSearchOptions.ScoreConfidence`
  (the answer's confidence is always the average of the summaries used), and `ContextualEmbeddingOptions.GenerateDualEmbeddings`
  (call `GenerateDualEmbeddingAsync` for both embeddings) / `MaxCombinedLength` (nothing truncates the combined text). The
  `generateDualEmbeddings` parameter of `WithContextualEmbedding` and `AddContextualEmbedding(llmThreshold, …)` goes with it.
  Migration: delete the assignments and the second argument.

### Dependencies
- Re-pinned sibling package(s) `WebFlux` 0.24.0 -> 0.25.0.

---

## [0.88.0] - 2026-10-11

### Changed
- **The packages from this repository depend on each other at exactly the same version** (`[x.y.z]`), not a floor.
  A consumer that moves one of them while a family member it depends on resolves at an older version now gets restore warning NU1608 naming
  the pair (an error where warnings are errors) — before, the mixed versions restored silently and could fail at run time.
  A member that reaches you only through another package's floor is not covered: pin every member you load and move them together.
- **Breaking: the FileFlux integration runs the LLM refine stage only when `FileFluxOptions.EnableLlmRefine` is on.** The
  switch (off by default) and `LlmRefineOptions` were read by nothing: the integration handed FileFlux processing options
  with only chunking set, and FileFlux runs its refine stage by default — so with a text completion service registered,
  every processed file was rewritten by an LLM with FileFlux's default settings whatever the switch said. Now the switch
  decides on both the whole-document and streaming paths of `FileFluxIntegration` and on the file and content paths of
  `DocumentProcessingPipeline` (which takes `IOptions<FileFluxOptions>`; its raw-text extraction never refines), and
  `LlmRefineOptions` is FileFlux's own `LlmRefineOptions`
  (`null` = FileFlux defaults) instead of the mirror `LlmRefineOptionsConfig`, which is removed. Migration: set
  `EnableLlmRefine = true` to keep refining; replace `LlmRefineOptionsConfig` with `FileFlux.Core.LlmRefineOptions`.

### Removed
- **Breaking: `GradingCriteria.RequiredEntities` and `ProhibitedPatterns`** — nothing read them. Migration: delete the
  assignments.
- **Breaking: `ICacheStore.WarmupAsync` with `CacheWarmupOptions` and `CacheWarmupResult`.** The Redis store warmed nothing:
  it returned the entry counts already in the cache as «warmed up» and ignored every option. Warm a cache by reading
  through it from the application. Migration: delete the call.
- **Breaking: options nothing read** — `CacheMaintenanceOptions.TargetMemoryUsagePercent`/`CompactStorage`/`UpdateStatistics`
  (maintenance removes expired and cold entries only), `QuantizationOptions.TrainingSamples` (the migration's
  `MigrationOptions.TrainingSampleSize` is the sample size) and `NormalizeVectors` (no quantizer normalizes),
  `QuantizedVectorStoreOptions.StoreOriginalEmbeddings` (the wrapped store always keeps them) and `DefaultCandidateMultiplier`
  (`HybridSearchOptions.QuantizedCandidateMultiplier` and the `candidateMultiplier` argument decide), `ClassificationOptions.Enabled`
  (registering the classifier is the switch) and `CacheExpirationHours` (your `IClassificationCacheService` owns expiry),
  `ClassificationValidationOptions.DuplicateThreshold` (the duplicate check is an exact content hash),
  `SelfRAGOptions.EnableContextExpansion`/`EnableMultiPerspectiveSearch` (no such step in the search loop), and
  `SelfRAGServiceOptions.DefaultMaxIterations`/`DefaultQualityThreshold` (per-call `SelfRAGOptions` carries them).
  Migration: delete the assignments.

## [0.87.0] - 2026-10-10

### Fixed
- **Breaking: a cancelled chunk-graph walk throws `OperationCanceledException`.** `TraverseBfsAsync`, `TraverseDfsAsync`,
  `FindShortestPathAsync`, `FindKShortestPathsAsync`, `FindStrongestPathAsync`, `FindAllPathsAsync`,
  `FindConnectedComponentsAsync` and `FindBridgeChunksAsync` stopped on cancellation and returned what they had — a lone start chunk, «no path»,
  a partial list — as if the walk had finished. Migration: catch `OperationCanceledException` where you cancel.
- **`VerificationOptions.CustomCriteria` weighs that call's grades.** It was never read: every call graded with the
  service's `DefaultCriteria`, which is still used when it is null (the default).
- **A verification cancelled during parallel grading throws at once** instead of grading the remaining documents as
  «Verification timeout» first (the per-document timeout still grades that way).
- **`SmallToBigOptions.MaxWindowSize` caps the window** (adaptive recommendation or `DefaultWindowSize`); it was never read.
  The default (10) matches the old fixed cap.
- **Breaking: `GetNeighborhoodAsync(chunkId, maxHops, options)` stops at `maxHops` when options are given.** It walked to the
  options' `MaxDepth` (5 by default) instead; the options still contribute their relationship, strength, direction and
  document filters, and the caller's object is not changed. Migration: pass the depth you want as `maxHops`.

### Removed
- **Breaking: graph and small-to-big settings nothing read.** `PathFindingOptions.WeightType` (with the `PathWeightType`
  enum), `UseRelationshipStrength` and `TimeoutMs` (`FindShortestPathAsync` counts hops and `FindStrongestPathAsync`
  weighs strength — the method chooses, not a setting; use the cancellation token for a time limit), `SmallToBigOptions.TimeoutMs` (Core and SDK), `ContextExpansionOptions.MaxExpansionDistance` (expansion follows the
  window size) and `QueryDecompositionOptions.MaxDecompositionDepth` (decomposition is one level). Migration: delete the
  assignments.
- **Breaking: rerank, verification and synthesis settings nothing read.** `ListwiseRerankOptions.UseLlm`,
  `UseAttentionScoring` (the `Method` decides) and `IncludeExplanation` (no explanation is produced), `RerankOptions.Model`
  and `ModelParameters` (the registered reranker decides), `VerificationOptions.MaxHallucinationRisk` and
  `IncludeDetailedReasoning`, `IterativeRetrievalOptions.IncludeReasoningTrace` (the iterations are always returned) and
  `AnswerSynthesisOptions.StructuredAnswer`. Migration: delete the assignments.

## [0.86.0] - 2026-10-10

### Fixed
- **Breaking: the enrichment presets take effect.** `AddDocumentEnrichmentPipelineBasic` and
  `AddDocumentEnrichmentPipelineWithAI` reassigned their lambda's parameter, so the registered configuration was always
  the plain default: «Basic» still ran entity extraction, keywords and LLM summaries when a completion service was
  registered, «WithAI» never turned on HyDE, summary embeddings or questions, and its `configure` never applied.
  `EnrichmentPipelineConfig`'s properties are now settable, so `AddDocumentEnrichmentPipeline(configure)` can change
  them. Migration: a caller of «Basic» that relied on the extra enrichment registers the plain pipeline instead.
- **`EnrichmentEntityOptions.EntityTypes` reaches the extractor** (empty = every type, as before).
- **`CorrectiveRAGOptions.Timeout` limits the correction.** It was never read; it is now `TimeSpan?`, null by default (no
  limit, as before), and when set an over-long correction throws `TimeoutException` (the caller's cancellation still
  throws `OperationCanceledException`).
- **`GraphTraversalOptions.DocumentIdFilter` keeps a chunk-graph walk inside one document.** `TraverseBfsAsync`,
  `TraverseDfsAsync` and `GetNeighborhoodAsync` ignored it; with it set they now only step to chunks of that document (null,
  the default, walks across documents as before).
- **`EntityGraphMergeOptions.UseEmbeddingsForMatching` merges entities by embedding.** When set, two entities of the same
  type whose embeddings are both present also match at cosine similarity ≥ `EntitySimilarityThreshold`; off by default, as
  before.

### Removed
- **Breaking: settings Corrective RAG never read.** `CorrectiveRAGOptions.CorrectThreshold` and `AmbiguousThreshold`
  (grading always used the service's `CorrectiveRAGServiceOptions` thresholds — set them there, with
  `AddCorrectiveRAGService(o => …)`), `EnableWebSearch` (there is no web retrieval), `EnableDetailedLogging` (use the log
  level), `RetryCount`, and `CorrectiveRAGServiceOptions.MaxRetries` (nothing retried). Migration: delete the
  assignments; move threshold values to the service options.
- **Breaking: enrichment settings nothing read.** `EnrichmentOptions.MinEntityConfidence` and `ExtractRelationships`
  (duplicates — extraction reads `EntityExtractionOptions.MinConfidence` / `ExtractRelationships`), `AnalyzeQuality`,
  `CacheEmbeddings`, `GenerateEntityEmbedding`, `GraphBuildOptions` (enrichment builds no graph), and
  `EnrichmentEntityOptions.ResolveCoreferences` / `LinkExternalKnowledge` (no such step exists). Migration: delete the
  assignments; set the entity values on `EntityExtractionOptions`.
- **Breaking: graph and embedding settings nothing read.** `EnrichmentOptions.GenerateHypotheticalQuestions` and
  `EmbeddingGenerationOptions.GenerateQuestionEmbeddings` / `MaxQuestions` (no question embeddings are produced — the
  «WithAI» preset no longer sets it), `EmbeddingGenerationOptions.Types` (duplicated the `Generate*` switches),
  `HyDEDocumentCount` (one hypothetical document is generated), `UseCache` and `ModelId` (no cache, no per-call model);
  `GraphBuildOptions.MergeThreshold` (merging is by normalized name), `CalculateImportanceScores` and
  `MaxCommunityIterations` (communities are connected components); `GraphStoreTraversalOptions.EntityTypes`,
  `IncludeEmbeddings` and `IncludeEvidence` (stores return every entity they reach with what they hold — filter
  `result.Entities` by `Type`); `EntitySearchOptions.PriorityEntityTypes`. Migration: delete the assignments.

## [0.85.0] - 2026-10-10

### Fixed
- **The sqlite-vec store returns the vectors it stored.** `SQLiteVecVectorStore.GetAsync`, `GetByDocumentIdAsync` and
  `GetChunksByIdsAsync` read each chunk's vector back from the vec0 table into `DocumentChunk.Embedding`, as every other
  store does; before, they always returned `Embedding = null`. `Retriever.FindSimilarAsync` on this store therefore fell
  back to its keyword search without saying so — it now compares the stored vectors. The shared vector-store contract
  suite holds every store to the round trip.

### Changed
- **Breaking** — **one semantic cache contract, and the SQLite/PostgreSQL caches now serve search.** Search reads
  `ISemanticCacheService`, which only Redis implemented. The SQLite and PostgreSQL caches implemented a second
  interface, `ISemanticCache`, that nothing on the search path consumed, so with those providers no search ever read
  from or wrote to the cache. Old → new:
  - **Storage selectors no longer pick a cache.** `UseSQLite`, `UseSQLiteInMemory`, `UsePostgreSQL`, `UseLocalStorage`
    and `UseBestInClass` set `SemanticCache.Provider` (inert); they leave it at `"None"`, and `UseSQLite` alone no
    longer creates a `semantic_cache` table. Caching is **opt-in**:
    `WithSemanticCacheOptions(o => o.Provider = "SQLite" | "PostgreSQL" | "Redis")`. It answers *similar* queries
    (cosine ≥ the threshold, 0.95 by default), so two different questions can share an answer. Turn it on where that is
    acceptable.
  - With a provider opted in, `FluxIndexContext.SearchAsync` answers similar unfiltered queries from the cache, at one
    query embedding per search.
    - A hit is used only if the stored request asked for at least as many results with a minimum score no higher, and
      it is trimmed to the current request.
    - Filtered searches neither read nor fill the cache.
    - Every indexer write empties it.
    - A failing lookup or store is logged and the search continues.
    - An unreadable stored row is a miss.
  - **Thresholds:** `SemanticCacheOptions.SimilarityThreshold` (now `float?`) reaches the lookup; null lets the cache's
    own `SimilarityThreshold` decide. SQLite, PostgreSQL and Redis (new `RedisSemanticCacheOptions.SimilarityThreshold`)
    all default to 0.95. Before, the context asked for a fixed 0.95, and the storage caches' unread option said 0.85.
  - **Build errors:** two registered caches, or a provider opted into without its storage package (`AddSQLiteStorage()`
    / `AddPostgreSQLStorage()`), fail at `Build()` and name the fix. A cache registered through `ConfigureServices`
    with `Provider = "None"` keeps working.
  - **Removed:** `ISemanticCache`, `CacheResult`, `CacheMetadata`, `SimilarQuery`, `CacheStatistics`,
    `CacheOptimizationResult`, and the caches' `GetAsync`/`SetAsync`/`HasSimilarQueryAsync`/`FindSimilarQueriesAsync`/
    `InvalidateAsync`/`ClearAsync`/`GetStatisticsAsync`/`OptimizeAsync`. The caches expose the `ISemanticCacheService`
    members.
  - **Changed:**
    - `ISemanticCacheService.GetCachedResultAsync` takes `float? similarityThreshold = null` (was `float = 0.95f`) and
      gains `ClearCacheAsync`, which implementers add.
    - The SQLite/PostgreSQL caches are singletons.
    - PostgreSQL `SemanticCacheEntity.Results`/`Metadata` → `ResultsJson`/`MetadataJson` (the columns are unchanged);
      the SQLite entity's `GetResults`/`SetResults` are gone.
    - `FluxIndexContext` and `Indexer` take an optional trailing cache argument.
  - Redis entries stored before this version are misses (no stored request), so a Redis cache starts cold once.
- **`FluxIndexContext.WarmupCacheAsync` pre-loads the cache it says it does.** It handed the queries to the cache
  service, which has no search: the SQLite/PostgreSQL caches stored nothing and Redis only query embeddings, and the
  call still returned `true`. It now runs one unfiltered search per distinct query, so the results are stored and a later
  similar query is a hit. It returns `false` when a search failed (logged; the rest still run) or no cache is registered.
  New optional `maxResults` (results stored per query; a cached entry serves requests for that many or fewer). Breaking
  only for code that passed the cancellation token positionally (pass it by name).
- **`HybridSearchOptions.TimeoutMs` is enforced.** A hybrid search that outlives it throws `TimeoutException`, not a
  shorter result; the caller's own cancellation still throws `OperationCanceledException`. The default is now 0 (no
  limit). It was declared as 30000 but never applied, so an unset option behaves as before. In a batch, the limit
  applies to each query.

### Removed
- **Breaking** — **search and storage options nothing could honour:**
  - `HybridSearchOptions.EnableDiversity`/`DiversityThreshold`: there is no diversity step.
  - `VectorSearchOptions.SimilarityMetric`: the metric is fixed when the store is created.
  - `VectorSearchOptions.BooleanOperator`/`EnablePhraseSearch`/`EnableTermExpansion` and the `BooleanOperator` enum:
    keyword settings on the vector leg; the keyword leg reads `SparseSearchOptions`.
  - `SearchOptions.GraphRAGOptions`: this path does no graph search; graph options go to `IGraphRAGService.QueryAsync`.
  - `SQLiteVecOptions.IndexType`: sqlite-vec only searches flat.
  - `SQLiteVecOptions.Fts5Bm25Weights`: FTS5 `bm25()` takes column weights, not k1/b.
  - `SQLiteVecOptions.BatchTransactionCommitInterval`: batches already commit per `MaxBatchSize`.
  Migration: delete the assignments.

### Dependencies
- Re-pinned sibling package(s) `FluxImprover` 0.18.3 -> 0.19.0.

---

## [0.84.0] - 2026-10-10

### Fixed
- **LLM chunk classification stops at the caller's cancel instead of retrying it.** `LlmChunkClassificationService`
  (`IChunkClassificationService`) counted a cancelled completion call as a failed attempt and called the model again up to `MaxRetries` times before the
  cancel came through. It now surfaces on the first call.
- **`QueryAnalysis.Entities` lists the names a query mentions, so Dynamic Alpha Tuning's «two or more names → more keyword
  weight» rule applies.** The analyzer looked for capitalised words after lower-casing the query, so every query had zero
  entities and the documented rule never fired. Entities now come from the query as written; the first word counts only if
  it is an acronym or has an inner capital (`SQL`, `GitHub`), since its capital is otherwise sentence case. DAT weights move
  toward keyword search for queries naming two or more things, and no others.

### Changed
- **Breaking** — **a caller's cancellation reaches the caller as `OperationCanceledException`.** Old → new, when the
  caller cancels:
  - `FileFluxIntegration.ProcessAndIndexAsync` / `ProcessAndIndexStreamingAsync`: `InvalidOperationException`
    («Failed to process file») → `OperationCanceledException`. (A cancel that FileFlux itself reports as its own exception
    still arrives wrapped until FileFlux passes cancellation through.)
  - SQLite vector storage start-up (`SQLiteVecMigrationService` and the `sqlite-vec` initialisation) with
    `FallbackToInMemoryOnError = true`: a cancelled start-up fell back to in-memory mode and carried on → it throws
    `OperationCanceledException`. Real initialisation failures still fall back.
  Migration: handle `OperationCanceledException` where you handle cancellation.

- **Breaking** — **`QueryAnalysis.ContainsTechnicalTerms` is true only when the query names a term from a technical
  domain** (`TechnicalDomains` is non-empty). Any word longer than six characters used to make it true, so almost every
  prose query counted as technical. `Concepts` is unchanged and stays a separate signal. Retrieval does not move:
  a simple query is still recommended `Hybrid` whether or not it is technical, and Dynamic Alpha Tuning's weights and fusion
  are unchanged (it reads the flag only together with a specificity above 0.5, which already takes a technical term).
  Migration: a caller that relied on the old flag can test `Concepts.Count > 0`.

- **Breaking** — **`IQueryComplexityAnalyzer.RecommendStrategy` recommends only strategies adaptive search executes:**
  `DirectVector`, `KeywordOnly`, `Hybrid`, `MultiQuery`, `TwoStage`. It used to recommend `HyDE`, `SelfRAG` and `Adaptive`,
  which adaptive search ran as `Hybrid`; those queries now get `Hybrid` by name, so their retrieval is unchanged. The
  per-query-type defaults for reasoning and multi-hop queries (`Adaptive`, `SelfRAG`) are `Hybrid` for the same reason.
  Migration: code that compared a recommendation or `UsedStrategy` against `HyDE`, `SelfRAG` or `Adaptive` compares
  against `Hybrid`.

- **Breaking** — **`AdaptiveSearchResult.UsedStrategy` is the strategy that produced the results.** It used to be the
  selected strategy even when a fallback replaced it or when the selected strategy is one adaptive search does not
  execute (which runs as `Hybrid`). The new `AdaptiveSearchResult.SelectedStrategy` is the strategy chosen before the
  search ran (the forced one or the one selected from the query analysis). Strategy statistics, feedback and the
  semantic cache's recorded algorithm now follow the strategy that ran. Migration: read `SelectedStrategy` where you
  need the choice rather than the outcome.

- **Breaking** — **`LearningBasedFusionService` classifies queries with `IQueryComplexityAnalyzer`, the classifier Dynamic
  Alpha Tuning uses**, instead of its own rules, so both fusion paths give a query the same type, complexity and
  technical-term flag. Its own rules disagreed, e.g. "for" matched the comparison word "or". The constructor takes the
  analyzer: `LearningBasedFusionService(IQueryComplexityAnalyzer, ILogger<LearningBasedFusionService>)`, and
  `AddLearningBasedFusion` registers the analyzer when it is missing. Learned models stay keyed by `QueryType` names, so
  an exported model still imports; examples may now fall under a different type than they were trained under.
  Migration: pass an `IQueryComplexityAnalyzer` when constructing the service yourself; retrain a persisted model if its
  examples were classified by the old rules.

- **`IQueryComplexityAnalyzer` is registered as a singleton** by `AddDynamicAlphaTuning`, `AddQueryComplexityAnalyzer`,
  `AddLearningBasedFusion` and the context builder (it was scoped). The analyzer holds no state, and the singleton
  learning-based fusion service depends on it.

### Removed
- **Breaking** — **`FluxIndexTextCompletionAdapter` no longer has `AnalyzeStructureAsync`, `SummarizeContentAsync`,
  `ExtractMetadataAsync` and `AssessQualityAsync`.** FileFlux 0.57.0 removed them from `IDocumentAnalysisService` (nothing
  in FileFlux called them), together with their result types. Migration: none for FileFlux; a caller that used the
  adapter's own methods directly calls `GenerateAsync` with its own prompt.
- **Breaking** — **unread query-analysis members are removed:** `QueryAnalysis.Intent`, `Language`, `HasTemporalContext`,
  `EstimatedProcessingTime` and `Metadata`, with the `QueryIntent` and `Language` enums. No decision read them (temporal words
  still raise the complexity and, in a question, make the type `QueryType.TemporalQuery`). Migration: none expected.

- **Breaking** — **never-called feedback and recommendation members are removed:**
  `IQueryComplexityAnalyzer.UpdatePerformanceAsync` with `QueryAnalysisResult`,
  `QueryComplexityAnalyzer.GetHybridSearchRecommendation` with `HybridSearchRecommendation`, and
  `IDynamicFusionService.UpdatePerformanceFeedbackAsync` with `FusionPerformanceFeedback`. Each only logged or returned
  values nothing used. Migration: drop the calls; adaptive-search feedback goes through `IAdaptiveSearchService.UpdateFeedbackAsync`.

### Dependencies
- Re-pinned sibling package(s) `FileFlux` 0.55.0 -> 0.56.0, `WebFlux` 0.23.0 -> 0.24.0.
- Re-pinned sibling package(s) `FileFlux` 0.56.0 -> 0.57.0.

## [0.83.0] - 2026-10-09

### Removed
- **Breaking** — **`IndexingService`, `EnrichedChunkIndexingService`, `Domain.ValueObjects.DocumentMetadata` and
  `Document.UpdateMetadata` are removed.** No registration or SDK path used them; they were a second indexing pipeline
  beside `Indexer`. Migration: index through `Indexer` (`FluxIndexContext`); set document metadata with `Document.Metadata`
  or `Document.SetMetadata`.

- **Breaking** — **`IMetadataEnrichmentService`, `RuleBasedMetadataEnrichmentService` and `AddMetadataEnrichment` are
  removed**, and `AddFluxIndexCore` no longer registers the service. Only the removed `IndexingService` consumed it.
  `DocumentChunk.ChunkMetadata` and `Quality` stay and are still stored. Migration: drop the `AddMetadataEnrichment` call.

- **Breaking** — **the chunk-level relationship record is removed**: `DocumentChunk.Relationships`,
  `DocumentChunk.AddRelationship`, `Domain.Entities.ChunkRelationship`, `MetadataHelper.SerializeRelationships` /
  `DeserializeRelationships` and `MetadataHelper.ReservedKeys.ChunkRelationships`. Nothing wrote it. Stores no longer
  write or read the `_cr` metadata key; a value stored by an earlier release stays an ordinary metadata entry.
  `DocumentReassignment.RewriteMetadata` loses its `chunkIdMap` parameter, which only served that record. Migration: model
  chunk relationships with the hierarchy graph (`IChunkHierarchyRepository`, `IGraphTraversalService`); drop the
  `chunkIdMap` argument.

- **Breaking** — **the hierarchy graph's `ChunkRelationshipExtended` is renamed `ChunkRelationship`**
  (`FluxIndex.Core.Domain.Models`), now the only chunk relationship type. Members, graph store tables and columns are
  unchanged. Migration: rename the type.

- **Breaking** — `Domain.Models.BatchProcessingOptions`: nothing read it. Migration: none expected.

- **Breaking** — **Core's `EnrichedChunkAdapter` / `EnrichedChunkExtensions` (`IEnrichedChunk` → `AugmentedChunk`) and
  `IKeywordExtractionService` are removed, with the adapter's `Application.Models.AugmentedChunk` and `SourceMetadata`.**
  No code called the adapter or used its two types, and the interface had no implementation. Migration: none expected.

## [0.82.0] - 2026-10-09

### Changed
- **Breaking** — **`IFluxIndexContext.GetCacheStatisticsAsync` returns the cache's own `SemanticCacheStatistics`.** It
  copied them into `Domain.ValueObjects.CacheStatistics`, where `TotalQueries` held the number of cached entries and the
  memory size, response times and similarity were always 0 although the cache reports size and response time.
  Migration: read `TotalEntries`, `CacheHits`, `CacheMisses`, `HitRate`, `AverageResponseTimeMs`, `CacheSizeBytes`,
  `ExpiredEntries`.

- **Breaking** — **`SQLiteVecVectorStore.HybridSearchAsync` returns Core's `HybridSearchResult`**, the type its
  `INativeHybridSearch` implementation already reported, now with `FusedRank`, `Source` (which leg found the chunk) and
  `Fusion` (RRF, the effective weights, `Caller` or `ServiceDefault`). The store-local `HybridSearchResult` is removed.
  Migration: `RrfScore` → `FusedScore`, `FtsRank`/`Bm25Score` → `SparseRank`/`SparseScore` (0 when the leg did not find
  the chunk), `FoundInTextSearch`/`FoundInVectorSearch`/`FoundInBoth` → `Source`.

- **Breaking** — **`WebFluxIntegration.IndexMultipleUrlsBatchAsync` returns `UrlBatchIndexingResult`** (was
  `BatchIndexingResult`, the name the SDK's document batch result also uses — the two are different results, URLs vs
  documents). Migration: rename the type in code that names it; its members are unchanged.

- **Breaking** — **`IHybridSearchService.RecommendSearchStrategyAsync` returns `HybridSearchStrategy`** (was
  `FluxIndex.Core.Domain.Models.SearchStrategy`, the name adaptive search's strategy enum also uses — one is a retrieval
  pipeline, the other how a hybrid search weighs its two legs). `BatchHybridSearchResult.Strategy` is the same type.
  `QueryCharacteristics` keeps what the hybrid heuristic decides from — `Length`, `ContainsTechnicalTerms`; `Type`,
  `Complexity`, `ContainsNamedEntities` and `Sentiment` are removed (nothing read them; `Sentiment` was always `Neutral`),
  with `Domain.Models.QueryType` and `SentimentPolarity`. Query classification is `IQueryComplexityAnalyzer`'s
  (`Application.Interfaces.QueryType`). Migration: rename the type; read the analyzer for a query's type.

- **Breaking** — **one `RelationshipType`, in `FluxIndex.Core.Domain.Entities`.** The hierarchy graph's copy in
  `Domain.Models` (`ChunkRelationshipExtended`, graph traversal, small-to-big, the graph stores) is removed; the merged enum
  holds both member sets with fixed values — the enrichment's stored numbers (`Sequential` 0 … `Elaboration` 7) are
  unchanged and `Contrastive` / `Complementary` are 8 / 9. Stored data reads back as before: chunk metadata keeps its numbers,
  the graph stores keep member names. Migration: `Domain.Models.RelationshipType` → `Domain.Entities.RelationshipType`.

- **Breaking** — `FluxIndex.SDK.DocumentMetadata`: nothing took or returned it (the SDK indexes with per-document and
  per-chunk metadata dictionaries). `DocumentMetadata` is now only Core's (`Domain.ValueObjects`). Migration: none expected.

### Fixed
- **The Qdrant hybrid service's recommendation is what it applies.** `RecommendSearchStrategyAsync` answered keyword-first
  for a quoted query and vector-first for a short one, while a search with fusion left unset always used the service's
  fixed RRF 0.7 / 0.3. It now reports those defaults. Search results are unchanged.
- **The SQLite store's native hybrid search scores the vector leg 1/rank.** It scored the first vector hit 0.5, the second
  0.33, … (1/(rank+1)); `VectorScore` of a native hybrid result now reads 1 for the top vector hit.

### Removed
- **Breaking** — `FluxIndex.Core.Domain.ValueObjects` `CacheResult`, `CacheMetadata`, `CacheStatistics` and
  `CacheHitType`: no cache produced or read them. The semantic cache models are `FluxIndex.Core.Application.Interfaces`'
  (`ISemanticCache`) and `SemanticCacheStatistics` (`ISemanticCacheService`). Migration: a `using` of
  `FluxIndex.Core.Domain.ValueObjects` for these names moves to `FluxIndex.Core.Application.Interfaces`.

- **Breaking** — the token-aware search system: `ITokenAwareSearchService` / `TokenAwareSearchService`,
  `IQueryAnalysisService` / `QueryAnalysisService`, `AddTokenAwareSearch`, and `FluxIndex.Core.Application.Models`'
  `QueryAnalysis`, `QueryIntent`, `QueryComplexityLevel`, `QueryEntity`, `EntityType`, `TokenAwareSearchRequest`,
  `TokenAwareSearchResult`, `SelectedChunk` and `SearchStrategy`. The SDK never registered it, and its search ignored the
  recommended strategy and every filter (always a vector search without filters). Query analysis is
  `IQueryComplexityAnalyzer` (adaptive search, dynamic fusion). `AddFluxIndexCore` still registers `ITokenCounter`.
  Migration: none expected — a direct `AddTokenAwareSearch()` caller searches through `IFluxIndexContext` or
  `IAdaptiveSearchService` instead.

- **Breaking** — Core's `SearchService`, `IAdvancedRerankingService`, `EnhancedSearchResult`, and both Core `SearchResult`
  types (`Application.Interfaces`, `Domain.Entities`). Nothing registered `SearchService`, and nothing implemented the
  reranking interface it required; the `Domain.Entities` result was referenced nowhere. `SearchResult` is now only the
  SDK's. `IQualityMonitoringService.EvaluateSearchQualityAsync` takes the scored chunks a search returned
  (`VectorSearchResult`). Migration: an `IQualityMonitoringService` implementation reads `DocumentChunk.DocumentId` and
  `Score` from `VectorSearchResult`.

### Dependencies
- Re-pinned sibling package(s) `FileFlux` 0.53.0 -> 0.54.0.
- Re-pinned sibling package(s) `FileFlux` 0.54.0 -> 0.55.0.

---

## [0.81.0] - 2026-10-09

### Changed
- **Breaking** — **The document processing pipeline runs a requested stage on a real service or refuses it.**
  `AddDocumentProcessingPipeline()` no longer registers placeholder contextual enrichment, QA generation and text
  completion services, so `EnableContextualEnrichment`, `EnableQAGeneration` or `EnableMetadataEnrichment` without the
  matching service threw nothing and returned chunks without context, QA pairs or metadata. Now `ProcessAsync` and
  `ProcessFromContentAsync` throw `InvalidOperationException` naming the option before the document is read.
  `GenerateEmbeddings` is `bool?`: unset embeds when an embedding service is configured (keyword-only otherwise), `true`
  requires one. Migration: register the services (`AddFluxIndexFluxImprover()` provides contextual enrichment and QA
  generation), turn the options off, or set `GenerateEmbeddings = true` where vectors are required. The pipeline's
  constructor takes every service but `IDocumentProcessorFactory` as optional.
- **`AddFluxIndexFluxImprover()` / `AddQAGeneration()` also register FluxIndex.Core's `IQAGenerationService`**, so the
  pipeline's QA stage generates pairs through FluxImprover (contextual enrichment already did this).
- FluxIndex.CLI 0.5.0: `process --contextual-enrich` and `--generate-qa` run through FluxImprover over the CLI's local text
  completion; before, they returned nothing.

- **Breaking** — **`VectorStoreBase.SearchCoreAsync` returns `ScoredChunk`** (was the `FluxIndex.Core.Application.Utilities`
  record struct `VectorSearchResult`, which shared its name with the search result class `FluxIndex.Core.Domain.Models.
  VectorSearchResult` that `Retriever` returns — a file importing both namespaces could name neither). Same shape:
  `ScoredChunk(DocumentChunk Chunk, float Score)`. Migration: in a custom store, rename `VectorSearchResult` to
  `ScoredChunk` in `SearchCoreAsync`.

- **Breaking** — **The SDK's hybrid knobs are on `SearchOptions`**: `VectorWeight`, `KeywordWeight`, `FusionMethod` and
  `RrfK` (all nullable; unset = the hybrid search service chooses per query). The `FluxIndex.SDK.HybridSearchOptions`
  subclass, which shared its name with `FluxIndex.Core.Domain.Models.HybridSearchOptions`, is removed, and with it the SDK
  `RerankingStrategy` enum (same name as Core's; `CrossEncoder` and `Custom` mapped to nothing) and the unused `SearchType`
  enum. `new HybridSearchOptions()` used to mean weighted sum at 0.7/0.3; unset knobs now leave the choice to the service.
  Migration: `new HybridSearchOptions { … }` → `new SearchOptions { … }`; `RerankingStrategy.WeightedAverage` →
  `FusionMethod = FusionMethod.WeightedSum`, `ReciprocalRankFusion` → `FusionMethod.RRF`; set the weights you relied on.

- **Breaking** — **One namespace per folder in FluxIndex.Core's services**: the eleven files under `Application/Services` that
  declared `FluxIndex.Core.Services` (`HybridSearchService`, `BM25SparseRetriever`, `SearchService`, `IndexingService`,
  `AdaptiveSearchService`, `DynamicFusionService`, `QueryComplexityAnalyzer`, `RankFusionService`, `HybridFusion`,
  `SimpleChunkingService`, `SmallToBigRetriever`) now declare `FluxIndex.Core.Application.Services`, like the other 25.
  Migration: `using FluxIndex.Core.Services;` → `using FluxIndex.Core.Application.Services;`. Likewise `IMetadataExtractor`
  moves from `FluxIndex.Core.Interfaces` to `FluxIndex.Core.Application.Interfaces`, and `ExtractedMetadata`,
  `MetadataSchema`, `AIMetadataExtractionOptions` and the batch metadata types from `FluxIndex.Core.Models` to
  `FluxIndex.Core.Application.Models` (the folders they live in).
- **Breaking** — Two more shared names resolved: late chunking's `ChunkBoundary` (`FluxIndex.Core.Application.Services`) is
  `ChunkSpan`, distinct from the hierarchy's `FluxIndex.Core.Domain.Models.ChunkBoundary`; FluxIndex.Integrations.FluxImprover's
  `ChunkQAPairs` is `ChunkQAGenerationResult`, distinct from FluxIndex.Core's `ChunkQAPairs`.

### Removed
- **Breaking** — `NoOpContextualEnrichmentService`, `NoOpQAGenerationService` and `NoOpTextCompletionService` (the
  last one answered every prompt with `Mock response for: …`), and `AddDocumentProcessingPipelineWithFallback()` (now
  identical to `AddDocumentProcessingPipeline()`).
- **Breaking** — `DocumentProcessingOptions.EnableTextCleaning`, which nothing read (FileFlux's refining stage cleans the
  text), and FluxIndex.CLI 0.5.0's `process --clean` flag and `ENABLE_TEXT_CLEANING` setting. `--clean` also shared `-c` with
  `--chunk-size`.
- **Breaking** — **The storage-provider layer is gone**: `IStorageProvider`, `IVectorCapable`, `IGraphCapable`,
  `IRdbCapable`, `ISemanticCacheCapable`, `StorageCapabilities`, `StorageConfiguration`, `IStorageOrchestrator`,
  `StorageOrchestrator`, `AddStorageOrchestrator()`, the `SQLiteUnifiedProvider` / `PostgreSQLUnifiedProvider` /
  `QdrantProvider` / `Neo4jProvider` classes and their `Add…Provider()` methods. The builder never consulted them — a
  registered provider changed nothing. Stores are chosen by the `Add*Storage()` registrations (the last one to register
  a store serves it, as `docs/GUIDE.md` now says). Migration: delete calls to the removed methods; register a custom
  store as the service itself (`IVectorStore`, `IGraphStore`).
- **Breaking** — **`IEntityExtractionService` is gone.** Nothing in FluxIndex registered, implemented or read it; entity and
  relation extraction is `IAdvancedEntityExtractionService`. Migration: implement or depend on `IAdvancedEntityExtractionService`.

### Fixed
- **The provider integration guide's samples compile against this version.** `docs/AI_PROVIDER_INTEGRATION.md` showed the
  Azure.AI.OpenAI 1.x beta API (`OpenAIClient.GetEmbeddingsAsync`, `GetChatCompletionsAsync`), overrode members the base
  classes do not have (`GenerateCoreAsync`) and omitted ones they require (`GetProviderName`); its `ITextCompletionService`
  and `RerankModelInfo` listings did not match the types. The OpenAI samples now use the `OpenAI` 2.x package
  (`EmbeddingClient`, `ChatClient`), every sample overrides the real members, and the LMSupply sample embeds stored text as
  passages and queries as queries. The `<example>` blocks of `EmbeddingServiceBase`, `TextCompletionServiceBase` and
  `RerankerBase` had the same stale calls; they now show the members to implement and point to the guide.
- **The samples in `docs/GUIDE.md`, `docs/ADVANCED_RAG.md` and `docs/REFERENCE.md` compile against this version.** They used
  calls the library no longer has (`IndexRequest`/`IndexBatchAsync`, `ChunkingStrategies.Intelligent`, fusion result members
  `KeywordWeight`/`Method`/`TuningReason`, `TraverseBfsAsync(maxDepth:, maxNodes:)`, `GenerateSummariesAsync`), listed interfaces with
  members they do not declare, and described options that do not exist (`DynamicFusionOptions` — Dynamic Alpha Tuning uses a fixed
  weight table, now shown; the query types of that table). The quick start and the test fixture searched without an embedder, which
  throws; they now use keyword search. Every C# block of the four guides is compiled in CI, one compilation per document.

### Dependencies
- Re-pinned sibling package(s) `FileFlux` 0.51.0 -> 0.52.0, `LMSupply.Embedder` 0.114.0 -> 0.115.1, `LMSupply.Generator` 0.114.0 -> 0.115.1, `LMSupply.Reranker` 0.114.0 -> 0.115.1, `WebFlux` 0.22.4 -> 0.23.0.
- Re-pinned sibling package(s) `FileFlux` 0.52.0 -> 0.53.0.

---

## [0.80.17] - 2026-10-09

### Fixed
- **The `FluxIndex.CLI` tool package (0.4.2) carries the README and the LICENSE text.** The packaging block named `src/` projects
  only, so the tool's gallery page showed just its one-line description.
- **The SQLite stores apply `BusyTimeout`, `CacheSize`, `MmapSize`, `TempStore`, `Synchronous` and `WalAutocheckpoint` to
  every connection.** SQLite keeps these per connection, and they were set once on the startup migration's connection
  only, so every connection a store opened afterwards ran on SQLite's defaults (no busy timeout, a 2 MB cache, no memory
  map). The vector stores (`AddSQLiteVectorStore`, `AddSQLiteVecVectorStore`, `AddSQLiteQuantizedVectorStore`), the
  graph and semantic-cache stores, and a keyword index registered without its own connection string
  (`AddSQLiteKeywordSearch()`) now apply them each time a connection opens. The keyword index used to force
  `synchronous=NORMAL`; it now follows the store's `Synchronous` (default `Normal`).

### Changed
- **The LMSupply embedding identity follows the revision of the paths this library embeds through.** With
  `UseVectorSpaceRevision`, the stored identity (and `EmbeddingIdentity.VectorSpaceRevision`) is now the model's
  `RetrievalVectorSpaceRevision` (LMSupply 0.114.0) — the revision of `EmbedQueryAsync` and `EmbedPassageAsync` — instead of
  the all-paths `VectorSpaceRevision`. LMSupply 0.112.0 moved the all-paths value for E5 and Nomic models because `EmbedAsync`
  gained a default prefix, although their query and passage vectors did not change; their retrieval revision is the value
  they had on LMSupply 0.111.0, so a store built with this library keeps its identity and does not re-embed. An app that
  pinned LMSupply 0.112.0–0.113.0 directly and stored the identity under it sees the identity move back once.

### Dependencies
- Re-pinned sibling package(s) `FileFlux` 0.50.1 -> 0.51.0, `LMSupply.Embedder` 0.111.0 -> 0.114.0, `LMSupply.Generator` 0.111.0 -> 0.114.0, `LMSupply.Reranker` 0.111.0 -> 0.114.0.

---

## [0.80.16] - 2026-10-08

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.50.0 -> 0.50.1. No source changes.

---

## [0.80.15] - 2026-10-08

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.49.2 -> 0.50.0.

### Fixed
- **A document without images is extracted once, not twice, when `ExtractImages` is on.** The pipeline extracted the file
  again to look for images whenever the first extraction found none — through the same reader, so it could not find any —
  and that second pass only ran for a fixed list of formats (`.html`, `.docx`, `.pdf`, `.pptx`, `.xlsx`). Images now come
  from the one extraction for every format the reader returns them for.

---

## [0.80.14] - 2026-10-07

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.49.1 -> 0.49.2, `FluxCurator` 0.13.0 -> 0.14.0, `FluxImprover` 0.18.2 -> 0.18.3, `Iyu.Conventions.Testing` 0.4.0 -> 0.5.0, `LMSupply.Embedder` 0.110.0 -> 0.111.0, `LMSupply.Generator` 0.110.0 -> 0.111.0, `LMSupply.Reranker` 0.110.0 -> 0.111.0, `WebFlux` 0.22.3 -> 0.22.4. No source changes.

---

## [0.80.13] - 2026-10-07

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.49.0 -> 0.49.1, `FluxImprover` 0.18.1 -> 0.18.2, `LMSupply.Embedder` 0.109.0 -> 0.110.0, `LMSupply.Generator` 0.109.0 -> 0.110.0, `LMSupply.Reranker` 0.109.0 -> 0.110.0. No source changes.

---

## [0.80.12] - 2026-10-07

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.48.1 -> 0.49.0. No source changes.

---

## [0.80.11] - 2026-10-07

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.48.0 -> 0.48.1. No source changes.

---

## [0.80.10] - 2026-10-07

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.47.0 -> 0.48.0. No source changes.

---

## [0.80.9] - 2026-10-07

### Changed
- The FileFlux integration calls the processor's extraction with a named cancellation token, so it builds against
  FileFlux 0.47's `ExtractAsync(ExtractOptions?, CancellationToken)` as well as earlier versions. No behaviour change.
- Re-pinned sibling package(s) `FileFlux` 0.46.1 -> 0.47.0.

### Fixed
- **A failed LLM refinement keeps the page spans.** When the completion service fails, `LlmRefinerAdapter` returns the
  input text unchanged; it now returns the input's spans with it (they were dropped, so the result lost its pages).

---

## [0.80.8] - 2026-10-07

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.46.0 -> 0.46.1, `FluxCurator` 0.12.0 -> 0.13.0, `FluxImprover` 0.18.0 -> 0.18.1, `LMSupply.Embedder` 0.108.0 -> 0.109.0, `LMSupply.Generator` 0.108.0 -> 0.109.0, `LMSupply.Reranker` 0.108.0 -> 0.109.0, `WebFlux` 0.22.2 -> 0.22.3. No source changes.

---

## [0.80.7] - 2026-10-07

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.45.0 -> 0.46.0. No source changes.

---

## [0.80.6] - 2026-10-06

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.44.0 -> 0.45.0, `FluxImprover` 0.17.0 -> 0.18.0. No source changes.

---

## [0.80.5] - 2026-10-06

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.43.0 -> 0.44.0, `FluxCurator` 0.11.0 -> 0.12.0, `WebFlux` 0.22.1 -> 0.22.2. No source changes.

---

## [0.80.4] - 2026-10-06

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.42.0 -> 0.43.0. No source changes.

---

## [0.80.3] - 2026-10-06

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.41.1 -> 0.42.0. No source changes.

---

## [0.80.2] - 2026-10-06

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.41.0 -> 0.41.1. No source changes.

---

## [0.80.1] - 2026-10-06

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.40.0 -> 0.41.0, `FluxCurator` 0.10.4 -> 0.11.0, `FluxImprover` 0.16.3 -> 0.17.0, `LMSupply.Embedder` 0.107.0 -> 0.108.0, `LMSupply.Generator` 0.107.0 -> 0.108.0, `LMSupply.Reranker` 0.107.0 -> 0.108.0, `WebFlux` 0.22.0 -> 0.22.1. No source changes.

---

## [0.80.0] - 2026-10-06

### Changed
- **Breaking — a fusion method or weight you set on `HybridSearchOptions` is now used as given.** `FusionMethod`,
  `VectorWeight` and `SparseWeight` are nullable: a value you set reaches the fusion unchanged, and only the ones you
  leave unset (null, the new default) are chosen per query — by Dynamic Alpha Tuning when `EnableDynamicAlphaTuning` is
  on, otherwise by the query heuristic. `EnableAutoStrategy` is removed: it defaulted to on and replaced all three with
  the heuristic's picks, so configured relative-score fusion silently ran as rank-sized RRF. The same override had been
  discarding the weights FluxIndex's own Self-RAG, Corrective RAG, agentic router (keyword-only routing) and adaptive
  search (its Dynamic Alpha Tuning weights) set. Migration: delete `EnableAutoStrategy = false` — what you set now
  sticks; to keep per-query choice, leave the three values unset rather than setting `EnableAutoStrategy = true`.
- **Breaking — every hybrid result reports the fusion that ran.** `HybridSearchResult.Fusion` (`AppliedFusion`: method,
  effective weights, RRF k, and `SelectedBy` = `Caller` / `DynamicAlphaTuning` / `QueryHeuristic` / `ServiceDefault`)
  replaces `HybridSearchResult.FusionMethod`. Migration: read `result.Fusion.Method`.
- With Dynamic Alpha Tuning on and all three values set, the tuning service is no longer called (it has nothing left to
  choose).

### Fixed
- **Qdrant's native hybrid search applies the fusion method you set.** `QdrantHybridSearchService` fused with RRF
  whatever `FusionMethod` said; it now fuses through the same implementation as the in-process hybrid service (new public
  `HybridFusion.Fuse`), so every method means the same thing whichever service is registered. Values you leave unset are
  filled with its defaults (RRF, 0.7 / 0.3) and reported as `SelectedBy = ServiceDefault`.
- **Every fused row carries a confidence.** Only relative-score fusion set `HybridSearchResult.Confidence` (so
  `IsHighConfidence` was always false under the other methods); it is now derived the same way for every method.

## [0.79.1] - 2026-10-06

### Fixed
- **An API key set through the SDK builder always goes over TLS again.** 0.79.0 made `QdrantUseHttps` reach a self-hosted
  Qdrant, but read it alone: a key set without `QdrantUseHttps = true` (which before 0.79.0 selected the Cloud registration
  and forced https) went out over plaintext gRPC. A key now implies https; `QdrantUseHttps` adds https without a key.
  (The 0.79.0 entry below says a key was sent in plaintext before 0.79.0 - it was not; only a key-less TLS server was
  reached in plaintext.)

## [0.79.0] - 2026-10-06

### Fixed
- **A self-hosted Qdrant set up through the SDK builder gets `QdrantUseHttps` and `QdrantApiKey`.** Only the Qdrant Cloud
  methods passed them on; a self-hosted server behind TLS or an API key was reached over plaintext gRPC without the key.
  `AddQdrantStorage()` now copies every Qdrant setting from the builder options to the store.

### Removed
- **Breaking: SDK option members that nothing read are removed.** `EmbeddingOptions.ApiKey`, `ModelName`, `BatchSize`,
  `MaxRetries`, `RetryDelay`, `EnableCache` and `ProviderSpecificOptions` (the SDK has no built-in OpenAI embedding provider -
  register an `IEmbeddingService`, e.g. through the LMSupply or OpenAI-compatible integrations), and
  `VectorStoreOptions.MaxConnections`, `ConnectionTimeout`, `ProviderSpecificOptions` and `QdrantHttpPort` (Qdrant is reached
  over gRPC: `QdrantGrpcPort`). Setting them never changed anything; delete the assignments.

## [0.78.0] - 2026-10-06

### Changed
- Re-pinned sibling package(s) `FluxGuard.Remote` 0.20.0 -> 0.21.0, `LMSupply.Embedder` 0.106.1 -> 0.107.0, `LMSupply.Generator` 0.106.1 -> 0.107.0, `LMSupply.Reranker` 0.106.1 -> 0.107.0, `WebFlux` 0.21.1 -> 0.22.0.
- Re-pinned sibling package(s) `FluxImprover` 0.16.2 -> 0.16.3.
- Re-pinned sibling package(s) `FileFlux` 0.39.1 -> 0.40.0.

### Removed
- **Breaking: public types that nothing used are removed.** No code path in this library constructed, returned or accepted them, and no implementation existed where they were interfaces. Code that never named them is unaffected; code that did can delete the reference - there was no behaviour behind it.
  Removed: `IExtractedImageRepository`, `ITextAnalysisService`, `CacheEvictionPolicy`, `EnrichmentRelationship`, `DetectedCommunity`; in the SDK `IndexedDocument`, `IndexingStatus`, `IndexingState`, `QualityAnalysisCompletedEventArgs`; and the static `Neo4jProviderFactory`, `PostgreSQLUnifiedProviderFactory`, `QdrantProviderFactory`, `SQLiteUnifiedProviderFactory` (register the providers through the `Add…` extensions).

## [0.77.1] - 2026-10-06

### Changed
- Re-pinned sibling package(s) `LMSupply.Embedder` 0.106.0 -> 0.106.1, `LMSupply.Generator` 0.106.0 -> 0.106.1, `LMSupply.Reranker` 0.106.0 -> 0.106.1, `WebFlux` 0.21.0 -> 0.21.1.
- Re-pinned sibling package(s) `FluxImprover` 0.16.1 -> 0.16.2.
- Re-pinned sibling package(s) `FileFlux` 0.39.0 -> 0.39.1.

### Fixed
- **Breaking** (released as a patch) — **cancelling a call now cancels it.** 108 method(s) that take a `CancellationToken` caught every exception to
  return a fallback (`null`, an empty result, a failure value) or to log and continue, and treated the caller's own
  cancellation the same way. They now let the caller's `OperationCanceledException` through; other failures behave
  as before. For example, hybrid search degraded a cancelled vector or keyword leg to «no matches», so a cancelled caller received an empty result; the RAG services, rerankers, SDK context and indexer, storage providers and MCP tools did the same.
  Migration: code that relied on a cancelled call returning `null`, an empty result or a failure value now
  receives `OperationCanceledException` — catch it where a cancellation is expected.

## [0.77.0] - 2026-10-06

### Changed
- **Retrieval services report a failure by throwing instead of returning a result that says it failed.** Each of these
  caught every exception and returned an object with `IsSuccessful = false` and an `ErrorMessage`, which a caller that read
  only the documents saw as "nothing found":
  - `IAgenticRetrievalRouter.RouteAndRetrieveAsync` throws when the primary strategy fails and no fallback runs. A
    fallback that runs and finds nothing is still an empty result. **Fixed with it:** the Corrective RAG strategy returned
    an empty result on failure, so the router never tried its fallbacks for it; now the failure reaches the router and
    the fallbacks run.
  - `IAgenticRetrievalRouter.ExecuteRetrievalPlanAsync` throws when every step fails; a partial run still returns, and
    each failed step keeps its own error in `StepResults`.
  - `ICorrectiveRAGService.RetrieveWithCorrectionAsync` and `PerformAlternativeRetrievalAsync` throw. "No documents
    retrieved" is an empty result, no longer an error.
  - `VectorQuantizationMigrationService.MigrateAllAsync` / `MigrateByDocumentIdsAsync` throw when the migration cannot
    run, and **a cancelled migration now throws `OperationCanceledException`** (before, it stopped quietly and could report
    `IsSuccess = true`). Per-chunk failures are still counted in `FailureCount` when `ContinueOnError` is set; with
    `ContinueOnError = false` the first failure now reaches the caller (it was caught and returned). `AnalyzeQuantizationAsync`
    throws on cancellation instead of returning a partial analysis.
  **Breaking**: `RoutingResult.IsSuccessful`/`ErrorMessage`, `MultiStepRetrievalResult.IsSuccessful`/`ErrorMessage`,
  `CorrectiveRAGResult.IsSuccessful`/`ErrorMessage`, `AlternativeRetrievalResult.IsSuccessful`/`ErrorMessage` and
  `MigrationResult.ErrorMessage` are removed; `MigrationResult.IsSuccess` is now read-only (`FailureCount == 0`).
  Replace the flag checks with a `try`/`catch` around the call.
- **Search quality monitoring no longer reports a search with no results as a failed search.** `QualityMetrics.IsSuccessful`
  was `ResultCount > 0`, so every empty search raised a critical availability alert, while a search that really failed
  showed "unknown error" (its message was in the metadata). **Breaking**: `IsSuccessful` is now `HasResults`, and the
  never-assigned `ErrorMessage` is replaced by `SearchError`, read from the `"error"` metadata. An empty search raises the
  low-result-count warning; only a failed search raises the availability alert, with its message.
- `IImageExtractionService.ExtractAndStoreAsync` lets the caller's cancellation propagate; before, a cancellation while
  storing an image was recorded as that image's error.
- **`DocumentProcessingPipeline` (FluxIndex.Integrations.FileFlux) throws when a document cannot be processed.**
  `ProcessAsync`, `ProcessAndSaveAsync`, `ProcessFromContentAsync` and `ExtractOnlyAsync` caught every exception and
  returned a result with `Success = false`; the progress callback still reports the `Failed` stage before the exception
  propagates. The optional stages (image extraction, text cleaning, metadata enrichment, the PDF reader's fallback) still
  fall back when they fail, but no longer treat the caller's cancellation as such a failure.
  **Breaking**: `DocumentProcessingResult.Success`/`ErrorMessage` and `ExtractionResult.Success`/`ErrorMessage` are removed
  (an `ExtractionResult` exists only for an extraction that ran; a persisted one with a `success` field still loads).
  `ProcessFromExtractionAsync` no longer returns a failed result for a failed extraction.

### Removed
- **Breaking:** `IImageDescriptionService` with `ImageDescriptionResult`, `ImageDataExtractionResult` and
  `ImageDataExtractionType`. Nothing implemented or registered it.
- **Breaking:** the FluxImprover orchestration executors in FluxIndex.Integrations.FluxImprover — `FluxImproverPipeline`,
  `ParallelPipelineExecutor`, `CachedPipelineExecutor` (with `PipelineOptions`, `PipelineResult`, `BatchPipelineResult`,
  their option and result types), `AddFluxImproverPipeline`, `AddParallelPipelineExecutor`, `AddCachedPipelineExecutor`,
  `AddFluxImproverIntegration`, `AddFluxImproverFullIntegration`, the cache-options overload of `AddFluxIndexFluxImprover`,
  and `FluxIndexContext.GetPipeline`/`RunPipelineAsync`/`RunBatchPipelineAsync`. Nothing used them, and the documented
  entry point `AddFluxImproverIntegration` registered a pipeline without any of the services it runs, so it did nothing.
  Use `AddFluxIndexFluxImprover()` and the services it registers (`ChunkEnrichmentServiceWrapper`, `QAGenerationService`,
  `RAGEvaluationService`, `ChunkFilteringServiceWrapper`, the contextual enrichment wrapper), or FluxImprover's own
  `QAPipeline`.

---

## [0.76.1] - 2026-10-06

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.38.3 -> 0.39.0.

### Fixed
- **Building or updating a GraphRAG index no longer fails intermittently with "FOREIGN KEY constraint failed"**
  (SQLite and PostgreSQL entity graph stores). Communities were written level by level, children (level 0) before
  their parents, and an incremental update gives a parent that gained chunks a new id — so a child could reference a
  parent row not written yet. Seen on re-memorizing an edited document. Communities are now written parents first.

## [0.76.0] - 2026-10-05

### Fixed
- **Forgetting or reassigning chunks no longer drops chunks a concurrent build adds to the same entity.**
  `IGraphRAGService.ForgetChunksAsync` and `ReassignChunksAsync` read the entities, computed the new chunk lists and
  wrote them back with `UpdateEntityAsync`, which replaces every field — a chunk another build of the same partition
  merged in between was lost, and an entity it had just given a chunk could be deleted. The store now changes each
  entity as one write against what is stored: the SQLite and PostgreSQL stores under the row's concurrency token
  (retried over a fresh read), Neo4j in one statement that locks the node before reading its list.
- **Neo4j: `Neo4jOptions.Encrypted = true` encrypts the connection.** Nothing read the option, so a plain `bolt://` or
  `neo4j://` address stayed unencrypted whatever it said. It now sets the driver's encryption level; a `+s` / `+ssc`
  address encrypts on its own and is used as given.

### Removed
- **Breaking**: `Neo4jOptions.NodeLabelPrefix` (default `"FluxIndex_"`). Nothing read it — the store's labels have
  always been `Entity` and `Community` — and honouring it now would relabel every existing graph. Remove the setting.

### Added
- `IGraphStore.RemoveEntityChunksAsync(chunkIds, partition)` → `GraphEntityChunkRemoval` (trimmed and deleted entity
  ids) and `IGraphStore.RemapEntityChunksAsync(chunkIdMap, oldDocumentId, newDocumentId, partition)` → changed entity
  ids, with `GraphEntityChunks` holding the list arithmetic. Both have default implementations that read and write back
  (correct without concurrent writers), so a custom `IGraphStore` keeps compiling; override them for concurrency.

## [0.75.1] - 2026-10-05

### Fixed
- **Neo4j: concurrent writes of one new entity id leave one node.** The store created only a plain index on `id`, and
  a single-node `MERGE` takes no lock when nothing matches unless a uniqueness constraint covers the property, so two
  builds writing the same new entity (ids are derived since 0.75.0) each created a node — eight concurrent writes made
  eight nodes. The store now provisions uniqueness constraints on `Entity.id` and `Community.id` at first connection,
  dropping the plain `id` index an earlier version created. If nodes already share an id, the constraint is not
  created: the store logs an error naming the label and the number of duplicated ids, keeps the plain index, and
  creates the constraint on the next start after the duplicates are merged. With `CreateIndexesOnStartup = false`,
  create both constraints yourself.
- **Two builds that add chunks to the same already-stored entity at the same time keep both builds' chunks** (SQLite and
  PostgreSQL entity graph stores). Each write read the stored row and wrote it back, so the later write dropped the
  chunks, documents and surface forms the earlier one had just added. The row's `UpdatedAt` is now an optimistic
  concurrency token: a write whose row changed after its read is retried over a fresh read (up to ten attempts). No
  schema change. `UpdateEntityAsync` and `DeleteEntityAsync` retry the same way instead of surfacing the conflict, and
  still replace / delete: an entity computed from an earlier read can replace over chunks a concurrent build added.
- The SQLite entity graph store's `ClearAsync` deletes set-based, as the PostgreSQL store does, so a concurrent write no
  longer makes it fail.

## [0.75.0] - 2026-10-05

### Fixed
- **Two documents of one partition indexed at the same time no longer split one entity into two nodes.** A new entity
  node got a random id, so two entity graph builds that both looked up the stored entities before either wrote missed
  each other and stored the same entity twice (seen about once in four concurrent memorizes of related documents). A
  new node's id is now derived from its partition and identity (normalized name, type family, subtype), so both builds
  write the same node. Nodes already stored keep their ids: a build joins them by identity as before.
- **Writing an entity that is already stored adds to its chunks, documents and surface forms instead of replacing
  them** (SQLite, PostgreSQL and Neo4j entity graph stores), so the second of two concurrent builds does not erase the
  first one's provenance; the SQLite and PostgreSQL stores retry a write whose insert lost the race to the same id.
  **Breaking** for a caller that used `StoreEntityAsync` / `StoreEntitiesBatchAsync` to shrink an entity's provenance:
  that is `UpdateEntityAsync`, which still replaces every field.

## [0.74.2] - 2026-10-05

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.38.2 -> 0.38.3, `FluxGuard.Remote` 0.19.1 -> 0.20.0, `FluxImprover` 0.16.0 -> 0.16.1, `LMSupply.Embedder` 0.105.2 -> 0.106.0, `LMSupply.Generator` 0.105.2 -> 0.106.0, `LMSupply.Reranker` 0.105.2 -> 0.106.0, `WebFlux` 0.20.0 -> 0.21.0. No source changes.

---

## [0.74.1] - 2026-10-05

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.38.1 -> 0.38.2, `FluxImprover` 0.15.12 -> 0.16.0. No source changes.

---

## [0.74.0] - 2026-10-05

### Changed
- **One name typed differently across documents is one graph node when the types are of one family.** An extractor
  types one thing differently when documents frame it differently — a product in one, a technology described as an
  architecture in another — and the graph used to keep one node per exact type, so the same thing became two nodes of
  one partition. Entity identity is now (normalized name, type **family**, declared subtype): `Product`, `Technology`,
  `Software` and `TechnicalConcept` are one family; `Location`, `GeopoliticalEntity` and `Facility` another; every other
  type is its own. The node keeps the type of its most confident mention, or the stored node's type when it joins one.
  Same-name entities of different families (a company and a river, a person and a brand) stay separate. Query matching
  uses the same identity. Nodes already split stay split until re-indexed.

## [0.73.8] - 2026-10-05

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.37.2 -> 0.38.1, `FluxImprover` 0.15.11 -> 0.15.12, `LMSupply.Embedder` 0.105.1 -> 0.105.2, `LMSupply.Generator` 0.105.1 -> 0.105.2, `LMSupply.Reranker` 0.105.1 -> 0.105.2, `WebFlux` 0.19.6 -> 0.20.0. No source changes.

---

## [0.73.7] - 2026-10-05

### Changed
- **Log templates and exception messages are plain ASCII.** Seven of them carried an em dash or an arrow (the listwise
  rerank summary, the GraphRAG global-search warning, the sqlite-vec recovery warning, the empty-filter exception and
  three LMSupply embedding-identity exceptions); they now use `-` and `->`, so they grep and tokenize like the rest.
  A convention test covering every FluxIndex assembly — log templates and exception messages — keeps it that way.

## [0.73.6] - 2026-10-05

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.37.1 -> 0.37.2, `FluxGuard.Remote` 0.19.0 -> 0.19.1, `FluxImprover` 0.15.10 -> 0.15.11, `LMSupply.Embedder` 0.105.0 -> 0.105.1, `LMSupply.Generator` 0.105.0 -> 0.105.1, `LMSupply.Reranker` 0.105.0 -> 0.105.1, `WebFlux` 0.19.5 -> 0.19.6. No source changes.

---

## [0.73.5] - 2026-10-04

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.37.0 -> 0.37.1, `FluxImprover` 0.15.9 -> 0.15.10, `LMSupply.Embedder` 0.104.0 -> 0.105.0, `LMSupply.Generator` 0.104.0 -> 0.105.0, `LMSupply.Reranker` 0.104.0 -> 0.105.0. No source changes.

---

## [0.73.4] - 2026-10-04

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.36.2 -> 0.37.0, `FluxImprover` 0.15.8 -> 0.15.9, `LMSupply.Embedder` 0.103.0 -> 0.104.0, `LMSupply.Generator` 0.103.0 -> 0.104.0, `LMSupply.Reranker` 0.103.0 -> 0.104.0. No source changes.

---

## [0.73.3] - 2026-10-04

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.36.1 -> 0.36.2, `FluxImprover` 0.15.7 -> 0.15.8, `LMSupply.Embedder` 0.102.0 -> 0.103.0, `LMSupply.Generator` 0.102.0 -> 0.103.0, `LMSupply.Reranker` 0.102.0 -> 0.103.0. No source changes.

---

## [0.73.2] - 2026-10-04

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.36.0 -> 0.36.1, `FluxImprover` 0.15.6 -> 0.15.7, `LMSupply.Embedder` 0.101.0 -> 0.102.0, `LMSupply.Generator` 0.101.0 -> 0.102.0, `LMSupply.Reranker` 0.101.0 -> 0.102.0. No source changes.

---

## [0.73.1] - 2026-10-03

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.35.0 -> 0.36.0, `FluxImprover` 0.15.5 -> 0.15.6, `LMSupply.Embedder` 0.100.0 -> 0.101.0, `LMSupply.Generator` 0.100.0 -> 0.101.0, `LMSupply.Reranker` 0.100.0 -> 0.101.0. No source changes.

---

## [0.73.0] - 2026-10-03

### Changed
- Re-pinned sibling package(s) `LMSupply.Embedder` 0.99.0 -> 0.100.0, `LMSupply.Generator` 0.99.0 -> 0.100.0, `LMSupply.Reranker` 0.99.0 -> 0.100.0.
- Re-pinned sibling package(s) `FluxImprover` 0.15.4 -> 0.15.5.
- Re-pinned sibling package(s) `FileFlux` 0.34.3 -> 0.35.0.

### Removed
- **Breaking: the HNSW auto-tuning surface is removed** — `IVectorIndexBenchmark`, `VectorIndexAutoTuner`,
  `VectorIndexPerformanceMonitor` and their models (`HnswParameters`, `HnswBenchmarkOptions`, `HnswBenchmarkResult`,
  `HnswAutoTuningOptions`, `TuningStrategy`, `IndexPerformanceMetrics`). The library never implemented the benchmark
  the tuner and monitor require and never registered either, so none of it could run. Migration: delete references;
  HNSW parameters of a vector store are set on that store's options (for example `QdrantOptions.HnswM`).

## [0.72.1] - 2026-10-03

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.34.2 -> 0.34.3, `FluxImprover` 0.15.3 -> 0.15.4, `LMSupply.Embedder` 0.98.2 -> 0.99.0, `LMSupply.Generator` 0.98.2 -> 0.99.0, `LMSupply.Reranker` 0.98.2 -> 0.99.0. No source changes.

---

## [0.72.0] - 2026-10-03

### Changed
- **`AddPostgresEntityGraph` now provisions the entity graph schema at host start when `EntityGraphOptions.AutoMigrate`
  is on (the default).** Before, the option was copied by the registration and read by nothing: no schema was created
  unless the application called `EnsureEntityGraphSchemaAsync`. **Breaking (behaviour)**: an application on a database
  where it may not run `CREATE EXTENSION`, or that manages the schema itself, sets `o.AutoMigrate = false`. Same shape
  as the PostgreSQL graph store and the SQLite entity graph.

### Removed
- **Breaking: options that nothing read are removed** — setting them never had an effect.
  - `EntityGraphOptions.IvfflatLists` (obsolete since 0.20.1; the entity graph uses HNSW). Migration: delete the assignment.
  - `RedisCacheStoreOptions.EnableDetailedLogging`. Migration: set the `FluxIndex.Cache.Redis` log category's level instead.
  - `SQLiteVecOptions.DefaultMinScore`. Migration: `RetrieverOptions.DefaultMinScore` (or `minScore` per search) is the
    default minimum score; the SQLite store applies the score each search passes.

## [0.71.3] - 2026-10-03

### Changed
- Re-pinned sibling package(s) `FluxGuard.Remote` 0.18.2 -> 0.19.0. No source changes.

---

## [0.71.2] - 2026-10-02

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.34.1 -> 0.34.2, `FluxImprover` 0.15.2 -> 0.15.3, `LMSupply.Embedder` 0.98.1 -> 0.98.2, `LMSupply.Generator` 0.98.1 -> 0.98.2, `LMSupply.Reranker` 0.98.1 -> 0.98.2. No source changes.

---

## [0.71.1] - 2026-10-02

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.33.12 -> 0.34.1, `FluxCurator` 0.10.3 -> 0.10.4, `FluxGuard.Remote` 0.18.1 -> 0.18.2, `FluxImprover` 0.15.1 -> 0.15.2, `LMSupply.Embedder` 0.98.0 -> 0.98.1, `LMSupply.Generator` 0.98.0 -> 0.98.1, `LMSupply.Reranker` 0.98.0 -> 0.98.1, `WebFlux` 0.19.4 -> 0.19.5. No source changes.

---

## [0.71.0] - 2026-10-02

### Fixed
- **Concurrent keyword writes on PostgreSQL no longer wait for each other's whole batch.** A write locked every term row
  it would touch when it started and held the locks until it committed, so any other writer sharing one word - in one
  language, nearly every pair of documents - waited for the whole document. With a few large documents indexed at once
  the wait passed the command timeout (`57014`) and indexing failed, which no retry covered. Term rows are now locked only
  at the end of the write, in one order, just before document frequency is updated; new terms are registered in a short
  transaction of their own, so a writer that needs a word another writer has just added waits for that registration, not
  for the other document. Two writers of the same chunk still take turns (a lock per chunk id), which keeps document
  frequency exact.
- **The first open under a different keyword field set no longer fails on a large index.** That open recounts every
  term's document frequency, and the recount was one statement over the whole term table - on a production-sized index
  it passed the command timeout and the host failed to start. It now walks the term table in id ranges of at most
  `TermIdBatchSize` rows (PostgreSQL 2 000, SQLite 5 000), each its own statement, inside the same transaction, so the
  counts and the recorded field set still commit together. `OptimizeIndexAsync` uses the same recount.
- **A long metadata value no longer fails PostgreSQL keyword indexing.** Every metadata value is stored for filtering, in
  a B-tree key that holds about 2.7 KB, so a chunk carrying a longer value (a summary, a keyword list) failed the write
  with `54000` and rolled back the whole batch. Values over 1 KB are now stored as their SHA-256 digest and filter values
  are compared the same way; a filter still matches whole values only. SQLite stores values as before.
- **A document scope wider than 256 ids reads the chunk's own document id in the keyword leg.** A wide filter is resolved
  to a chunk set once, and that path still looked `document_id` up in the metadata copy, so a chunk indexed without one
  dropped out of a large scope while a narrow scope found it (0.63.0 fixed only the narrow path).
- **`GetDocumentFrequenciesAsync` initializes the index like every other operation.** Called first in a process, it read
  the table before the schema check and the field-set recount, so it returned the counts of the previous field set (or
  failed on an empty database).

### Changed
- **Breaking (custom keyword backends)**: `RelationalKeywordSearchService.UpsertTermReturningIdSql` is replaced by
  `InsertTermIfAbsentSql` (an insert that leaves an existing row unlocked) and `BuildTermTextPredicate` (selects terms by
  their text). New optional members for a backend with concurrent writers: `RegistersTermsInOwnTransaction`,
  `InsertTermsAsync` (register a sorted set in one statement), `TermRowLockClause`, `TermCleanupLockClause`,
  `LockChunksAsync` (serialize writers of the same chunk) and `IsTermRowRemovedFailure`. Only a subclass of
  `RelationalKeywordSearchService` is affected.

## [0.70.0] - 2026-10-01

### Fixed
- **`FluxIndex.Providers.LMSupply` completions end where the answer ends.** A request without a system prompt was sent as a
  raw text completion, which an instruction-tuned model continues until the token limit — every such call came back cut
  off at `MaxTokens`. All requests are now chat requests (the model's chat template applies). This is the path FluxImprover
  enrichment through `AddFluxIndexFluxImprover` used: chunk summaries came back empty.

### Added
- **The reasoning switch reaches the generator.** `TextCompletionOptions.EnableThinking` (Flux.Abstractions 0.27.0) is
  honoured by `LMSupplyTextCompletionService` (`true` on, `false` off, `null` the model's default), kept by
  `CompleteJsonAsync`, and FluxImprover's `CompletionOptions.Thinking` is passed through by the FluxImprover adapter — so
  FluxImprover 0.15.0's `EnrichmentOptions.Thinking = Off` keeps a reasoning model from spending the summary budget thinking.

## [0.69.1] - 2026-10-01

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.33.11 -> 0.33.12, `Flux.Abstractions` 0.26.0 -> 0.27.0, `FluxCurator` 0.10.2 -> 0.10.3, `FluxImprover` 0.14.24 -> 0.15.1, `WebFlux` 0.19.3 -> 0.19.4. No source changes.

---

## [0.69.0] - 2026-10-01

### Changed
- **Breaking**: **`FluxIndex.Providers.LMSupply` now embeds with the model's query and passage prefixes.** Stored text
  uses `EmbedPassageAsync` and search queries `EmbedQueryAsync`, so E5 (`fast`, `large`: `query: `/`passage: `) and nomic
  (`search_query: `/`search_document: `) are used as they were trained; before, both sides were embedded without the
  prefixes. Because the stored vectors change, a model that declares prefixes gets `prefixed` in its identity revision
  (`LMSupplyEmbeddingService.PrefixedRevisionMarker`, combined as `<revision>+prefixed` with a revision you set): its
  fingerprint — and the collection named after it — changes, so a store written by an earlier version starts empty
  instead of mixing two vector spaces. **Re-index (re-memorize) once** after upgrading if you use such a model. A model
  without prefixes (`default`, BGE-M3; MiniLM) keeps its fingerprint and vectors. For a model the LMSupply catalog does
  not know, whether it has prefixes is learned at the load: if its identity was read before the load and the model turns
  out to have prefixes, the load fails and says to set `WarmUpOnStart`.

## [0.68.0] - 2026-10-01

### Added
- **Search queries now reach the embedder in their own role, so an asymmetric embedding model can apply its query
  convention.** `IEmbeddingService.GenerateQueryEmbeddingAsync` embeds a query that is compared against stored vectors;
  `GenerateEmbeddingAsync` stays the role for stored text. Every search path calls the query method — hybrid search
  (`IHybridSearchService` and `Retriever.HybridSearchAsync`), vector search, quantized search, the Qdrant hybrid
  service, the semantic caches, community (global) search and the verification/reranking services. The method
  defaults to `GenerateEmbeddingAsync`, so a symmetric model changes nothing; an asymmetric one (E5
  `query: `/`passage: `, Qwen3-Embedding or BGE query instructions) overrides it — on `EmbeddingServiceBase`,
  `EmbedQueryCoreAsync` — and applies its document convention in `EmbedCoreAsync`. The stored side is unchanged, so no
  re-index is needed.

### Changed
- **Breaking (test doubles)**: a mock of `IEmbeddingService` that stubs only `GenerateEmbeddingAsync` (for example an
  NSubstitute substitute) no longer feeds a search — stub `GenerateQueryEmbeddingAsync` for the query. A hand-written
  implementation needs no change. A service that wraps another `IEmbeddingService` should forward both methods.
- **If you wrote your own asymmetric adapter** (an `EmbeddingServiceBase` subclass or an `IEmbeddingService`) and mapped
  the single-text `GenerateEmbeddingAsync` to the query role, move it to the document role: stored text arrives through
  `GenerateEmbeddingAsync` one chunk at a time on some paths (FluxFeed's resumed ingest, for example), and queries now
  arrive through `GenerateQueryEmbeddingAsync`.

### Removed
- **Breaking**: `FluxIndex.SDK.Interfaces.IEmbeddingService`, `FluxIndex.SDK.Interfaces.IIndexingService` and the
  `FluxIndex.SDK` types `EmbeddingModelInfo`, `EmbeddingVector` and `VectorStoreStats` — nothing implemented or read
  them; the embedding contract is `FluxIndex.Core.Application.Interfaces.IEmbeddingService`.

## [0.67.2] - 2026-10-01

### Fixed
- **A large keyword write on PostgreSQL no longer times out maintaining document frequency.** Every term a write
  touched used to go into one `UPDATE … WHERE id = ANY(…)`; on a large index (1.5 M postings) a rebuild of one entry ran
  that single statement past the 30 s command timeout and failed. Term ids now go in batches of 2,000 per statement, in
  the same transaction — same result.
- **`PostgreSQLOptions.CommandTimeout` now applies to the keyword index too** (it reached the vector store only). With
  an explicit connection string, its `Command Timeout` applies as before.
- **Every package now carries the `LICENSE` text**, not only the MIT expression — MIT asks that the copyright and
  permission notice travel with each copy.

## [0.67.1] - 2026-10-01

### Fixed
- **Several processes or workers starting against the same PostgreSQL database at the same moment now all start.**
  Schema creation (vector store, keyword index, graph, cache, and the pgvector extension) is serialized with a
  database-wide advisory lock; before, concurrent "if not exists" DDL failed one starter with a catalogue unique
  violation (23505) or a deadlock (40P01). Two starters creating the database itself no longer fail on 42P04.

## [0.67.0] - 2026-10-01

### Fixed
- **Indexing one document per transaction no longer slows down as the keyword index grows.** Document frequency is
  updated from the rows each write actually deleted and wrote (`DELETE ... RETURNING`), instead of recounting every
  touched term's postings — a commit used to cost time in proportion to the corpus for every common term. Measured
  (SQLite, CJK bigrams, one transaction per document, 500 -> 6,000 documents): the document-frequency step went from
  0.37 -> 2.94 ms to 0.27 -> 0.38 ms per document. Correct under concurrent writers of the same chunk on PostgreSQL.

### Changed
- **`OptimizeIndexAsync` also recounts document frequency from the posting rows** — the repair path for the
  incrementally maintained counts; it retries on lock conflicts. On PostgreSQL it locks all term rows while it runs.
- **The first open of a keyword index written by an earlier release, or under a different set of keyword fields,
  recounts document frequency once** (time in proportion to the index size; logged).

## [0.66.1] - 2026-10-01

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.33.10 -> 0.33.11, `FluxImprover` 0.14.23 -> 0.14.24, `LMSupply.Embedder` 0.97.0 -> 0.98.0, `LMSupply.Generator` 0.97.0 -> 0.98.0, `LMSupply.Reranker` 0.97.0 -> 0.98.0. No source changes.

---

## [0.66.0] - 2026-10-01

### Changed
- **Breaking: indexing a document id that is already indexed replaces the document.** `Indexer.IndexDocumentAsync`
  (every overload, and `IndexChunksAsync(..., documentId)`) used to store the new chunks beside the old ones, so the old
  text kept matching searches. Now the previous version's chunks leave the vector store and the keyword index (a shorter
  version drops the old tail too), and the stored document record is the new version. `UpdateDocumentAsync` and
  `ReindexDocumentAsync` go through the same replacement. Appending chunks is `AddChunksAsync`.
  - The sqlite-vec store and the relational keyword indexes replace in one transaction each; other stores write the new
    chunks before removing the old, so an interrupted call leaves a document duplicated, never missing, and calling it
    again repairs it.
  - **Migration:** code that indexed several parts under one document id to accumulate them should index them under
    ids of their own (as FileFlux's streaming path does) or use `AddChunksAsync`.
- **`Build()` no longer writes to standard output.** The AI-service report goes to the context's `ILogger`
  (category `FluxIndex.SDK.Services.StartupMessageService`, Information; the in-memory storage warning at Warning).
  `SuppressStartupMessages()` still turns it off. The in-memory warning now follows the store that is actually
  registered: it used to be keyed on the provider name, so the builder's in-memory fallback never warned and Qdrant
  did.
- Re-pinned sibling package(s) `LMSupply.Embedder` 0.96.0 -> 0.97.0, `LMSupply.Generator` 0.96.0 -> 0.97.0, `LMSupply.Reranker` 0.96.0 -> 0.97.0.
- Re-pinned sibling package(s) `FluxImprover` 0.14.22 -> 0.14.23.
- Re-pinned sibling package(s) `FileFlux` 0.33.9 -> 0.33.10.

- **The batch APIs write once.** `IndexDocumentsBatchAsync` and `IndexBatchAsync` prepare each document on its own
  (split, metadata, embeddings) and then write all of them through one replacement per store, instead of indexing one
  document at a time. On a file-backed SQLite index without an embedder, 2,000 short documents went from about
  2.6 ms to about 0.4 ms per document.
  - A document that cannot be prepared is still a per-document failure (`FailedDocuments`, `IndexingFailed`); a
    failure of the write itself now throws, for the batch. Calling again with the same documents is safe.
  - An id given twice in one batch is written as its last occurrence.
  - `IndexDocumentsBatchAsync` now applies its `options` argument (it was accepted and ignored).
- **SQLite keyword index: `synchronous=NORMAL` on a database in WAL mode**, the setting the sqlite-vec store already
  applies to the same file. Each commit no longer waits for a sync of the log.
- `IndexingOptions.EnableGraphRAG = true` without a registered `IGraphRAGService` throws before anything is written
  (it used to throw after the chunks were stored).

- **Breaking: RAG security moved out of the SDK into `FluxIndex.Integrations.FluxGuard`.** `FluxIndex.SDK` no longer
  depends on FluxGuard, so it no longer brings FluxGuard, ONNX Runtime and `Microsoft.ML.Tokenizers` into every install.
  The SDK applies an `IRetrievalGuard` (new, in `FluxIndex.Core`) to every search path, exactly where it applied the
  pipeline. The `Retriever` constructor parameter is now `IRetrievalGuard? retrievalGuard`.
  - **Migration:** add `FluxIndex.Integrations.FluxGuard` and call `services.AddFluxGuardRetrievalGuard()` next to your
    `IRAGSecurityPipeline` registration. `Build()` throws if a pipeline is registered without a retrieval guard, so the
    upgrade cannot silently turn RAG security off.

### Added
- **`FluxIndex.Integrations.FluxGuard`**: `FluxGuardRetrievalGuard` and `AddFluxGuardRetrievalGuard()`.
- **`IRetrievalGuard`** (`FluxIndex.Core.Application.Interfaces`): judge retrieved content before a search hands it out
  (block / replace / keep), for a guard other than FluxGuard.
- **`IVectorStore.ReplaceDocumentsAsync` / `IKeywordSearchService.ReplaceDocumentsAsync`**: replace every chunk of a
  set of documents with a given chunk list. Both have default implementations, so custom stores keep compiling.

### Fixed
- **README examples compile against this release** — a test compiles every C# block of the README and runs the Quick Start.
- **`Retriever.GetDocumentAsync` returned every chunk twice** (the record's own chunks plus the store's) and grew the
  stored record on each call. It now returns a copy carrying the store's chunks.

### Removed
- **Breaking:** `IndexingOptions.GenerateEmbeddings` and `IndexingOptions.ExtractMetadata`, which were never read.
  Keyword-only indexing follows from registering no embedding service; AI metadata extraction is
  `WithAIMetadataExtraction(...)`.

---

## [0.65.1] - 2026-10-01

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.33.8 -> 0.33.9, `FluxImprover` 0.14.21 -> 0.14.22. No source changes.

---

## [0.65.0] - 2026-09-30

### Changed
- **Breaking: with no embedding service registered, the context is keyword-only instead of indexing random vectors.**
  The builder used to register `InMemoryEmbeddingService` silently, so a context without an embedder stored
  meaningless vectors, and a real embedder added later needed a full re-index. Now `NoEmbeddingService` stands in:
  - chunks are stored without vectors;
  - the keyword index is the search index, and hybrid search runs its keyword leg alone;
  - `Retriever.SearchAsync` (vector) throws `InvalidOperationException` naming how to add an embedder.
  - With keyword-only indexing, a keyword-index write failure is thrown instead of logged, because it is the
    document's only index. Indexing with no keyword index at all throws too.
  - **Migration:** register an embedder (`UseEmbeddingService`, a provider package or `ConfigureServices`). For
    tests, call `UseInMemoryEmbedding()` explicitly.
- **Qdrant `StoreBatchAsync` throws for chunks without an embedding** instead of dropping them and returning fewer
  ids.
- Re-pinned sibling package(s) `LMSupply.Embedder` 0.95.0 -> 0.96.0, `LMSupply.Generator` 0.95.0 -> 0.96.0, `LMSupply.Reranker` 0.95.0 -> 0.96.0.

### Added
- **Keyword-only indexing** (`NoEmbeddingService`, `Indexer.IsKeywordOnly`, `Retriever.IsKeywordOnly`). SQLite,
  sqlite-vec and the in-memory store keep chunks without vectors. sqlite-vec creates no vector table until an
  embedding identity is bound, and a vector search on an unbound sqlite-vec store says it is keyword-only rather
  than returning nothing.
- **`Indexer.BackfillEmbeddingsAsync(documentId)`**: embeds the chunks of a document that were stored without a
  vector (indexed keyword-only), in one batch, and writes them back under their ids. Returns how many it filled.
- **`MetadataValues`** (`FluxIndex.Core.Application.Utilities`): `Deserialize(json)` and `ToPlain(...)`, the conversion
  every store read uses; for a custom store or keyword index that keeps metadata as JSON.
- **`MetadataHelper.ForStorage(chunk)` and `MetadataHelper.RestoreRichMetadata(chunk)`**: the write and read halves of a
  chunk's rich state, for a custom `IVectorStore` that does not derive from `VectorStoreBase`.

### Fixed
- **Breaking: `Retriever.FindSimilarAsync` searches with the whole document, one result per document, with real
  scores, and takes a `filter`.** Before, it searched with the first chunk's vector, returned several chunks of the
  same neighbour, reported every score as 1.0, took no filter, and returned nothing for a document without vectors.
  - With an embedder, the query is the L2-normalized mean of the document's chunk vectors.
  - Keyword-only, the query is the document's 24 most frequent terms, ranked by BM25, and `minScore` does not apply.
  - **Migration:** the new `filter` parameter sits before `cancellationToken`, so a positional call passing a token
    must name it (`cancellationToken:`).
- **`Indexer.DeleteByDocumentIdAsync` returns true when it removed the document's chunks.** It returned the
  process-local document record's answer, which is false after a restart even when the store held the document.
- **`Retriever.KeywordSearchAsync` pushes its metadata filter into the keyword query.** It used to filter the top
  `maxResults` of the whole index, so a scope whose chunks ranked below other scopes got nothing back.
- **Chunk metadata reads back as plain values on every store and every hybrid leg.** SQLite, sqlite-vec, the SQLite
  and PostgreSQL quantized stores, PostgreSQL and the relational keyword index returned `JsonElement` values, so
  `Metadata["file_name"] is string` was false for a keyword-only hybrid hit (and on those stores generally) while the
  same chunk from another store read true. Strings are `string`, integers `long`, other numbers `double`, booleans
  `bool`, arrays `List<object?>`, objects `Dictionary<string, object>`; a JSON `null` member is left out. Graph entity
  and relationship properties follow the same rule, and an integral property no longer reads back as `double`.
- **`ChunkQuality`, `ChunkMetadata` and chunk relationships survive a store round trip on every store.** sqlite-vec, the
  SQLite and PostgreSQL quantized stores and Qdrant never wrote them, and the SQLite and PostgreSQL stores wrote them
  but dropped them on read (their restore accepted only `string` values). New contract facts run on every store.


---

## [0.64.0] - 2026-09-30

### Added
- **A document can be moved to a new id without re-embedding it.** `IVectorStore.ReassignDocumentAsync(oldDocumentId,
  newDocumentId, chunkIdMap, metadataUpdates)` moves every chunk of a document to a new document id and to the chunk
  ids the map gives, keeps content and vectors as stored, and applies metadata updates (a null value removes the key).
  It returns the number of chunks moved. Every check runs before anything is written: a stored chunk missing from the
  map throws `ArgumentException`; a target document that already has chunks, or a new chunk id that is already taken,
  throws `InvalidOperationException`. Implemented by every shipped store — InMemory, SQLite (in-memory scan, quantized,
  sqlite-vec), PostgreSQL (plain and quantized), Qdrant and the quantization decorator. The SQL stores do it in one
  transaction; Qdrant copies each point with its stored vector to the new point id before deleting the old one.
- **`IKeywordSearchService.ReassignDocumentAsync`** does the same for the keyword leg with the same checks: the relational
  indexes (SQLite, PostgreSQL) rewrite the chunk, metadata and posting rows in one transaction, so a changed
  `file_name` or `title` field is searchable under its new value; the in-memory BM25 index moves its entries.
- **`IGraphRAGService.ReassignChunksAsync(chunkIdMap, oldDocumentId, newDocumentId, partition)`** points the persisted
  graph — entity chunk and document ids, relationship evidence, community membership — at the new ids. Nothing is
  extracted or summarized again.
- `DocumentReassignment` holds the shared argument, coverage and metadata rules, for implementers outside FluxIndex.
- The new interface members have a default implementation that throws `NotSupportedException`, so existing
  implementations outside FluxIndex keep compiling.

### Changed
- **Documentation comments describe behaviour only.** Code comments, test descriptions, build files and past
  release notes no longer refer to where a defect was found or to tracking ids outside this repository; they state
  the behaviour and the condition that triggers it. The maintainer-local `build-local.ps1` script and an internal
  planning document under `docs/plans/` were removed. Re-pin entries no longer name the tool that produced them.
- Re-pinned sibling package(s) `FluxCurator` 0.10.1 -> 0.10.2, `FluxGuard.Remote` 0.18.0 -> 0.18.1, `LMSupply.Embedder` 0.94.0 -> 0.95.0, `LMSupply.Generator` 0.94.0 -> 0.95.0, `LMSupply.Reranker` 0.94.0 -> 0.95.0.
- Re-pinned sibling package(s) `FluxImprover` 0.14.20 -> 0.14.21, `WebFlux` 0.19.2 -> 0.19.3.
- Re-pinned sibling package(s) `FileFlux` 0.33.7 -> 0.33.8.

### Fixed
- **Deleting from the PostgreSQL quantized store removes the quantized embeddings too.** With a chunk id that is not a
  lower-case UUID, `DeleteByDocumentIdAsync` left every quantized row of the document behind: they stayed in
  `GetQuantizedStatsAsync` and took candidate slots in every quantized search. `DeleteAsync`, re-storing a chunk and
  the quantized-embedding lookups also find rows written by earlier versions, which named the chunk by its row key.
- **The PostgreSQL quantized search returns chunks with non-UUID ids.** `SearchQuantizedAsync` (and the candidate phase
  of `SearchWithRerankAsync`) dropped every chunk whose id was not a UUID and fell back to the unquantized search. A
  chunk holding a quantized row under each id spelling is returned once.
- **Two PostgreSQL stores with different `EmbeddingDimensions` in one process each get their own vector column.** The
  EF Core model was cached per context type, so the first store's dimension was used for every later one: the second
  store's table was created as the wrong `vector(N)` and every write to it failed. Applies to the vector store, the
  quantized vector store, the semantic cache and the entity graph.

---

## [0.63.0] - 2026-09-30

### Fixed
- **One context can be shared by concurrent callers on every EF-backed store.** Overlapping calls — one caller indexing
  or deleting while another searches — failed with EF Core's "A second operation was started on this context instance"
  (on the sqlite-vec store: a failed extension load), because the context kept one store, and the store one EF Core
  context, for its whole lifetime. The PostgreSQL and SQLite vector stores (in-memory scan, sqlite-vec, quantized), the
  graph and entity graph stores and the semantic caches now open a context per operation; a multi-step write keeps one
  context (and one transaction) for the whole operation. The sqlite-vec store loads the extension on each operation's
  connection, so a delete no longer depends on the connection the store was initialized on.
- The PostgreSQL registrations build their Npgsql data source once instead of once per scope, so every operation shares
  one connection pool.
- **SQLite in-memory graph, entity graph and semantic cache databases keep their data across operations.** They used a
  private `:memory:` database, which exists only as long as one connection — the schema created at start-up was not the
  database a store then read. They now use a shared-cache in-memory database named per options instance, like the
  vector store.
- **Semantic cache statistics count every hit, miss and eviction.** The counters were edited on an untracked row and
  never written after the first; they are now updated in one atomic statement. A SQLite cache hit also records its hit
  count and access time. `UpdateQuantizedEmbeddingAsync` on both quantized stores writes an existing embedding instead
  of reporting success without a write.
- **The PostgreSQL semantic cache stores and serves entries.** On a fresh database it could not write at all: its data
  source did not register pgvector (`InvalidCastException` writing the query embedding), and the extension was installed
  through a data source that had already read the type catalogue ("Cannot resolve 'vector'"). Its UNLOGGED tables
  also used `timestamp` columns where the model maps `timestamptz`, so every hit failed saving its count; existing
  tables have those columns converted (the stored values are UTC). Every PostgreSQL store now installs the extension
  and reloads the data source's types in one place.
- **The in-memory vector store keeps its per-document index exact under concurrent writes.** Two callers storing or
  deleting chunks of one document at once could lose chunk ids or leave stale ones, so `GetByDocumentIdAsync` and
  `DeleteByDocumentIdAsync` missed chunks. Updating a chunk to another document now also moves it in the index.
- **A `document_id` filter matches the chunk's own document id in every store and keyword index.** The Qdrant store
  already read it that way; every other vector store, both relational keyword backends and the in-memory keyword
  retriever compared a metadata entry of that name instead. A chunk indexed without a metadata copy of its document id
  was therefore invisible to document-scoped search and `DeleteByFilterAsync` — in a hybrid search, one leg found it and
  the other never could. The key is now reserved as `FilterKeys.DocumentId`; a metadata entry named `document_id` is no
  longer consulted by filters.

### Changed
- **Breaking: in-memory filter matching takes the chunk's document id.** `MetadataFilterMatcher.Matches(documentId,
  metadata)`, `VectorStoreBase.MatchesMetadataFilter(documentId, metadata, filters)` and
  `KeywordMetadataFilter.Matches(documentId, metadata, expanded)` gained a leading `documentId` parameter; pass the
  chunk's `DocumentId`. A filter with no entries now matches a chunk without metadata.
- **Breaking: the EF-backed stores take an `IDbContextFactory<TContext>` instead of a context.** Changed constructors:
  `PostgreSQLVectorStore`, `PostgreSQLQuantizedVectorStore`, `PostgresGraphStore`, `PostgresEntityGraphStore`,
  `PostgresSemanticCache`, `SQLiteVectorStore`, `SQLiteVecVectorStore`, `SQLiteQuantizedVectorStore`, `SQLiteGraphStore`,
  `SQLiteEntityGraphStore` and `SQLiteSemanticCache`. The storage registrations supply the factory
  (`AddDbContextFactory`); the context type itself stays resolvable. Migration for a store built by hand: pass a factory
  — `services.AddDbContextFactory<FluxIndexDbContext>(...)`, or an `IDbContextFactory<T>` over your own options.
- Re-pinned sibling package(s) `FluxCurator` 0.10.0 -> 0.10.1, `FluxGuard.Remote` 0.17.1 -> 0.18.0, `LMSupply.Embedder` 0.93.1 -> 0.94.0, `LMSupply.Generator` 0.93.1 -> 0.94.0, `LMSupply.Reranker` 0.93.1 -> 0.94.0.
- Re-pinned sibling package(s) `FluxImprover` 0.14.19 -> 0.14.20, `WebFlux` 0.19.1 -> 0.19.2.
- Re-pinned sibling package(s) `FileFlux` 0.33.6 -> 0.33.7.

---

## [0.62.1] - 2026-09-30

### Changed
- Re-pinned sibling package(s) `FluxGuard.Remote` 0.17.0 -> 0.17.1. No source changes.

---

## [0.62.0] - 2026-09-30

### Changed
- **Breaking: `AddFluxIndexFluxCurator` and `AddFluxCuratorBasic` register the curator as `IFluxCurator`.** They
  registered it under the concrete class, so a consumer resolving the contract (`IFluxCurator`, the type FluxCurator's
  own `AddFluxCurator` registers) got nothing. Migration: resolve `IFluxCurator` instead of the concrete class.
- Re-pinned sibling package(s) `LMSupply.Embedder` 0.93.0 -> 0.93.1, `LMSupply.Generator` 0.93.0 -> 0.93.1, `LMSupply.Reranker` 0.93.0 -> 0.93.1.
- Re-pinned sibling package(s) `FluxCurator` 0.9.1 -> 0.10.0, `FluxImprover` 0.14.18 -> 0.14.19.
- Re-pinned sibling package(s) `FileFlux` 0.33.5 -> 0.33.6, `WebFlux` 0.19.0 -> 0.19.1.

---

## [0.61.6] - 2026-09-29

### Changed
- Re-pinned sibling package(s) `WebFlux` 0.18.0 -> 0.19.0. No source changes.

---

## [0.61.5] - 2026-09-29

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.33.4 -> 0.33.5, `FluxImprover` 0.14.17 -> 0.14.18, `LMSupply.Embedder` 0.92.1 -> 0.93.0, `LMSupply.Generator` 0.92.1 -> 0.93.0, `LMSupply.Reranker` 0.92.1 -> 0.93.0. No source changes.

---

## [0.61.4] - 2026-09-29

### Changed
- **`WebFluxIntegration.Events` documents the events a crawl now raises.** It named `PageCrawledEvent`, which WebFlux never
  published and 0.18.0 removes. `IndexWebContentAsync` crawls through `ProcessWebsiteAsync`, which raised no processing
  events before WebFlux 0.18.0; with 0.18.0 a subscriber sees `UrlProcessedEvent`/`UrlProcessingFailedEvent` per page,
  `ChunkGeneratedEvent` per chunk and `ProcessingCompletedEvent` at the end.
- Re-pinned sibling package(s) `LMSupply.Embedder` 0.92.0 -> 0.92.1, `LMSupply.Generator` 0.92.0 -> 0.92.1, `LMSupply.Reranker` 0.92.0 -> 0.92.1, `WebFlux` 0.17.0 -> 0.18.0.
- Re-pinned sibling package(s) `FluxImprover` 0.14.16 -> 0.14.17.
- Re-pinned sibling package(s) `FileFlux` 0.33.3 -> 0.33.4.

---

## [0.61.3] - 2026-09-29

### Changed
- Re-pinned sibling package(s) `FluxImprover` 0.14.15 -> 0.14.16, `LMSupply.Embedder` 0.91.0 -> 0.92.0, `LMSupply.Generator` 0.91.0 -> 0.92.0, `LMSupply.Reranker` 0.91.0 -> 0.92.0. No source changes.
- Re-pinned sibling package(s) `FileFlux` 0.33.2 -> 0.33.3.

---

## [0.61.2] - 2026-09-29

### Changed
- Re-pinned sibling package(s) `WebFlux` 0.16.0 -> 0.17.0. No source changes.

---

## [0.61.1] - 2026-09-29

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.33.1 -> 0.33.2, `FluxImprover` 0.14.14 -> 0.14.15, `LMSupply.Embedder` 0.90.0 -> 0.91.0, `LMSupply.Generator` 0.90.0 -> 0.91.0, `LMSupply.Reranker` 0.90.0 -> 0.91.0. No source changes.

---

## [0.61.0] - 2026-09-29

### Changed
- **Breaking**: `FluxIndex.Integrations.FileFlux.ProcessingOptions.MetadataSchema` and `FileFluxOptions.DefaultMetadataSchema` are
  `MetadataSchema` (was `string`). The strings they took (`"Academic"`, `"Legal"`, …) named no schema that exists. Configuration
  binding keeps working for the real names (`General`, `ProductManual`, `TechnicalDoc`, `Article`, `Custom`).
- **Breaking**: `Indexer.IndexDocumentAsync` throws `InvalidOperationException` when the options ask for AI metadata extraction
  (`IndexingOptions.WithAIMetadataExtraction`, or the builder default) and no `IMetadataExtractor` is registered. It used to
  skip the extraction without a word.
- Re-pinned sibling package(s) `LMSupply.Embedder` 0.89.0 -> 0.90.0, `LMSupply.Generator` 0.89.0 -> 0.90.0, `LMSupply.Reranker` 0.89.0 -> 0.90.0.
- Re-pinned sibling package(s) `FluxImprover` 0.14.13 -> 0.14.14.
- Re-pinned sibling package(s) `FileFlux` 0.33.0 -> 0.33.1.

### Added
- `Indexer.SupportsAIMetadata` — whether an `IMetadataExtractor` is registered.

### Removed
- **Breaking**: `FluxIndex.Integrations.FileFlux.ProcessingOptions.EnableLanguageAutoDetection`. It only wrote a `CustomProperties` key
  FileFlux never reads, so it never did anything; leaving `Language` unset detects the language.

### Fixed
- **The FileFlux integration's `Language` reaches FileFlux.** It was written into `ChunkingOptions.CustomProperties["language"]` (and
  auto-detection into `["enableLanguageAutoDetection"]`), keys FileFlux never reads, so a configured language had no effect on
  segmentation. It is passed as `ChunkingOptions.LanguageCode`, which FileFlux 0.33.0 hands to the chunker; unset means `auto`.
- **The FileFlux integration's `EnableMetadataEnrichment` extracts AI metadata.** It was written into FileFlux chunking properties
  no stage reads, so it did nothing. It now asks the indexer for AI metadata extraction with `MetadataSchema`, on every path that
  indexes: the whole document, the streamed document, and the batches immediate indexing writes as it goes. With no
  `IMetadataExtractor` registered, processing throws before the file is read.

---

## [0.60.1] - 2026-09-29

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.32.0 -> 0.33.0. No source changes.

---

## [0.60.0] - 2026-09-29

### Removed
- **Breaking**: `AddGraphRAGService()`. It registered `IGraphRAGService` without the entity graph, community detection and
  summarization it is built from, so a context built on it alone failed to resolve the service. Use `AddFullGraphRAG()` —
  every registration in it is a `TryAdd`, so services you registered first are still the ones used.
- **Breaking**: `CacheOptions.CacheDuration` and `CacheOptions.CacheTTL`. Nothing read either; how long a cached search lives
  is `RetrieverOptions.CacheDuration`, set with `WithCacheDuration` (unchanged).

### Fixed
- **The "GraphRAG is enabled but IGraphRAGService is not registered" errors name a method that exists** —
  `AddFullGraphRAG()`, not `UseNeo4jGraph()`, which never did.
- **`UseMemoryCache(maxCacheSize)` bounds the search cache.** The size was stored and never read — the in-memory cache grew
  without limit. It now holds at most `CacheOptions.MaxCacheSize` entries (default 1000) in its own `MemoryCache`, so the
  bound does not touch any other `IMemoryCache` user. `UseMemoryCache` rejects a size below 1.
- **A registered RAG security pipeline now guards every `Retriever` search path, not one overload.** `IRAGSecurityPipeline`
  used to run only in `SearchAsync(query, SearchOptions)`; `SearchAsync(query, maxResults, …)` (the Quick Start call),
  `HybridSearchAsync`, `KeywordSearchAsync`, `FindSimilarAsync`, `SearchQuantizedAsync`, `SearchWithRerankAsync` — and
  `context.SearchAsync`/`HybridSearchAsync`, which delegate to them — returned blocked documents unmarked, and so did the
  context searches that bypass the retriever (`HybridSearchV2Async`, `AdaptiveSearchAsync`/`AdaptiveSearchWithStrategyAsync`,
  `SmallToBigSearchAsync`). Cache hits are guarded too, and each call validates its final result once (a hybrid search no
  longer validates each leg separately). In a small-to-big result a blocked primary drops the result and a blocked context
  chunk drops that chunk; `CombinedText` is rebuilt from what remains.
- **Adaptive search no longer writes into the stored chunk's metadata.** Each result document took the chunk's own
  `Metadata` dictionary and added `chunk_id`/`chunk_content`/`relevance_score` to it — the dictionary the store or cache
  holds. It now copies it.
- **A sanitized result no longer rewrites the stored chunk.** The vector paths hand out the instance the store or cache
  holds; sanitizing it in place made the sanitized text the stored text for every later reader. The result now carries
  a copy.

### Added
- **`IFluxIndexContext` — what `Build()` returns — now carries every public call of the context.** Ten were on the concrete
  class only and needed a cast: `AdaptiveSearchAsync`, `AdaptiveSearchWithStrategyAsync`, `SupportsAdaptiveSearch`,
  `GetStrategyPerformanceReportAsync`, `ProvideSearchFeedbackAsync`, `SmallToBigSearchAsync`, `AnalyzeQueryComplexityAsync`,
  `GetCacheStatisticsAsync`, `WarmupCacheAsync`, `OptimizeCacheAsync`. **Breaking** only for a type that implements
  `IFluxIndexContext` itself.
- `DocumentChunk.WithContent(string)` — a copy of the chunk with other content, every other field (the id included) kept.
- `SmallToBigResult.Combine(primary, context)` — the `CombinedText` format, for a caller that rebuilds a result from changed chunks.

---

## [0.59.5] - 2026-09-28

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.31.13 -> 0.32.0. No source changes.

---

## [0.59.4] - 2026-09-28

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.31.12 -> 0.31.13, `FluxImprover` 0.14.12 -> 0.14.13, `LMSupply.Embedder` 0.88.0 -> 0.89.0, `LMSupply.Generator` 0.88.0 -> 0.89.0, `LMSupply.Reranker` 0.88.0 -> 0.89.0. No source changes.

---

## [0.59.3] - 2026-09-28

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.31.11 -> 0.31.12. No source changes.

---

## [0.59.2] - 2026-09-28

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.31.10 -> 0.31.11, `FluxImprover` 0.14.11 -> 0.14.12, `LMSupply.Embedder` 0.87.0 -> 0.88.0, `LMSupply.Generator` 0.87.0 -> 0.88.0, `LMSupply.Reranker` 0.87.0 -> 0.88.0. No source changes.

---

## [0.59.1] - 2026-09-28

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.31.8 -> 0.31.10, `FluxImprover` 0.14.10 -> 0.14.11, `LMSupply.Embedder` 0.86.0 -> 0.87.0, `LMSupply.Generator` 0.86.0 -> 0.87.0, `LMSupply.Reranker` 0.86.0 -> 0.87.0. No source changes.

---

## [0.59.0] - 2026-09-27

### Added
- **`IGraphRAGService.ForgetChunksAsync(chunkIds, partition)`: the graph leg forgets chunks that no longer exist.** Call it
  with the chunks a re-index replaced or a document deletion removed. The graph store kept everything it derived from them:
  communities, entity-to-chunk links and relationships, so deleted documents stayed in community listings and entity lookups.
  Now:
  - a community that groups any of the chunks is deleted;
  - an entity loses those chunk ids, and is deleted with its relationships when none are left;
  - a relationship whose evidence lies only in those chunks is deleted.

  It returns `GraphForgetResult` with the counts. It does nothing without a graph store. An entity's `DocumentIds` are left
  as they are. **Breaking** for custom `IGraphRAGService` implementations: implement the member (delegate to your store, or
  return an empty `GraphForgetResult` if nothing is persisted).

---

## [0.58.0] - 2026-09-27

### Fixed
- **A GraphRAG re-build replaces the communities an earlier build of the same chunks persisted.** Community ids are
  upserted, so a document whose chunks clustered differently on re-build (an edit, or the one-time id change of 0.56.0)
  kept its old communities next to the new ones, and `LoadIndexAsync` returned both, the old summaries included. Now
  `BuildIndexAsync` first stores the new hierarchy, then deletes every stored community that groups one of the build's
  chunks and is not part of that hierarchy. A community that also groups chunks outside the build (a corpus-wide build
  re-built per document) is deleted too: a missing community comes back with the next build, while a stale summary would
  be read as current. A community with no chunk in the build is not touched. When every chunk of a document was
  replaced, the build does not see its old communities; removing them per chunk is follow-up work.

### Added
- **`IGraphStore.DeleteCommunitiesAsync(ids)`** deletes communities with their membership rows and returns how many
  it deleted. Implemented by the SQLite, PostgreSQL and Neo4j stores.
  **Breaking** for custom `IGraphStore` implementations: implement the member. Delete the community rows and whatever
  links entities to them.

---

## [0.57.1] - 2026-09-27

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.31.7 -> 0.31.8, `FluxImprover` 0.14.9 -> 0.14.10, `LMSupply.Embedder` 0.85.0 -> 0.86.0, `LMSupply.Generator` 0.85.0 -> 0.86.0, `LMSupply.Reranker` 0.85.0 -> 0.86.0. No source changes.

---

## [0.57.0] - 2026-09-27

### Fixed
- **`LeidenCommunityService.UpdateHierarchyAsync` keeps the existing hierarchy.** It detected communities among the new chunks only and
  returned that as the hierarchy. A GraphRAG `UpdateIndexAsync` with `RebuildCommunities = false` therefore replaced every existing community
  with communities of the new chunks. Now each new chunk joins the level-0 community whose centroid is most similar (at least
  `SimilarityThreshold`) and every ancestor of that community. Chunks that fit no community form their own level-0 communities. A chunk
  already in the hierarchy is skipped. A community that gains chunks gets the id of its new chunk set.
- **GraphRAG summaries follow the updated hierarchy.** After `UpdateIndexAsync`, the index stored the updated community hierarchy next to
  summaries matched against the old one. A community's id follows its chunks, so a community that gained a chunk had no summary, and the
  summary of its old id stayed. This happened on the default path (`RebuildCommunities = true`) too. Global search read those summaries.
  Now every summarized community of the updated hierarchy has a summary. A summary is kept when its community is unchanged and not affected,
  generated otherwise (coarser levels from the finer summaries just made), and dropped when its community is gone.

### Changed
- **Breaking** (implementers only): `IHierarchicalSummarizationService.UpdateSummariesAsync` takes the updated `CommunityHierarchy` as its
  second parameter. Callers of `IGraphRAGService` are not affected. Migration: pass the hierarchy the summaries must describe.

## [0.56.0] - 2026-09-27

### Fixed
- **Coarser community levels hold the right chunks.** `LeidenCommunityService.DetectHierarchicalCommunitiesAsync`
  read the node numbers of an aggregated level as chunk numbers. Every community above level 0 therefore named the
  first few chunks of the corpus instead of the chunks of the communities it merged. A GraphRAG build with the default
  `MaxHierarchyLevels = 3` stored and summarized those wrong communities. A community at any level now holds exactly
  the chunks of the communities under it. Community ids above level 0 are derived from their chunks, so they change
  once when an index is rebuilt; level 0 is unchanged.
  **Note for persisted GraphRAG stores:** the graph store upserts communities by id and does not remove old ones, so after the
  first rebuild a store written before 0.56.0 holds the old (wrong) coarser-level rows next to the new ones, and `LoadIndexAsync`
  returns both. Fixed in 0.58.0: a re-build now deletes the communities it supersedes.
- **The hierarchy is linked.** `ParentCommunityId` and `ChildCommunityIds` were never set. Every finer community now
  names the coarser community that holds its chunks, and every coarser community lists its children. The reduce step
  of hierarchical summarization combines exactly the child summaries of a community, instead of guessing them from
  shared chunks.
- **No repeated top level.** A coarser level that merged nothing was added as a copy of the level below with new ids,
  and was stored and summarized twice. Detection now stops at the last level that merged something.
- `MinCommunitySize` counts chunks at every level (its documentation now says so). Above level 0 it counted merged
  communities. A small community still takes part in coarser levels even when it is not reported.


## [0.55.4] - 2026-09-27

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.31.6 -> 0.31.7, `FluxImprover` 0.14.8 -> 0.14.9, `LMSupply.Embedder` 0.84.0 -> 0.85.0, `LMSupply.Generator` 0.84.0 -> 0.85.0, `LMSupply.Reranker` 0.84.0 -> 0.85.0. No source changes.

---

## [0.55.3] - 2026-09-27

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.31.5 -> 0.31.6, `FluxImprover` 0.14.7 -> 0.14.8, `LMSupply.Embedder` 0.83.0 -> 0.84.0, `LMSupply.Generator` 0.83.0 -> 0.84.0, `LMSupply.Reranker` 0.83.0 -> 0.84.0. No source changes.

---

## [0.55.2] - 2026-09-27

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.31.4 -> 0.31.5, `FluxImprover` 0.14.6 -> 0.14.7, `LMSupply.Embedder` 0.81.1 -> 0.83.0, `LMSupply.Generator` 0.81.1 -> 0.83.0, `LMSupply.Reranker` 0.81.1 -> 0.83.0. No source changes.

---

## [0.55.1] - 2026-09-27

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.31.3 -> 0.31.4, `FluxImprover` 0.14.5 -> 0.14.6, `LMSupply.Embedder` 0.80.0 -> 0.81.1, `LMSupply.Generator` 0.80.0 -> 0.81.1, `LMSupply.Reranker` 0.80.0 -> 0.81.1.

### Fixed
- **`AddLMSupplyEmbedding` with any LMSupply catalog alias works in `FluxIndexContextBuilder`.** The registration is
  lazy, so the provider announces the model's dimension before loading; it decided "is this a catalog model" by
  comparing with the catalog's model list, which holds one entry per repository. An alias whose repository another
  alias names — `multilingual-e5-small` shares `fast`'s — was taken for an unknown model, and `Build()` threw asking
  for `LMSupplyEmbeddingOptions.Dimensions`. The provider now asks LMSupply's catalog resolver directly.

---

## [0.55.0] - 2026-09-27

### Added
- **`IFluxIndexContext` (what `Build()` returns) and `FluxIndexWorkspace` are `IAsyncDisposable` — `await using var context = …Build();` releases every registered service.** `IFluxIndexContext` now also extends `IDisposable` (**Breaking** only for a custom implementation of the interface).
  - A synchronous `Dispose()` cannot release a service that implements only `IAsyncDisposable`: the container throws on it and skips the registrations after it. `FluxIndexContext.Dispose()` caught and logged that throw, so the partial dispose was invisible. The sync `Dispose()` is unchanged; prefer `DisposeAsync`.

### Changed
- **The MCP `search` tool honours its `strategy` argument.** `hybrid` (the default) runs vector + keyword. Before, every strategy ran the vector search alone, while the tool description promised hybrid. `vector` and `keyword` run one leg each, and an unknown value returns an error instead of a vector search. Keyword results come from the workspace's SQLite keyword index and survive a restart.
- **The MCP workspace embedding config says what runs.** New workspaces write `provider: "lmsupply"`, `model: "default"`; `model` is used when the provider is `lmsupply`/`local`. Workspaces created before 0.55.0 have `"openai"` / `"text-embedding-3-small"` written as defaults. They keep running the local `default` model, now with a warning in the log, and the `status` tool reports that model instead of the configured name.
- **The MCP workspace (`provider: local` / `lmsupply`) uses `FluxIndex.Providers.LMSupply`'s embedding service.** Before, it used its own copy, which implemented only `IAsyncDisposable` and loaded the model synchronously inside the DI factory. With the old copy, disposing a workspace whose embedder had been used threw `InvalidOperationException` inside `Dispose()`, and native model resources were not released. The model now loads on first use.

### Removed
- **Breaking**: MCP `WorkspaceConfig.Completion` / `.Search` and `EmbeddingConfig.Dimensions` (and the `CompletionConfig` / `SearchConfig` types) — nothing read them. Keys already in a `config.json` are ignored on load. The `status` tool no longer echoes a search strategy and top-k that search never used.
- **Breaking**: `FluxIndex.MCP.AI.LMSupplyEmbedder` and `FluxIndex.MCP.AI.ServiceCollectionExtensions.AddLMSupplyEmbedding` — use `FluxIndex.Providers.LMSupply` (`AddLMSupplyEmbedding`, same name, namespace `FluxIndex.Providers.LMSupply.Extensions`).

---

## [0.54.1] - 2026-09-27

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.31.1 -> 0.31.3, `FluxImprover` 0.14.4 -> 0.14.5, `LMSupply.Embedder` 0.79.1 -> 0.80.0, `LMSupply.Generator` 0.79.1 -> 0.80.0, `LMSupply.Reranker` 0.79.1 -> 0.80.0. No source changes.

---

## [0.54.0] - 2026-09-26

### Removed
- **Breaking**: **`services.AddFluxIndex(...)` (all three overloads, `FluxIndex.SDK.Extensions`) is gone — `FluxIndexContext.CreateBuilder()` is the one way to register FluxIndex.**
  - The overloads registered keyword and hybrid search without a vector store or an embedding service, so they could never assemble a working pipeline on their own, and `CacheProvider = "Redis"` registered nothing on that path.
  - Migration: replace `services.AddFluxIndex(...)` with `FluxIndexContext.CreateBuilder()` (use `ConfigureServices` to add your own registrations; builder defaults are registered with `TryAdd`, so services you register there are kept). For a Redis cache, call `UseRedisCache(...)` + `AddRedisStorage()` from `FluxIndex.Cache.Redis`.
- **Breaking**: **`CacheOptions.EnableEmbeddingCache` is removed — no embedding cache ever read it.**
  - Its only reader was the removed `AddFluxIndex`, which used it to decide whether to register `IMemoryCache`; no FluxIndex path caches embeddings. A configuration key of that name is now ignored by binding.

---

## [0.53.1] - 2026-09-26

### Changed
- Re-pinned sibling package(s) `LMSupply.Embedder` 0.79.0 -> 0.79.1, `LMSupply.Generator` 0.79.0 -> 0.79.1, `LMSupply.Reranker` 0.79.0 -> 0.79.1.
- Re-pinned sibling package(s) `FluxImprover` 0.14.3 -> 0.14.4.
- Re-pinned sibling package(s) `FileFlux` 0.31.0 -> 0.31.1.

### Fixed
- **A service provider disposed with `Dispose()` no longer throws when an LMSupply service or the Qdrant / Neo4j store is registered.**
  `LMSupplyEmbeddingService`, `LMSupplyRerankerService`, `LMSupplyTextCompletionService`, `QdrantVectorStore` and
  `Neo4jGraphStore` implemented only `IAsyncDisposable`, and a container or scope disposed with `Dispose()` throws on such a service ("type only implements IAsyncDisposable"); it now implements `IDisposable` too.

---

## [0.53.0] - 2026-09-26

### Added
- **A chunk from a recording says where in it it came from.** The FileFlux integration writes `ff_start_seconds` /
  `ff_end_seconds` (seconds from the start) from a chunk's time range, next to the existing `pageNumber` /
  `ff_start_page` / `ff_end_page` — the same keys FluxFeed writes, so a consumer reads one vocabulary on either path.

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.30.0 -> 0.31.0, `FluxImprover` 0.14.2 -> 0.14.3, `LMSupply.Embedder` / `LMSupply.Generator` / `LMSupply.Reranker` 0.78.0 -> 0.79.0.

---

## [0.52.3]

### Fixed
- **A PostgreSQL store started with a different embedding size than its table fails at startup, naming both sizes.**
  Provisioning never alters an existing table, so after a model change (or a different `EmbeddingDimensions`) the store
  started cleanly and then failed every write and vector search with `22000: expected N dimensions, not M`.
  **Behaviour change**: `Build()` / startup initialization now throws `InvalidOperationException` in that case — configure
  the table's size to keep the index, or re-index into a new database for the new model.

---

## [0.52.2]

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.29.2 -> 0.30.0. No source changes.

---

## [0.52.1]

### Changed
- Re-pinned sibling package(s) `LMSupply.Embedder` 0.77.0 -> 0.78.0, `LMSupply.Generator` 0.77.0 -> 0.78.0, `LMSupply.Reranker` 0.77.0 -> 0.78.0.
- Re-pinned sibling package(s) `FluxImprover` 0.14.1 -> 0.14.2.
- Re-pinned sibling package(s) `FileFlux` 0.29.1 -> 0.29.2.

### Fixed
- **A service registered through `FluxIndexContextBuilder.ConfigureServices()` is the one the context resolves.** `Build()` added its defaults after `ConfigureServices()` ran, so the default was the later registration and silently replaced the caller's: `ConfigureServices(s => s.AddOpenAICompatibleEmbedding(...))` — the README's own example — resolved the in-memory random embedder, and every write to a store sized for the real model failed on the dimension. The same happened to a registered `IChunkingService`, `IDocumentRepository`, `IHybridSearchService` (e.g. `AddQdrantWithHybridSearch`'s Qdrant hybrid), `IRankFusionService`, `ISmallToBigRetriever`, `IQueryComplexityAnalyzer` and `IAdaptiveSearchService`. The defaults now apply only when nothing is registered. `UseInMemoryEmbedding()` is an explicit selection and still wins.
- The startup guidance names the embedding service that was resolved, not the default provider name.

---

## [0.52.0]

### Added
- **Contextual enrichment options reach FluxFeed and FileFlux.** `AddContextualEnrichmentWrapper(options)` takes the `ContextualEnrichmentOptions` every call through FluxIndex.Core's string port uses — the port has no options parameter, so before this those pipelines always ran on FluxImprover's defaults. Null keeps the defaults.
- **`IKeywordSearchService.GetDocumentFrequenciesAsync(terms)`** — how many indexed chunks hold each term, in one call (one `IN (…)` statement per 500 terms on the relational indexes). A consumer judging a term's rarity no longer inverts `GetIDF` or runs a search per term. **Breaking** for a custom `IKeywordSearchService` implementation: implement the new member.

### Changed
- Re-pinned `FluxImprover` 0.13.3 -> 0.14.0: contextual enrichment asks the model not to reason by default. A reasoning model had spent most of the output budget thinking, and about one context in ten was cut off and dropped.
- Re-pinned sibling package(s) `LMSupply.Embedder` 0.76.0 -> 0.77.0, `LMSupply.Generator` 0.76.0 -> 0.77.0, `LMSupply.Reranker` 0.76.0 -> 0.77.0.
- Re-pinned sibling package(s) `FluxImprover` 0.14.0 -> 0.14.1.
- Re-pinned sibling package(s) `FileFlux` 0.29.0 -> 0.29.1.

### Fixed
- **A write through `Indexer` now invalidates what `Retriever` cached.** The search-result cache is on by default (`CacheProvider = "Memory"`), and the indexer held no cache, so a deleted or re-indexed document kept coming back for the same query for up to `RetrieverOptions.CacheDuration` (10 min) while the delete reported success. Every indexer write (index, update, add chunks, delete document/chunk, re-index, metadata update) now replaces a cache generation that search keys include, and drops the cached copy of the document. An add invalidates too, since a new document can belong to a cached result set. The generation lives in the same `ICacheService`, so a cache shared across processes (Redis) is invalidated for all of them. A write made directly to `IVectorStore` still bypasses this.
- **`CacheOptions.EnableSearchCache = false` turns the retriever's cache off** — search results and document lookups. It was never read.
- **PostgreSQL: `vectors."DocumentId"` (and `quantized_vectors."ChunkId"`) are no longer `varchar(50)`.** A longer id failed inside the store with `22001`. Startup widens the column in place on an existing database; in PostgreSQL this is a catalog-only change with no table rewrite. Provisioning now widens any character column the model no longer bounds, and never narrows one.

---

## [0.51.4]

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.28.2 -> 0.29.0, `FluxImprover` 0.13.2 -> 0.13.3, `LMSupply.Embedder` 0.75.0 -> 0.76.0, `LMSupply.Generator` 0.75.0 -> 0.76.0, `LMSupply.Reranker` 0.75.0 -> 0.76.0. No source changes.

---

## [0.51.3]

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.28.1 -> 0.28.2, `FluxImprover` 0.13.1 -> 0.13.2, `LMSupply.Embedder` 0.74.0 -> 0.75.0, `LMSupply.Generator` 0.74.0 -> 0.75.0, `LMSupply.Reranker` 0.74.0 -> 0.75.0, `WebFlux` 0.15.0 -> 0.16.0. No source changes.

---

## [0.51.2]

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.28.0 -> 0.28.1, `FluxImprover` 0.13.0 -> 0.13.1, `LMSupply.Embedder` 0.73.0 -> 0.74.0, `LMSupply.Generator` 0.73.0 -> 0.74.0, `LMSupply.Reranker` 0.73.0 -> 0.74.0. No source changes.

---

## [0.51.1]

### Changed
- Re-pinned sibling package(s) `WebFlux` 0.14.1 -> 0.15.0. No source changes.

---

## [0.51.0]

### Changed
- **`LMSupplyTextCompletionService` honours `TextCompletionOptions.ThrowOnTruncation`.** With the option set, an
  answer the local model stopped at `MaxTokens` throws `TextCompletionTruncatedException` instead of being returned as
  if it were whole — on the plain-prompt path and with a `SystemPrompt`, and through `CompleteJsonAsync`. Without the
  option nothing changes. The service now reads the generator's finish reason (`GenerateCompleteResultAsync`, or the
  last `GenerateChatStreamAsync` chunk with a system prompt), so the call it makes changed — a test double of
  `ITextGenerator` stubs those members now.
- Re-pinned sibling package(s) `FileFlux` 0.27.1 -> 0.28.0, `FluxImprover` 0.12.20 -> 0.13.0. No source changes.

### Fixed
- **FluxImprover on a FluxIndex completion service hears about a cut-off answer.** `TextCompletionServiceAdapter` (the
  FluxImprover `ITextGenerationService` over `ITextCompletionService`) passes FluxImprover 0.13.0's
  `CompletionOptions.ThrowOnTruncation` to the port's `TextCompletionOptions.ThrowOnTruncation`, so FluxImprover's
  summaries and contextual enrichment leave out cut-off text on this path too. Before, the adapter dropped the option.

### Dependencies
- `LMSupply.*` 0.72.1 -> 0.73.0.

---

## [0.50.6]

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.27.0 -> 0.27.1, `FluxCurator` 0.9.0 -> 0.9.1, `FluxImprover` 0.12.19 -> 0.12.20, `WebFlux` 0.14.0 -> 0.14.1. No source changes.

---

## [0.50.5]

### Fixed
- **`FluxIndexTextCompletionAdapter` hands FileFlux a truncation it can recognise.** When the wrapped
  `ITextCompletionService` reports that the model stopped at the output token limit
  (`Flux.Abstractions.TextCompletionTruncatedException`), the adapter now throws FileFlux's
  `GenerationTruncatedException` (with `MaxTokens` and the original as inner exception), as FileFlux's
  `IDocumentAnalysisService` contract names. FileFlux's refiner keeps the document and records the skip instead of
  adopting cut-off text. It sets `TextCompletionOptions.ThrowOnTruncation` on that call — the port reports
  truncation only when asked.
- **`TextCompletionServiceBase.CompleteJsonAsync` keeps `ThrowOnTruncation`.** It rebuilds the caller's options for the
  JSON call; the new flag is now carried over like the other caller settings.

### Dependencies
- `Flux.Abstractions` 0.25.0 -> 0.26.0 · `FileFlux` 0.26.1 -> 0.27.0.

### Known limitations
- `LMSupplyTextCompletionService` ignores `ThrowOnTruncation` for now: its raw-prompt path goes through
  `GenerateCompleteAsync`, which returns text only.

---

## [0.50.4]

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.26.0 -> 0.26.1, `FluxImprover` 0.12.18 -> 0.12.19, `LMSupply.Embedder` 0.72.0 -> 0.72.1, `LMSupply.Generator` 0.72.0 -> 0.72.1, `LMSupply.Reranker` 0.72.0 -> 0.72.1. No source changes.

---

## [0.50.3]

### Fixed
- **FileFlux LLM refinement through `FluxIndexTextCompletionAdapter` gets the output budget and temperature it asks
  for.** The adapter did not implement `GenerateAsync(prompt, GenerationSettings, ct)`, so FileFlux's settings were
  dropped and every refinement pass ran on a fixed 2000 tokens — a long document's rewrite came back cut off. The
  settings now reach `ITextCompletionService.CompleteAsync` (unset values keep 2000 tokens / 0.7).
- **`FluxIndexTextCompletionAdapter.ProviderInfo.MaxContextLength` is 0 (not declared) instead of 128000.** The adapter
  wraps whatever `ITextCompletionService` is registered, a local model included, and FileFlux now reads this value to
  decide whether a prompt fits; 0 skips that check rather than passing prompts the model cannot take.
- **`QuantizedVectorStoreDecorator` (`AddQuantizedVectorStoreDecorator`) answers for the store it wraps.** Seven
  `IVectorStore` members with a default body fell through to that default on the decorator: `BindIdentity` never reached
  the inner store (a decorated SQLiteVec store then refused every call with "Call BindIdentity() before accessing the
  vector store", and a decorated Qdrant store lost fingerprint collection naming and the model-mismatch guard),
  `BoundIdentity` / `ResolvedStoreName` / `DetectedDimension` were always null, `VerifyHealthAsync` always true,
  `GetDistinctDocumentCountAsync` always 0, and `DeleteByFilterAsync` threw `NotSupportedException`. All now forward;
  a filtered delete also drops the quantized copies of the chunks it removed.
- **`SQLiteVecVectorStore` reports the vec0 table it resolved and the bound dimension.** `ResolvedStoreName` and
  `DetectedDimension` fell through to the interface default `null`, so retriever statistics showed "not resolved" for a
  store that writes to a fingerprinted `chunk_embeddings_<fingerprint>` table — the one fact that says which model's
  vectors a database holds. Both are now reported (null before initialization and on the in-memory fallback).
- **`SQLiteVectorStore` and the SDK's `InMemoryVectorStore` count their documents.** `GetDistinctDocumentCountAsync`
  returned 0, and retriever statistics treat 0 as "not implemented" and fall back to the document repository — which the
  default in-memory repository resets on restart, so `TotalDocuments` read 0 after a restart while the store still held
  every chunk. The sqlite-vec store's in-process fallback is `SQLiteVectorStore`, so it was affected too. Every store's
  shared contract suite now checks the count.

### Known limitations
- The adapter still cannot tell FileFlux that a response was cut off (`GenerationTruncatedException`):
  `ITextCompletionService.CompleteAsync` returns text only, so the completion reason does not reach it.

---

## [0.50.2]

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.25.1 -> 0.26.0. No source changes.

---

## [0.50.1]

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.25.0 -> 0.25.1. No source changes.

---

## [0.50.0]

### Changed
- **`UseVectorSpaceRevision` no longer forces the embedding model to load at host start.**
  `LMSupplyEmbeddingService.PreReadVectorSpaceRevisionAsync` reads the revision from the cached model files
  (LMSupply 0.72.0 `LocalEmbedder.GetVectorSpaceRevisionAsync` — no session, no download), and
  `AddLMSupplyEmbedding` does that at host start; the model loads on first use as without the option. Only when
  the files cannot answer (not cached, GGUF, dimension declared nowhere) does the host load the model, as before.
  `WarmUpOnStart = true` still loads at start. A load that reports a different revision than the one the
  identity was announced with fails instead of embedding into a collection named after another vector space.
  `EmbeddingIdentity.VectorSpaceRevision` reports the pre-read value before the load once it was read.
- Re-pinned sibling package(s) `FluxImprover` 0.12.17 -> 0.12.18. No source changes.

### Removed
- **Breaking** (`FluxIndex.Integrations.WebFlux`): `WebFluxOptions.DefaultIncludeImages` and
  `WebFluxProcessingOptions.IncludeImages`. The first was read by nothing; the second was handed to WebFlux as
  `ChunkingOptions.IncludeImageDescriptions`, which WebFlux never read — no image description ever reached a chunk
  through either. WebFlux 0.14.0 removes the multimodal options it pointed at. Delete the assignment; there is no
  replacement.

### Changed
- `FluxIndex.Integrations.WebFlux` no longer sets `ChunkingOptions.IncludeMetadata` on the WebFlux chunking
  options — WebFlux never read it and removes it in 0.14.0. No behaviour change.
- Re-pinned sibling package(s) `LMSupply.Embedder` 0.71.0 -> 0.72.0, `LMSupply.Generator` 0.71.0 -> 0.72.0, `LMSupply.Reranker` 0.71.0 -> 0.72.0, `WebFlux` 0.13.0 -> 0.14.0. No source changes.

---

## [0.49.0]

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.24.1 -> 0.25.0, `WebFlux` 0.12.0 -> 0.13.0. No source changes.

### Added
- **`EmbeddingIdentity.VectorSpaceRevision`** — the vector-space revision the embedding service *observed* (for
  `FluxIndex.Providers.LMSupply`: `IEmbeddingModel.VectorSpaceRevision` from LMSupply 0.71.0, derived from what the
  loader actually did — tokenizer, pooling, normalization, sequence length, model file). Store it next to your vectors and
  compare on the next load: a different value means the vectors stored for that model id are stale. It is an
  **information member**: it does not enter the `Fingerprint`, equality or the hash, so upgrading renames no collection
  and a lazily loaded service's identity is the same before and after the load (the value is `null` before it, and
  for a service that computes none). `EmbeddingServiceBase.GetVectorSpaceRevision()` is the seam for other providers;
  `ToString()` appends ` vs:<value>` when set.
- **`LMSupplyEmbeddingOptions.UseVectorSpaceRevision`** (also `LMSupplyEmbeddingService.UseVectorSpaceRevision` and a
  `CreateAsync` parameter) — opt-in: fold that value into `Revision`, and so into the fingerprint, when no `Revision` is
  set by hand. **Turning it on moves the collection/table name once** (a re-embed) and again whenever an LMSupply
  release changes the model's vector space — stale and new vectors are then never mixed. `AddLMSupplyEmbedding` implies
  `WarmUpOnStart` for it, because the value exists only after the load; reading the identity before the load throws
  and says so. A hand `Revision` wins.

### Changed
- `FluxIndex.Integrations.FileFlux`: compiles against FileFlux 0.25.0, where `LlmRefineOptions.MaxTokens` is `int?` (null or 0 = the
  service's default; this adapter's default stays 4000).

### Removed
- A PDF table-quality log branch in `FluxIndex.Integrations.FileFlux` that read `TablesDetected` /
  `LowConfidenceTables` / `MinTableConfidence` hints no FileFlux reader ever writes — it never logged.

---

## [0.48.1]

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.23.20 -> 0.24.1, `FluxImprover` 0.12.16 -> 0.12.17, `LMSupply.Embedder` 0.70.0 -> 0.71.0, `LMSupply.Generator` 0.70.0 -> 0.71.0, `LMSupply.Reranker` 0.70.0 -> 0.71.0. No source changes.

---

## [0.48.0]

### Changed
- Re-pinned sibling package(s) `WebFlux` 0.11.0 -> 0.12.0. No source changes.

### Fixed
- **`AddOpenAICompatibleReranker` returns scores between 0 and 1 whatever the endpoint answers in.**
  "OpenAI-compatible" fixes the wire shape of `/v1/rerank`, not the scale of `relevance_score`: hosted
  APIs answer in (0, 1), a llama.cpp server answers with raw logits (5.02 / −10.98 for a relevant and an
  irrelevant document). The service passed the number through, so the same `RerankResult.RerankScore` —
  and `SearchResult.Score` under `UseReranker` — meant two things, and a relevance threshold broke
  silently when the endpoint changed. A response with any value outside [0, 1] is now mapped through a
  sigmoid as a whole (order unchanged); a response already in [0, 1] is left as it is.
  **Behaviour change:** scores from a logit-scale endpoint are different numbers than before. If you
  compared them against a logit threshold, move the threshold to the 0..1 scale (`sigmoid(0) = 0.5`),
  or pass `ScoreScale.Probability` to keep the raw values.

### Added
- `FluxIndex.Providers.OpenAI.ScoreScale` (`Auto`, `Probability`, `Logit`) — optional last parameter
  of `AddOpenAICompatibleReranker` and of both `OpenAICompatibleRerankerService` constructors;
  `GetModelInfo().Capabilities["ScoreScale"]` reports it. `Auto` cannot tell a logit response whose
  values all fall inside [0, 1] from a probability one — say `Logit` for such an endpoint.

---

## [0.47.0]

### Fixed
- **A reranker that scores on a logit scale no longer loses rows to the default options.**
  `RerankOptions.ScoreThreshold` defaulted to `0f`, which is "no threshold" only for a reranker that
  answers in (0, 1). On a raw-logit reranker relevant documents routinely score below zero, so every
  `RerankerBase` provider dropped them with nothing set — including the SDK's
  `SearchOptions.UseReranker` path, which passes default options. `ListwiseRerankOptions` had the same
  default and the same effect: candidates arriving with negative initial scores came back as an empty
  list.

### Changed
- **Breaking: `RerankOptions.ScoreThreshold` and `ListwiseRerankOptions.ScoreThreshold` are `float?`,
  default `null` = no threshold.** An explicit value still filters, including `0f` and negative
  values. Assignments (`ScoreThreshold = 0.5f`) compile unchanged; code that *reads* the property as
  `float` — a custom `IReranker` honouring it — handles `null`. If you relied on the old default to
  drop negative scores, set `ScoreThreshold = 0f`.
- Re-pinned sibling package(s) `LMSupply.Embedder` 0.69.0 -> 0.70.0, `LMSupply.Generator` 0.69.0 -> 0.70.0, `LMSupply.Reranker` 0.69.0 -> 0.70.0, `WebFlux` 0.10.0 -> 0.11.0. No source changes.
- Re-pinned sibling package(s) `FluxImprover` 0.12.15 -> 0.12.16. No source changes.
- Re-pinned sibling package(s) `FileFlux` 0.23.19 -> 0.23.20. No source changes.

---

## [0.46.4]

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.23.18 -> 0.23.19, `FluxCurator` 0.8.3 -> 0.9.0, `FluxImprover` 0.12.14 -> 0.12.15, `LMSupply.Embedder` 0.68.3 -> 0.69.0, `LMSupply.Generator` 0.68.3 -> 0.69.0, `LMSupply.Reranker` 0.68.3 -> 0.69.0, `WebFlux` 0.9.0 -> 0.10.0. No source changes.

---

## [0.46.3]

### Changed
- Re-pinned sibling package(s) `FluxGuard.Remote` 0.16.0 -> 0.17.0. No source changes.

---

## [0.46.2]

### Changed
- Re-pinned sibling package(s) `WebFlux` 0.8.0 -> 0.9.0. No source changes.

---

## [0.46.1]

### Changed
- Re-pinned sibling package(s) `FluxGuard.Remote` 0.15.1 -> 0.16.0. No source changes.

---

## [0.46.0]

### Fixed
- **A scoped search on the SQLite vector store no longer re-parses the query vector once per stored
  vector.** When a metadata filter is narrow enough that the candidate window cannot fill `TopK`, the
  store walks every vector exactly (so a match ranked past the window is still found). That walk bound
  the query vector as text, and the scalar distance function parses its argument per row — so the scan
  paid for parsing the whole query vector 6,000 times on a 6,000-vector store. It is now bound as a
  float32 blob. Measured over 6,000 chunks of 384 dimensions at `TopK` 10, a scope of 100 documents:
  **277 ms to 63 ms**. Unfiltered and vault-wide scopes were already ~6 ms and are unchanged.

### Added
- **`MetadataFilterMatcher` — a metadata filter with its alternatives expanded once.** Every store that
  cannot push a filter into its query matches rows in memory, and each of those loops re-expanded and
  re-normalized the filter for every row: a scope of 100 documents over 6,000 rows was 600,000
  normalizations for one search. `MetadataFilterMatcher.Compile(filters)` does that work once and
  `Matches(metadata)` is a set lookup; all nine in-memory filter loops now use it.
  `VectorStoreBase.MatchesMetadataFilter` remains for one-shot use and delegates to it, so match
  semantics are defined in exactly one place. (This removes a quadratic; at the sizes measured above it
  is not where the time was going — see the scan fix.)

### Changed
- **A malformed filter value now throws when the search starts, not when the first row is matched.**
  Expanding the filter up front means an unsupported or empty collection value fails the search even
  when no row reaches the match — previously such a filter passed silently as an empty result on an
  empty store.
- Re-pinned sibling package(s) `WebFlux` 0.7.4 -> 0.8.0. No source changes.

---

## [0.45.0]

### Added
- **`SearchOptions.UseReranker` — a registered `IReranker` now reaches `Retriever`.** `AddLMSupplyReranker` and
  `AddOpenAICompatibleReranker` registered a reranker that nothing called; you had to resolve it and rerank the
  results yourself. With `UseReranker = true`, `Retriever.SearchAsync(query, options)` fetches
  `RerankCandidateCount` candidates (default `TopK × 3`), runs them through the registered reranker after the RAG
  security pass, and returns its top `TopK`. `SearchResult.Score` becomes the rerank score, the new
  `SearchResult.RetrievalScore` keeps the retrieval score, and `SearchResponse.Metadata["reranked"]` reports it.
  Off by default, so existing searches are unchanged; `UseReranker = true` with no reranker registered throws
  `InvalidOperationException`. `Retriever`'s constructor takes a new optional `IReranker`.

- **`AddSQLiteKeywordSearch()`** (`FluxIndex.Storage.SQLite`) registers the SQLite keyword index in a container the
  builder does not assemble, as `AddPostgreSQLKeywordSearch` does for PostgreSQL. With no connection string it uses
  the database of the registered SQLite vector store. It picks up a registered `ITextAnalyzer` and
  `KeywordFieldOptions`, which a hand-written `new SQLiteKeywordSearchService(...)` registration has to remember.
  The README has named this method since 0.33.0; it did not exist until now.

### Fixed
- **`SearchOptions.MinSimilarity` no longer empties a hybrid search.** The builder registers a hybrid search service,
  so `Retriever.SearchAsync(query, options)` runs hybrid by default — and the threshold was mapped to the fused
  score, which is rank-sized under reciprocal rank fusion (about 0.016 at best), so any similarity-sized value
  dropped every result. It is now a similarity floor on the vector leg, as it is on the vector path. **Behaviour
  change**: a thresholded hybrid search returns results where it returned none.
- **A hybrid search returns up to `MaxResults` / `TopK` results.** `HybridSearchService` fetched each leg's own
  `MaxResults` (default 10) whatever the fused list was asked for, so a request for 25 returned about 17. A leg now
  fetches at least as many candidates as the fused list must return.
- **`HybridSearchOptions` (SDK) weights and `FusionMethod` are applied.** The hybrid service's auto strategy is on
  by default and replaces the weights and the fusion method per query, so the values mapped from the SDK options
  were dead. Passing the SDK's `HybridSearchOptions` now turns auto strategy off for that search; plain
  `SearchOptions` keep it.

---

## [0.44.7]

### Fixed
- **A keyword-index write costs what it writes, not the size of the index** (SQLite and PostgreSQL keyword
  services). Every `IndexChunksAsync` and delete re-read both posting tables in full to update document frequency —
  the term filter sat outside a `UNION ALL` the planner did not push it into — and recounted the corpus statistics
  from every posting row. Writing entries one at a time therefore cost the square of the index: about 7 ms per entry
  at the start of a 1 500-entry run and 41 ms at its end, half an hour for a 6 000-entry rebuild. Document frequency
  is now read per term through the posting tables' keys, and the statistics move by what the transaction added and
  removed. An index written by an earlier release is recounted once, on its next write; `OptimizeIndexAsync`
  recounts on demand.
- **A keyword search with a wide metadata filter no longer slows with the number of accepted values.** The filter
  was tested per posting row, value list and all: on a 6 000-chunk index a search that takes 30 ms unfiltered took
  9 s when scoped to every document id (a filter of 6 000 values) — the shape a vault-wide FluxFeed search sends on
  every keyword and hybrid request. The filter is now an uncorrelated membership test, and one with more than 256
  accepted values is resolved to its chunk set once per search (78 ms for the same request). Results are unchanged,
  and the value list is no longer bounded by the backend's parameter limit.
- **Re-indexing a chunk whose new content has no terms removes its old postings.** The chunk was skipped before its
  previous rows were deleted, so text it no longer held kept matching.
- **Hybrid auto strategy matched technical terms as substrings.** "email", "maintain" and "html" counted as `AI` and
  `ML`, which switched those queries from rank fusion to weighted-sum fusion — a different ranking and a different
  score scale. Terms are matched as whole tokens.

---

## [0.44.6]

### Fixed
- **A registered `IRAGSecurityPipeline` now reaches the builder's `Retriever`.** `FluxIndexContextBuilder.Build()`
  constructed the retriever without it, so the guard registered in `ConfigureServices` never ran on a search. A roster
  test now holds every optional retriever dependency to the container.
- **The "UseHybridSearch is enabled but IHybridSearchService is not registered" error named a method that does not
  exist** (`UseQdrantWithHybrid()`). It now points at `AddQdrantWithHybridSearch` and the builder's default registration.

### Changed
- **README: Key Features rewritten against the code** — each feature names its entry point and how to enable it.
  Corrected along the way: `IReranker` is not called by `Retriever` (rerank the results yourself); the query-embedding
  cache is internal to `Retriever`; `UseRedisCache` needs `AddRedisStorage()`; `FluxIndex.MCP` is a library you host.
  The Performance table is removed — the benchmark results it cited are no longer in the repository.

---

## [0.44.5]

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.23.17 -> 0.23.18, `FluxImprover` 0.12.13 -> 0.12.14, `LMSupply.Embedder` 0.68.2 -> 0.68.3, `LMSupply.Generator` 0.68.2 -> 0.68.3, `LMSupply.Reranker` 0.68.2 -> 0.68.3, `WebFlux` 0.7.3 -> 0.7.4. No source changes.

### Fixed
- **Exception messages in `FluxIndex.Core` and `FluxIndex.Storage.SQLite` were not in English.** Twelve distinct messages, thrown from eighteen places (sqlite-vec extension loading, `SQLiteVecOptions.Validate`, the performance monitor, and the retrieval evaluation helpers), were Korean. Operators read exception messages, paste them into issues and search them in log pipelines, and the library's log messages were already English-only. The messages are now English; their meaning is unchanged.

---

## [0.44.4]

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.23.15 -> 0.23.17, `FluxImprover` 0.12.11 -> 0.12.13, `LMSupply.Embedder` 0.68.0 -> 0.68.2, `LMSupply.Generator` 0.68.0 -> 0.68.2, `LMSupply.Reranker` 0.68.0 -> 0.68.2, `WebFlux` 0.7.2 -> 0.7.3. No source changes.

### Fixed
- **`SQLiteVecVectorStore`: a metadata-filtered search could miss in-scope chunks that ranked past the KNN window, and on a large enough store it returned nothing at any `topK`.** The metadata lives in `vector_chunks`, not in the vec0 table, so the filter ran after a KNN window of `topK * 3`, capped at sqlite-vec's `k` ceiling of 4,096. A narrow scope inside a store of a few thousand chunks could therefore not be answered however large `topK` was. When the window comes back full and the filter still cannot fill `topK`, the store now computes exact distances over the whole vec0 table, using the table's own distance metric, and walks the candidates in distance order until `topK` pass the filter. The result is exact. vec0 is a brute-force index, so the scan costs about what the KNN costs, and it only runs in that case. The on-disk schema is unchanged, so an existing database works as it is. The window warnings added in 0.29.0 and 0.44.2/0.44.3 ("the metadata filter is applied after the KNN step", "results may starve") no longer describe a possible outcome and are gone. The clamp and the scan are recorded at `Debug`.
- **`SQLiteVecVectorStore.HybridSearchAsync`: the text leg had the same shape.** A filtered FTS5 query read `LIMIT topK * 3` rows and filtered those, so an in-scope match ranked past that limit was dropped. Filtered text queries now read in rank order until `topK` matches pass.

---

## [0.44.3]

### Changed
- **`SQLiteVecVectorStore`: the KNN-window clamp warns only when the clamped window actually filled.** 0.44.2 logged the clamp at `Warning` the moment the requested window passed the ceiling, so a store holding a handful of chunks reported "results may starve" for every query wide enough to trip it — the search had in fact returned everything it held. The clamp is now judged by what the KNN returns: a full window keeps the warning (the answer really is drawn from the nearest 4,096 chunks, and a filter applied after the KNN step can starve inside it), while a window the store could not fill is recorded at `Debug` naming the row count. Nothing about which results are returned changes.

---

## [0.44.2]

### Fixed
- **`SQLiteVecVectorStore`: a KNN window past sqlite-vec's `k` ceiling failed the whole search.** vec0 rejects `k > 4096` (`k value in knn query too large`), and the store widens the caller's `topK` on its own — ×3 under a metadata filter, ×2 more on the vector leg of `HybridSearchAsync` — so a scoped hybrid search with `topK` as low as 683 threw instead of answering. The window is now clamped to the ceiling; the search answers from the nearest 4,096 chunks and logs a warning naming the requested and clamped sizes (a filter applied after the KNN step may starve in a clamped window, which the existing saturation warning also reports).

---

## [0.44.1]

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.23.14 -> 0.23.15, `FluxCurator` 0.8.2 -> 0.8.3, `FluxGuard.Remote` 0.15.0 -> 0.15.1, `FluxImprover` 0.12.10 -> 0.12.11. No source changes.

---

## [0.44.0]

### Added
- **Graph store partitions.** One `IGraphStore` instance can hold several tenants' graphs: `GraphEntity.Partition` and `GraphCommunity.Partition`, `GraphRAGBuildOptions.Partition` / `GraphRAGLoadOptions.Partition` / `GraphRAGIndex.Partition`, `EntityGraphBuildOptions.Partition`, `EntityGraphResult.Partition`, `LeidenOptions.GraphPartition`, and `GraphPartition.Default` (the empty string). Entities merge only within their partition, community ids are derived inside it, and `UpdateIndexAsync` writes into the index's partition. A build whose entity-graph or community options name a different partition than `GraphRAGBuildOptions.Partition` is refused.
- `IGraphStore.GetEntitiesByNormalizedNamesAsync(normalizedNames, partition)` — exact normalized-name lookup in one round trip.
- `GraphRAGBuildOptions.WithPartition(partition)` — a copy in another partition, for a host that assigns the partition to options its caller supplied.

### Changed
- **Breaking:** the multi-result `IGraphStore` reads — `GetEntitiesByNameAsync`, `GetEntitiesByTypeAsync`, `GetRelationshipsByTypeAsync`, `GetEntitiesByChunkIdsAsync`, `GetTopCommunitiesAsync`, `GetCommunitiesByChunkIdsAsync`, `GetStatisticsAsync` — take `string partition = GraphPartition.Default` before the cancellation token, and return that partition only. The default is the default partition, not every partition. Callers passing the token positionally must name it (`ct: ct`); implementers add the parameter.
- An entity extracted from one document now joins the stored entity of the same identity (normalized name, type, declared subtype) that another document produced, even when the two share no chunk — previously the join only reached entities already attached to the build's own chunks, so the graph gained one duplicate node per document mentioning an entity. Existing duplicates are not merged; re-index to collapse them.
- **`AddLMSupplyReranker()` and `LMSupplyRerankerOptions` default to the `auto` reranker** instead of `default`. `default` is an English-only cross-encoder: over a non-English query it ranks an unrelated passage in the query's language above one in another language that answers it. `auto` picks by hardware tier — `quality` (multilingual) on mid-range machines, `multilingual` above, `default` on low-spec machines — so search results change for consumers that relied on the old default; pass `"default"` to keep it.
- LMSupply dependency raised to 0.68.0, where the `large` and `multilingual` rerankers load (external weights, ONNX export) and `auto` resolves to `multilingual` on High and Ultra tiers.
- SQLite and PostgreSQL entity graph stores add a `partition` column (default `''`) to entity and community tables; start-up provisioning adds it to existing databases, whose rows read as the default partition. Neo4j nodes without a `partition` property read as the default partition.

### Fixed
- Neo4j: `StoreEntitiesBatchAsync` did not write an entity's `Properties`, `Embedding` or `ExternalLinks` (the single-entity write did), so every entity the entity graph build persisted lost them — including the declared subtype its identity is keyed on. Both writes now share one upsert.
- Documentation snippets for `LoadIndexAsync`, `LocalSearchAsync` and `GetEntitiesByChunkIdsAsync` passed the cancellation token into an options parameter.
- SQLite entity graph store registered through `AddSQLiteEntityGraphStore`: re-storing an entity, relationship or community that already existed (`StoreEntityAsync`, `StoreEntitiesBatchAsync`, `UpdateEntityAsync`, `StoreRelationshipAsync`, `StoreRelationshipsBatchAsync`, `StoreCommunityAsync`) changed nothing and reported success, because the registration's no-tracking context left the looked-up row detached. Inserts were unaffected, so the loss showed only as updates that never landed — an entity joined by a second document kept the first document's chunks and mention count. Existing rows are now loaded tracked.

---

## [0.43.2]

### Changed
- Microsoft.Extensions.* / Microsoft.Data.Sqlite / EF Core pins raised to 10.0.12 (September 2026 .NET servicing).
- Re-pinned sibling package(s) `FileFlux` 0.23.12 -> 0.23.14, `LMSupply.Embedder` 0.66.1 -> 0.67.0, `LMSupply.Generator` 0.66.1 -> 0.67.0, `LMSupply.Reranker` 0.66.1 -> 0.67.0. No source changes.

---

## [0.43.1]

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.23.11 -> 0.23.12, `FluxGuard.Remote` 0.14.2 -> 0.15.0, `FluxImprover` 0.12.9 -> 0.12.10. No source changes.

---

## [0.43.0]

### Removed

- **`IAdvancedEntityExtractionService.LinkEntitiesAsync`, `EntityLinkingOptions`, `LinkedEntityGraph`,
  `LinkedEntity`, `EntityLinkingStats`.** Nothing in the library called it: the indexing pipeline links
  entities through `EntityGraphService` (one identity - normalized name, type, subtype - shared with the
  stored merge), so this method was a second, unused implementation of linking that keyed on the
  lower-cased normalized text and, with `RequireSameType = false`, collapsed every type into one. A
  consumer that replaces the extractor no longer has to implement it. Options-roster baseline entry
  for `EntityLinkingOptions` (three never-read properties) removed with it.

### Fixed

- **Entity identity is defined in one place, and every stage that needs it uses that one.** Four
  stages had drifted apart, and nothing failed when they disagreed - the graph simply came out
  differently depending on which path ran:
  - In-build linking grouped entities by the normalized text **alone**. One name carried by two types
    (`Apple` the organisation and `Apple` the product) collapsed into a single node, named after
    whichever member scored the higher confidence.
  - The merge against stored extractions keyed on **(normalized name, type)**. So the pair the first
    stage had just collapsed was looked up as two - and a re-index whose confidences ordered
    differently stopped matching the nodes the first index wrote.
  - Whether the extractor's own `ExtractedEntity.NormalizedText` was honoured depended on
    `EntityGraphBuildOptions.LinkEntitiesAcrossChunks`: the linking path recomputed the name and
    dropped it, the non-linking path read it. Toggling that option changed stored identity.
  - `NormalizedText` is a non-nullable string that defaults to empty, so the `??` the non-linking path
    was written with could never reach its fallback: **every node built through that path was named the
    empty string**, and because the merge keys on that name, all entities of one type collapsed onto a
    single stored node.
  Identity is now one function used by the grouping, the stored merge, both node-building paths and the
  query-side match. **Behavior change after re-index**: entities that share a name but not a type are
  now separate nodes (that is the point), and an extractor-supplied `NormalizedText` is honoured
  whatever the linking option says.
- **The declared subtype is part of entity identity.** An extractor that classifies with its own
  vocabulary - two `Custom` subtypes sharing a name - had the second merged into the first and its
  label dropped, because identity was (normalized name, type) alone. Identity is now (normalized name,
  type, subtype): each subtype is its own node carrying its label under `"subtype"` in the node's
  properties, and `GetEntitiesByChunkIdsAsync` returns each with its own label. The subtype is trimmed
  and compared ordinally (a declared key, not free text); null or whitespace keys as none. A query
  entity that declares no subtype matches every subtype of that name and type, and `SearchByEntitiesAsync`
  now returns all of them rather than the first. **Behavior change after re-index**: subtyped and
  non-subtyped entities of one name are separate nodes.
- **Cache entries declare a size.** `HierarchicalSummarizationService` (community summaries) and the SDK's
  `InMemoryCacheService` wrote entries to the host's shared `IMemoryCache` without `Size`. A host that
  sets `SizeLimit` on that cache - which any library sharing it is entitled to do - made `Set` throw,
  and the whole memorize failed on the summary. Every entry now counts as one unit.
- **Property values read back from a store are the values the build wrote.** Every store keeps node
  properties as JSON and deserialized them to `JsonElement`s, so `Properties["subtype"]` on a
  reconstituted node was never equal to the string the build compared it with - and a re-index would
  have written a second node beside every subtyped one. Reconstitution now unwraps JSON primitives
  (string, number, boolean); objects and arrays stay elements.

---

## [0.42.1]

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.23.10 -> 0.23.11, `FluxGuard.Remote` 0.14.1 -> 0.14.2, `FluxImprover` 0.12.8 -> 0.12.9, `LMSupply.Embedder` 0.66.0 -> 0.66.1, `LMSupply.Generator` 0.66.0 -> 0.66.1, `LMSupply.Reranker` 0.66.0 -> 0.66.1. No source changes.

---

## [0.42.0]

### Added
- Relational keyword index (SQLite, PostgreSQL): chunk **metadata fields are scored with BM25F**. `KeywordFieldOptions` names the metadata keys the index treats as fields and their weights; a query term that appears only in a document's title or file name now retrieves the chunk. Register an instance (`services.AddSingleton(new KeywordFieldOptions { Fields = [new KeywordField("title", 2.0)] })`) before `AddSQLiteKeywordSearch` / `AddPostgreSQLKeywordSearch`; `KeywordFieldOptions.None` is body-only. The index path and the query path share one instance and the body's `ITextAnalyzer`. Fields are stored in a new relation (`bm25_field_postings`) created `IF NOT EXISTS`, so an existing database needs no migration.
- `FluxIndex.SDK.HybridSearchOptions.FusionMethod` and `RrfK` pass through to the hybrid search service; previously only the two-value `RerankingStrategy` reached it, so relative-score fusion, product, maximum and harmonic mean were unreachable from the SDK.
- `Indexer` writes `Document.FileName` into each chunk's `file_name` metadata when the chunk does not already carry one, so the default file-name field applies to documents indexed through the SDK, not only through FluxFeed.

### Changed
- **Behavior change after re-index**: the default field set is `title` and `file_name` at weight 1.0, on. A chunk carrying either key ranks differently once its keyword leg is re-indexed on 0.42.0 (that is the point) and exactly as before until then (an index with no field postings takes the previous scoring expression verbatim). Changing the field set of an existing index is like changing the analyzer: re-index the keyword leg afterwards. Document frequency counts a chunk once however many fields carry the term, and only the configured fields count.
- `KeywordIndexStatistics.TotalTermOccurrences` is documented as a body count; field occurrences are not included.

---

## [0.41.2]

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.23.9 -> 0.23.10, `LMSupply.Embedder` 0.65.1 -> 0.66.0, `LMSupply.Generator` 0.65.1 -> 0.66.0, `LMSupply.Reranker` 0.65.1 -> 0.66.0. No source changes.

---

## [0.41.1]

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.23.8 -> 0.23.9, `FluxCurator` 0.8.1 -> 0.8.2, `FluxImprover` 0.12.7 -> 0.12.8, `WebFlux` 0.7.1 -> 0.7.2. No source changes.
- Raised `Microsoft.Extensions.*` package references from 10.0.8 to 10.0.12 (latest servicing release). The re-pinned `FluxCurator`, `FileFlux` and `WebFlux` releases declare `Microsoft.Extensions.*` floors above 10.0.8.

---

## [0.41.0]

### Added
- `TextCompletionServiceBase.CompleteJsonAsync` passes the caller's `TextCompletionOptions.ResponseSchema`
  (Flux.Abstractions 0.25.0) through, so an implementation over a schema-capable provider can enforce the shape the
  caller parses.

### Fixed
- `FluxIndex.Providers.LMSupply`: `LMSupplyTextCompletionService` forwarded only `MaxTokens` and `Temperature` and
  silently dropped the rest of `TextCompletionOptions`. `TopP`, `FrequencyPenalty`, `PresencePenalty`,
  `StopSequences` and `ResponseSchema` (as `GenerationOptions.JsonSchema`) now reach the generator when set, unset
  members keep the generator's defaults, and `SystemPrompt` is sent as the system message on the chat path.
  `ResponseFormat = "json"` without a schema has no LMSupply counterpart and is documented as not forwarded.

### Changed
- Requires Flux.Abstractions 0.25.0.

---

## [0.40.1]

### Fixed
- **GraphRAG: rebuilding an unchanged document no longer adds communities.** `LeidenCommunity.Id` was a new GUID on
  every build and `LeidenCommunityService` shuffled nodes with an unseeded `Random`, so each re-index persisted a fresh
  set of communities next to the previous ones (the graph store upserts by id, and no id ever matched) and paid for
  every community summary again. Community ids are now derived from the level and the member chunk ids, detection
  without `LeidenOptions.RandomSeed` uses a seed derived from the input chunk ids and no longer depends on input order,
  and a stored community with the same id and a summary is reused instead of summarized again. A document whose text
  changed still gets new communities; removing the previous build's communities is not part of this release.

### Changed
- `LeidenOptions.RandomSeed = null` now means "derived from the input" rather than "a different random seed each call":
  the same chunks always produce the same communities.

---

## [0.40.0]

### Added
- **`IKeywordSearchService.DeleteChunksAsync(IEnumerable<string> chunkIds)`** — removes a set of chunks
  as one operation, the removal counterpart of `IndexChunksAsync`. A generation swap that drops a
  document's superseded chunks should call it once instead of `DeleteChunkAsync` per chunk: a
  relational index rewrites the document frequency of every term the chunks hold, and per-chunk calls
  rewrite the same shared term rows once for every chunk holding them. Blank and unknown ids are
  ignored, a repeated id is removed once. Implemented by the SQLite, PostgreSQL and in-memory indexes;
  held by the shared keyword contract suite. **Breaking for custom `IKeywordSearchService`
  implementations**, which must add the member.

### Removed
- **Twelve public service implementations that nothing in the library registered, constructed or called —
  and the capability clusters around them.** Each compiled and passed its own tests, and none of it
  ran: no DI registration, no caller, and in most cases no registration or caller for its interface
  either. Removed with their interfaces and the models, options and tests only they used:
  - `ColBERTService` / `IColBERTService` (+ `ColBERTOptions`, `ColBERTCompressionOptions` and the ColBERT
    result records)
  - `CommunityDetectionService` / `ICommunityDetectionService` — community detection runs through the
    registered `LeidenCommunityService` / `ILeidenCommunityService`, which `GraphRAGService` consumes
  - `BM25Service` / `IBM25Service` (+ `BM25Result`) — keyword search is `IKeywordSearchService`
    (SQLite, PostgreSQL, in-memory `BM25SparseRetriever`)
  - `QueryTransformationService` / `IQueryTransformationService` (+ both `QueryTransformationOptions`,
    `HyDEOptions`, `QuOTEOptions`, `HyDEResult`, `QuOTEResult`, `QueryIntentResult`, `QueryComplexity`).
    `docs/REFERENCE.md` showed resolving `IQueryTransformationService` from DI; it was never registered,
    so that example threw — the section is removed
  - evaluation tooling with no registration: `EvaluationJobManager`, `GoldenDatasetManager`,
    `QualityGateService` and their interfaces (+ `QueryLog`, `DatasetValidationResult`,
    `DatasetStatistics`, `QualityGateResult`, `PerformanceComparisonResult`, `EvaluationJob`, `EvaluationStatus`), `KeywordOverlapEvaluator` /
    `IResponseEvaluator` (+ `QATestCase`, `EvalCaseResult`, `EvalRunResult`), `InMemoryEvaluationResultCache` /
    `IEvaluationResultCache`, `MockEvaluationSearchProvider` / `IEvaluationSearchProvider`
  - `HNSWParameterOptimizer` / `IVectorIndexOptimizer` (+ `HNSWOptimizerOptions`, `HNSWParameters`,
    `HNSWPerformanceProfile`, `ParameterValidationResult`, `QualityTarget`, the Core `DistanceMetric` enum) —
    no store accepted the parameters it produced
  - `AlgorithmicReranker` — the registered `IReranker` implementations are unchanged
  - `RuleBasedMetadataExtractor` / `IRuleBasedMetadataExtractor`
  - `IRAGEvaluationService` and its models (`RAGEvaluationResult`, `GoldenDatasetItem`, `EvaluationDifficulty`,
    `EvaluationConfiguration`, `BatchEvaluationResult`, `EvaluationCriteria`, the Domain `QualityThresholds`) — no
    implementation anywhere, and the builder's `WithEvaluationSystem` / `WithEvaluationSystemForDevelopment` /
    `WithEvaluationSystemForProduction` returned the builder unchanged; those three methods are removed too
    (the monitoring `QualityThresholds` used by `SetQualityThresholdsAsync` is unaffected; FluxIndex.Integrations.FluxImprover
    keeps its own `RAGEvaluationService`)
  - `QueryDecompositionResult`, `QueryRelationshipType` and the Domain `QueryIntent` (the `QueryIntent` enums used by
    the complexity analyzer and token-aware search are separate types and stay)
  - both unread `MetadataExtractionOptions` (Domain and Core.Options), `Core.Options.BatchProcessingOptions`, `MetadataExtractionStatistics` and `MetadataExtractionErrorType`
- **SDK settings that nothing read.**
  - `FluxIndexOptions.Indexing` (`IndexingConfiguration`, `ChunkingDefaults`), `FluxIndexOptions.Search`
    (`SearchConfiguration`) and `FluxIndexOptions.RAGEnhancement` (`RAGEnhancementOptions`, `RAGEnhancementMode`,
    `LateChunkingConfiguration`, `MultiHyDEConfiguration`, `ContextualRetrievalConfiguration`). The builder wrote
    the first two and nothing read either; the third was never wired to the Core services it names.
    Chunking and search defaults are `IndexerOptions` / `RetrieverOptions`, as before.
  - `WithChunking(string strategy, int chunkSize, int chunkOverlap)` is now `WithChunking(int chunkSize, int chunkOverlap)`:
    the SDK splitter has one algorithm, so `strategy` was parsed and discarded (`IndexerOptions.ChunkingStrategy` and the
    `ChunkingStrategy` enum are removed with it).
  - `IndexingOptions.ChunkingStrategy`, `MaxChunkSize`, `OverlapSize` and `EnableOCR` — the `Document` overloads they
    were passed to do not chunk or parse files. (`GenerateEmbeddings` and `ExtractMetadata` remain, still not read,
    pending a design decision.)
  - `ISearchService`, which had no implementation, and the models only it used: `SearchRequest`,
    `SemanticSearchOptions`, the SDK `KeywordSearchOptions`, `FacetSearchOptions`, `FacetedSearchResponse`,
    `FacetValue`, `SimilarityOptions`, `RerankingOptions`. The Core `KeywordSearchOptions` used by
    `IKeywordSearchService` is unaffected.
- **Store, cache and service options that nothing read.** Setting any of these had no effect:
  - `SQLiteOptions.AllowDuplicates`, `BatchSize`, `DefaultSearchThreshold`, `DefaultVectorWeight`, `EnableVectorCache`,
    `VectorCacheSize` — the store upserts by chunk id, takes thresholds and weights per call, writes a batch in one
    `SaveChanges`, and has no vector cache (it scans every row per search; use the sqlite-vec store for large
    collections, now stated on `SQLiteOptions`)
  - `QdrantOptions.HttpPort` (the store speaks gRPC only) and the `CollectionName` alias — use `BaseCollectionName`
  - 17 `RedisSemanticCacheOptions` properties the Redis semantic cache never read (`KeyPrefix`, `DefaultSimilarityThreshold`,
    the timeout/retry/compaction/metrics/normalization/warm-up settings, …)
  - `AgenticRetrievalRouterOptions.DefaultMaxResults`, `EnableAdaptiveRouting`, `EnableDetailedExplanations`,
    `EnablePerformanceTracking`, `MaxFallbackAttempts`, `MinRoutingConfidence`, `StrategyTimeout`
  - `SelfRAGOptions.EnableDetailedLogging` and `UserContext`
  - `GraphRAGBuildOptions.GenerateEntityEmbeddings` and `LocalSearchOptions.UseEntityEmbeddings` — local search matches
    entities by name and never used entity embeddings
  - the Core `SemanticCacheOptions` and `ValueObjects.CacheOptions` types (every property unread; FluxImprover's own
    `CacheOptions` is unaffected), and the SDK `FluxIndexOptions.QualityMonitoring` block — `WithQualityMonitoring()`
    still registers the monitoring service and loses its unread `enableRealTimeAlerts` parameter
  README and the philosophy page no longer promise an algorithmic reranking fallback (there is none) or
  HyDE/QuOTE query transformation.
  **Breaking** for code that constructed these types directly or called the evaluation builder methods. The unreferenced-implementation roster
  test is now empty, so the next public implementation nothing references fails the build.

### Fixed
- **Deleting keyword-index chunks no longer deadlocks against concurrent indexing.** Every
  transaction that writes the shared term rows now acquires them first, in the one order indexing
  already used: deletion (`DeleteChunkAsync`, `DeleteByDocumentIdAsync`, `DeleteByFilterAsync`) and
  the terms of chunks an indexing call replaces. Deletion used to update those rows in whatever order
  the database chose, so a re-index that removed a document's previous chunks while another document
  was being indexed could fail with PostgreSQL's `40P01`. Measured against a real PostgreSQL server:
  six writers running re-index swaps over a shared vocabulary surfaced `40P01` before the change, and
  complete with zero deadlocks after it.
- **Deletion now retries a lost lock conflict** (`40P01`/`40001`) the way indexing does, instead of
  failing its caller on the first one.
- The cleanup of zero-frequency terms is scoped to the rows the transaction touched instead of
  scanning every term on every write.

### Changed
- Re-pinned `FileFlux` 0.23.7 -> 0.23.8. `AddFileFlux` no longer sets `SizeLimit` on the host's shared `IMemoryCache`, which made GraphRAG community summaries (stored without a `Size`) throw and fail indexing when `FluxIndex.Integrations.FileFlux` shared a container with GraphRAG.

---

## [0.39.1]

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.23.6 -> 0.23.7. No source changes.

---

## [0.39.0]

### Added
- `IKeywordSearchService.GetChunkIdsByDocumentIdAsync(documentId)` — the ids the keyword index holds for a document, the counterpart of `IVectorStore.GetChunkIdsByDocumentIdAsync`. A pipeline swapping a document's generation can now capture the previous keyword generation from the keyword index itself instead of assuming it shares ids with the vector store. Implemented by the relational backends (SQLite, PostgreSQL) and the in-memory BM25 index; `KeywordSearchChunkIdentityContractSuite` covers all of them.

### Changed
- **Breaking for implementers**: `IKeywordSearchService` gained an abstract member; a custom keyword backend must implement it (answer from your own table — an unknown document yields an empty list).

---

## [0.38.1]

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.23.5 -> 0.23.6, `FluxImprover` 0.12.6 -> 0.12.7. No source changes.

---

## [0.38.0]

### Changed

- **`Indexer.IndexDocumentAsync(string content, …)` now splits the text** into chunks of
  `IndexerOptions.ChunkSize` characters (default 512, at the nearest sentence/paragraph/word boundary,
  overlapping by `ChunkOverlap`). The builder had registered a splitter from these options and injected it
  into the indexer since the option existed, but this overload never called it and stored the whole text as
  one chunk — `WithChunking(...)`/`WithIndexerOptions(o => o.ChunkSize = …)` changed nothing. A document
  indexed through the quick-start path now yields several chunks where it used to yield one; text that fits
  in one chunk is stored verbatim as before. `ChunkOverlap >= ChunkSize` throws `ArgumentOutOfRangeException`.
- **Breaking**: the SDK-local `FluxIndex.SDK.Services.SimpleChunkingService` is removed. It duplicated
  `FluxIndex.Core.Services.SimpleChunkingService` with a worse algorithm (collapsed whitespace, overlapped by
  `overlap / 10` words); the builder now registers the core one. Register your own `IChunkingService` if you
  relied on the removed type.
- **Breaking**: the second, never-registered `FluxIndex.Core.Services.SelfRAG.SelfRAGService` is removed. It
  was a public type with no DI registration and no caller; `AddSelfRAG…` has always registered
  `FluxIndex.Core.Application.Services.SelfRAGService`, which is the one every option and document describes.
  With it gone, `SelfRAGOptions.MinResults` / `EnableDetailedLogging` / `UserContext` — which only that dead
  class read — are now visibly unread (their XML docs say so); wiring or removing them is a follow-up decision.
- **Binary-breaking, source-compatible**: the `maxResults`/`minScore` parameters of `Retriever.SearchAsync`,
  `HybridSearchAsync`, `KeywordSearchAsync`, `FindSimilarAsync`, `SearchQuantizedAsync`, `SearchWithRerankAsync`
  and the `FluxIndexContext`/`IFluxIndexContext` facades are now nullable; an omitted argument takes
  `RetrieverOptions.DefaultMaxResults`/`DefaultMinScore`. `WithSearchOptions(...)` wrote those options and no
  search method read them — each overload carried its own constant (10 and 0.2; the `IFluxIndexContext`
  interface declared 0.5, so the same call had a different threshold through the interface than through the
  class). `RetrieverOptions.DefaultMinScore` now defaults to the 0.2 that actually ran, so callers who never
  used `WithSearchOptions` see no change; interface callers who omitted `minScore` move from 0.5 to 0.2.
- **Breaking**: `AddPostgreSQLVectorStore` no longer takes an `enableAutoMigration` parameter. Schema
  provisioning follows `PostgreSQLOptions.AutoMigrate` (the same shape every other component uses; the
  connection-string overload exposes it as `autoMigrate`). The builder maps `VectorStore.EnableAutoMigration`
  onto it, so the builder-level opt-out is unchanged.
- `Retriever.SearchAsync(query, SearchOptions)` **throws** when `SearchOptions.UseGraphRAG` is `true` instead
  of ignoring it: `InvalidOperationException` when no `IGraphRAGService` is registered, `NotSupportedException`
  otherwise — free-text search has no chunk set to build a graph index from; use
  `IGraphRAGService.BuildIndexAsync`/`LoadIndexAsync` + `QueryAsync`. `null` never auto-activated GraphRAG here;
  the XML docs that said it did are corrected.

### Fixed

- **`AdaptiveSearchOptions.Timeout` is honoured.** It was declared (default 30 s) and never read, so
  an adaptive search ran as long as it liked. It now bounds the whole search; a search that exceeds it
  fails with a `TimeoutException` (a caller's own cancellation still surfaces as
  `OperationCanceledException`). A search that used to run past 30 s now fails at 30 s unless
  `Timeout` is raised or set to `TimeSpan.Zero`.
- **`SelfRAGOptions.SearchTimeout` is honoured** by the registered Self-RAG service (default 2 min,
  never read before): an iterative search that overruns it ends as an unsuccessful `SelfRAGResult`
  whose `TerminationReason` starts with `Timeout:` — the shape every other failure takes there. The
  caller's own cancellation still propagates.
- **LLM entity and relation extraction discarded every result.** `EntityExtractionService` asked the
  model for lowercase keys (`"text"`, `"type"`, `"source"`, ... — its own prompt example) and then
  deserialized the reply into PascalCase records with case-sensitive matching, so every field stayed at its
  default and every item was dropped as empty — no exception, no log. With `UseLlm = true` a GraphRAG index
  therefore contained zero LLM-derived entities and relations; only the Latin-capitalisation pattern
  fallback ever contributed. Both replies now bind case-insensitively, and a reply that parses but carries
  no usable item (wrong keys) is logged as a warning instead of vanishing.
- `AutoMigrate = false` — the operator's "I manage this schema" switch — was never read by four
  provisioners: the SQLite graph store and entity-graph store (the builder copied
  `GraphStore.AutoMigrate` into their options and both ignored it, so the documented opt-out provisioned
  anyway), and the PostgreSQL vector stores (plain and quantized), where `PostgreSQLOptions.AutoMigrate`
  did nothing because a separate parameter was the gate. All four now honour it; with it off nothing is
  touched, not even a connection.
- Per-call `IndexingOptions.CustomOptions` were discarded by the indexer, so
  `new IndexingOptions().WithAIMetadataExtraction(...)` passed to `IndexDocumentAsync(document, options)` had
  no effect — only the builder-level `IndexerOptions.CustomOptions` were read. Both are read now; the caller's
  keys win.
- The core splitter could loop forever when a sentence boundary sat within `chunkOverlap` characters of the
  window start (the next window moved backwards). The window now always advances.
- `DocumentChunk.TotalChunks` — the "of N" in a "chunk i of N" citation — was lost twice on the way to a
  search result: the SDK indexer's embedding step rebuilt each chunk by hand in three places and none of them
  copied the field, and the SQLite, sqlite-vec and PostgreSQL vector stores (plain and quantized) had no
  column for it, so `Metadata["totalChunks"]` read `0` for every row. Chunks are now embedded in place, and
  the stores persist the field: the column is added to an existing database at start-up and rows written
  before it existed are backfilled with the per-document count, so nothing reads `0` afterwards. The shared
  vector-store contract suite now round-trips chunk position on every read path (in-memory, SQLite ×3,
  PostgreSQL, Qdrant).
- The indexer's safety split for chunks over ~8,000 tokens threw on its second piece (the pieces were created
  against the pre-split total) and never renumbered the document; the pieces and the chunks after them are
  now numbered 0..N-1 with `TotalChunks = N`.
- `SQLiteVectorStore` and the sqlite-vec store provision their tables through the shared per-table provisioner
  instead of `EnsureCreated` plus a hand-written `CREATE TABLE` (which had already drifted from the model), so
  they also pick up columns added later.
- `Indexer.ExtractMetadataBatchAsync` named two builder methods that do not exist in its "not configured"
  error; it now points at `ConfigureServices`.
- Documentation: `IndexingOptions.ChunkingStrategy/MaxChunkSize/OverlapSize/GenerateEmbeddings/ExtractMetadata/EnableOCR`,
  `IndexerOptions.ChunkingStrategy`, `ChunkingDefaults`, `SearchOptions.IncludeVectors`,
  `SQLiteOptions.AllowDuplicates/DefaultSearchThreshold/DefaultVectorWeight/BatchSize/EnableVectorCache/VectorCacheSize`,
  `QdrantOptions.HttpPort`, `GraphRAGBuildOptions.GenerateEntityEmbeddings` and
  `LocalSearchOptions.UseEntityEmbeddings` now say that nothing reads them and where the effective setting
  lives (the SQLite store scans every row per search — the "vector cache" it names does not exist; use
  sqlite-vec for large collections). `FluxIndexOptions` documents which of its blocks the builder reads:
  `Indexing` and `Search` are only written to (by `WithChunking`/`WithSearchOptions`), and the whole
  `RAGEnhancement` subtree is not wired to anything. The options-reachability roster now scans
  `*Configuration` and `*Defaults` types as well as `*Options`.
- Documentation examples that named API which does not exist are corrected in the README, GUIDE and
  REFERENCE (`UseOpenAIEmbedding`/`AddOpenAIEmbedding` → `AddOpenAICompatibleEmbedding`,
  `SearchOptions.MetadataFilter` → `MetadataFilters`, a GraphRAG query written against a method and type
  that never shipped, and wrong member names on `SelfRAGOptions`, `CorrectiveRAGOptions` and
  `GlobalSearchOptions`; method names on `IGraphTraversalService`, `IDynamicFusionService`,
  `IQueryTransformationService` and `ITextCompletionService`). The REFERENCE "LocalReranker" section, which
  described an options type and a registration that never existed, now documents the real
  `AddLMSupplyReranker` + `LMSupplyRerankerOptions` surface. A test checks every C# block in `README.md`
  and `docs/*.md` — option initialisers and every method call — against the public surface; the examples
  still known to be wrong are listed in it until their sections are rewritten. `docs/GUIDE.md` no longer lists chunking
  strategies the splitter does not have (`WithChunking("Sliding")` threw on `Enum.Parse`).
- Five options that were declared but never read now do what their documentation says (found by the new
  options-reachability roster, which pins that every public `*Options` property has a reader):
  - `EntityExtractionOptions.Language` — the default extractor tells the LLM the text's language and to
    return entity text exactly as written, in both the entity and the relation prompt. Pattern extraction
    is unaffected.
  - `EntityExtractionOptions.CustomPatterns` — each `key → regex` pair now extracts; matches are emitted as
    `NamedEntityType.Custom` with the key as `Subtype`, at pattern confidence, and honour `EntityTypes` and
    `MinConfidence` like built-in patterns. An invalid expression throws `ArgumentException` naming the key.
  - `GraphRAGQueryOptions.IncludeContext` — false returns `Documents` without chunk text (answer generation
    still sees it). `IncludeRelationships` — the relationships the local search traversed are returned in
    the new `GraphRAGQueryResult.Relationships` (local/hybrid scope). `IncludeCommunityContext` — false
    keeps community summaries out of the answer context and `RelatedCommunities`.
- Entity deduplication rebuilt the merged entity without `Subtype` and `ExternalLink`, so every
  `CustomPatterns` match (and any extractor-supplied subtype) arrived as a bare `Custom`. Both are carried
  now, and `Subtype` is part of the merge key.

### Added

- `GraphRAGQueryResult.Relationships`.

---

## [0.37.2]

### Fixed

- GraphRAG: `GraphRAGBuildOptions.EntityOptions` now reaches the entity extractor. It was declared but
  never read — the entity graph build composed its own `EntityExtractionOptions` from
  `EntityGraphBuildOptions` alone, so a consumer's `Language`, `UseLlm`, `CustomPatterns`,
  `IncludeContext` and `ContextWindowSize` silently stayed at their defaults. They are now the base the
  build lays its own knobs over (`MinEntityConfidence`, `MaxEntitiesPerChunk`, `ExtractRelations`
  always; `EntityTypes` when set). New `EntityGraphBuildOptions.ExtractionOptions` is the seam the
  build reads them through; consumers calling `IEntityGraphService` directly can set it themselves.
- GraphRAG: an extractor that returns fewer graphs than inputs from `ExtractBatchAsync` is rejected
  (`InvalidOperationException`) instead of the tail chunks silently indexing with no entities. The
  contract — exactly one `EntityGraph` per input, in input order; a batch may be resolved as one set —
  is now stated on the interface.
- GraphRAG: what an extractor says about an entity beyond name/type/confidence now survives to the
  graph store. `ExtractedEntity.Metadata` entries and `Subtype` (as `"subtype"`) land in
  `EntityNode.Properties` → `GraphEntity.Properties`; they were dropped at the node conversion, with
  and without cross-chunk linking.

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.23.4 -> 0.23.5, `LMSupply.Embedder` 0.65.0 -> 0.65.1, `LMSupply.Generator` 0.65.0 -> 0.65.1, `LMSupply.Reranker` 0.65.0 -> 0.65.1.

---

## [0.37.1]

### Fixed

- Vector stores: an id generated for a chunk that carried none is now written onto the chunk instance in
  every store, not only returned. Qdrant already did; the SQLite, PostgreSQL and in-memory stores left the
  caller's object with an empty `Id` (the in-memory store stored a copy), so a consumer that kept the
  instance could not address the row it had just written. Pinned by two new facts in the shared
  `IVectorStore` chunk-identity contract suite. `docs/REFERENCE.md` "Chunk identity" states the rule.

---

## [0.37.0]

### Added
- **`EntityGraphBuildOptions.ReuseStoredExtractions` (default true).** `IEntityGraphService.BuildEntityGraphAsync` no longer sends a chunk to the entity extractor when the graph store already holds entities extracted from it (matched by chunk id): those entities, their provenance and their relationships are reconstituted from the store, only the remaining chunks are extracted, and an entity extracted again is joined to its stored counterpart (same normalized name and type) instead of being persisted a second time — the stored entity's provenance grows rather than being replaced. Building the same chunks twice therefore costs one round of extraction, not two; a consumer that keys its chunks deterministically pays for extraction once per passage across re-indexes. `EntityGraphStats` reports `ChunksExtracted` / `ChunksReused`. Needs a graph store; without one every chunk is extracted, as before. A chunk that was extracted before but yielded no entity leaves no trace in the store and is extracted again.

### Fixed
- **Re-indexing a chunk id on the in-memory BM25 index replaces its postings.** `BM25SparseRetriever.IndexChunkAsync`/`IndexChunksAsync` overwrote the chunk in the document index but appended a second posting per term and counted the chunk twice, so a re-indexed chunk scored with doubled term frequencies and still matched the wording it no longer had. The relational keyword indexes (SQLite, PostgreSQL) already replaced. Re-indexing an id now removes what the previous version contributed (postings, term totals, length) before indexing the new one; deleting a chunk does the same bookkeeping. `KeywordSearchChunkIdentityContractSuite` (in `FluxIndex.Core.Tests`, next to the vector-store suite) pins the contract for the in-memory and SQLite indexes.
- **The Qdrant store generates an id for a chunk stored without one.** `FluxIndex.Storage.Qdrant` keyed such a point on the hash of the empty string and returned `""` as its id, so the caller could never find or delete it by id; it now generates a GUID and returns it, as the other stores do. Found by running `VectorStoreChunkIdentityContractSuite` on a Qdrant container (the suite now also runs on a PostgreSQL container).
- **The SQLite stores now honour `DocumentChunk.Id`.** `FluxIndex.Storage.SQLite`'s sqlite-vec store (the README default) and its in-process fallback store generated a `Guid` of their own in `StoreAsync`/`StoreBatchAsync` and returned that, discarding the id the caller set — while `docs/REFERENCE.md` promised that every store keys on the caller's id (the PostgreSQL and Qdrant stores were fixed to do so in 0.28.8). A consumer that recorded the ids it wrote could therefore never find those rows again: a partial-write rollback that deletes by recorded id removed nothing, and graph provenance written with the caller's chunk ids never matched the chunks a search returned. Ids are now kept as given (an empty one is still generated and returned), and re-storing an id is an update rather than a second row on all three indexes — the row (`ON CONFLICT DO UPDATE` on the batch path), the vec0 vector (deleted and re-inserted; dropped when the re-store carries no embedding) and the FTS5 keyword index (via the existing update trigger). Existing rows are unaffected: they were keyed on the generated UUID, which reads back verbatim.
- **Re-storing a chunk id on the PostgreSQL stores is an update.** `FluxIndex.Storage.PostgreSQL`'s two vector stores added a fresh row for every `StoreAsync`/`StoreBatchAsync`, so storing an id that was already stored failed — with an EF "already being tracked" error in the scope that wrote it, or a primary-key violation from a fresh scope — even though 0.28.8 documented re-storing as an update. Both stores now update the existing row (the quantized store also drops the previous quantized embedding before re-quantizing). The integration test that carried this promise in its name stored only once; it now stores twice, through both paths.
- **Re-storing a chunk id is an update on every store — and a shared contract suite now says so.** The same call disagreed across implementations: the SQLite quantized store added a duplicate row (and treated an empty `Id` as a real id), the SDK's `InMemoryVectorStore` silently kept the first write (`TryAdd`), the SQLite stores minted their own ids and the PostgreSQL stores failed on the second write, while only Qdrant upserted. All of them now update in place, keep the document index consistent, and generate an id only when none was given. `VectorStoreChunkIdentityContractSuite` (in `FluxIndex.Core.Tests`, next to the filter-contract suite) pins the contract and runs against every in-process store; the container-backed stores carry the same cases in their integration suites.

---

## [0.36.1]

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.23.3 -> 0.23.4, `FluxImprover` 0.12.5 -> 0.12.6. No source changes.

---

## [0.36.0]

### Fixed
- **Persisted graph entities now carry their provenance.** `EntityGraphService.PersistGraphAsync` stored each entity with empty `GraphEntity.ChunkIds` and `GraphEntity.DocumentIds`, even though the build result already held the entity↔chunk mapping. Every chunk- or document-scoped read on the graph store (`IGraphStore.GetEntitiesByChunkIdsAsync`, and any tenant/document isolation built on it) therefore matched nothing — silently, since storing succeeded and querying returned an empty list without error. Entities are now stored with the distinct chunk ids and document ids they were extracted from, so scoped queries match. (Neo4j, PostgreSQL and SQLite stores already persisted both lists; only the producer was empty.)

- **Relations no longer dangle after cross-chunk entity linking.** With `EntityGraphBuildOptions.LinkEntitiesAcrossChunks` (the default), linking replaced every per-chunk entity id with a canonical one but left the extracted relations pointing at the old ids. Every edge therefore referenced entities that did not exist: unreachable in in-memory traversal, silently dropped by Neo4j (`MATCH` on absent nodes), and rejected by the SQLite store's foreign key on persist. Relations are now re-keyed with the linked ids; a relation whose two ends merged into one entity is dropped.
- **Chunk-scoped entity lookup is exact for any graph size.** `IGraphStore.GetEntitiesByChunkIdsAsync` — the root of `LoadIndexAsync` and of every document- or tenant-scoped read — inspected only the first 1,000 entities on SQLite (`DefaultPageSize * 10`, then filtered in memory), so a graph beyond that size returned a silently shorter scope; on PostgreSQL it matched chunk ids by substring (`c1` matched an entity of `c10`). SQLite now stores the entity's chunk ids as a primitive collection in the same `chunk_ids` TEXT column (existing rows are read unchanged) and the lookup translates to `json_each` over every row; PostgreSQL uses the `jsonb ?|` element test. No schema change on either store.
- **SQLite graph store round-trips `NormalizedName`.** It was derived from `Name` on write and never read back, so an entity loaded from SQLite had an empty normalized name and matched every query in text-based entity matching.
- **`LocalSearchAsync` applies `MinEntityScore` to what it documents.** The option ("minimum entity match score") was used as a floor on the PageRank-weighted chunk score — probability mass spread over the whole graph — which filtered out every chunk of any graph beyond a few entities. It now filters on the share of query entities a chunk mentions (`EntitySearchHit.EntityMatchScore`, 0..1). Local search documents also carry their chunk `Content` (taken from the index's chunks; entity search never had the text).
- **Community membership round-trips the graph store — and persisting communities to a relational store no longer throws.** GraphRAG communities are clusters of chunks, but they were persisted with chunk ids in `GraphCommunity.EntityIds`. On the PostgreSQL and SQLite stores the member table has a foreign key to the entities table, so every `BuildIndexAsync` that detected a community failed at `StoreCommunityAsync` with a foreign-key violation (SQLite error 19); the Neo4j store tried to link each community to *entity* nodes by those chunk ids (a `MATCH` that never matched, so it silently created nothing); and the SQLite `GetTopCommunitiesAsync` returned communities with an empty member list. `GraphCommunity` now carries both memberships honestly: `EntityIds` are the entities extracted from the community's chunks (derived from the entity↔chunk mappings at persist; this is what the member tables and Neo4j `CONTAINS` edges store, and what `GetCommunitiesForEntityAsync` answers from), and `ChunkIds` are the chunks the community groups. The Neo4j store persists `ChunkIds` as a node property; the PostgreSQL and SQLite stores add a `chunk_ids` column to the community table (an EF primitive collection, so `GetCommunitiesByChunkIdsAsync` translates to an array overlap / `json_each` rather than a substring match — the first graph column shaped that way). SQLite returns members from every community read and replaces a re-stored community's member set; Neo4j still reads the legacy `entityIds` property as chunk ids for nodes written before this version.

### Changed
- **Schema provisioning adds columns the model gained since the database was created** (`FluxIndex.Storage.PostgreSQL`, `FluxIndex.Storage.SQLite`). Start-up provisioning used to know only tables: a database with every owned table present was reported up to date even when the current model declared a column it lacked, and the first write then failed with "no such column" / `42703`. When every owned table exists, provisioning now compares the model's columns with the database's and issues `ALTER TABLE … ADD COLUMN` for the ones it can add without inventing data for existing rows — nullable columns, or columns with a default (the DDL comes from the provider's own migrations SQL generator, so it matches what a fresh create would produce). A missing column that is required with no default is refused with the same actionable error as a half-built schema; columns the database has that the model does not, and type differences, are left alone. This is what lets an existing entity-graph database pick up the community `chunk_ids` column above. It runs on every provisioning path (vector store, quantized store, keyword index, graph, entity graph, semantic cache) and respects the existing per-component auto-migration opt-outs.
- Pattern-only entity extraction (no `ITextCompletionService`, or `EntityExtractionOptions.UseLlm = false`) now logs a warning once per service instance: its named-entity pattern recognises Latin capitalised sequences only, so a corpus without letter case yields no organisations or people — previously that degradation was silent. `UseLlm` documents the limitation.

### Added
- `IGraphRAGService.LoadIndexAsync(chunks, options)` — reconstructs a `GraphRAGIndex` for the given chunks from the persisted `IGraphStore`, so an index built in one process can be queried and updated (`UpdateIndexAsync`) after a restart. The chunks define the scope: entities extracted from them, relationships between those entities, every persisted community that groups at least one of them (with its summary, so `GlobalSearchAsync` works on a loaded index), and the chunks themselves as `GraphRAGIndex.Chunks`. Requires a graph store (throws `InvalidOperationException` otherwise). `GraphRAGLoadOptions.LoadRelationships` skips the per-entity relationship reads.
- `IGraphStore.GetCommunitiesByChunkIdsAsync(chunkIds)` — every community that groups at least one of the given chunks; the community-side counterpart of `GetEntitiesByChunkIdsAsync`. Implemented by the Neo4j, PostgreSQL and SQLite stores (a new interface member: custom `IGraphStore` implementations must add it).
- `EntityChunkMapping.DocumentId` — the document of the mapped chunk, filled during `BuildEntityGraphAsync` and preserved through cross-chunk entity linking and graph merging. Consumers reading `EntityGraphResult.ChunkMappings` get document provenance without a second lookup.

---

## [0.35.4]

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.23.2 -> 0.23.3, `FluxImprover` 0.12.4 -> 0.12.5, `LMSupply.Embedder` 0.64.0 -> 0.65.0, `LMSupply.Generator` 0.64.0 -> 0.65.0, `LMSupply.Reranker` 0.64.0 -> 0.65.0. No source changes.

---

## [0.35.3]

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.23.1 -> 0.23.2, `FluxImprover` 0.12.3 -> 0.12.4, `LMSupply.Embedder` 0.63.0 -> 0.64.0, `LMSupply.Generator` 0.63.0 -> 0.64.0, `LMSupply.Reranker` 0.63.0 -> 0.64.0. No source changes.

---

## [0.35.2]

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.23.0 -> 0.23.1, `FluxImprover` 0.12.2 -> 0.12.3, `LMSupply.Embedder` 0.62.0 -> 0.63.0, `LMSupply.Generator` 0.62.0 -> 0.63.0, `LMSupply.Reranker` 0.62.0 -> 0.63.0, `WebFlux` 0.7.0 -> 0.7.1. No source changes.

---

## [0.35.1]

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.22.13 -> 0.23.0, `FluxImprover` 0.12.1 -> 0.12.2, `LMSupply.Embedder` 0.61.0 -> 0.62.0, `LMSupply.Generator` 0.61.0 -> 0.62.0, `LMSupply.Reranker` 0.61.0 -> 0.62.0. No source changes.

---

## [0.35.0]

### Added
- `QdrantOptions.FailOnCollectionMismatch` (default `false`) — turns the new startup warning below
  into a startup failure, for deployments that would rather not start than serve empty results.
- `IVectorStore.GetChunkIdsByDocumentIdAsync` — returns a document's chunk ids without loading their
  content, metadata or embeddings. Callers that resolve which points belong to a document (a
  generation to delete, an indexed-state check) used to fetch every chunk in full and discard all but
  the id. The interface carries a default implementation deriving the ids from
  `GetByDocumentIdAsync`, so every store answers it; Qdrant overrides it to select only the chunk-id
  payload field and no vectors.
- `QdrantOptions.ScrollPageSize` (default `256`) — bounds the size of a scroll response. A value
  below 1 is rejected at construction rather than silently substituted.

  > ⚠️ **If you mock `IVectorStore` in your tests, stub `GetChunkIdsByDocumentIdAsync` too.** The
  > default implementation makes this additive for real stores, but a mocking framework intercepts
  > the member instead of running the default — so a substitute that stubs only
  > `GetByDocumentIdAsync` returns an empty id list here, and any delete path driven by it silently
  > stops deleting. This repository's own test harnesses hit exactly that; four suites needed the
  > extra stub.

### Fixed
- **Concurrent keyword indexing no longer deadlocks against itself.**
  `RelationalKeywordSearchService.IndexChunksAsync` upserted term rows one statement at a time, in
  whatever order each chunk's token stream produced them. An upsert holds that row's lock for the
  rest of the transaction, so two transactions indexing different documents that share vocabulary
  acquired the same rows in opposite orders — the textbook deadlock, and one that needs no unusual
  input: any two documents in the same language share common words, so it becomes near-certain as
  concurrency grows. Reported from a deployment with four indexing workers where it fired
  continuously, and each occurrence failed the entire indexing job because nothing retried
  PostgreSQL's `40P01`.
  The term rows a transaction *upserts* are now acquired in one globally sorted pass before any chunk
  is written — batch-wide, not per chunk, since the transaction spans the batch. That removes the
  first reported cycle (two concurrent upserts) outright.
  The second reported cycle is **retried, not eliminated**: the document-frequency recompute updates
  rows for terms whose postings are being *replaced*, which are not all in this run's upsert set, and
  the database chooses its own row order for that statement. A serialization failure (`40P01`/
  `40001`) now retries the whole transaction with jittered backoff instead of failing the job, so it
  surfaces as a `Warning` log line under load rather than a dead job. Backends whose driver signals
  contention differently can override `IsTransientConcurrencyFailure`.
  Consumers that dropped indexing concurrency to 1 can raise it again — expect occasional retry
  warnings rather than none. Moving the recompute out of the indexing transaction would remove the
  remaining contention and is proposed separately.
- **Reading a document from Qdrant no longer fails once its chunks exceed the gRPC receive limit.**
  `GetByDocumentIdAsync` issued a single unpaged scroll with `limit: 10000`, requesting full payload
  *and* vectors, so the response grew with the document rather than with a page size. Past the
  channel's 4 MB default the call threw `ResourceExhausted`, and `QdrantOptions` exposed no way to
  raise the limit — an undocumented ceiling on indexable document size, reached by an ordinary
  few-MB spreadsheet. The same call also truncated silently at 10 000 chunks. It now pages through
  `NextPageOffset`, so response size is bounded by `ScrollPageSize` and no document is truncated.
  A scroll whose reported next offset does not advance now throws instead of looping forever.

### Changed
- **Qdrant now warns when it is about to serve an empty collection while a sibling of the same base
  name holds data.** Changing `CollectionNamingStrategy`, or the bound embedding identity, resolves
  the same logical index to a different collection name. The store used to create the new (empty)
  collection, log "ready", and return zero results for every search while the previous collection
  still held the data — nothing threw, so the deployment looked healthy. The check is the emptiness
  of the collection being served, not merely the existence of siblings: one collection per embedding
  model (what `ModelFingerprint` is for) never warns, the warning survives a restart, and it stops on
  its own once the new collection is indexed.
- `NamingStrategy` documentation now states that changing it means re-indexing or migrating
  explicitly; it previously said only that `ModelFingerprint` was recommended.
- Corrected the collection-initialization failure log, which still claimed the store was "assuming it
  exists" after that behaviour was replaced by propagating the failure.

---

## [0.34.2]

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.22.12 -> 0.22.13, `FluxImprover` 0.12.0 -> 0.12.1, `LMSupply.Embedder` 0.60.0 -> 0.61.0, `LMSupply.Generator` 0.60.0 -> 0.61.0, `LMSupply.Reranker` 0.60.0 -> 0.61.0. No source changes.

---

## [0.34.1]

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.22.11 -> 0.22.12, `FluxImprover` 0.11.9 -> 0.12.0, `LMSupply.Embedder` 0.59.1 -> 0.60.0, `LMSupply.Generator` 0.59.1 -> 0.60.0, `LMSupply.Reranker` 0.59.1 -> 0.60.0. No source changes.

---

## [0.34.0]

### Added
- `FluxIndex.Integrations.FluxImprover`: `ContextualEnrichmentServiceWrapper` now also implements FluxIndex.Core's
  `IContextualEnrichmentService` (`GenerateContextAsync` / `GenerateContextBatchAsync`, one context per chunk in order),
  and `AddContextualEnrichmentWrapper()` registers it under that port as well. Consumers that hold plain chunk text —
  FluxFeed's ingestion pipeline, the FileFlux integration's document pipeline — can now get FluxImprover-backed
  contextual retrieval by registering FluxImprover plus this wrapper, with no FluxImprover types in their own code.
  Previously the Core port had no shipped implementation at all.

### Changed
- `FluxIndex.Core`: the three no-op defaults that shipped under "Mock" names in the production assembly are renamed
  — `MockContextualEnrichmentService` → `NoOpContextualEnrichmentService`, `MockQAGenerationService` →
  `NoOpQAGenerationService`, `MockTextCompletionService` → `NoOpTextCompletionService` (source-breaking rename;
  0.x). `FluxIndex.Integrations.FileFlux.AddDocumentProcessingPipeline()` now registers them with `TryAdd`, so a real
  implementation the consumer registered first is no longer shadowed by the no-op default (it used `Add`).

---

## [0.33.1]

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.22.9 -> 0.22.11, `FluxImprover` 0.11.7 -> 0.11.9, `LMSupply.Embedder` 0.59.0 -> 0.59.1, `LMSupply.Generator` 0.59.0 -> 0.59.1, `LMSupply.Reranker` 0.59.0 -> 0.59.1. No source changes.

---

## [0.33.0]

### Added
- `ITextAnalyzer` (`FluxIndex.Core`): the keyword (BM25) index's notion of a term — tokenization,
  stop words and minimum token length as one unit — is now injectable. `RelationalKeywordSearchService`
  and both backends (`SQLiteKeywordSearchService`, `PostgresKeywordSearchService`) take an optional
  analyzer (constructor parameter; the DI registrations resolve a registered `ITextAnalyzer`), and use
  the same instance on the index path and the query path. `DefaultTextAnalyzer` is the previous
  behaviour, unchanged; `CjkBigramTextAnalyzer` is a dependency-free opt-in for Korean/Japanese/Chinese
  text that emits overlapping character bigrams for CJK runs so a bare stem matches its inflected forms.
  Before this the analyzer was a private static: a CJK consumer could not change it without
  re-implementing the whole `IKeywordSearchService`.

## [0.32.1]

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.22.8 -> 0.22.9, `FluxImprover` 0.11.6 -> 0.11.7, `LMSupply.Embedder` 0.58.0 -> 0.59.0, `LMSupply.Generator` 0.58.0 -> 0.59.0, `LMSupply.Reranker` 0.58.0 -> 0.59.0. No source changes.

---

## [0.32.0]

### Added
- `INativeHybridSearch.HybridSearchAsync` takes a `filters` parameter (same vocabulary as
  `IVectorStore.SearchAsync`) and `SQLiteVecVectorStore` applies it to **both** legs before fusion —
  the vec leg through its existing over-fetch window, the FTS5 leg on the matched rows. A scoped
  hybrid request is now answered by the fused ranking of the in-scope chunks; before, the native path
  could only run unscoped, so a consumer that needed a document-id scope had to give up fusion
  entirely. Breaking for external implementers of the interface (one parameter, optional at the
  call site); the only implementation ships in this repository.
- `FluxIndex.Providers.LMSupply`: `AddLMSupplyEmbedding`, `AddLMSupplyReranker` and `AddLMSupplyTextCompletion`
  now register **lazily loading** services — building the container and resolving the service never
  loads or downloads a model. The load happens on first use, with the caller's `CancellationToken`, or
  at host start with `WarmUpOnStart`. New `Action<…Options>` overloads expose `Progress`
  (`IProgress<DownloadProgress>`), `LoadTimeout`, `WarmUpOnStart` and the LMSupply loader options;
  `LMSupplyEmbeddingOptions` adds `Dimensions`/`ModelName` to announce the identity of a non-catalog
  model before it is loaded (verified against the loaded model). The services implement
  `ILazilyLoadedModel` (`IsLoaded`, `EnsureLoadedAsync`). Previously the DI factories blocked on
  `CreateAsync(...).GetAwaiter().GetResult()` inside container resolution — no progress, no
  cancellation, a deadlock candidate under a `SynchronizationContext`, and load failures surfaced as
  "Error while validating the service descriptor".

### Behaviour change
- `FluxIndex.Providers.LMSupply`: for **catalog** models (`default`, `fast`, `quality`, `large`, …)
  the embedding identity is announced from the LMSupply registry before the load, so `BindIdentity`
  and collection naming work exactly as before without loading anything. For a HuggingFace repo id or a
  local path the dimension is not known up front: `GetEmbeddingDimension()`/`GetIdentity()` throw an
  actionable `InvalidOperationException` until the model is loaded (`EnsureLoadedAsync`,
  `WarmUpOnStart`) or `LMSupplyEmbeddingOptions.Dimensions` is set. `FluxIndexContext` builds its
  indexer eagerly, so such consumers must warm up or announce the dimension before `Build()`.

### Fixed
- `FluxIndex.Storage.SQLite`: the hosted startup initializer registered by `AddSQLiteVecVectorStore`
  required an embedding identity before any consumer could bind one. With the default
  `FallbackToInMemoryOnError = true` every host start logged an initialization error and a misleading
  "continuing in fallback mode"; with `false` the host failed to start with
  "EmbeddingFingerprint is required for vec table naming". The identity-dependent part of startup
  (legacy vec table migration, vec0 table creation, warmup) is now deferred until the first access
  after `IVectorStore.BindIdentity`, where it already ran for late-bound scopes. The native extension is
  still validated at startup, so a missing sqlite-vec library surfaces as before. Consumers that set
  `SQLiteVecOptions.EmbeddingFingerprint` explicitly keep the eager startup path.
- `FluxIndex.Storage.SQLite`: a store used without the hosted initializer (plain `ServiceCollection`, no
  host start) created the vec0 virtual table before the EF model tables, so `EnsureCreated` saw a
  database with tables and skipped them — the first write failed with "no such table: vector_chunks".
  The store now creates the model tables first on its own first access, and repairs a database already
  left in that state.

---

## [0.31.2]

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.22.7 -> 0.22.8, `FluxImprover` 0.11.5 -> 0.11.6, `LMSupply.Embedder` 0.57.0 -> 0.58.0, `LMSupply.Generator` 0.57.0 -> 0.58.0, `LMSupply.Reranker` 0.57.0 -> 0.58.0. No source changes.

---

## [0.31.1]

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.22.6 -> 0.22.7, `FluxImprover` 0.11.4 -> 0.11.5, `LMSupply.Embedder` 0.56.0 -> 0.57.0, `LMSupply.Generator` 0.56.0 -> 0.57.0, `LMSupply.Reranker` 0.56.0 -> 0.57.0. No source changes.

---

## [0.31.0]

### Fixed
- `FluxIndex.Storage.SQLite`, `FluxIndex.Storage.PostgreSQL`: deleting a chunk in the same scope it
  was stored in threw `InvalidOperationException` ("another instance with the same key value is
  already being tracked"). Same root cause as the update defect below, in the opposite direction:
  the delete paths read through a `NoTracking` query and then called `Remove`, which tries to attach
  the detached instance and collides with the one a preceding `Store` left in the change tracker.
  Every delete path across the five vector stores — by id, by document id, by filter, and clear —
  now reads with `AsTracking()`.
- `FluxIndex.Storage.SQLite`, `FluxIndex.Storage.PostgreSQL`: `UpdateAsync` returned `true` while
  persisting nothing. These contexts are registered with `QueryTrackingBehavior.NoTracking` for read
  performance, so the entity the method queried was never in the change tracker and
  `SaveChangesAsync` found no changes to write — the row was never touched, and no error said so.
  Affected `SQLiteVecVectorStore.UpdateAsync`, `SQLiteQuantizedVectorStore.UpdateAsync` and
  `UpdateQuantizedEmbeddingAsync`, and the same two methods on
  `PostgreSQLQuantizedVectorStore`; a re-quantized vector was discarded the same way a metadata
  edit was. The lookup in each now runs `AsTracking()`.
- `FluxIndex.Storage.SQLite`, `FluxIndex.Storage.PostgreSQL`: the non-quantized
  `SQLiteVectorStore.UpdateAsync` and `PostgreSQLVectorStore.UpdateAsync` had the same shape and
  worked only because their contexts happen to be registered with tracking left on. They no longer
  depend on that: enabling `NoTracking` on those registrations is now a performance decision rather
  than a silent data-loss one.

### Changed
- **`IVectorStore.UpdateAsync` can now return `false`.** Previously it returned `true` whenever the
  chunk existed, regardless of whether anything was written. It now reports `false` when the update
  had changes that reached no row. An update whose values are identical to what is stored is still
  a successful no-op and returns `true`. Callers that ignored the return value should start reading
  it — a discarded `false` is the shape that turned this defect into a silent one downstream.

### Dependencies
- `LMSupply.Embedder`, `LMSupply.Generator`, `LMSupply.Reranker`: 0.55.4 → 0.56.0.

---

## [0.30.0]

### Added
- `FluxIndex.Core`: `EmbeddingIdentity.Revision` — an optional, opaque pipeline revision supplied by
  the consumer. `Provider + Model` cannot express the case where the *same* model starts producing
  vectors that are incomparable with what is already stored: a tokenizer fix, a pooling or
  normalisation change, a quantization switch, or an ONNX re-export all change the numbers while
  leaving both names untouched. Raising `Revision` declares a new vector space, so the fingerprint
  changes and the collections and tables named after it separate instead of silently mixing.
- `FluxIndex.Core`: `EmbeddingServiceBase.Revision` (an `init` property) and
  `EmbeddingServiceBase.GetRevision()` (a `protected virtual` seam) — two ways to declare it, because
  every embedding service this repository ships is `sealed` and so cannot override anything. Set the
  property in an object initializer, or override the method when the revision is computed.
  `GetIdentity()` carries whichever is used; services that override `GetIdentity()` outright are
  unaffected.
- `FluxIndex.Providers.LMSupply`: `LMSupplyEmbeddingService.CreateAsync` and `AddLMSupplyEmbedding`
  take an optional `revision`, so the revision can be set through the registration a consumer
  already uses rather than by constructing the service by hand.

### Changed
- `LMSupplyEmbeddingService.CreateAsync`'s parameter order — `revision` sits before
  `cancellationToken`, which analyzer rules require to come last. Callers passing the token
  positionally must name it; callers using the default are unaffected.

### Compatibility
- Additive apart from that parameter order. With no `Revision` set the fingerprint is byte-identical to every previous release, so
  no existing collection or table is renamed by upgrading — a regression test pins the pre-revision
  hash to keep it that way.
- A blank or whitespace-only `Revision` normalises to unset, so a configuration binding that yields
  an empty value cannot split a vector space by accident.
- `Revision` is case-sensitive, unlike `Provider` and `Model`. It is an opaque token whose whole
  purpose is to distinguish; folding case would let two different revisions share one fingerprint.

---

## [0.29.2]

### Fixed
- `FluxIndex.Storage.PostgreSQL`: `PostgreSQLQuantizedVectorStore` now applies a metadata filter as
  part of the query instead of over rows already selected by distance, so a scope narrow relative
  to the table no longer loses matches. `0.29.1` made that loss visible; this removes it. The
  warning it added is gone with it — there is no filter shape left that runs after the candidate
  window, and a warning that can never fire is worse than none.
- The predicate builder both PostgreSQL stores use now lives in one place, so they cannot drift on
  where a filter runs. Behaviour of `PostgreSQLVectorStore` is unchanged; it already pushed the
  filter down.

> `FluxIndex.Storage.SQLite`'s `SQLiteVecVectorStore` still filters after its KNN step and still
> warns — vec0 can only pre-filter on columns declared on the virtual table, which is a schema
> change rather than a query change.

---

## [0.29.1]

### Changed
- `FluxIndex.Storage.PostgreSQL`: `PostgreSQLQuantizedVectorStore` now reports the same recall loss
  `0.29.0` made visible in the SQLite vec store. It fetches a `topK * 3` candidate window from the
  database and applies the metadata filter afterwards — the metadata is a jsonb column the query
  does not constrain — so a scope narrow relative to the table loses matches that never enter the
  window. A search that requested `topK`, ran a filter, saw a full window and still came up short
  now warns; one that fills its request, or has no filter, stays silent. The non-quantized
  `PostgreSQLVectorStore` is unaffected: it constrains the query itself, so its filter is a real
  pre-filter. An audit of every `IVectorStore` implementation found these two stores are the only
  ones that filter after a candidate window; Qdrant filters server-side and the remaining SQLite
  stores filter before any trim.

---

## [0.29.0]

> Numbered as a minor, not a patch, to correct the version line: `0.28.9` removed a public enum
> member (`CollectionNamingStrategy.DimensionSuffix`), which is a breaking change and should not
> have shipped in a patch. `FluxIndex.Storage.Qdrant` `0.28.9` is being unlisted; the other packages
> at that version are unaffected and stay available. Nothing in this release re-adds the removed
> member — migrate to `ModelFingerprint` as `0.28.9` describes.

### Changed
- `FluxIndex.Storage.SQLite`: a vector search whose metadata filter could not be satisfied from
  within the candidate window now logs a warning instead of returning a quietly short result. The
  filter is applied after the KNN step — the metadata lives in `vector_chunks`, not in the vec0
  table — so a scope narrow enough relative to the store loses matches that never enter the
  `topK * 3` window. That recall loss was previously indistinguishable from "the store held
  nothing else". A search that fills its request, or one with no filter, stays silent.
- `FluxIndex.Storage.SQLite`: corrected the comment claiming vec0 cannot filter on metadata. It can
  — sqlite-vec has supported metadata columns and partition keys since 0.1.6 and this project pins
  0.1.7 — but only for columns declared on the vec0 table, which this store does not do. Pushing
  the filter down properly is a schema change and is tracked separately.

---

## [0.28.9]

### Removed
- `FluxIndex.Storage.Qdrant`: `CollectionNamingStrategy.DimensionSuffix`, deprecated in `0.28.8`,
  is gone. Set `NamingStrategy` to `ModelFingerprint` (the default) instead — it distinguishes
  models that share a dimension, and until an embedding identity is bound it falls back to the same
  `{baseName}_{dimension}` collection name the removed member produced, so an existing deployment
  keeps addressing its collections. The remaining members keep the numeric values they shipped with
  (`Fixed = 1`, `ModelFingerprint = 2`) so a configuration that binds this strategy as a number does
  not silently change meaning.

### Fixed
- `FluxIndex.Storage.PostgreSQL`, `FluxIndex.Storage.SQLite`: `AddPostgreSQLQuantizedVectorStore`
  and `AddSQLiteQuantizedVectorStore` now register a default `IVectorQuantizer`, so a quantized
  store can be activated from the registration alone. Both stores take the quantizer as a required
  constructor dependency and neither registration supplied one, which made direct registration fail
  with `Unable to resolve service for type 'IVectorQuantizer'`; the SDK builder resolved it as
  optional and so never supplied one either. The default is the library's existing
  `QuantizationOptions` default (`ScalarInt8`), not a new choice, and an explicit
  `AddVectorQuantization` still wins in either registration order.

---

## [0.28.8]

### Fixed
- `FluxIndex.Storage.PostgreSQL`: `AddPostgreSQLVectorStore` now registers its schema initializer,
  so a direct registration provisions the pgvector extension and tables like the quantized overload
  already did. Previously only the SDK builder registered it, and a direct caller's first write
  failed with `relation "vectors" does not exist`. The `EnableAutoMigration` opt-out moved onto the
  registration as an optional `enableAutoMigration` argument (default true).
- `FluxIndex.Storage.PostgreSQL`: installing the pgvector extension no longer leaves the store
  unable to write on a fresh database. The extension was created through the same data source the
  store then wrote with, and Npgsql had already cached that database's type catalogue from before
  `vector` existed, so the first write failed with "Cannot resolve 'vector' to a fully qualified
  datatype name". It is now installed over a separate short-lived connection.
- `FluxIndex.Storage.PostgreSQL`: the vector stores now honour `DocumentChunk.Id`. `StoreAsync`
  previously generated an id of its own and returned that, discarding the one the caller set, while
  every read path ran the caller's id through `Guid.Parse` and threw on anything that was not a
  UUID — so a consumer with its own id scheme could neither store under it nor look a chunk up by
  it. Ids are now kept as given (a non-UUID one is mapped to a deterministic key and preserved
  alongside the row), and reads return the id that was stored. A UUID id is still used as the key
  verbatim, leaving existing rows readable.
- `FluxIndex.Storage.Qdrant`: chunks whose `Id` is not a UUID can now be stored, retrieved and
  deleted. Qdrant accepts only UUIDs or unsigned integers as point ids, and the adapter previously
  handed `DocumentChunk.Id` straight to `Guid.Parse` — so any consumer using its own id scheme hit
  a `FormatException` on the first store, even though every other `IVectorStore` implementation
  treats the id as a free string. A non-UUID id is now mapped to a deterministic name-based UUID
  (RFC 9562 version 8) and the original id is preserved in the point payload, so reads return the
  id the caller supplied. UUID ids are still used verbatim, leaving existing collections readable.

### Changed
- Re-pinned sibling package(s) `FileFlux` 0.22.2 -> 0.22.6, `FluxImprover` 0.11.2 -> 0.11.4, `LMSupply.Embedder` 0.55.2 -> 0.55.4, `LMSupply.Generator` 0.55.2 -> 0.55.4, `LMSupply.Reranker` 0.55.2 -> 0.55.4.

---

## [0.28.7]

### Fixed
- Re-pinned `LMSupply.Embedder`/`.Generator`/`.Reranker` from `0.55.0` to `0.55.2` — picks up the
  embedder's provider fallback on inference timeout and the tokenizer fix that stops padding every
  input to the model maximum (a short sentence on CPU went from ~38s to ~0.4s).
- CLI (`FluxIndex.CLI` 0.4.1): `fluxindex <file>` now exits with code 1 when processing fails
  (previously 0, so scripted callers saw a silent success); failures from local embedding print a
  hint with actions that exist on this CLI (`--no-embeddings`, retry, `fluxindex set GPUSTACK_*`);
  the banner version is read from the assembly instead of a hard-coded string; the output summary
  lists what is actually in the `-o` directory; settings moved to `~/.fluxindex/settings.json`
  (legacy `~/.vault/settings.json` is still read until the next save).

### Deprecated
- `CollectionNamingStrategy.DimensionSuffix` is now documented as planned for removal in a future
  release. It has been superseded by `ModelFingerprint` (the default since the deprecation) for
  every consumer we are aware of; if your configuration sets `NamingStrategy` to `DimensionSuffix`
  explicitly, migrate before upgrading past that release.

---

## [0.28.6]

### Fixed
- Re-pinned `LMSupply.Embedder`/`.Generator`/`.Reranker` from `0.54.0` to `0.55.0` — `0.54.0` was
  never actually published to nuget.org for these packages (their published history jumps
  `0.45.0` -> `0.55.0`), so `0.28.5`'s restore failed with NU1603 escalated to error and no nupkg
  for `0.28.5` was ever produced.

---

## [0.28.5]

### Changed
- Re-pinned `LMSupply.Embedder`/`.Generator`/`.Reranker` from `0.42.10` to `0.54.0` — patch
  re-consumption of already-consumed sibling packages (cold-GPU-kernel-hang protection propagated
  to all ONNX-backed lm-supply modules). No source changes.

---

## [0.28.4]

### Changed
- Re-pinned `FileFlux` from `0.22.1` to `0.22.2` — patch re-consumption of an already-consumed
  sibling package. No source changes.

---

## [0.28.3]

### Changed
- Re-pinned `FluxImprover` from `0.11.1` to `0.11.2` — patch re-consumption of an already-consumed
  sibling package. No source changes.

---

## [0.28.2]

### Changed
- Re-pinned already-consumed sibling packages to their latest patch/minor: `FileFlux`
  (`0.20.1`→`0.22.1`), `FluxGuard.Remote` (`0.13.0`→`0.14.1`), `LMSupply.Embedder`/`.Generator`/
  `.Reranker` (`0.42.2`→`0.42.10`). No source changes.

---

## [0.28.1]

### Changed
- Updated `ModelContextProtocol`/`ModelContextProtocol.AspNetCore` to 2.2.0 (previously 1.3.0 /
  0.9.0-preview.2). No public API changes — this package's MCP server only registers tools over
  stdio and does not use any of the capabilities the 2.0 protocol revision deprecated (roots,
  sampling, logging) or `DiscoverResult.ServerInfo`.

---

## [0.28.0]

### Added
- `Retriever` accepts an optional `FluxGuard.Remote.RAG.IRAGSecurityPipeline` (opt-in RAG
  poisoning / indirect prompt injection detection). When supplied, `SearchAsync(query,
  SearchOptions?, ...)` validates retrieved documents before returning them — a document the
  pipeline suggests blocking is dropped from the result set, one it suggests sanitizing has its
  content replaced with the pipeline's sanitized version. Off by default (constructor parameter
  defaults to `null`); no behavior change for existing consumers. Applied to the unified
  `SearchAsync(SearchOptions)` entry point only, not every legacy overload.

---

## [0.27.3]

### Changed
- Bumped `FileFlux` 0.19.1 → 0.20.1, `FluxCurator` 0.7.5 → 0.8.1, `FluxImprover` 0.9.1 → 0.11.1,
  `LMSupply.*` 0.42.1 → 0.42.2, `WebFlux` 0.6.0 → 0.7.0 (dependency freshness, no known breaking
  changes consumed).

---

## [0.27.2] - 2026-08-23

### Fixed
- `tests/Directory.Build.props` and `samples/Directory.Build.props` did not chain-import the root
  `Directory.Build.props`, so MSBuild's nearest-file lookup silently shadowed every root-level
  setting (local package feed, analyzer configuration, package metadata) for all test and sample
  projects. Added the explicit import.

### Changed
- `LMSupply.Embedder`/`.Generator`/`.Reranker` dependencies raised `0.34.17` → `0.42.1`.
- `FileFlux` dependency raised `0.11.0` → `0.19.1`.

---

## [0.27.1] - 2026-08-17

### Fixed

- Test-only dependency: lifted the `Testcontainers` family (`Testcontainers`,
  `.Neo4j`, `.PostgreSql`, `.Qdrant`, `.Redis`) from 4.10.0-4.12.0 to 4.14.0.
  Earlier versions pull a transitive `SSH.NET` release with a High-severity
  advisory (GHSA-q939-rpr3-3284); 4.14.0 is the first to move past it.
  Does not affect any published package — `Testcontainers.*` is referenced
  only by test projects.

---

## [0.27.0] - 2026-08-06

### Changed — `FluxIndex.Integrations.WebFlux` 의 웹 청크 경계가 바뀐다

WebFlux 핀을 `0.5.3` → `0.6.0` 으로 올렸다. WebFlux 가 범용 청킹을 FluxCurator 에 위임하면서
계약 위반 몇 건이 해소됐고, 그 결과 **웹 콘텐츠의 청크 경계가 달라진다.**

**웹 인덱싱을 쓰는 소비자는 재인덱싱이 필요하다.** 특히:

- `MaxChunkSize` 가 문서대로 **토큰 수**로 동작한다. 이전에는 문자 수로 강제됐으므로, 같은
  설정에서 청크가 더 커진다(영어 문서는 대략 4배). 오차 크기가 언어마다 달랐으므로 변화 폭도
  콘텐츠에 따라 다르다.
- `ChunkOverlap` 이 실제로 적용된다. 이전에는 어떤 전략도 이 값을 읽지 않아 겹침이 0 이었다.
- `Semantic` 전략은 임베더를 요구한다. 이전에는 조용히 문단 분할로 폴백했다.

**파일 인덱싱 경로(FileFlux)는 영향 없다.** 이 변경은 `Integrations.WebFlux` 에 한정된다.
전략 이름은 그대로이므로 `ChunkingStrategyType` 로 고르는 코드는 수정이 필요 없다.
상세는 WebFlux `CHANGELOG.md` 의 `0.6.0` 항목.

---

## [0.26.0] - 2026-08-06

### Added

- **The keyword (sparse) leg has storage options of its own** — `FluxIndexOptions.KeywordSearch`
  (`Provider`, `ConnectionString`, `UseVectorStoreConnection`, `EnableAutoMigration`).

  It was the only storage component without them: registration lived inside the vector store's
  provider block, so the leg could only ever be placed wherever the vectors were. The split
  deployment this library itself recommends — vectors in Qdrant, metadata in PostgreSQL — therefore
  had no way to express a persistent keyword index at all, and consumers responded by copying the
  registration out of the library.

  ```csharp
  var builder = FluxIndexContext.CreateBuilder()
      .UseQdrant("localhost").AddQdrantStorage()
      .UseOpenAIEmbedding(apiKey);

  builder.Options.KeywordSearch.Provider = "PostgreSQL";
  builder.Options.KeywordSearch.UseVectorStoreConnection = false;
  builder.Options.KeywordSearch.ConnectionString = metadataConnectionString;

  var context = builder.AddPostgreSQLStorage().Build();   // contributes the keyword leg only
  ```

  The provider must be named. Left unset the leg follows the vector store, which is what the old
  gate did — and in this configuration that means Qdrant, so `AddPostgreSQLStorage()` would
  contribute nothing.

- **`services.AddPostgreSQLKeywordSearch(connectionString, autoMigrate)`** — registers the leg
  directly on a service collection. `IKeywordSearchService` is resolved from consumers' own root
  containers by pipelines built on top of FluxIndex, not only from inside `FluxIndexContext`, and
  without a public entry point those consumers had to reproduce the singleton lifetime the indexer
  and the retriever depend on sharing.

- **Naming a keyword provider whose package is not registered now throws at `Build()`**, with the
  call that is missing. Falling through to the in-memory index is the silent failure this option
  could otherwise introduce: hybrid search goes on returning vector-only results, so nothing
  reports the loss and the sparse leg is simply empty after every restart. Same guard the vector
  store and the cache already had.

### Compatibility

Defaults reproduce the previous behavior, with one deliberate exception: asking for a connection of
the leg's own (`UseVectorStoreConnection = false`) and not supplying one now throws at registration.
It previously registered and failed later — or worse, indexed into whatever database the vector
store happened to use. An unset `Provider` means "follow the vector store", which is what the
vector-gated registration did. `EnableAutoMigration` is nullable on
purpose: the two backends did not agree before — PostgreSQL gated keyword provisioning on
`VectorStore.EnableAutoMigration` while SQLite always provisioned — so a non-nullable `true` would
have turned DDL back on for a caller who had switched it off, which is the one case that flag
exists to prevent.

---

## [0.25.0] - 2026-08-05

*Backfilled — this release shipped without a changelog entry.*

### Added

- **The keyword leg takes metadata filters**, in the same vocabulary as the vector store, so one
  filter object scopes both legs of a hybrid index: `KeywordSearchOptions.MetadataFilter` and
  `IKeywordSearchService.DeleteByFilterAsync`, symmetric with `IVectorStore.DeleteByFilterAsync`.

  Filter dimensions are stored in a normalized side table rather than through JSON functions, so
  the predicate is an ordinary `EXISTS (…)` on both backends — no per-dialect hook, and the
  backend-equivalence guarantee introduced in 0.23.0 stays intact. Existing rows can be backfilled
  without reindexing; the original `metadata` column is retained for return values.

### Fixed

- **A scope declared on a hybrid query reached the keyword leg.** `HybridSearchService` did not
  forward the filter to the keyword leg, and the SDK's `Retriever` dropped `MetadataFilters`
  entirely on the hybrid path while applying them on the vector-only path — so *enabling hybrid
  search silently widened the scope*. Qdrant's hybrid path filtered neither leg. Scope is now
  declared once per query and reaches both legs.
- **`DocumentIdFilter` was ignored by the in-memory store.**
- **`EnablePhraseSearch` was ignored on the hybrid path.**

---

## [0.24.0] - 2026-08-02

### Changed

- **`Flux.Abstractions` is no longer built here.** It now ships from its own repository and
  versions independently, starting at `0.24.0`. This repository consumes it as a package like
  any other consumer.

  The contract was previously produced here while also being consumed by FileFlux, FluxCurator,
  FluxImprover and WebFlux — all four of which this repository consumes in turn. That is a cycle
  in the dependency graph, and its practical effect was that those four could only ever reference
  a contract release older than the one they were being built against: raising the pin required a
  new release here, which immediately made the pin stale again. Freezing those pins was what kept
  the graph buildable.

  Nothing about the contract's API changes — same types, same namespace, same package id, and the
  version line continues forward.

- **For consumers of this repository, nothing changes.** `Flux.Abstractions` still arrives
  transitively through `FluxIndex.Core`. Only its origin and version line moved.

---

## [0.23.0] - 2026-07-30

The keyword leg is now persistent on **PostgreSQL** as well, and the BM25 implementation is shared by
every SQL backend so ranking cannot drift between them.

### Added — persistent keyword index on PostgreSQL

`AddPostgreSQLStorage()` registers `PostgresKeywordSearchService`, which keeps the BM25 inverted index
in the same database as the vectors. `KeywordSearchAsync`/`HybridSearchAsync` therefore keep working
after a restart and across processes, instead of degrading to vector-only (the degradation 0.21.5
started warning about). Schema provisioning follows `VectorStore.EnableAutoMigration`, like the vector
store's.

**One reindex is needed** to populate the keyword index for documents indexed earlier.

Verified against a live PostgreSQL (Testcontainers): **35 integration tests pass**, covering the
restart roundtrip, ranking, deletion propagation, re-indexing without document-frequency drift,
document-scoped search, Korean whole-token matching, a 6,000-term batch through the array predicate,
and provisioning into a database that already holds other applications' tables. Six of them index one
corpus into **both** SQL backends and compare the results — order, scores, matched terms, term
frequencies and document lengths — so "ranking does not depend on the store" is asserted by execution
rather than inferred from the shared code. A nightly `Integration Tests (PostgreSQL)` workflow keeps
them running.

### Changed — one shared BM25 implementation behind the SQL backends

Scoring, tokenization, index maintenance and the index schema now live in
`FluxIndex.Core.Application.Services.KeywordSearch.RelationalKeywordSearchService`; each storage
package supplies only its SQL dialect (DDL, upsert syntax, id-list predicate). Consequences:

- Keyword scores are comparable between SQLite and PostgreSQL, and a fix in the shared code applies to
  both. A second hand-written copy of BM25 was the alternative, and it would have drifted silently.
- `SQLiteKeywordSearchService` is unchanged in behavior and public shape; its SQLite schema DDL is
  byte-identical, so existing databases are untouched.
- Removed `FluxIndex.Storage.SQLite.KeywordSearch.BM25TermEntity` / `BM25PostingEntity` /
  `BM25StatisticsEntity` — unused EF entity types with no `DbContext` mapping (the service uses raw
  SQL). Breaking only for code that referenced the types themselves.

### Fixed — `KeywordSearchOptions.DocumentIdFilter` was ignored

The option existed on the contract but no implementation read it: a caller scoping a keyword search to
one document received global results. It is now applied to the postings themselves, not to the result
set — filtering after the top-N cut would have returned nothing when the scoped document's matches sat
below the global top N.

### Fixed — keyword `document_frequency` update could exceed SQLite's statement limit

Recomputing document frequency inlined every affected term id into one statement. A batch touching
enough distinct terms would exceed `SQLITE_MAX_SQL_LENGTH`; the ids are now sent in bounded batches.
PostgreSQL passes them as one array parameter instead, so its statement size is independent of the
batch.

### Fixed — null parameters were sent without a type

A null bound as a bare `DBNull` carries no type information and fails on providers that require one.
The only nullable column in the keyword schema is text (`bm25_chunks.metadata`), which is the common
case — most chunks have no metadata.

### Fixed — intermittent failures in the SQLite concurrency tests

Two concurrency tests resolved one `IVectorStore` and used it from several tasks at once. The store is
`DbContext`-backed and EF Core forbids that; the corrupted connection state surfaced later as a
`NullReferenceException` while the service provider was disposed, failing roughly half of full-solution
runs. Each worker now resolves from its own scope. Test-only change — no product behavior is affected.
Fixture teardown also no longer calls the process-global `SqliteConnection.ClearAllPools()`.

---

## [0.22.0] - 2026-07-30

The hybrid keyword leg is now populated by indexing and persisted alongside the vectors — on the
**SQLite** path. See "Not covered yet" below for PostgreSQL and Qdrant.

### Fixed — indexing never populated the keyword index

`Indexer` wrote to the vector store and nothing else. No indexing API touched the keyword (sparse)
index, so the hybrid keyword leg only ever held what the running process happened to search: empty
after a restart, and empty in any process that did not itself index. Hybrid search returned results
and looked fine while ranking by vector similarity alone (0.21.5 added the warning that made this
visible). Every mutation path now keeps the keyword index in step — `IndexDocumentAsync`,
`AddChunksAsync`, `UpdateDocumentAsync`, `ReindexDocumentAsync`, `DeleteByDocumentIdAsync`,
`DeleteChunkAsync`.

`IndexerOptions.IndexKeyword = false` stops the indexer *adding* to the keyword index. It is **not** a
compatibility switch: with nothing in the index, keyword search returns no results and hybrid search
ranks by vector similarity alone — whereas before 0.22.0 the keyword leg scanned chunk content and did
return something. Turn it off only if you do not use keyword or hybrid search. Deletions are still
propagated while a keyword index exists, so the option cannot leave postings for deleted documents
behind.

**Consumers may need one reindex** to build the keyword index for documents indexed before 0.22.0.

### Fixed — common terms were silently dropped from keyword results

BM25 used the unsmoothed Robertson IDF `log((N-df+0.5)/(df+0.5))`, which is **negative** once a term
appears in more than half the documents. Combined with the default `MinScore` of 0, every such result
was discarded: the more common a term was in the corpus, the more certainly the keyword leg
contributed nothing. Now uses the smoothed form Lucene uses, `log(1 + (N-df+0.5)/(df+0.5))`, which is
always positive. Keyword **recall improves** (results that were being thrown away now appear) and
scores change. The default fusion method (`RelativeScoreFusion`) min-max normalises each leg before
applying the weights, and RRF is rank-based, so `VectorWeight`/`SparseWeight` keep their meaning on
those paths; the raw-score methods (`Product`, `Maximum`, `HarmonicMean`) do see an absolute-scale
shift in the sparse leg.

### Fixed — the SQLite keyword search service could not run on its own

`SQLiteKeywordSearchService` read chunk content back from the vector store's private `vectors` table
instead of storing it, which made it unusable without a co-located SQLite vector store and, worse,
made `DeleteByDocumentIdAsync` a silent no-op whenever the vector rows had already been dropped —
the natural order when deleting a document, leaving keyword postings that still matched. It now owns
its payload (`bm25_chunks`). Re-indexing a chunk also replaces its postings instead of layering new
ones on top, so document frequency can no longer drift. Batch indexing commits once instead of once
per chunk.

### Fixed — SQLite schema provisioning on the builder path used `EnsureCreated()`

Same defect class as 0.21.1 (PostgreSQL), still present for the SQLite vector store: the initializer
`AddSQLiteStorage()` registers called `EnsureCreated()`, which skips schema creation entirely if the
database holds any relation. Pointing FluxIndex at a database that already has your own tables meant
`Build()` succeeded and the first write failed with "no such table: vectors". Now provisions per
owned table, like every other component since 0.21.3.

### Changed — one keyword backend, two entry points *(breaking)*

- `ISparseRetriever` **removed**. `IKeywordSearchService` is the single keyword contract; it is a
  superset (it also has the index-management and delete operations). `BM25SparseRetriever` still
  implements it, and its previously-explicit `SearchAsync`/`GetStatisticsAsync` are now public.
- `IHybridSearchService` implementations take `IKeywordSearchService` instead of `ISparseRetriever`.
  This is what lets a persistent backend serve the sparse leg at all.
- `IDocumentRepository.SearchByKeywordAsync` **removed**. `Retriever.KeywordSearchAsync` (unchanged
  as a public method) now reads the keyword index instead of scanning each document's chunks for a
  substring, so its results are **BM25-ranked** rather than substring-matched.
- `QdrantHybridSearchService` takes `IKeywordSearchService` instead of the concrete
  `BM25SparseRetriever`, so a registered persistent backend reaches that path too.
- `Indexer` and `Retriever` take an optional trailing `IKeywordSearchService`. Builder users are
  unaffected; callers constructing them by hand are not broken (the parameter is optional).

### Added

- `IndexerOptions.IndexKeyword` (default `true`) and `FluxIndexContextBuilder.WithIndexerOptions(...)`
  — the builder previously had no way to configure the indexer at all, which would have left the new
  option unreachable.
- `SQLiteKeywordSearchService` is registered by `AddSQLiteStorage()` on the same database as the
  vector store, and its schema is provisioned during `Build()` like every other component.
- `SQLiteKeywordSearchService.EnsureSchemaAsync()`.

### Fixed — the in-memory keyword index was registered per scope

The default in-memory BM25 index was registered `Scoped`, so each scope got its own empty index —
harmless while nothing wrote to it, a silent "no results" now that indexing does. Registered
`Singleton`, and with `TryAdd` so a storage package's persistent backend wins (storage registrations
run before the SDK's defaults, so a plain `Add` would have discarded them).

### Not covered yet

- **PostgreSQL and Qdrant have no persistent keyword backend.** On those paths the keyword leg is now
  correctly *populated by indexing* and benefits from the IDF fix, but it still lives in process
  memory and is empty after a restart. The PostgreSQL backend is the next piece of this work.
- CJK tokenisation is unchanged: the tokenizer splits on `\W+` and Hangul is `\w`, so a Hangul run is
  never split — `착수계` does not match `착수계약서`. Whole-token queries work and are covered by tests.

---

## [0.21.5] - 2026-07-28

### Fixed — `Retriever.SearchAsync` discarded the caller's hybrid weights

`SearchOptions` has a `HybridSearchOptions` subclass carrying `VectorWeight` / `KeywordWeight` /
`RerankingStrategy`, and `FluxIndexContext.HybridSearchV2Async` honoured them — but
`Retriever.SearchAsync` built its Core options inline with hardcoded `0.7` / `0.3`, so passing
`HybridSearchOptions` to the main search entry point changed nothing. Both paths now map through one
place (`HybridSearchOptionsMapper`); plain `SearchOptions` still gets 0.7/0.3, so default behaviour
is unchanged.

### Added — hybrid search warns when it degrades to vector-only

The keyword leg is process-local and no indexing API populates it, so after a restart — or in any
process that did not itself index — hybrid search silently ranks by vector similarity alone. That
limitation was documented in 0.19.0 but invisible at runtime: results came back and looked fine.
Both hybrid paths now emit one warning when the keyword/sparse leg contributes nothing while the
vector leg matched, naming the reason.

This is diagnostics only. Making the keyword leg survive a restart is the 0.22.0 work
(the indexing API will populate the sparse index and persistent backends land with it).

---

## [0.21.4] - 2026-07-28

### Fixed — the PostgreSQL quantized vector store provisioned no schema at all

`AddPostgreSQLQuantizedVectorStore(...)` registered the DbContext and the store but no provisioning
whatsoever — no initializer, no migration — so `vectors` and `quantized_vectors` were never created
and the first write failed even against an empty database. It now provisions through the same shared
routine as the other components, exposed both as an `IStorageInitializer` and as a hosted service.
The store is reachable only by direct registration, never from the SDK builder, which is why nothing
had surfaced it.

### Fixed — remaining `EnsureCreated` provisioning on shared databases

The PostgreSQL entity graph (`EnsureEntityGraphSchemaAsync`) and the SQLite vector, quantized and
main migration paths still created their schema with `EnsureCreated`, which does nothing once the
database holds any table — including tables another FluxIndex component put there. They now
provision per owned table like everything else.

### Fixed — schema provisioning inside an open transaction

The provisioner's existence probe issued a raw ADO command without enlisting the ambient EF
transaction, so provisioning from a context with a transaction in flight failed with *"Execute
requires the command to have a transaction object"*. Caught by the SQLite native-extension
concurrency test. The probe now enlists `CurrentTransaction` when one is open.

**Known remaining gap.** `SQLiteVecDbContext` keeps its own bespoke initialization (vec0 virtual
tables plus a fingerprint-based re-init added in 0.20.2) and is deliberately left alone — its schema
is not fully EF-modelled, so the shared provisioner does not apply.

**Upgrade note — when the partial-schema guard can fire.** The components swept in 0.21.2–0.21.4 own
two or more tables each, so the "partially present" error is now reachable where it was not in
0.21.1. Upgrading alone cannot trigger it: no release has ever shipped one of these components with
fewer tables than it has today, so an older database is either complete or empty for a given
component. The realistic trigger is a **name collision** in a database shared with your own schema —
an existing `cache_stats`, `chunk_relationships` or similarly named table makes that component see a
partial schema and refuse to start. The message names the tables it found and the ones it wants; the
remedies are to give the index its own database or schema, rename the colliding table, or turn that
component's auto-migration off (`EnableAutoMigration` for the vector store, `AutoMigrate` for graph
and cache) and manage its schema yourself.

---

## [0.21.3] - 2026-07-28

### Fixed — the SQLite graph store, entity graph and semantic cache were never provisioned by the SDK builder

The SQLite side had the same defect 0.21.2 fixed for PostgreSQL, and it reaches further because SQLite
is the default local stack: `UseSQLite(path)` / `UseLocalStorage(path)` enable the vector store, the
graph store, the entity graph and the semantic cache, but only the vector store was provisioned by
`Build()`. The other three migrated from `IHostedService` implementations, which the builder never
starts. A freshly built database contained exactly one table — `vectors` — and the first graph,
GraphRAG or semantic-cache operation failed on a missing table.

Each component's migration now lives in one routine shared by both paths: an `IStorageInitializer`
the builder runs at `Build()`, wrapped by the existing hosted service for consumers registering the
stores directly. Provisioning creates only the tables each component owns (`SQLiteSchemaProvisioner`),
so components sharing one database file no longer suppress each other — `EnsureCreated` skipped
schema creation as soon as whichever component ran first had created anything, which is also why a
database shared with the consumer's own tables got nothing.

Regression coverage runs a real `UseSQLite(...).AddSQLiteStorage().Build()` and asserts each enabled
component's tables exist, including the derived entity-graph database file. It needs no container, so
unlike the PostgreSQL equivalent it runs in CI.

**Known remaining gap.** `AddSQLiteVecVectorStore`, `AddSQLiteQuantizedVectorStore`,
`AddPostgreSQLEntityGraph` and `AddPostgreSQLQuantizedVectorStore` are reachable only by direct
registration, not from the builder, and are still hosted-service-only (the PostgreSQL quantized store
has no provisioning at all). Tracked separately.

---

## [0.21.2] - 2026-07-28

### Fixed — the PostgreSQL graph store and semantic cache were never provisioned by the SDK builder

`UsePostgreSQL(conn)` enables the vector store, the graph store **and** the semantic cache on one
connection. The graph and cache schemas, however, were created by `IHostedService` migrations, and
`FluxIndexContextBuilder.Build()` never starts a host — it builds its own service provider and runs
the registered `IStorageInitializer` instances. So on the builder path those two components were
never provisioned on **any** database, fresh or shared, and the first graph or cache write failed
with `42P01`. Only consumers who registered the stores directly into an application's service
collection (where the host runs the migration at start-up) were unaffected.

Each component's migration now lives in one routine that both paths share: an `IStorageInitializer`
the builder runs at `Build()`, wrapped by the existing hosted service for the direct-registration
path. Schema creation goes through the same owned-relation provisioner introduced in 0.21.1, so the
components no longer skip each other's tables when they share a database — which `EnsureCreated`
did as soon as any one of them had been provisioned first.

Also fixed: the vector store's provisioning is now reused rather than duplicated
(`RelationalSchemaProvisioner`).

**Known remaining gap.** The SQLite graph store, entity graph and semantic cache have the same
shape and are still hosted-service-only; `UseSQLite(path)` enables graph and cache the same way.
Tracked separately. PostgreSQL entity graph (`AddPostgreSQLEntityGraph`, not reachable from the
builder) and `AddPostgreSQLQuantizedVectorStore` (no provisioning at all) are also still open.

---

## [0.21.1] - 2026-07-28

### Fixed — PostgreSQL auto-init no longer skips schema creation on a non-empty database

`AddPostgreSQLStorage()` provisioned the vector schema through EF's `EnsureCreated()`, which skips
schema creation entirely once the database contains **any** relation. Pointing FluxIndex at a
database that already held the consumer's application tables therefore created nothing: `Build()`
reported success and the first index write failed with `42P01: relation "vectors" does not exist`.
Fresh databases were unaffected, so the failure appeared only in production.

The initializer now enumerates the relations its EF model owns, probes each with `to_regclass`, and
provisions through `IRelationalDatabaseCreator` when none are present — leaving unrelated relations
in the database untouched. The database itself is created when absent. A partial schema (some owned
relations present, some missing) is refused with an actionable exception instead of being silently
half-repaired; with the current single-relation model this guard cannot yet trigger, and it becomes
live as soon as the context owns more than one relation.

No API change — upgrading is enough.

**Known adjacent gap (not fixed here).** PostgreSQL graph, entity-graph, and semantic-cache still
initialize with `EnsureCreatedAsync` and, by default, on the vector store's connection. Tracked
separately; use `AutoMigrate`-off plus an externally managed schema until it lands.

> Correction (0.21.2): that gap was worse than described here. Those components migrate from hosted
> services, and the SDK builder never starts a host — so on the builder path they were not merely
> skipped after `vectors` existed, they never ran at all. Fixed in 0.21.2.

---

## [0.21.0] - 2026-07-28

### Changed — BREAKING: pipeline integrations split out of `FluxIndex.SDK`

`FluxIndex.SDK` no longer depends on FileFlux, WebFlux, FluxCurator, or FluxImprover.
Each integration now ships as its own opt-in package:

| New package | Contains |
|---|---|
| `FluxIndex.Integrations.FileFlux` | FileFlux DI wiring + `DocumentProcessingPipeline` |
| `FluxIndex.Integrations.WebFlux` | WebFlux DI wiring + context builder extensions |
| `FluxIndex.Integrations.FluxCurator` | FluxCurator DI wiring + embedding adapters |
| `FluxIndex.Integrations.FluxImprover` | FluxImprover DI wiring + enrichment pipeline |

**Why.** The bundled graph made unrelated transitive vulnerabilities block FluxIndex CI:
0.19.0 failed `restore` on `NU1902` (AngleSharp mXSS) reached through `FluxIndex.SDK` → WebFlux →
AngleSharp, in a library that does not use AngleSharp at all. Fixing WebFlux removed that symptom
but not the shape, so the next transitive advisory would have repeated it. Consumers now pay only
for the pipelines they use.

**Migration.** Add the packages you actually use and update namespaces:

```diff
  <PackageReference Include="FluxIndex.SDK" Version="0.21.0" />
+ <PackageReference Include="FluxIndex.Integrations.FileFlux" Version="0.21.0" />
```

```diff
- using FluxIndex.SDK.Extensions.FileFlux;
- using FluxIndex.SDK.Processing;
+ using FluxIndex.Integrations.FileFlux;
+ using FluxIndex.Integrations.FileFlux.Processing;
```

Namespace mapping is mechanical — `FluxIndex.SDK.Extensions.<X>` → `FluxIndex.Integrations.<X>`
(same for `.Adapters` / `.Services` sub-namespaces), and `FluxIndex.SDK.Processing` →
`FluxIndex.Integrations.FileFlux.Processing`. No type names, signatures, or behavior changed.
Extension methods (`AddFileFluxIntegration`, `AddDocumentProcessingPipeline*`, `AddWebFlux*`, …)
keep their names.

### Removed

- `samples/ChunkingQualityTest` and `samples/FileFluxIndexSample` — both referenced projects and
  packages that no longer exist (`src/FluxIndex.Extensions.FileFlux`, a bare `FluxIndex` package),
  were outside the solution so nothing built them, and had been untouched since 2025-11-29.
  README linked to both. Available in git history.

---

## [0.20.2] - 2026-07-24

### Fixed
- **SQLite-vec: writes silently broke after the effective embedding fingerprint drifted on a
  latched store instance** — once `SQLiteVecVectorStore.EnsureInitializedAsync` succeeded it
  short-circuited on `_initialized` alone, so a later fingerprint change (e.g. a `BindIdentity`
  in another scope mutating the shared `SQLiteVecOptions`) left subsequent writes targeting a
  `chunk_embeddings_{fingerprint}` table that was never created (`no such table`). The store now
  tracks the table name captured at init and re-initializes when the current effective name
  diverges, creating the new vec0 table (`CREATE VIRTUAL TABLE IF NOT EXISTS`) before writing.
  Regression guard: `SQLiteVecBindIdentityDriftTests`.

### Docs
- `SQLiteVecOptions.EmbeddingFingerprint` doc corrected: a null fingerprint throws
  `InvalidOperationException` from `GetVecTableName()` — there is no automatic
  `chunk_embeddings_{dimension}` fallback (the comment contradicted the throw contract).

---

## [0.20.1] - 2026-07-22

### Fixed
- **EntityGraph (PostgreSQL): `EnsureCreated` failed whenever `EmbeddingDimension > 0`** —
  the entity/community `Embedding` columns were mapped as dimensionless `vector`, which pgvector
  rejects for any vector index ("column does not have dimensions"). Columns now declare
  `vector(EmbeddingDimension)`. Latent since the ivfflat era; exposed by the new schema
  integration tests.
- EntityGraph vector indexes converted **ivfflat → HNSW** (entity + community), matching the main
  vector store: ivfflat trains centroids at CREATE INDEX time, so an index created on an empty
  table silently loses recall for data inserted afterwards. `EntityGraphOptions.IvfflatLists` is
  now `[Obsolete]` and has no effect (removal in a future minor).

### Removed
- Expired `NU1903` (CVE-2025-6965) build suppression — SQLitePCLRaw 2.1.12 has shipped and src
  projects pin it directly; restore is warning-clean without it.

---

## [0.20.0] - 2026-07-21

### Added
- **Multi-value (MatchAny) metadata filters** across every `IVectorStore` implementation: a
  collection-valued filter entry (`List<string>`, arrays, JSON arrays) now matches when the chunk's
  metadata value equals ANY element — Qdrant `Match.Keywords`, PostgreSQL per-element jsonb `@>`
  OR-combined (each branch GIN-indexable), in-memory stores via the shared backstop. One query
  replaces the N-way per-value fan-out consumers previously had to run
  (`filters: new() { ["document_id"] = fileHashes }`).
- `VectorStoreBase.ExpandFilterValue` / `VectorStoreBase.ValidateFilters` — public helpers that
  define and enforce the filter-value contract for store implementations.
- Shared filter-contract regression suite (`VectorStoreFilterContractSuite`) run against InMemory,
  SQLite, and SQLite-quantized stores; PostgreSQL/Qdrant cover the same cases in their own suites.

### Changed (behavioral)
- **Unsupported filter values now throw `ArgumentException`** at call time instead of silently
  matching nothing. Previously e.g. a `List<string>` filter value degraded to its `ToString()`
  type name and returned zero results with no signal; empty collections, nested collections, and
  arbitrary objects are rejected loudly. Validation is eager (at `SearchAsync` call), not deferred
  to result enumeration.

### Fixed
- `PostgreSQLQuantizedVectorStore.SearchAsync` and `SQLiteQuantizedVectorStore.SearchAsync`
  silently **ignored the `filters` parameter entirely**, leaking chunks across filter scope
  (e.g. other tenants). Both now apply the shared match semantics before the topK trim.

---

## [0.16.0] - 2026-07-02

### Changed (BREAKING)

- **`FluxIndex.Extensions.FileVault` extracted to the [FluxFeed](https://github.com/iyulab/FluxFeed) repository.** File-to-vector synchronization (git-like file tracking, folder monitoring, background ingestion) is now the FluxFeed document-pipeline surface (④b), which feeds into FluxIndex (④a). The `FluxIndex.Extensions.FileVault` package is no longer published from the FluxIndex family (family: 12 → 11 packages). The public API surface (`IVault`, `AddFileVaultWithFluxIndex`, etc.) is preserved, so consumer migration is a package-id + namespace swap (`FluxIndex.Extensions.FileVault` → `FluxFeed`), not an API rewrite. See [docs/FILEVAULT_GUIDE.md](./docs/FILEVAULT_GUIDE.md) for the migration note.

---

## [0.15.0] - 2026-06-29

### Added
- `FluxIndex.Extensions.FileVault`: **terminal-await for background memorize**. The facade previously
  discarded the queued job id and returned an early-stage `VaultEntry`, so consumers in background mode polled
  entry stage / queue status to know when memorize actually finished ("success lie"). Two additive members:
  - `IVaultQueueService.WaitForJobAsync(jobId, ct)` — signal-driven (no polling) wait that resolves on the
    Completed/Failed/Cancelled transition and immediately for an already-terminal job (race-free).
  - `IVault.MemorizeAsync(filePath, bool waitForCompletion, ct)` — when `true`, awaits terminal completion and
    returns the entry at its Memorized stage; a failed/cancelled job surfaces as an exception rather than a
    silently-incomplete entry. `false` is identical to the existing single-arg overload (zero regression).

## [0.13.19] - 2026-06-10

### Fixed
- `FluxIndex.Extensions.FileVault`: a removed entry could persist in `ListAsync(null)` indefinitely after a preceding hybrid `SearchAsync`. Root cause: `VaultEntry.Load`/`SaveMetadata` opened `meta.json` without `FileShare.Delete`, so a concurrent `ListAsync` enumeration read blocked the background remove job's `Directory.Delete` (Windows `ERROR_SHARING_VIOLATION`), leaving the entry directory on disk (and growing it unboundedly). Now opened with `FileShare.ReadWrite | FileShare.Delete`, and `VaultStorageService.DeleteEntryStorageAsync` retries the directory delete (5×, 100 ms backoff) to absorb the residual `RemoveDirectory` race and transient foreign locks. Entries stuck in `RemovalPartial` from before the fix self-heal via `RecoverPartialRemovalsAsync` on next host start.

---

## [0.13.15] - 2026-05-28

### Fixed
- `FluxIndex.Extensions.FileVault`: `VaultBackgroundService` — replaced polling `Task.Delay` loop with event-driven wake signal via `IVaultQueueService.JobEnqueued`. Job scheduling latency drops from 5–10s (idle poll interval) to < 1ms after enqueue.

### Changed
- `FluxIndex.Extensions.FileVault.Tests`: Added `[Trait("Category", "Integration")]` to `FileVaultPipelineSimulationTests` and `VaultSubfolderScenariosTests` — these were missing the trait despite living in the `Integration/` folder, causing them to run with unit tests.

---

## [0.13.14] - 2026-05-22

### Added
- `FluxIndex.Providers.OpenAI`: `WellKnownOpenAIModels` — static lookup for 30+ model embedding dimensions
- `FluxIndex.Providers.OpenAI`: `OpenAICompatibleEmbeddingService(endpoint, apiKey, model, logger)` constructor — auto-resolves dimension for well-known models
- `FluxIndex.Providers.OpenAI`: `AddOpenAICompatibleEmbedding(endpoint, apiKey, model)` DI overload — no dimension required for well-known models

### Changed
- `build-and-release.yml`: Pack step now uses `dotnet pack FluxIndex.slnx` (solution-wide) instead of per-project loop — ensures all family packages are published together at the same version
- `build-and-release.yml`: `version_check` step now uses correct `fluxindex.sdk` package ID (was `fluxindex` which doesn't exist on NuGet)

### Docs
- Added `CHANGELOG.md` (historical breaking changes from 0.2.x → 0.13.x)
- Added `docs/MIGRATION.md` (step-by-step upgrade guide for 0.2.x → 0.13.x consumers)
- Updated `docs/AI_PROVIDER_INTEGRATION.md` with `FluxIndex.Providers.OpenAI` official package usage
- Updated `docs/README.md` with MIGRATION.md quick link

---

## [0.13.12] - 2026-05-22

### Changed
- `FluxIndex.Core`: Remove `TokenMeter.Abstractions` dependency — `ITokenCounter` is now defined locally

---

## [0.13.10] - 2026-04-xx

### Fixed
- `FluxIndex.Core`: Remove unnecessary `FileFlux` dependency

### Added
- `FluxIndex.Extensions.FileVault`: `IVault.RemoveAsync(IEnumerable<string>)` batch overload

---

## [0.13.7] - 2026-03-xx

### Fixed
- `FluxIndex.Storage.SQLite`: Clean legacy-fingerprint vec0 orphans on delete and startup sweep
- `FluxIndex.Storage.SQLite`: Pass `CancellationToken` correctly to `ExecuteSqlRawAsync`

---

## [0.13.3] - 2026-03-xx

### Changed
- `FluxIndex.Core`: All `[LoggerMessage]` strings translated from Korean to English (ASCII-only)
- Added `LogLanguageConventionTests` regression test to prevent Korean log string regressions

---

## [0.13.0] - 2026-02-xx

### Added
- `ProcessingStage.Error` — new terminal error stage for vault pipeline
- `VaultStatus`: `RefinedCount`, `StaleCount`, `ErrorStageCount` counters
- `IVault.GetErrorEntriesAsync` — query entries in Error stage

---

## [0.12.0] - 2026-02-xx

### Added
- `EmbeddingIdentity` / `ModelFingerprint` for model-aware vector collection naming
- `IVectorStoreManager` interface with collection listing support
- **Require `EmbeddingFingerprint` for vec table naming** (breaking for custom `IEmbeddingService` implementations that do not return a stable model name)

---

## [0.11.0] — 2026-03-20

### Removed (BREAKING)
- `FluxIndex.SDK`: `AddOpenAIEmbedding()`, `AddAzureOpenAIEmbedding()` extension methods removed.
  These were no-ops in prior versions. Use `FluxIndex.Providers.OpenAI` package instead:

  ```csharp
  // Before (0.10.x, was already a no-op)
  services.AddOpenAIEmbedding(apiKey);

  // After (0.11.0+)
  // Install: dotnet add package FluxIndex.Providers.OpenAI
  services.AddOpenAICompatibleEmbedding(
      "https://api.openai.com/v1", apiKey, "text-embedding-3-small", dimension: 1536);
  ```

### Changed
- `FluxIndex.SDK`: Storage provider registration decoupled from SDK (was already separate but stubs removed)

---

## [0.10.1] - 2026-02-xx

### Added
- Dimension-aware vault + SQLite-vec table naming (breaking if using raw `IVectorStore` without dimension)

---

## [0.9.0] - 2026-01-xx

### Added
- `FluxIndex.Providers.OpenAI` — new package for OpenAI-compatible embedding and reranking
  - `OpenAICompatibleEmbeddingService(endpoint, apiKey, model, dimension, logger)`
  - `AddOpenAICompatibleEmbedding(endpoint, apiKey, model, dimension)` DI extension
  - `OpenAICompatibleRerankerService` + `AddOpenAICompatibleReranker(endpoint, apiKey, model)` DI extension
- `FluxIndex.Providers.LMSupply` — new package for LMSupply local embedding and reranking

---

## [0.6.0] - 2025-xx-xx

### Added
- SQLite Entity Graph Store for local GraphRAG
- Unified storage provider architecture (auto-maximize)

---

## [0.4.0] — 2025-12-15

### Removed (BREAKING)
**Package consolidation — several packages were merged or renamed.**

#### Removed packages
| Old package | Replacement |
|-------------|-------------|
| `FluxIndex.AI.OpenAI` | `FluxIndex.Providers.OpenAI` (added in 0.9.0) |
| `FluxIndex.AI.Anthropic` | Implement `IEmbeddingService` directly in your app |
| `FluxIndex.AI.Google` | Implement `IEmbeddingService` directly in your app |
| `FluxIndex.AI.Local` | Merged into `FluxIndex.SDK` |
| `FluxIndex.Extensions.FileFlux` | Merged into `FluxIndex.SDK` |
| `FluxIndex.Extensions.FluxCurator` | Merged into `FluxIndex.SDK` |
| `FluxIndex.Extensions.FluxImprover` | Merged into `FluxIndex.SDK` |
| `FluxIndex.Extensions.WebFlux` | Merged into `FluxIndex.SDK` |

#### Namespace changes (SDK extensions)
| Old namespace | New namespace |
|---------------|---------------|
| `FluxIndex.Extensions.WebFlux` | `FluxIndex.SDK.Extensions.WebFlux` |
| `FluxIndex.Extensions.FileFlux` | `FluxIndex.SDK.Extensions.FileFlux` |

#### Builder API changes
- `FluxIndexContextBuilder.UseOpenAI(apiKey, model)` — removed
- `FluxIndexContextBuilder.UseAzureOpenAI(endpoint, apiKey, model)` — removed
- `FluxIndexContextBuilder.UseLocalAI()` — still available (ONNX local model)

  Migration:
  ```csharp
  // Before (0.2.x)
  var ctx = FluxIndexContext.CreateBuilder()
      .UseLocalStorage("index.db")
      .UseOpenAI(apiKey, "text-embedding-3-small")
      .Build();

  // After (0.9.0+, using FluxIndex.Providers.OpenAI)
  var ctx = FluxIndexContext.CreateBuilder()
      .UseLocalStorage("index.db")
      .UseEmbeddingService(new OpenAICompatibleEmbeddingService(
          "https://api.openai.com/v1", apiKey, "text-embedding-3-small", 1536, logger))
      .Build();

  // Or with DI
  services.AddOpenAICompatibleEmbedding(
      "https://api.openai.com/v1", apiKey, "text-embedding-3-small", dimension: 1536);
  ```

---

## [0.3.1] - 2025-xx-xx

### Changed
- Namespace reorganization: `FluxIndex.Domain.Entities` → `FluxIndex.Core.Domain.Entities`

  **Migration:**
  ```csharp
  // Before (0.2.x)
  using FluxIndex.Domain.Entities;

  // After (0.3.x+)
  using FluxIndex.Core.Domain.Entities;
  ```

  Affected types: `DocumentChunk`, `Document`, `SearchResult` and all other domain entities.

---

## [0.2.16] - 2025-xx-xx

Last version with:
- `FluxIndex.Domain.Entities` namespace (use `FluxIndex.Core.Domain.Entities` in 0.3.x+)
- `FluxIndex.AI.OpenAI` package (use `FluxIndex.Providers.OpenAI` in 0.9.x+)
- `FluxIndex.Extensions.WebFlux` separate package (merged into `FluxIndex.SDK` in 0.4.0)
- `UseOpenAI()` / `UseAzureOpenAI()` builder methods (removed in 0.4.0)

---

## [0.2.x] - 2025

Initial public versions. Feature development.
