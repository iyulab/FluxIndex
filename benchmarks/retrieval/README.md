# Retrieval benchmark

Measures the search of the published FluxIndex packages on a public test, next to a public BM25 implementation, so the figures in
[docs/QUALITY-BENCHMARKS.md](../../docs/QUALITY-BENCHMARKS.md) can be produced again. Needs the .NET 10 SDK or later and Python 3.10
with `pyarrow` and `numpy`; the Lucene runs need Docker or Java 21.

Run everything from this folder.

## 1. The test

```bash
python retrieval_eval.py fetch --data data/miracl-ko
```

[MIRACL](https://github.com/project-miracl/miracl) Korean, dev split, on its
[hard-negatives corpus](https://huggingface.co/datasets/mteb/MIRACLRetrievalHardNegatives) at a fixed revision: 43,293 passages, 213
queries. A passage is indexed as its title, a line break and its text.

## 2. FluxIndex

```bash
dotnet run RetrievalRuns.cs -- --data data/miracl-ko --out runs                                       # keyword search
dotnet run RetrievalRuns.cs -- --data data/miracl-ko --out runs --model gguf:gpustack/bge-m3-GGUF     # vector and hybrid too
```

The package versions stand at the top of `RetrievalRuns.cs`. The second line embeds every passage: about 20 minutes on a laptop GPU
with 8 GB, many hours on a CPU. SQLite without the sqlite-vec extension compares a query with every vector, so vector and hybrid
queries take seconds each here; that is the store, not the ranking.

## 3. Lucene

[Anserini](https://github.com/castorini/anserini) is the tool MIRACL's own BM25 baseline was made with.

```bash
curl -LO --output-dir data https://repo1.maven.org/maven2/io/anserini/anserini/2.4.0/anserini-2.4.0-fatjar.jar
docker run --rm -v "$PWD/data:/data" -v "$PWD/runs:/runs" eclipse-temurin:21-jdk bash -c '
  A="java -cp /data/anserini-2.4.0-fatjar.jar"
  for l in zh ko; do
    $A io.anserini.index.IndexCollection -collection JsonCollection -generator DefaultLuceneDocumentGenerator \
        -input /data/miracl-ko/corpus-lucene -index /tmp/$l -threads 4 -language $l
    $A io.anserini.search.SearchCollection -index /tmp/$l -topics /data/miracl-ko/topics.tsv -topicReader TsvString \
        -output /runs/lucene-$l.trec -bm25 -bm25.k1 1.2 -bm25.b 0.75 -hits 100 -language $l
  done
  $A io.anserini.search.SearchCollection -index /tmp/ko -topics /data/miracl-ko/topics.tsv -topicReader TsvString \
      -output /runs/lucene-ko-default.trec -bm25 -hits 100 -language ko'
```

`-language zh` is Lucene's `CJKAnalyzer`: pairs of characters, for Hangul as well, like FluxIndex's `CjkBigramTextAnalyzer`.
`-language ko` is its morphological `KoreanAnalyzer` (Nori). Without `-bm25.k1` and `-bm25.b` Anserini uses 0.9 and 0.4.

## 4. The score

```bash
python retrieval_eval.py score --data data/miracl-ko --against runs/miracl-ko.keyword.trec runs/*.trec
```

nDCG@10 uses the judged grade as the gain, Recall@100 counts the passages judged relevant; the intervals are 95% bootstrap over the
queries.
