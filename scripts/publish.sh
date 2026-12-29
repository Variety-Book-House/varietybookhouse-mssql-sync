#!/usr/bin/env bash
# Builds the Windows service (net48) and packages it as dist/VbhSync-<version>.zip:
#   VbhSync.exe + dlls + VbhSync.exe.config, sync.config.example.json, sql/, README.md
# Runs on macOS/Linux/Windows (Git Bash) with the .NET SDK; the output runs on Windows only.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
VERSION="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$ROOT/Directory.Build.props" | head -n1)"
OUT="$ROOT/dist/VbhSync"
ZIP="$ROOT/dist/VbhSync-${VERSION}.zip"

rm -rf "$OUT" "$ZIP"
mkdir -p "$OUT"

dotnet publish "$ROOT/src/Vbh.Sync.Service/Vbh.Sync.Service.csproj" -c Release -o "$OUT" --nologo

# never ship a real config or debug symbols
rm -f "$OUT/sync.config.json" "$OUT"/*.pdb
cp "$ROOT/config/sync.config.example.json" "$OUT/sync.config.example.json"
cp "$ROOT/README.md" "$OUT/README.md"
if [ -d "$ROOT/sql" ]; then
  mkdir -p "$OUT/sql"
  cp "$ROOT"/sql/*.sql "$OUT/sql/" 2>/dev/null || true
fi

( cd "$ROOT/dist" && if command -v zip >/dev/null 2>&1; then zip -qr "$(basename "$ZIP")" VbhSync; else ditto -c -k --keepParent VbhSync "$(basename "$ZIP")"; fi )
echo "Packaged $ZIP"
ls -1 "$OUT"
