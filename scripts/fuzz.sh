#!/usr/bin/env bash
# Builds, instruments and fuzzes one SharpFuzz target. Usage:
#   scripts/fuzz.sh [query-parser|segment-reader] [budget-seconds]
#
# Requires afl-fuzz (apt install afl++) and the SharpFuzz.CommandLine tool:
#   dotnet tool install --global SharpFuzz.CommandLine --version 2.3.0
#
# The findings land in artifacts/fuzz/<target>/ (crashes/, hangs/, queue/). A crash is a file,
# not a stack trace: reproduce it by running the instrumented DLL on that file, and add it to
# the corpus once fixed so the next run starts past it.
set -euo pipefail

target="${1:-query-parser}"
budget="${2:-300}"

case "$target" in
    query-parser | segment-reader) ;;
    *)
        echo "usage: $0 [query-parser|segment-reader] [budget-seconds]" >&2
        exit 2
        ;;
esac

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
project="$root/tests/LexiSharp.Fuzz"
corpus="$project/Testcases/$target"
findings="$root/artifacts/fuzz/$target"
output="$project/bin/fuzz"

command -v afl-fuzz >/dev/null \
    || { echo "afl-fuzz is required: apt install afl++" >&2; exit 1; }
command -v sharpfuzz >/dev/null \
    || { echo "install it with: dotnet tool install --global SharpFuzz.CommandLine --version 2.3.0" >&2; exit 1; }

dotnet publish "$project" -c Release -o "$output"

# Instrument the library, not the harness. SharpFuzz rewrites IL so a branch calls into the
# coverage map; the map has to follow the code under test. Instrumenting only LexiSharp.Fuzz.dll
# tells afl-fuzz where the harness went, which is every input and no finding.
# Exclusions mirror SharpFuzz's own fuzz.ps1: the fuzzer runtime, the harness and the BCL.
for assembly in "$output"/*.dll; do
    case "$(basename "$assembly")" in
        LexiSharp.Fuzz.dll | SharpFuzz*.dll | dnlib.dll | System.*.dll) continue ;;
    esac
    sharpfuzz "$assembly"
done

mkdir -p "$findings"

export AFL_SKIP_BIN_CHECK=1
export AFL_SKIP_CPUFREQ=1
export AFL_I_DONT_CARE_ABOUT_MISSING_CRASHES=1

set +e
# -t 10s because .NET startup dwarfs a native target's; -m none because the CLR reserves far more
# address space than AFL's default limit allows.
timeout "$budget" afl-fuzz -i "$corpus" -o "$findings" -t 10000 -m none -- dotnet "$output/LexiSharp.Fuzz.dll" "$target"
status=$?
set -e

# 124 is the timeout ending the run, which is how a time-boxed fuzz session normally ends.
if [[ "$status" -ne 0 && "$status" -ne 124 ]]; then
    exit "$status"
fi

echo "findings: $findings"
