#!/usr/bin/env python3
"""Generate the rank-fusion differential fixture from ranx.

Run from the repository root with ranx installed:
    python3 scripts/generate-fusion-fixture.py
"""

from __future__ import annotations

import importlib.metadata
import json
import random
from pathlib import Path

from ranx import Run, fuse

OUTPUT = Path("tests/LexiSharp.Tests/TestData/fusion-ranx.json")
SEED = 20261226


def engine(*pairs: tuple[str, float]) -> list[dict[str, object]]:
    return [{"id": doc_id, "score": score} for doc_id, score in pairs]


def build_run(items: list[dict[str, object]]) -> Run:
    return Run({"q": {str(item["id"]): float(item["score"]) for item in items}})


def expected(result: Run) -> list[dict[str, object]]:
    merged = result.to_dict()["q"]

    # Descending score, document id ascending on a tie: one deterministic serialization. The
    # C# test compares score maps and monotonicity rather than this tie order, because neither
    # implementation promises an order between equal fused scores.
    return [
        {"id": doc_id, "score": float(score)}
        for doc_id, score in sorted(merged.items(), key=lambda pair: (-pair[1], pair[0]))
    ]


def case(name: str, engines: list[list[dict[str, object]]], weights: list[float]) -> dict[str, object]:
    runs = [build_run(items) for items in engines]

    return {
        "name": name,
        "engines": engines,
        "weights": weights,
        "expected": {
            # RRF uses rank only: norm=None states that the score normalization is irrelevant.
            "rrf": expected(fuse(runs, norm=None, method="rrf")),
            "rrfK10": expected(fuse(runs, norm=None, method="rrf", params={"k": 10})),
            # LexiSharp's default CombSum/CombMNZ/weighted normalizer divides by the maximum, which
            # is ranx's "max" normalization. ranx's own default (min-max) maps the bottom document
            # of each list to 0 and keeps it; LexiSharp drops non-positive contributions on purpose,
            # so the shared convention is max and that documented difference stays out of the fixture.
            "combSum": expected(fuse(runs, norm="max", method="sum")),
            "combMnz": expected(fuse(runs, norm="max", method="mnz")),
            "weightedSum": expected(
                fuse(runs, norm="max", method="wsum", params={"weights": weights})
            ),
        },
    }


def main() -> int:
    weights_by_engine_count = {
        2: [1.0, 2.0],
        3: [0.5, 1.0, 2.0],
    }

    cases: list[dict[str, object]] = [
        case(
            "overlap",
            [
                engine(("a", 1.0), ("b", 0.8), ("c", 0.5)),
                engine(("b", 2.0), ("c", 1.0), ("d", 0.5)),
            ],
            weights_by_engine_count[2],
        ),
        case(
            "disjoint",
            [
                engine(("a", 0.9), ("b", 0.4)),
                engine(("c", 0.7), ("d", 0.2)),
            ],
            weights_by_engine_count[2],
        ),
        case(
            "different-lengths",
            [
                engine(("a", 0.9), ("b", 0.7), ("c", 0.5), ("d", 0.3), ("e", 0.1)),
                engine(("f", 0.8), ("b", 0.6)),
            ],
            weights_by_engine_count[2],
        ),
        case(
            "three-engines",
            [
                engine(("a", 1.0), ("b", 0.5)),
                engine(("b", 1.0), ("c", 0.5)),
                engine(("c", 1.0), ("a", 0.5), ("d", 0.2)),
            ],
            weights_by_engine_count[3],
        ),
        case(
            "identical-lists",
            [
                engine(("a", 1.0), ("b", 0.5), ("c", 0.25)),
                engine(("a", 1.0), ("b", 0.5), ("c", 0.25)),
            ],
            weights_by_engine_count[2],
        ),
        case(
            "single-document-lists",
            [
                engine(("a", 0.5)),
                engine(("b", 0.9)),
                engine(("a", 0.1)),
            ],
            weights_by_engine_count[3],
        ),
    ]

    # The fixture generator draws from random.Random with a fixed seed: the point is a
    # reproducible fixture, not unpredictability, so S2245 does not apply. Each use is marked
    # below rather than the rule being switched off for the project.
    random_source = random.Random(SEED)
    score_pool = [round(0.05 + 0.01 * index, 3) for index in range(500)]
    documents = [f"d{index:02d}" for index in range(12)]

    for case_index in range(25):
        engine_count = random_source.choice([2, 3])
        engines = []

        for _ in range(engine_count):
            length = random_source.randint(1, 7)
            chosen_docs = random_source.sample(documents, length)
            chosen_scores = sorted(random_source.sample(score_pool, length), reverse=True)
            engines.append(
                [
                    {"id": doc_id, "score": score}
                    for doc_id, score in zip(chosen_docs, chosen_scores, strict=True)
                ]
            )

        cases.append(
            case(
                f"random-{case_index:03d}",
                engines,
                weights_by_engine_count[engine_count],
            )
        )

    OUTPUT.parent.mkdir(parents=True, exist_ok=True)
    OUTPUT.write_text(
        json.dumps(
            {
                "source": "ranx",
                "version": importlib.metadata.version("ranx"),
                "seed": SEED,
                "cases": cases,
            },
            indent=2,
        )
        + "\n",
        encoding="utf-8",
    )
    print(f"wrote {len(cases)} cases to {OUTPUT}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
