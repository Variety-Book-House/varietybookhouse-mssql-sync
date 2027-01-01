#!/usr/bin/env bash
# Greps the SQL scripts for T-SQL features that do not exist on SQL Server 2008 R2.
# Comments are stripped first (block comments keep their line count), so prose in headers
# does not trigger. Exit status 1 if anything is found.
#
#   tests/sql/lint-2008.sh            # lints sql/*.sql, tests/sql/cases/*.sql and src/Vbh.Sync.Core/PollingSql.cs
#                                     # (the SELECTs polling mode sends; that C# file holds only SQL text)
#   tests/sql/lint-2008.sh file.sql   # lints the given files instead
set -u
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO="$(cd "$HERE/../.." && pwd)"

if [ "$#" -gt 0 ]; then FILES=("$@"); else FILES=("$REPO"/sql/*.sql "$HERE"/cases/*.sql "$REPO"/src/Vbh.Sync.Core/PollingSql.cs); fi

# name|extended regex (case-insensitive, applied to comment-stripped text)
RULES=(
  'THROW|\bTHROW\b'
  'IIF()|\bIIF[[:space:]]*\('
  'CONCAT()|\bCONCAT[[:space:]]*\('
  'FORMAT()|\bFORMAT[[:space:]]*\('
  'TRY_CAST|\bTRY_CAST\b'
  'TRY_CONVERT|\bTRY_CONVERT\b'
  'TRY_PARSE|\bTRY_PARSE\b'
  'PARSE()|\bPARSE[[:space:]]*\('
  'STRING_AGG|\bSTRING_AGG\b'
  'STRING_SPLIT|\bSTRING_SPLIT\b'
  'DROP ... IF EXISTS|\bDROP[[:space:]]+[A-Za-z_]+[[:space:]]+IF[[:space:]]+EXISTS\b'
  'CREATE OR ALTER|\bCREATE[[:space:]]+OR[[:space:]]+ALTER\b'
  'OFFSET ... FETCH|\bOFFSET[[:space:]]+[^;]*\bROWS?[[:space:]]+(FETCH|ONLY)\b|\bFETCH[[:space:]]+(NEXT|FIRST)[[:space:]]+[0-9@]'
  'multi-row VALUES list|\bVALUES[[:space:]]*\([^()]*\)[[:space:]]*,[[:space:]]*\('
  'EOMONTH|\bEOMONTH\b'
  'CHOOSE()|\bCHOOSE[[:space:]]*\('
  '*FROMPARTS|\b(DATE|DATETIME|DATETIME2|TIME|SMALLDATETIME)FROMPARTS\b'
  'SEQUENCE / NEXT VALUE FOR|\bNEXT[[:space:]]+VALUE[[:space:]]+FOR\b|\bCREATE[[:space:]]+SEQUENCE\b'
  'SESSION_CONTEXT|\bSESSION_CONTEXT\b'
  'AT TIME ZONE|\bAT[[:space:]]+TIME[[:space:]]+ZONE\b'
  'TRIM()|\bTRIM[[:space:]]*\('
  'LAG/LEAD|\b(LAG|LEAD)[[:space:]]*\('
  'OVER (ORDER BY) in aggregate|\b(SUM|COUNT|AVG|MIN|MAX)[[:space:]]*\([^)]*\)[[:space:]]+OVER[[:space:]]*\([^)]*ORDER[[:space:]]+BY'
)

strip_comments() {   # strips /* */ (keeping newlines) and -- to end of line
  perl -0777 -pe 's{/\*.*?\*/}{ my $m = $&; $m =~ s/[^\n]//g; $m }gse; s/--[^\n]*//g' "$1"
}

hits=0
for f in "${FILES[@]}"; do
  [ -f "$f" ] || continue
  clean="$(strip_comments "$f")"
  for rule in "${RULES[@]}"; do
    name="${rule%%|*}"; re="${rule#*|}"
    found="$(printf '%s\n' "$clean" | grep -inE "$re" || true)"
    if [ -n "$found" ]; then
      while IFS= read -r line; do
        echo "$(basename "$f"):$line   <-- not available on SQL Server 2008 R2: $name"
        hits=$((hits + 1))
      done <<< "$found"
    fi
  done
done

n=0; for f in "${FILES[@]}"; do [ -f "$f" ] && n=$((n + 1)); done
if [ "$hits" -gt 0 ]; then echo "lint-2008: $hits problem(s) in $n file(s)"; exit 1; fi
echo "lint-2008: OK ($n files, ${#RULES[@]} rules)"
