#!/usr/bin/env python3
"""Read a CIFF export with the external pisa-engine/BMP bindings and score it.

This is the interoperability check for LexiSharp's sparse-bmp CIFF writer: it converts the
exported CIFF with `bmp.ciff2bmp`, loads the resulting index through `bmp.Searcher`, runs the
judged BEIR test queries and reports nDCG@10 and latency. Install `bmp` (the PyPI wheel of
pisa-engine/BMP) in the same virtualenv used by encode_splade.py; see sparse/README.md.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import math
import os
import statistics
import sys
import time
from pathlib import Path

from bmp import Searcher, ciff2bmp


def digest(text: str) -> str:
    return hashlib.sha256(text.encode("utf-8")).hexdigest()


def read_query_vectors(path: Path) -> dict[str, dict[str, float]]:
    vectors: dict[str, dict[str, float]] = {}

    for line in path.open(encoding="utf-8"):
        fields = line.rstrip("\n").split("\t")
        if not fields or len(fields) < 2:
            continue

        terms: dict[str, float] = {}
        for item in fields[1:]:
            if not item:
                continue
            token, value = item.rsplit(":", 1)
            terms[token] = float(value)
        vectors[fields[0]] = terms

    return vectors


def read_qrels(path: Path) -> dict[str, dict[str, float]]:
    qrels: dict[str, dict[str, float]] = {}

    with path.open(encoding="utf-8") as handle:
        for line_number, line in enumerate(handle):
            if line_number == 0 and line.lower().startswith("query"):
                continue
            parts = line.rstrip("\n").split("\t")
            if len(parts) < 3:
                continue
            query_id, document_id, relevance = parts[0], parts[1], float(parts[2])
            if relevance <= 0:
                continue
            by_document = qrels.setdefault(query_id, {})
            by_document[document_id] = max(by_document.get(document_id, 0.0), relevance)

    return qrels


def ndcg_at_10(retrieved: list[str], graded: dict[str, float], k: int = 10) -> float:
    dcg = 0.0
    for rank, document_id in enumerate(retrieved[:k]):
        relevance = graded.get(document_id, 0.0)
        if relevance > 0:
            dcg += (2.0**relevance - 1.0) / math.log2(rank + 2.0)

    ideal = sorted(graded.values(), reverse=True)[:k]
    idcg = sum((2.0**relevance - 1.0) / math.log2(rank + 2.0) for rank, relevance in enumerate(ideal))
    return dcg / idcg if idcg > 0 else 0.0


def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(description="Score a CIFF file through pisa-engine/BMP's Python bindings")
    parser.add_argument("--ciff", required=True, type=Path)
    parser.add_argument("--vectors", required=True, type=Path, help="sparse-vectors directory")
    parser.add_argument("--data", required=True, type=Path, help="BEIR data directory")
    parser.add_argument("--corpus", required=True)
    parser.add_argument("--sizes", default="8,32,128")
    parser.add_argument("--limit", type=int, default=10)
    parser.add_argument("--compress-range", action="store_true")
    parser.add_argument("--work-dir", default="/tmp/opencode/bmp-eval", type=Path)
    args = parser.parse_args(argv)

    query_vectors = read_query_vectors(args.vectors / f"{args.corpus}.queries.tsv")
    qrels = read_qrels(args.data / args.corpus / "qrels" / "test.tsv")
    queries = []

    for line in (args.data / args.corpus / "queries.jsonl").open(encoding="utf-8"):
        record = json.loads(line)
        query_id = record["_id"]
        text = record.get("text") or ""
        vector = query_vectors.get(digest(text))
        if query_id in qrels and vector:
            queries.append((query_id, vector))

    if not queries:
        print("No judged query had an encoded sparse vector.", file=sys.stderr)
        return 1

    args.work_dir.mkdir(parents=True, exist_ok=True)

    for block_size in [int(value) for value in args.sizes.split(",") if value.strip()]:
        output = args.work_dir / f"{args.corpus}-b{block_size}.bmp"
        started = time.perf_counter()
        ciff2bmp(ciff_file=str(args.ciff), output=str(output), bsize=block_size, compress_range=args.compress_range)
        conversion = time.perf_counter() - started

        started = time.perf_counter()
        searcher = Searcher(str(output))
        load = time.perf_counter() - started

        for query_id, vector in queries[:10]:
            searcher.search(vector, args.limit, 1.0, 1.0)

        latencies = []
        ndcgs = []
        counts = []

        for query_id, vector in queries:
            started = time.perf_counter()
            documents, _scores = searcher.search(vector, args.limit, 1.0, 1.0)
            latencies.append((time.perf_counter() - started) * 1000.0)
            ndcgs.append(ndcg_at_10(documents, qrels[query_id]))
            counts.append(len(documents))

        latencies.sort()
        p50 = latencies[len(latencies) // 2]
        p90 = latencies[min(len(latencies) - 1, math.ceil(len(latencies) * 0.9) - 1)]
        print(
            f"b={block_size:3d} compress_range={args.compress_range!s:5} "
            f"ciff2bmp={conversion:.2f}s load={load:.2f}s size={os.path.getsize(output) / 1e6:.1f}MB "
            f"nDCG@10={sum(ndcgs) / len(ndcgs):.4f} p50={p50:.3f}ms p90={p90:.3f}ms "
            f"total={sum(latencies):.1f}ms mean_docs={statistics.mean(counts):.1f}"
        )

    return 0


if __name__ == "__main__":
    raise SystemExit(main(sys.argv[1:]))
