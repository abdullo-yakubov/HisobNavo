#!/usr/bin/env bash
# Restores a dump into a NEW database (never overwrites an existing one) and prints a
# verification summary. Usage: scripts/restore.sh <dump-file> [target-db]
# Default target: hisobnavo_restore_<UTC timestamp>. Switching the API to the restored
# database is a separate, deliberate step (see docs/operations/backup.md).
set -euo pipefail

DUMP="${1:?usage: scripts/restore.sh <dump-file> [target-db]}"
TARGET="${2:-hisobnavo_restore_$(date -u +%Y%m%d%H%M%S)}"
DB_USER="${DB_USER:-hisobnavo}"
COMPOSE="${COMPOSE:-docker compose}"

[[ -f "$DUMP" ]] || { echo "dump not found: $DUMP" >&2; exit 1; }
[[ "$TARGET" =~ ^[a-z_][a-z0-9_]{0,62}$ ]] || { echo "invalid database name: $TARGET" >&2; exit 1; }

psql() { $COMPOSE exec -T db psql -U "$DB_USER" -d postgres -v ON_ERROR_STOP=1 -tAq "$@"; }

if [[ "$(psql -c "SELECT 1 FROM pg_database WHERE datname = '$TARGET'")" == "1" ]]; then
  echo "database $TARGET already exists; refusing to overwrite" >&2
  exit 1
fi

$COMPOSE exec -T db createdb -U "$DB_USER" "$TARGET"
$COMPOSE exec -T db pg_restore -U "$DB_USER" -d "$TARGET" --no-owner --no-privileges --exit-on-error < "$DUMP"

echo "restored into: $TARGET"
$COMPOSE exec -T db psql -U "$DB_USER" -d "$TARGET" -v ON_ERROR_STOP=1 -c "
  SELECT (SELECT count(*) FROM shops)       AS shops,
         (SELECT count(*) FROM customers)   AS customers,
         (SELECT count(*) FROM operations)  AS operations,
         (SELECT coalesce(sum(balance), 0) FROM customers) AS total_customer_balance,
         (SELECT max(\"MigrationId\") FROM __ef_migrations_history) AS last_migration;"
