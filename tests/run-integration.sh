#!/usr/bin/env bash
# Runs tests/Vbh.Sync.Integration.Tests against the LOCAL scratch SQL Server container, without ever putting the SA
# password on this host: a temporary sysadmin login with a random password is created INSIDE the container (sqlcmd
# reads the container's own MSSQL_SA_PASSWORD there), used by the tests through VBH_SYNC_TEST_CONN, and dropped at the end.
#
#   DOCKER_HOST=unix:///Users/<you>/.colima/default/docker.sock tests/run-integration.sh [dotnet test args...]
#
# Environment (optional): VBH_CONTAINER (default vbh-mssql), VBH_HOST_PORT (default 14330, the container's published 1433).
# The tests restore their own uniquely named scratch databases from /backup and drop them again; the VBH database is never touched.
set -u -o pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO="$(cd "$HERE/.." && pwd)"
CONTAINER="${VBH_CONTAINER:-vbh-mssql}"
PORT="${VBH_HOST_PORT:-14330}"
LOGIN="vbh_it_tmp_$(openssl rand -hex 4)"
PW="Vbh!$(openssl rand -hex 12)Aa1"
SQLCMD=/opt/mssql-tools18/bin/sqlcmd

in_container() {   # in_container <sql>  (runs as sa, with the container's own password)
  docker exec -i "$CONTAINER" sh -c "SQLCMDUSER=sa SQLCMDPASSWORD=\"\$MSSQL_SA_PASSWORD\" $SQLCMD -C -S localhost -b" <<<"$1"
}

cleanup() {
  # The test host may still hold a pooled connection for a moment after `dotnet test` returns: end the login's sessions, drop it, retry.
  local i out=""
  for i in 1 2 3 4 5 6; do
    out="$(in_container "SET NOCOUNT ON; DECLARE @s int, @k nvarchar(40);
      DECLARE c CURSOR LOCAL FOR SELECT session_id FROM sys.dm_exec_sessions WHERE login_name = N'$LOGIN' AND session_id <> @@SPID;
      OPEN c; FETCH NEXT FROM c INTO @s;
      WHILE @@FETCH_STATUS = 0 BEGIN SET @k = N'KILL ' + CAST(@s AS nvarchar(10)); EXEC (@k); FETCH NEXT FROM c INTO @s; END;
      CLOSE c; DEALLOCATE c;
      IF EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'$LOGIN') DROP LOGIN [$LOGIN];" 2>&1)" && return 0
    sleep 2
  done
  echo "WARNING: could not drop the temporary login $LOGIN ($(printf '%s' "$out" | head -c 300)); drop it by hand" >&2
}
trap cleanup EXIT

in_container "CREATE LOGIN [$LOGIN] WITH PASSWORD = N'$PW', CHECK_POLICY = OFF; ALTER SERVER ROLE sysadmin ADD MEMBER [$LOGIN];" >/dev/null \
  || { echo "could not create the temporary login (is container $CONTAINER running, and DOCKER_HOST set?)" >&2; exit 2; }

export VBH_SYNC_TEST_CONN="Server=127.0.0.1,$PORT;User Id=$LOGIN;Password=$PW;TrustServerCertificate=true;Encrypt=false"
cd "$REPO" && dotnet test tests/Vbh.Sync.Integration.Tests -c Release "$@"
