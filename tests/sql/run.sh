#!/usr/bin/env bash
# End-to-end SQL tests for sql/*.sql against a LOCAL scratch SQL Server container.
#
#   tests/sql/run.sh
#
# Restores a FRESH scratch database VBH_SQLTEST from the billing backup, then runs
# preflight, install (twice), create-sync-login, the assertion cases in tests/sql/cases,
# uninstall (twice) and drops the scratch database again. The existing VBH database in the
# container is never touched. Exit status is non-zero on any FAIL line or any SQL error.
#
# Environment (all optional):
#   DOCKER_CONFIG          docker config dir (default: the session scratchpad dockercfg)
#   VBH_SA_PASSWORD_FILE   file holding the container's SA password (never printed). Without it the
#                          container's own MSSQL_SA_PASSWORD is used, inside the container only
#   VBH_CONTAINER          container name (default vbh-mssql)
#   VBH_BACKUP             backup path inside the container
set -u -o pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO="$(cd "$HERE/../.." && pwd)"
SQLDIR="${VBH_SQL_DIR:-$REPO/sql}"   # override only to test a modified copy of the scripts
CASES="$HERE/cases"

SCRATCH_DEFAULT="/private/tmp/claude-501/-Users-pratulwadhwa-Documents-Workspace-VarietyBookHouse-varietybookhouse-website/5d8d2358-f29c-423d-8809-5a2a9366bc9f/scratchpad"
export DOCKER_CONFIG="${DOCKER_CONFIG:-$SCRATCH_DEFAULT/dockercfg}"
PWFILE="${VBH_SA_PASSWORD_FILE:-$SCRATCH_DEFAULT/sa.pw}"
CONTAINER="${VBH_CONTAINER:-vbh-mssql}"
BACKUP="${VBH_BACKUP:-/backup/Variety_Book_House_DB_New_20062026.bak}"
DB="VBH_SQLTEST"
SQLCMD="/opt/mssql-tools18/bin/sqlcmd"
RDIR="/tmp/vbh_sqltest"

# SA password: from the password file when there is one. Otherwise it is never read onto this host
# at all: sqlcmd runs inside the container and takes MSSQL_SA_PASSWORD from the container's own
# environment (SA_PW then holds only a marker).
SA_IN_CONTAINER="@container-env@"
if [ -r "$PWFILE" ]; then SA_PW="$(cat "$PWFILE")"; else SA_PW="$SA_IN_CONTAINER"; fi
WORK="$(mktemp -d "${TMPDIR:-/tmp}/vbhsql.XXXXXX")"

SYNC_PW="Vbh!$(openssl rand -hex 8)Aa1"
BILL_PW="Vbh!$(openssl rand -hex 8)Bb2"

PASS=0; FAIL=0; ERRS=0
OUT="$WORK/out.txt"

# ---------------------------------------------------------------------------------------------
# sqlcmd_as <user> <password> <sqlcmd args...>: runs sqlcmd in the container. The SA marker means
# "use the container's MSSQL_SA_PASSWORD" (resolved inside the container, never on this host).
sqlcmd_as() {
  local user="$1" pw="$2"; shift 2
  if [ "$pw" = "$SA_IN_CONTAINER" ]; then
    docker exec -e SyncPassword -e BillingPw "$CONTAINER" \
      sh -c 'SQLCMDUSER="$0" SQLCMDPASSWORD="$MSSQL_SA_PASSWORD" exec "$@"' "$user" "$SQLCMD" -C -S localhost "$@"
  else
    SQLCMDUSER="$user" SQLCMDPASSWORD="$pw" \
      docker exec -e SQLCMDUSER -e SQLCMDPASSWORD -e SyncPassword -e BillingPw "$CONTAINER" "$SQLCMD" -C -S localhost "$@"
  fi
}

# sqlrun <user> <password> <database> <file-in-container> [extra sqlcmd args]
# Scripting variables SyncPassword / BillingPw are passed through the environment (sqlcmd reads
# them), the login password through SQLCMDPASSWORD; nothing secret is on a command line.
sqlrun() {
  local user="$1" pw="$2" db="$3" file="$4"; shift 4
  sqlcmd_as "$user" "$pw" -d "$db" -b -W -i "$file" "$@"
}

# put_file <local-file> -> prints container path
put_file() {
  local f="$1" base; base="$(basename "$f")"
  docker cp "$f" "$CONTAINER:$RDIR/$base" >/dev/null || { echo "docker cp failed for $f" >&2; exit 2; }
  echo "$RDIR/$base"
}

tally() {   # tally <label>   (reads $OUT)
  local label="$1" p f e rc="$2"
  p=$(grep -c '^PASS: ' "$OUT"); f=$(grep -c '^FAIL: ' "$OUT")
  e=$(grep -Ec '^Msg [0-9]+, Level (1[1-9]|2[0-9]),|^Sqlcmd: Error' "$OUT")
  if [ "$rc" -ne 0 ] && [ "$e" -eq 0 ]; then e=1; fi
  PASS=$((PASS + p)); FAIL=$((FAIL + f)); ERRS=$((ERRS + e))
  printf '  %-34s PASS %-3s FAIL %-3s SQL-errors %s\n' "$label" "$p" "$f" "$e"
  if [ "$f" -gt 0 ] || [ "$e" -gt 0 ]; then sed 's/^/      | /' "$OUT"; fi
}

# run_case <file> [user password]     (default: sa)
run_case() {
  local file="$1" user="${2:-sa}" pw="${3:-$SA_PW}" name combined rpath rc
  name="$(basename "$file" .sql)"
  combined="$WORK/$name.sql"
  cat "$CASES/_common.sql" "$file" > "$combined"
  rpath="$(put_file "$combined")"
  SyncPassword="$SYNC_PW" BillingPw="$BILL_PW" sqlrun "$user" "$pw" "$DB" "$rpath" >"$OUT" 2>&1; rc=$?
  tally "$name" "$rc"
}

# run_script <label> <script> [expect: ok|fail] [env assignments handled by caller]
run_script() {
  local label="$1" script="$2" expect="${3:-ok}" rpath rc
  rpath="$(put_file "$script")"
  SyncPassword="${SCRIPT_SYNC_PW-$SYNC_PW}" sqlrun sa "$SA_PW" "$DB" "$rpath" >"$OUT" 2>&1; rc=$?
  if [ "$expect" = "ok" ]; then
    local e; e=$(grep -Ec '^Msg [0-9]+, Level (1[1-9]|2[0-9]),|^Sqlcmd: Error' "$OUT")
    if [ "$rc" -eq 0 ] && [ "$e" -eq 0 ]; then
      PASS=$((PASS + 1)); echo "PASS: $label"
    else
      FAIL=$((FAIL + 1)); echo "FAIL: $label (exit $rc)"; sed 's/^/      | /' "$OUT"
    fi
  else
    if [ "$rc" -ne 0 ]; then
      PASS=$((PASS + 1)); echo "PASS: $label (stopped with a clear error, as intended)"
      grep -E '^Msg|^Sqlcmd' "$OUT" | head -2 | sed 's/^/      | /'
    else
      FAIL=$((FAIL + 1)); echo "FAIL: $label (expected a failure, got exit 0)"; sed 's/^/      | /' "$OUT"
    fi
  fi
}

sa_query() {   # sa_query <db> <sql> -> stdout (plain values)
  sqlcmd_as sa "$SA_PW" -d "$1" -h -1 -W -b -Q "SET NOCOUNT ON; $2"
}

check() {      # check <name> <expected> <actual>
  if [ "$2" = "$3" ]; then PASS=$((PASS + 1)); echo "PASS: $1"
  else FAIL=$((FAIL + 1)); echo "FAIL: $1 (expected '$2', got '$3')"; fi
}

cleanup() {
  local rc=$?
  echo "-- cleanup: dropping scratch database and test logins"
  sa_query master "
    IF DB_ID(N'$DB') IS NOT NULL BEGIN ALTER DATABASE [$DB] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [$DB]; END
    IF EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'vbh_sync') DROP LOGIN vbh_sync;
    IF EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'vbh_test_billing') DROP LOGIN vbh_test_billing;
    IF EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'vbh_reader') DROP LOGIN vbh_reader;" >/dev/null 2>&1
  docker exec "$CONTAINER" rm -rf "$RDIR" >/dev/null 2>&1
  rm -rf "$WORK"
  return $rc
}
trap cleanup EXIT

docker exec "$CONTAINER" mkdir -p "$RDIR" || { echo "container $CONTAINER not reachable" >&2; exit 2; }

echo "== 0. fresh scratch database $DB (restored from backup; the VBH database is not touched)"
sa_query master "
  IF DB_ID(N'$DB') IS NOT NULL BEGIN ALTER DATABASE [$DB] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [$DB]; END
  IF EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'vbh_sync') DROP LOGIN vbh_sync;
  IF EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'vbh_test_billing') DROP LOGIN vbh_test_billing;
  IF EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'vbh_reader') DROP LOGIN vbh_reader;" >/dev/null || { echo "pre-clean failed" >&2; exit 2; }
sa_query master "RESTORE DATABASE [$DB] FROM DISK = N'$BACKUP' WITH FILE = 2,
  MOVE 'Variety_Book_House_DB_New' TO '/var/opt/mssql/data/$DB.mdf',
  MOVE 'Variety_Book_House_DB_New_log' TO '/var/opt/mssql/data/${DB}_log.ldf', REPLACE;
  ALTER DATABASE [$DB] SET MULTI_USER;
  -- The container also holds the VBH database restored from the same backup, so both carry the
  -- same Service Broker id and ENABLE_BROKER would be refused. Give the scratch copy its own id,
  -- then switch Broker off again so the test still exercises install.sql's ENABLE_BROKER step.
  ALTER DATABASE [$DB] SET NEW_BROKER WITH ROLLBACK IMMEDIATE;
  ALTER DATABASE [$DB] SET DISABLE_BROKER WITH ROLLBACK IMMEDIATE;" >"$OUT" 2>&1 || { cat "$OUT" >&2; echo "restore failed" >&2; exit 2; }
echo "  restored."
BASE_PI=$(sa_query "$DB" "SELECT COUNT(*) FROM dbo.Product_Info")
BASE_AS=$(sa_query "$DB" "SELECT COUNT(*) FROM dbo.Admin_Stock")
BASE_OBJ=$(sa_query "$DB" "SELECT COUNT(*) FROM sys.objects")
BASE_SUM=$(sa_query "$DB" "SELECT CAST(SUM(CAST(Product_ID AS decimal(38,0))) AS varchar(40)) + '/' + CAST(SUM(CAST(Pro_MRP AS decimal(38,2))) AS varchar(40)) FROM dbo.Product_Info")
echo "  Product_Info rows: $BASE_PI, Admin_Stock rows: $BASE_AS"

echo "== 1. preflight (read-only)"
run_script "preflight.sql runs without SQL errors" "$SQLDIR/preflight.sql"
if grep -q '^FAIL: ' "$OUT"; then FAIL=$((FAIL + 1)); echo "FAIL: preflight reported FAIL lines"; grep '^FAIL: ' "$OUT"
else PASS=$((PASS + 1)); echo "PASS: preflight reports no FAIL line on the restored database"; fi
grep -q '^PASS: version' "$OUT" && grep -q '^PASS: database owner' "$OUT" && grep -q '^PASS: all required columns' "$OUT" \
  && { PASS=$((PASS + 1)); echo "PASS: preflight reported version, owner and required columns"; } \
  || { FAIL=$((FAIL + 1)); echo "FAIL: preflight output is missing expected PASS lines"; }
grep -q '^WARN: Service Broker is disabled' "$OUT" \
  && { PASS=$((PASS + 1)); echo "PASS: preflight warned that Broker is disabled"; } \
  || { FAIL=$((FAIL + 1)); echo "FAIL: preflight did not warn about disabled Broker"; }
grep -q '^WARN: no full backup\|^WARN: last full backup' "$OUT" \
  && { PASS=$((PASS + 1)); echo "PASS: preflight warned about backup age"; } \
  || { FAIL=$((FAIL + 1)); echo "FAIL: preflight did not warn about backup age"; }
grep '^\(PASS\|WARN\|FAIL\|RESULT\|===\)' "$OUT" | sed 's/^/      | /'
check "preflight changed nothing (sys.objects count)" "$BASE_OBJ" "$(sa_query "$DB" "SELECT COUNT(*) FROM sys.objects")"

# preflight must FAIL (not crash) in a database that lacks the tables: run it in master
rpath="$(put_file "$SQLDIR/preflight.sql")"
sqlcmd_as sa "$SA_PW" -d master -b -W -i "$rpath" >"$OUT" 2>&1
if grep -q '^FAIL: required tables missing' "$OUT" && grep -q '^RESULT: FAIL' "$OUT"; then PASS=$((PASS + 1)); echo "PASS: preflight FAILs cleanly when run in the wrong database"
else FAIL=$((FAIL + 1)); echo "FAIL: preflight in master did not report missing tables"; sed 's/^/      | /' "$OUT"; fi

echo "== 2. install.sql (twice) and negative installer paths"
run_script "install.sql, first run" "$SQLDIR/install.sql"
grep -q 'VBH install OK' "$OUT" || { FAIL=$((FAIL + 1)); echo "FAIL: install did not print its OK line"; }
run_case "$CASES/05_installed_objects.sql"
run_case "$CASES/06_pre_reinstall.sql"
run_script "install.sql, second run (idempotent)" "$SQLDIR/install.sql"
run_case "$CASES/07_post_reinstall.sql"
# upgrade path: make the database look like an install from before the reconcile job, then install over it
run_case "$CASES/08_simulate_pre_reconcile_install.sql"
run_script "install.sql over an install without the reconcile objects (upgrade)" "$SQLDIR/install.sql"
run_case "$CASES/09_post_upgrade.sql"

echo "== 3. create-sync-login.sql"
SCRIPT_SYNC_PW="short" run_script "create-sync-login.sql refuses a short password" "$SQLDIR/create-sync-login.sql" fail
check "no login created by the refused run" "0" "$(sa_query master "SELECT COUNT(*) FROM sys.server_principals WHERE name = N'vbh_sync'")"
# no SyncPassword at all: variable undefined
rpath="$(put_file "$SQLDIR/create-sync-login.sql")"
sqlcmd_as sa "$SA_PW" -d "$DB" -b -W -i "$rpath" >"$OUT" 2>&1; rc=$?
if [ "$rc" -ne 0 ] && grep -q 'SyncPassword' "$OUT"; then PASS=$((PASS + 1)); echo "PASS: create-sync-login.sql refuses to run without SyncPassword"
else FAIL=$((FAIL + 1)); echo "FAIL: create-sync-login.sql ran without SyncPassword (exit $rc)"; sed 's/^/      | /' "$OUT"; fi
run_script "create-sync-login.sql, first run" "$SQLDIR/create-sync-login.sql"
run_script "create-sync-login.sql, second run (idempotent)" "$SQLDIR/create-sync-login.sql"
# the login really connects with the password that was supplied
r=$(sqlcmd_as vbh_sync "$SYNC_PW" -d "$DB" -h -1 -W -b -Q "SET NOCOUNT ON; SELECT SUSER_SNAME()" 2>&1)
check "vbh_sync can connect with the supplied password" "vbh_sync" "$r"

run_script "install.sql re-run while vbh_sync exists" "$SQLDIR/install.sql"
run_case "$CASES/34_grants_survive_reinstall.sql"

echo "== 4. logging, no-op, rollback, doorbell, failure isolation, reconcile"
for c in 10_logging_product_info 11_logging_admin_stock 12_noop_updates 13_rollback 20_doorbell 30_failure_isolation 31_broker_disabled 33_reconcile; do
  run_case "$CASES/$c.sql"
done
# the failure tests dropped and recreated the queue, which removes its grants: re-apply them
run_script "create-sync-login.sql re-run after the queue was recreated" "$SQLDIR/create-sync-login.sql"

echo "== 5. low-privilege billing login (real connection)"
run_case "$CASES/40_lowpriv_setup.sql"
run_case "$CASES/41_lowpriv_billing_as_login.sql" vbh_test_billing "$BILL_PW"
run_case "$CASES/42_lowpriv_verify.sql"

echo "== 6. vbh_sync least privilege (real connection)"
run_case "$CASES/50_sync_login_prep.sql"
run_case "$CASES/51_sync_login_as_login.sql" vbh_sync "$SYNC_PW"
run_case "$CASES/52_sync_login_verify.sql"

echo "== 7. the source tables are exactly as restored (all test rows removed)"
check "Product_Info row count unchanged" "$BASE_PI" "$(sa_query "$DB" "SELECT COUNT(*) FROM dbo.Product_Info")"
check "Admin_Stock row count unchanged" "$BASE_AS" "$(sa_query "$DB" "SELECT COUNT(*) FROM dbo.Admin_Stock")"
check "Product_Info id/MRP checksum unchanged" "$BASE_SUM" "$(sa_query "$DB" "SELECT CAST(SUM(CAST(Product_ID AS decimal(38,0))) AS varchar(40)) + '/' + CAST(SUM(CAST(Pro_MRP AS decimal(38,2))) AS varchar(40)) FROM dbo.Product_Info")"

echo "== 8. drop-sync-login.sql, uninstall.sql (twice each)"
run_script "drop-sync-login.sql, first run" "$SQLDIR/drop-sync-login.sql"
run_script "drop-sync-login.sql, second run (idempotent)" "$SQLDIR/drop-sync-login.sql"
check "vbh_sync login and user are gone" "0" "$(sa_query "$DB" "SELECT (SELECT COUNT(*) FROM sys.server_principals WHERE name = N'vbh_sync') + (SELECT COUNT(*) FROM sys.database_principals WHERE name = N'vbh_sync')")"
run_script "uninstall.sql, first run" "$SQLDIR/uninstall.sql"
run_case "$CASES/90_after_uninstall.sql"
run_script "uninstall.sql, second run (idempotent)" "$SQLDIR/uninstall.sql"
run_case "$CASES/90_after_uninstall.sql"
# install must work again after an uninstall (clean round trip), then be removed again
run_script "install.sql after uninstall (round trip)" "$SQLDIR/install.sql"
run_script "uninstall.sql after round trip" "$SQLDIR/uninstall.sql"
run_case "$CASES/90_after_uninstall.sql"
check "Product_Info row count still unchanged" "$BASE_PI" "$(sa_query "$DB" "SELECT COUNT(*) FROM dbo.Product_Info")"

echo "== 9. create-readonly-login.sql (polling mode: the only SQL Server setup it needs)"
SCRIPT_SYNC_PW="short" run_script "create-readonly-login.sql refuses a short password" "$SQLDIR/create-readonly-login.sql" fail
check "no reader login created by the refused run" "0" "$(sa_query master "SELECT COUNT(*) FROM sys.server_principals WHERE name = N'vbh_reader'")"
run_script "create-readonly-login.sql, first run" "$SQLDIR/create-readonly-login.sql"
run_script "create-readonly-login.sql, second run (idempotent)" "$SQLDIR/create-readonly-login.sql"
AFTER_READER_OBJ=$(sa_query "$DB" "SELECT COUNT(*) FROM sys.objects")
check "create-readonly-login.sql created no object (only a login, a user and five grants)" "$BASE_OBJ" "$AFTER_READER_OBJ"
run_case "$CASES/60_readonly_login_as_login.sql" vbh_reader "$SYNC_PW"
run_case "$CASES/61_readonly_login_verify.sql"
check "reading as the reader login changed no object" "$BASE_OBJ" "$(sa_query "$DB" "SELECT COUNT(*) FROM sys.objects")"
check "Product_Info id/MRP checksum unchanged after the reader login tests" "$BASE_SUM" "$(sa_query "$DB" "SELECT CAST(SUM(CAST(Product_ID AS decimal(38,0))) AS varchar(40)) + '/' + CAST(SUM(CAST(Pro_MRP AS decimal(38,2))) AS varchar(40)) FROM dbo.Product_Info")"

echo
echo "================ SUMMARY: PASS $PASS, FAIL $FAIL, SQL errors $ERRS ================"
if [ "$FAIL" -gt 0 ] || [ "$ERRS" -gt 0 ]; then exit 1; fi
exit 0
