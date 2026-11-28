#!/usr/bin/env bash
# Compare the same probe against the exact pre-Generation-Trace compiler.
set -euo pipefail
root="$(git rev-parse --show-toplevel)"
baseline="${1:-1224757b9ffaf88bca9dafa382aaba886aeb686f}"
temp="$(mktemp -d)"
worktree="$temp/baseline"
cleanup() {
    git -C "$root" worktree remove --force "$worktree" >/dev/null 2>&1 || true
    rm -rf "$temp"
}
trap cleanup EXIT
git -C "$root" worktree add --detach "$worktree" "$baseline"
mkdir -p "$worktree/build/GenerationTraceIlCheck"
cp "$root/build/GenerationTraceIlCheck/"{GenerationTraceIlCheck.csproj,Program.cs} "$worktree/build/GenerationTraceIlCheck/"
dotnet run --project "$worktree/build/GenerationTraceIlCheck/GenerationTraceIlCheck.csproj" -c Release -- "$temp/baseline.txt"
dotnet run --project "$root/build/GenerationTraceIlCheck/GenerationTraceIlCheck.csproj" -c Release -- "$temp/current.txt"
diff -u "$temp/baseline.txt" "$temp/current.txt"
echo "Production/F6 generated IL matches $baseline in all probe cases."
