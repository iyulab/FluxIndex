# Quality Benchmarks

Which public benchmarks measure FluxIndex retrieval — hybrid vector + keyword search with reranking — with Korean as a
primary language. [REFERENCE.md](REFERENCE.md#performance-benchmarks) has the speed figures.

## Korean retrieval: MTEB(kor, v2), led by MIRACL-ko

[MTEB(kor, v2)](https://github.com/embeddings-benchmark/mteb) ([MMTEB paper](https://arxiv.org/abs/2502.13595)) defines a
Korean suite whose retrieval tasks are corpus + queries + relevance judgements — a hybrid retriever produces a ranked list
and is scored like any other system, not only an embedding model.

| Choice | Value |
|---|---|
| Lead dataset | [MIRACL](https://github.com/project-miracl/miracl) Korean (native Korean Wikipedia, human-judged, Apache-2.0; 213 dev queries) — run on its [hard-negatives corpus](https://huggingface.co/datasets/mteb/MIRACLRetrievalHardNegatives) (43.3k passages) rather than the full 1.49M |
| Reranker on its own | MIRACLReranking |
| Smoke test | AutoRAGRetrieval (Korean domain documents, MIT; 114 queries — too small for a headline number) |
| Metric | nDCG@10 and Recall@100, against MIRACL's published BM25 baseline |
| English counterpart | [BEIR](https://github.com/beir-cellar/beir) |

The hard-negatives corpus is pooled from BM25 and two dense models, so recall on it is capped by that pool; the full corpus
is the check when a number looks surprisingly good. End-to-end Korean RAG leaderboards that grade an LLM's answer measure a
different layer.

## Status

**Default hybrid fusion (measured 2026-10, nDCG@10, no reranker, SQLite store).** Embedding model BAAI/bge-m3 (GGUF on
llama-server for the Korean sets, ONNX for the English ones); keyword leg with the CJK bigram analyzer. «Former» is the
default through 0.102 (RRF; vector weight 0.8 for CJK or long queries, 0.6 middle, 0.3 short; weighted sum for technical terms),
«current» the relative-score-fusion default that replaced it (vector weight 0.6 CJK or long, 0.5 middle, 0.4 short).

| Set | Queries | Vector only | Keyword only | Former default | Current default |
|---|---|---|---|---|---|
| MIRACL-ko (dev, full hard-negatives corpus, 43,293 passages) | 213 | 0.7024 | 0.4079 | 0.7083 | **0.7257** |
| AutoRAG-ko (`mteb/AutoRAGRetrieval` test, 720 passages) | 114 | 0.8298 | 0.9183 | 0.8581 | **0.9164** |
| BEIR SciFact (test) | 300 | 0.6435 | 0.6629 | 0.6749 | **0.7062** |
| BEIR NFCorpus (test) | 323 | 0.3150 | 0.3055 | **0.3472** | 0.3444 |

**How many candidates each leg brings (nDCG@10, the current default fusion).** The table above was measured with 100, which is the
default of `HybridSearchOptions.CandidateCount` since 0.118. Before, a search for 10 results fused 10 candidates a leg. The
brackets are paired 95% bootstrap intervals of the difference between 100 and 10.

| Set | 10 | 20 | 50 | 100 | 100 against 10 |
|---|---|---|---|---|---|
| MIRACL-ko | 0.6777 | 0.6951 | 0.7147 | 0.7257 | +0.048 [+0.028, +0.069] |
| AutoRAG-ko | 0.9026 | 0.9028 | 0.9098 | 0.9164 | +0.014 [+0.003, +0.027] |
| BEIR SciFact | 0.6976 | 0.7004 | 0.7067 | 0.7062 | +0.009 [-0.002, +0.020] |
| BEIR NFCorpus | 0.3339 | 0.3371 | 0.3436 | 0.3444 | +0.011 [+0.004, +0.017] |

The wider legs cost time. Over the 43,293 MIRACL-ko passages the median search for ten results took 11 to 16 % longer with 100
candidates than with 10 on sqlite-vec (two runs), and 83 ms against 56 ms on PostgreSQL with an HNSW index, one search at a time
and without the embedding of the question.

**Keeping each leg's first hits (`KeepLegHitsWithin`, default 5 since 0.123).** The tables above were measured without it. A hit of rank r in
one leg stands at position 5 × r at the latest. nDCG@10 with vector weight 0.6 for Korean and the default for English; paired 95% bootstrap intervals.

| Set | 0 (off) | 5 | Difference |
|---|---|---|---|
| MIRACL-ko | 0.7257 | 0.7199 | −0.0058 [−0.0102, −0.0025] |
| AutoRAG-ko | 0.9164 | 0.9164 | 0.0000 |
| BEIR SciFact | 0.7062 | 0.7080 | +0.0018 [0.0000, +0.0045] |
| BEIR NFCorpus | 0.3444 | 0.3455 | +0.0011 [−0.0009, +0.0030] |

It is there for rows that read alike. In 2,400 made-up rows of eight tables, asked for one row by its number (120 questions), the row was among the first
5 / 10 / 20 for 51 / 87 / 100 % of the questions without it and for 100 / 100 / 100 % with it. With vector weight 0.7 it was 24 / 33 / 61 % without.
A bound of 3 or 2 costs prose more (MIRACL-ko −0.018 and −0.059).

**Next to Lucene's BM25 (MIRACL-ko, the same 43,293 passages and 213 queries).** Anserini 2.4.0, the tool of MIRACL's own BM25
baseline; brackets are 95% bootstrap intervals over the queries. [benchmarks/retrieval](../benchmarks/retrieval/README.md) has the
scripts and commands.

| Search | Tokens | nDCG@10 | Recall@100 |
|---|---|---|---|
| FluxIndex keyword, 0.120 | pairs of characters | 0.4373 [0.3857, 0.4901] | 0.8505 |
| FluxIndex keyword, 0.117 | pairs of characters | 0.4079 [0.3548, 0.4613] | 0.8175 |
| Lucene BM25, k1 1.2, b 0.75 | pairs of characters (`CJKAnalyzer`) | 0.4145 [0.3615, 0.4679] | 0.8134 |
| Lucene BM25, k1 1.2, b 0.75 | Korean morphemes (`KoreanAnalyzer`) | 0.4546 [0.4019, 0.5066] | 0.9065 |
| Lucene BM25, Anserini's k1 0.9, b 0.4 | Korean morphemes (`KoreanAnalyzer`) | 0.4799 [0.4282, 0.5308] | 0.9179 |
| FluxIndex vector (bge-m3) | | 0.7024 [0.6602, 0.7422] | 0.9619 |
| FluxIndex hybrid, vector 0.6 | | 0.7257 [0.6858, 0.7637] | 0.9746 |

The keyword search gained 0.029 [0.012, 0.047] since 0.117, from the weights a Korean question's words get since 0.119; those weights
left hybrid search where it was, so the vector and hybrid rows stand as measured with 0.117. On pairs of characters FluxIndex is ahead
of Lucene by 0.023 [0.004, 0.042]. **Lucene with its Korean morphological analyzer at Anserini's settings is still better than
FluxIndex's keyword search as shipped**, by 0.043 [0.009, 0.077]; with k1 1.2 and b 0.75, the values FluxIndex uses, its lead of 0.017
is within the noise [−0.015, 0.050]. FluxIndex takes an analyzer of your own (`ITextAnalyzer`); it ships none that knows Korean
morphemes. Figures published for the full corpus of 1.49M passages are not comparable with these: 0.419 in the MIRACL
paper, 0.453 in [Pyserini's reproductions](https://castorini.github.io/pyserini/2cr/miracl.html).

The weights were chosen on MIRACL-ko, SciFact and NFCorpus; AutoRAG-ko was measured afterwards. Fitting the weight to an index's
own labelled queries did not beat these fixed values on any set.
