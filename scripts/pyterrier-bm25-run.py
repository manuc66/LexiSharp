#!/usr/bin/env python3
"""Produce a BM25 TREC run for a local BEIR-format corpus with PyTerrier/Terrier.

This is an experiment driver, not a test dependency: install PyTerrier with Java support
(``pip install 'pyterrier[java]'``), then run from the repository root, for example:

    python3 scripts/pyterrier-bm25-run.py --dataset nfcorpus --k1 0.9 --b 0.4 \
        --out /tmp/nfcorpus-pyterrier.trec --index-dir /tmp/pt-index-nfcorpus

The run is then scored by the library's own metric stack:

    dotnet run --project bench/LexiSharp.Eval -c Release -- --dataset nfcorpus \
        --score-run /tmp/nfcorpus-pyterrier.trec --ndcg-gain linear

The flat index holds ``text`` only, with Terrier's default English analysis (English tokeniser,
Terrier stopwords, Porter stemmer). Queries are pre-tokenised by PyTerrier's tokeniser before
retrieval so that TerrierQL does not read a colon in a medical query (``Infectobesity: ...``)
as a field selector; the term pipeline still applies stopwords and stemming.
"""

from __future__ import annotations

import argparse
import json
import shutil
from pathlib import Path


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--data-dir", default="bench/LexiSharp.Eval/data")
    parser.add_argument("--dataset", required=True)
    parser.add_argument("--out", required=True, help="TREC run file to write")
    parser.add_argument("--index-dir", help="Terrier index directory (built if missing)")
    parser.add_argument("--k1", type=float, default=1.2)
    parser.add_argument("--b", type=float, default=0.75)
    parser.add_argument("--num-results", type=int, default=1000)
    args = parser.parse_args()

    import pandas as pd
    import pyterrier as pt

    pt.java.init()

    data = Path(args.data_dir) / args.dataset
    if not (data / "corpus.jsonl").is_file():
        raise SystemExit(f"missing BEIR corpus under {data}")
    index_dir = Path(args.index_dir or f"/tmp/pt-index-{args.dataset}")

    def documents():
        with open(data / "corpus.jsonl", encoding="utf-8") as source:
            for line in source:
                document = json.loads(line)
                yield {"docno": document["_id"], "text": document.get("text") or ""}

    if not index_dir.exists():
        indexer = pt.IterDictIndexer(
            str(index_dir), meta={"docno": 100}, text_attrs=["text"], overwrite=True
        )
        indexer.index(documents())

    judged = set()
    with open(data / "qrels" / "test.tsv", encoding="utf-8") as source:
        next(source)
        for line in source:
            judged.add(line.split("\t")[0])

    queries = []
    with open(data / "queries.jsonl", encoding="utf-8") as source:
        for line in source:
            query = json.loads(line)
            if query["_id"] in judged:
                queries.append({"qid": query["_id"], "query": query.get("text") or ""})

    topics = pd.DataFrame(queries)
    retriever = pt.terrier.Retriever(
        str(index_dir),
        wmodel="BM25",
        controls={"bm25.k1": str(args.k1), "bm25.b": str(args.b)},
        num_results=args.num_results,
    )
    pipeline = pt.rewrite.tokenise(pt.TerrierTokeniser.english, matchop=True) >> retriever
    results = pipeline(topics)

    tag = f"PyTerrier-Terrier5.11-BM25-k1{args.k1}-b{args.b}"
    output = Path(args.out)
    output.parent.mkdir(parents=True, exist_ok=True)
    with open(output, "w", encoding="utf-8") as sink:
        for qid, group in results.groupby("qid", sort=False):
            group = group.sort_values(["score", "docno"], ascending=[False, False])
            for rank, row in enumerate(group.itertuples(index=False), start=1):
                sink.write(f"{row.qid} Q0 {row.docno} {rank} {float(row.score)!r} {tag}\n")

    print(f"wrote {output}: {len(results)} lines, {results['qid'].nunique()} queries")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
