#!/usr/bin/env bash
# Tries Runner on this computer with Docker. Asks for the database, starts everything and shows the link.
#   ./runner.sh                 install or start          ./runner.sh stop      stop, keep the data
#   ./runner.sh --database mssql --port 8090              ./runner.sh status    what is running
#   ./runner.sh logs            follow the log            ./runner.sh remove    delete everything
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")"
umask 077
settings=data/docker/runner.settings
command=start database='' port=''

fail() { printf '\nError: %s\n' "$1" >&2; exit 1; }
usage() { sed -n '2,5s/^# \{0,1\}//p' runner.sh; }
while [ $# -gt 0 ]; do
  case "$1" in
    start|stop|status|logs|remove) command=$1; shift ;;
    --database) [ $# -gt 1 ] || fail '--database needs postgres, mssql or sqlite'; database=$2; shift 2 ;;
    --port) [ $# -gt 1 ] || fail '--port needs a number'; port=$2; shift 2 ;;
    -h|--help) usage; exit 0 ;;
    *) usage; fail "Unknown argument: $1" ;;
  esac
done

read_setting() { [ -f "$settings" ] && sed -n "s/^$1=//p" "$settings" | tail -n 1 || true; }
save_setting() {
  mkdir -p data/docker
  { [ ! -f "$settings" ] || grep -v "^$1=" "$settings" || true; printf '%s=%s\n' "$1" "$2"; } > "$settings.new"
  mv "$settings.new" "$settings"
}
random() { od -An -N24 -tx1 /dev/urandom | tr -d ' \n'; }
normalize() {
  case "$(printf '%s' "$1" | tr '[:upper:]' '[:lower:]')" in
    1|postgres|postgresql|psql) echo postgres ;;
    2|mssql|sqlserver|'sql server') echo mssql ;;
    3|sqlite) echo sqlite ;;
  esac
}
compose() {
  local files=(-f compose.yaml)
  if [ "$database" != postgres ]; then
    files+=(-f "compose.$database.yaml")
    # compose.yaml asks for this one even though its database is replaced.
    local -x POSTGRES_PASSWORD=unused
  fi
  docker compose -p runner-local --env-file "$settings" "${files[@]}" -f compose.local.yaml "$@"
}
in_use() { (exec 3<>"/dev/tcp/127.0.0.1/$1") 2>/dev/null; }

command -v docker >/dev/null || fail 'Docker is not installed. Install Docker Desktop: https://docs.docker.com/get-docker/'
docker info >/dev/null 2>&1 || fail 'Docker is not running, or this account may not use it. Start Docker Desktop and try again.'
docker compose version >/dev/null 2>&1 || fail 'Docker Compose is missing. Update Docker Desktop.'

last=$(read_setting RUNNER_DATABASE)
if [ "$command" != start ]; then
  [ -n "$last" ] || fail 'Runner is not installed here. Start with ./runner.sh'
  database=$last
  case "$command" in
    stop) compose stop; echo 'Stopped. The data is kept; ./runner.sh starts it again.' ;;
    status) compose ps ;;
    logs) compose logs -f --tail 200 runner ;;
    remove)
      printf 'This deletes Runner, its databases and all jobs on this computer. Type "delete" to go on: '
      read -r answer || answer=''
      [ "$answer" = delete ] || fail 'Nothing was deleted.'
      compose down --remove-orphans
      for volume in postgres mssql keys files; do docker volume rm "runner-local_$volume" >/dev/null 2>&1 || true; done
      rm -f "$settings"
      echo 'Deleted. Your programs in data/docker/apps are still there.' ;;
  esac
  exit 0
fi

# ---- Database ----
if [ -n "$database" ]; then
  given=$database; database=$(normalize "$given")
  [ -n "$database" ] || fail "Unknown database: $given. Use postgres, mssql or sqlite."
fi
while [ -z "$database" ]; do
  printf '\nWhere should Runner keep its data?\n  1) PostgreSQL\n  2) SQL Server (Developer edition, for tests; needs about 2 GB of memory)\n  3) SQLite (a single file, no database server)\n'
  printf 'Choose 1, 2 or 3 [%s]: ' "${last:-postgres}"
  read -r answer || fail 'No answer. Use --database postgres, mssql or sqlite.'
  database=$(normalize "${answer:-${last:-postgres}}")
  [ -n "$database" ] || echo 'Please type 1, 2 or 3.'
done

# ---- Settings: made once, kept in a file only this account reads ----
case "$database" in mssql) secret=MSSQL_SA_PASSWORD ;; postgres) secret=POSTGRES_PASSWORD ;; *) secret='' ;; esac
if [ -n "$secret" ] && [ -z "$(read_setting $secret)" ]; then
  # The password is part of the stored database, so a new one would not open it.
  if docker volume inspect "runner-local_$database" >/dev/null 2>&1; then
    fail "There is a database of an earlier installation, but its password in $settings is gone. If you do not need the data: docker compose -p runner-local down, then docker volume rm runner-local_$database"
  fi
  save_setting $secret "$(random)Aa1"
fi
[ -n "$(read_setting RUNNER_API_KEY)" ] || save_setting RUNNER_API_KEY "$(random)"
if [ -n "$port" ]; then
  case "$port" in *[!0-9]*) fail 'The port must be a number.' ;; esac
  { [ "$port" -ge 1 ] && [ "$port" -le 65535 ]; } || fail 'The port must be between 1 and 65535.'
  if [ "$port" != "$(read_setting RUNNER_PORT)" ] && in_use "$port"; then fail "Port $port is already in use."; fi
elif [ -z "$(read_setting RUNNER_PORT)" ]; then
  port=8080
  while in_use "$port"; do port=$((port + 1)); [ "$port" -lt 8100 ] || fail 'No free port between 8080 and 8099. Choose one with --port.'; done
fi
[ -z "$port" ] || save_setting RUNNER_PORT "$port"
port=$(read_setting RUNNER_PORT)
mkdir -p data/docker/apps
chmod 755 data/docker/apps # Runner has another account in its container.

compose config -q || fail 'Docker Compose could not read the files. Version 2.24.4 or later is needed.'

# ---- Start ----
printf '\nBuilding Runner. The first time takes some minutes.\n'
compose build runner || fail 'The build failed. It needs access to mcr.microsoft.com and api.nuget.org.'
if [ -n "$last" ] && [ "$last" != "$database" ]; then
  echo "Stopping the installation with the other database. Its data is kept."
  chosen=$database; database=$last; compose stop; database=$chosen
fi
if [ -n "$secret" ]; then
  echo 'Starting the database.'
  compose up -d --wait "$database" || { compose logs --tail 30 "$database"; fail 'The database did not start.'; }
fi
save_setting RUNNER_DATABASE "$database"
# The tables may only be changed while no Runner works with them.
compose stop runner >/dev/null 2>&1 || true
echo 'Preparing the tables.'
compose run --rm -T initialize --initialize </dev/null >/dev/null || fail 'The tables could not be created.'
compose run --rm -T initialize --upgrade-platform </dev/null >/dev/null || fail 'The tables could not be updated.'
echo 'Starting Runner.'
compose up -d --remove-orphans || fail "Runner could not be started. If port $port is in use, choose another one with --port."
ready=''
for _ in $(seq 60); do
  if (exec 3<>"/dev/tcp/127.0.0.1/$port"; printf 'GET /health/ready HTTP/1.0\r\nHost: localhost\r\n\r\n' >&3; head -n 1 <&3 | grep -q ' 200 ') 2>/dev/null; then ready=1; break; fi
  sleep 2
done
[ -n "$ready" ] || { compose logs --tail 40 runner; fail 'Runner did not become ready.'; }

cat <<TEXT

Runner is ready.

  Open:          http://localhost:$port
  Operator key:  $(read_setting RUNNER_API_KEY)

  Programs to run: put Linux programs into data/docker/apps; Runner sees them under /apps.
  Databases on this computer: use host.docker.internal as the server name.
  Stop: ./runner.sh stop     Log: ./runner.sh logs     Delete: ./runner.sh remove
TEXT
