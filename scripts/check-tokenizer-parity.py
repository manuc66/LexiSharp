#!/usr/bin/env python3
"""Differential fuzz of LexiSharp.StaticEmbeddingTokenizer against Hugging Face tokenizers.

Run from the repository root with the `tokenizers` Python package and `dotnet` available:

    python3 scripts/check-tokenizer-parity.py path/to/tokenizer.json [more...]

Each argument is a Model2Vec checkpoint's tokenizer.json (or another Hugging Face tokenizer JSON).
The script builds a small throwaway .NET probe over LexiSharp.StaticEmbeddings in a temporary
directory, feeds curated multilingual clusters plus seeded random Unicode strings through both
tokenizers, and exits non-zero on the first divergence. No model weights or network access are
needed; the tokenizer files are supplied by the caller.
"""

from __future__ import annotations

import json
import os
import random
import subprocess
import sys
import tempfile
from pathlib import Path

from tokenizers import Tokenizer

ROOT = Path(__file__).resolve().parents[1]
PROJECT = ROOT / "src" / "LexiSharp.StaticEmbeddings" / "LexiSharp.StaticEmbeddings.csproj"

PROBE_CS = r"""
using System.Text.Json;
using LexiSharp.StaticEmbeddings;

if (args.Length < 1)
    return 1;

var tokenizer = StaticEmbeddingTokenizer.FromJson(File.ReadAllText(args[0]));
Console.WriteLine($"MEDIAN {tokenizer.MedianTokenLength} UNK {tokenizer.UnknownId} VOCAB {tokenizer.VocabularySize}");
string? line;

while ((line = Console.ReadLine()) is not null)
{
    string[] request = JsonSerializer.Deserialize<string[]>(line)!;
    int? maxLength = request.Length > 1 && request[1].Length > 0 ? int.Parse(request[1]) : null;
    Console.WriteLine(JsonSerializer.Serialize(tokenizer.Tokenize(request[0], maxLength)));
}

return 0;
"""

CURATED = [
    "",
    " ",
    "Hello, world!",
    "Les élèves ont étudié l’histoire de la Révolution française.",
    "Größere Äpfel schmecken süßer als kleinere, sagt Jürgen.",
    "Москва — столица России, крупнейший город Европы.",
    "Η Αθήνα είναι η πρωτεύουσα της Ελλάδας.",
    "İstanbul’da çay içip simit yedik.",
    "Hà Nội là thủ đô của Việt Nam.",
    "مرحبا بالعالم، كيف حالك اليوم؟",
    "שלום עולם, מה שלומך?",
    "こんにちは世界。今日はとても良い天気です。",
    "一个测试文本，包含中文和标点。",
    "한국어 문장도 토큰화합니다.",
    "नमस्ते दुनिया, यह एक परीक्षण है।",
    "①②③ ﬁle ㍿ café naïve",
    "🚀 emoji 👨‍👩‍👧‍👦 🇫🇷",
    "a\u00a0b\u200bc\u3000d",
    "e\u0301 A\u030a \u0130 \u03a3 \u03a3",
    "hello [PAD] world[UNK]test",
    "a\u061db a\u0890b a\u0891b a\u0892b a\u08e2b",
    "a\u07fdb a\u07fca",
    "a\U000a7b3ab a\uE000b",
    "a" * 101,
    "é" * 105,
    "👋" * 101,
]

SPECIALS = [
    "\u200d",
    "\ufe0f",
    "\u0301",
    "\u0308",
    "\u094d",
    "\u09cd",
    " ",
    "\t",
    "\n",
    "-",
    "'",
    "[PAD]",
    "[UNK]",
    "▁",
]

CODE_POINTS = list(range(0x20, 0x7F)) + [
    0x00, 0x09, 0x0A, 0x0D, 0x1C, 0x85, 0xA0, 0x1680, 0x2000, 0x200B, 0x200C, 0x200D,
    0x2028, 0x2029, 0x202F, 0x205F, 0x3000, 0xFEFF, 0xAD, 0xFFFD, 0x300, 0x301, 0x308,
    0x30A, 0x327, 0x345, 0x3B1, 0x3A3, 0x391, 0x3C2, 0x3C3, 0xDF, 0x1E9E, 0x130, 0x131,
    0x133, 0x1C5, 0x1F0, 0x587, 0xFB01, 0xFB02, 0x2460, 0x337F, 0x212B, 0x1E9B, 0xE33,
    0xF73, 0xF77, 0x1100, 0x1161, 0x11A8, 0xAC00, 0xD7A3, 0x3042, 0x30A2, 0x4E00,
    0x9FFF, 0x3400, 0x20000, 0xF900, 0x2F800, 0x600, 0x61C, 0x627, 0x64B, 0x5D0, 0x5B0,
    0x905, 0x93C, 0x94D, 0x9CD, 0xD4D, 0xE01, 0xE31, 0x1F600, 0x1F1EB, 0x1F1F7,
    0x1F44B, 0x1F3FD, 0x20E3, 0xFE0F, 0x2764, 0x1D400, 0x1D7D8, 0x2603, 0x61D, 0x890,
    0x891, 0x8E2, 0x7FD, 0x10D20D, 0x10A7B3,
]


def build_probe(directory: Path) -> Path:
    (directory / "Probe.csproj").write_text(
        f"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="{PROJECT}" />
  </ItemGroup>
</Project>
""",
        encoding="utf-8",
    )
    (directory / "Program.cs").write_text(PROBE_CS, encoding="utf-8")

    environment = dict(os.environ)
    environment.setdefault("MSBuildEnableWorkloadResolver", "false")
    result = subprocess.run(
        ["dotnet", "build", "-c", "Release", "--nologo", "-v", "quiet"],
        cwd=directory,
        env=environment,
        capture_output=True,
        text=True,
        check=False,
    )

    if result.returncode != 0:
        raise RuntimeError(f"probe build failed:\n{result.stdout}\n{result.stderr}")

    return directory / "bin" / "Release" / "net10.0" / "Probe.dll"


def texts_for_fuzz(seed: int, random_count: int) -> list[str]:
    rng = random.Random(seed)
    texts = list(CURATED)
    all_points = [
        cp for cp in range(0x110000) if not 0xD800 <= cp <= 0xDFFF
    ]

    for _ in range(random_count):
        parts = []
        for _ in range(rng.randint(1, 12)):
            roll = rng.random()
            if roll < 0.35:
                parts.append(chr(rng.choice(CODE_POINTS)))
            elif roll < 0.55:
                parts.append(rng.choice(SPECIALS))
            else:
                parts.append(chr(rng.choice(all_points)))
        texts.append("".join(parts))

    for _ in range(max(1, random_count // 4)):
        texts.append("".join(chr(rng.choice(CODE_POINTS)) for _ in range(rng.randint(20, 120))))

    return texts


def unknown_id(data: dict) -> int:
    model = data["model"]
    if isinstance(model["vocab"], list):
        return int(model["unk_id"])
    return int(model["vocab"][model["unk_token"]])


def main(argv: list[str]) -> int:
    if not argv:
        print(__doc__.strip(), file=sys.stderr)
        return 2

    seed = 20261223
    random_count = 500
    paths: list[str] = []
    index = 0
    while index < len(argv):
        argument = argv[index]
        if argument == "--seed" and index + 1 < len(argv):
            seed = int(argv[index + 1])
            index += 2
        elif argument == "--samples" and index + 1 < len(argv):
            random_count = int(argv[index + 1])
            index += 2
        else:
            paths.append(argument)
            index += 1

    if not paths:
        print("No tokenizer.json path supplied.", file=sys.stderr)
        return 2

    texts = texts_for_fuzz(seed, random_count)
    failures = 0

    with tempfile.TemporaryDirectory(prefix="lexisharp-tokenizer-fuzz-") as temporary:
        probe = build_probe(Path(temporary))

        for path in paths:
            data = json.loads(Path(path).read_text(encoding="utf-8"))
            unk = unknown_id(data)
            tokenizer = Tokenizer.from_file(path)

            process = subprocess.Popen(
                ["dotnet", str(probe), path],
                stdin=subprocess.PIPE,
                stdout=subprocess.PIPE,
                text=True,
                encoding="utf-8",
            )
            header = process.stdout.readline().strip().split()
            median = int(header[1])
            mismatches = 0

            for i, text in enumerate(texts):
                max_length = None if i % 5 else (i % 13) + 1
                send = json.dumps([text, "" if max_length is None else str(max_length)])
                assert process.stdin is not None and process.stdout is not None
                process.stdin.write(send + "\n")
                process.stdin.flush()
                actual = json.loads(process.stdout.readline())

                if max_length is None:
                    expected = tokenizer.encode(text, add_special_tokens=False).ids
                    expected = [token for token in expected if token != unk]
                else:
                    truncated = text[: max_length * median]
                    expected = tokenizer.encode(truncated, add_special_tokens=False).ids[:max_length]
                    expected = [token for token in expected if token != unk]

                if actual != expected:
                    mismatches += 1
                    if mismatches <= 5:
                        print(f"MISMATCH {path} {text!r} max={max_length}: expected {expected}, got {actual}")

            process.stdin.close()
            process.wait()

            if mismatches:
                print(f"{Path(path).name}: {mismatches}/{len(texts)} mismatches")
                failures += mismatches
            else:
                print(f"{Path(path).name}: {len(texts)} texts, 0 mismatches")

    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
