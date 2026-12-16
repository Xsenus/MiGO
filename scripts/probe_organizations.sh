#!/usr/bin/env bash
# D03-04: поднимаем только свой кластер без TCP; существующие службы не используем.
set -euo pipefail
umask 077
if (( EUID == 0 )); then
  echo 'Запустите от обычного пользователя, не от root.' >&2
  exit 1
fi
for name in "${!PG@}"; do unset "$name"; done
export LC_ALL=C
sql=$(cd "$(dirname "$0")/../tests/g0" && pwd)
bin=$(dirname "$(command -v initdb)")
version=$("$bin/postgres" --version)
if [[ "$version" != "postgres (PostgreSQL) 18."* ]]; then
  echo "Нужен PostgreSQL 18 в PATH, найден $version" >&2
  exit 1
fi
echo "$version"
tmp=$(mktemp -d /tmp/migo-g0-XXXXXXXX)
data="$tmp/data"
cleanup() {
  if [[ -f "$data/postmaster.pid" ]]; then
    "$bin/pg_ctl" -D "$data" -m fast -w stop || exit 1
  fi
  # Только каталог этого запуска, созданный mktemp; не PGDATA из окружения.
  if [[ "$tmp" == /tmp/migo-g0-???????? ]]; then rm -rf -- "$tmp"; fi
}
trap cleanup EXIT
trap 'exit 1' INT TERM

# trust ограничен одноразовым Unix-сокетом в каталоге 0700.
"$bin/initdb" -D "$data" -U probe_owner --no-locale -E UTF8 \
  --auth-host=reject --auth-local=trust -c listen_addresses= \
  -c "unix_socket_directories=$tmp" >/dev/null
export PGHOST="$tmp" PGPORT=5432 PGUSER=probe_owner PGCONNECT_TIMEOUT=3
if ! "$bin/pg_ctl" -D "$data" -l "$tmp/server.log" -w start; then
  cat "$tmp/server.log" >&2
  exit 1
fi
psql=("$bin/psql" -X -q -w -v ON_ERROR_STOP=1)
"$bin/createdb" g0_probe
"${psql[@]}" -d g0_probe -f "$sql/fixture.sql"
"${psql[@]}" -d g0_probe -U probe_app -f "$sql/assertions.sql"
"$bin/pg_dump" -Fc -f "$tmp/probe.dump" g0_probe
"$bin/createdb" g0_restore
"$bin/pg_restore" --exit-on-error -d g0_restore "$tmp/probe.dump"
"${psql[@]}" -d g0_restore -U probe_app -f "$sql/assertions.sql"
echo 'G0: проверки исходной и восстановленной БД пройдены.'
