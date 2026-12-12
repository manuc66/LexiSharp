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

command -v afl-fuzz >/dev/null \
    || { echo "afl-fuzz is required: apt install afl++" >&2; exit 1; }
command -v sharpfuzz >/dev/null \
    || { echo "install it with: dotnet tool install --global SharpFuzz.CommandLine --version 2.3.0" >&2; exit 1; }

dotnet build "$project" -c Release

dll="$project/bin/Release/net10.0/LexiSharp.Fuzz.dll"
# Rewrites the assembly in place: every branch gets a coverage callback, which is what lets
# afl-fuzz steer the next input instead of guessing.
sharpfuzz "$dll"

mkdir -p "$findings"

# Container-friendly: no CPU governor to change, and a missing core_pattern is expected there.
export AFL_SKIP_CPUFREQ=1
export AFL_I_DONT_CARE_ABOUT_MISSING_CRASHES=1

set +e
timeout "$budget" afl-fuzz -i "$corpus" -o "$findings" -- dotnet "$dll" "$target"
status=$?
set -e

# 124 is the timeout ending the run, which is how a time-boxed fuzz session normally ends.
if [[ "$status" -ne 0 && "$status" -ne 124 ]]; then
    exit "$status"
fi

echo "findings: $findings"
