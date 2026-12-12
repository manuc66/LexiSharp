#!/usr/bin/env bash
# Builds, instruments and fuzzes one SharpFuzz target. Usage:
#   scripts/fuzz.sh [query-parser|segment-reader|messagepack] [budget-seconds]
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
    query-parser | segment-reader | messagepack) ;;
    *)
        echo "usage: $0 [query-parser|segment-reader|messagepack] [budget-seconds]" >&2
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

# Instrument the code under test, and only the assembly that survives it. SharpFuzz rewrites IL
# so a branch calls into the coverage map, and the map has to follow the library.
#
# LexiSharp.MessagePack.dll is deliberately absent. Instrumenting it aborts the harness at startup
# (a fork server that dies with signal 6 before the first input), which is why the messagepack
# target sees coverage from LexiSharp's index code only. It still detects a crash in the loader -
# any exception the loader does not document escapes and the process dies - but its branches are
# not coverage-guided. Splitting the harness per dependency set is the way to fix that, not
# instrumenting a third-party stack that ships ready-to-run.
for assembly in "$output/LexiSharp.dll"; do
    [ -f "$assembly" ] || continue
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
