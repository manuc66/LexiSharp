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

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"

# One harness per dependency set. The parser and segment reader live in one console app; the
# MessagePack loader has its own, because it is the only target that references MessagePack and
# SharpFuzz rewrites the assemblies it is pointed at.
case "$target" in
    query-parser | segment-reader)
        project="$root/tests/LexiSharp.Fuzz"
        entry="LexiSharp.Fuzz.dll"
        assemblies=("LexiSharp.dll")
        ;;
    messagepack)
        project="$root/tests/LexiSharp.MessagePack.Fuzz"
        entry="LexiSharp.MessagePack.Fuzz.dll"
        # LexiSharp.MessagePack.dll is deliberately absent. Instrumenting it aborts the process
        # before the first input even when it is alone in the harness (a fork server crash with
        # signal 6, measured), so the loader's own branches are not coverage-guided. The target
        # still detects a crash in the loader - an undocumented exception escapes and the process
        # dies - and the guidance comes from LexiSharp's index code, which a valid payload runs.
        assemblies=("LexiSharp.dll")
        ;;
    *)
        echo "usage: $0 [query-parser|segment-reader|messagepack] [budget-seconds]" >&2
        exit 2
        ;;
esac

corpus="$project/Testcases/$target"
output="$project/bin/fuzz"
findings="$root/artifacts/fuzz/$target"

command -v afl-fuzz >/dev/null \
    || { echo "afl-fuzz is required: apt install afl++" >&2; exit 1; }
command -v sharpfuzz >/dev/null \
    || { echo "install it with: dotnet tool install --global SharpFuzz.CommandLine --version 2.3.0" >&2; exit 1; }

dotnet publish "$project" -c Release -o "$output"

# Instrument the code under test, and only the assemblies that survive it. SharpFuzz rewrites IL so
# a branch calls into the coverage map, and the map has to follow the library. Third-party
# assemblies are never instrumented: they ship ready-to-run, and rewriting their IL leaves an image
# the host refuses to start.
for name in "${assemblies[@]}"; do
    assembly="$output/$name"
    [ -f "$assembly" ] || { echo "missing $assembly after publish" >&2; exit 1; }
    sharpfuzz "$assembly"
done

mkdir -p "$findings"

export AFL_SKIP_BIN_CHECK=1
export AFL_SKIP_CPUFREQ=1
export AFL_I_DONT_CARE_ABOUT_MISSING_CRASHES=1

set +e
# -t 10s because .NET startup dwarfs a native target's; -m none because the CLR reserves far more
# address space than AFL's default limit allows.
timeout "$budget" afl-fuzz -i "$corpus" -o "$findings" -t 10000 -m none -- dotnet "$output/$entry" "$target"
status=$?
set -e

# 124 is the timeout ending the run, which is how a time-boxed fuzz session normally ends.
if [[ "$status" -ne 0 && "$status" -ne 124 ]]; then
    exit "$status"
fi

echo "findings: $findings"
