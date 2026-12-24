"""Fetch a public retrieval test and score TREC run files on it.

    pip install pyarrow numpy
    python retrieval_eval.py fetch --set miracl-ko --data data/miracl-ko
    python retrieval_eval.py score --data data/miracl-ko runs/*.trec

`fetch` downloads a fixed revision and writes corpus.jsonl and queries.jsonl ({"id", "text"}), corpus-lucene/docs.jsonl and
topics.tsv for Anserini, and qrels.txt. `score` prints nDCG@10 (gain = the judged grade) and Recall@100 with 95% bootstrap
intervals over the queries, and with --against RUN the paired difference to that run.
"""
import argparse
import glob
import json
import math
import pathlib
import urllib.request

import numpy as np

# Korean dev split, 43,293 passages pooled as hard negatives. Apache-2.0; the passages are Korean Wikipedia (CC BY-SA).
SETS = {"miracl-ko": "https://huggingface.co/datasets/mteb/MIRACLRetrievalHardNegatives/resolve/"
                     "d7d94fa4b946cec4a27c84653aa0cf6b33f74a3c/ko-{}/dev-00000-of-00001.parquet"}


def fetch(a):
    import pyarrow.parquet as pq
    data = pathlib.Path(a.data)
    (data / "corpus-lucene").mkdir(parents=True, exist_ok=True)
    def rows(part):
        path = pathlib.Path(a.source, f"ko-{part}", "dev-00000-of-00001.parquet") if a.source else data / f"{part}.parquet"
        if not path.exists():
            urllib.request.urlretrieve(SETS[a.set].format(part), path)
        return pq.read_table(path).to_pylist()
    def lines(name, items):
        with open(data / name, "w", encoding="utf-8", newline="\n") as f:
            f.writelines(i + "\n" for i in items)
    corpus = [(r["id"], f"{r['title']}\n{r['text']}") for r in rows("corpus")]
    judged = [(r["query-id"], r["corpus-id"], int(r["score"])) for r in rows("qrels")]
    answered = {q for q, _, s in judged if s > 0}
    queries = [(r["id"], " ".join(r["text"].split())) for r in rows("queries") if r["id"] in answered]
    dump = lambda **k: json.dumps(k, ensure_ascii=False)
    lines("corpus.jsonl", (dump(id=i, text=t) for i, t in corpus))
    lines("corpus-lucene/docs.jsonl", (dump(id=i, contents=t) for i, t in corpus))
    lines("queries.jsonl", (dump(id=i, text=t) for i, t in queries))
    lines("topics.tsv", (f"{i}\t{t}" for i, t in queries))
    lines("qrels.txt", (f"{q} 0 {d} {s}" for q, d, s in judged))
    print(f"{a.set}: {len(corpus)} passages, {len(queries)} queries, {len(judged)} judgements")


def score(a):
    judged = {}
    for line in open(pathlib.Path(a.data, "qrels.txt"), encoding="utf-8"):
        q, _, d, s = line.split()
        judged.setdefault(q, {})[d] = int(s)
    names = [json.loads(l)["id"] for l in open(pathlib.Path(a.data, "queries.jsonl"), encoding="utf-8")]
    def measure(path):
        found = {}
        for line in open(path, encoding="utf-8"):
            q, _, d, rank, *_ = line.split()
            found.setdefault(q, []).append((int(rank), d))
        out = []
        for q in names:
            top = [d for _, d in sorted(found.get(q, []))]
            rel = judged[q]
            ideal = sum(s / math.log2(r + 2) for r, s in enumerate(sorted(rel.values(), reverse=True)[:10]))
            dcg = sum(rel.get(d, 0) / math.log2(r + 2) for r, d in enumerate(top[:10]))
            positives = {d for d, s in rel.items() if s > 0}
            out.append((dcg / ideal, len(positives & set(top[:100])) / len(positives)))
        return np.array(out)
    pick = np.random.default_rng(20261224).integers(0, len(names), (10000, len(names)))
    interval = lambda v, sign="": f"[{{:{sign}.4f}}, {{:{sign}.4f}}]".format(*np.percentile(v[pick].mean(axis=1), [2.5, 97.5]))
    base = measure(a.against) if a.against else None
    print("| Run | nDCG@10 | Recall@100 |" + (" nDCG@10 difference |" if a.against else "") + "\n|---|---|---|" + ("---|" if a.against else ""))
    # A shell on Windows hands the pattern over as it is written.
    for path in (p for r in a.runs for p in (sorted(glob.glob(r)) or [r])):
        v = measure(path)
        row = f"| {pathlib.Path(path).stem} | {v[:, 0].mean():.4f} {interval(v[:, 0])} | {v[:, 1].mean():.4f} {interval(v[:, 1])} |"
        if a.against:
            row += f" {(v - base)[:, 0].mean():+.4f} {interval((v - base)[:, 0], '+')} |"
        print(row)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = parser.add_subparsers(required=True)
    p = sub.add_parser("fetch")
    p.set_defaults(run=fetch)
    p.add_argument("--set", choices=SETS, default="miracl-ko")
    p.add_argument("--data", required=True)
    p.add_argument("--source", help="a local copy of the data set at that revision, instead of downloading")
    p = sub.add_parser("score")
    p.set_defaults(run=score)
    p.add_argument("--data", required=True)
    p.add_argument("--against")
    p.add_argument("runs", nargs="+")
    args = parser.parse_args()
    args.run(args)
