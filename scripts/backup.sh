#!/usr/bin/env bash
# Creates a compressed PostgreSQL backup of the docker compose "db" service.
# Usage: scripts/backup.sh [output-dir]   (default: ./backups)
# Keeps the last ${BACKUP_KEEP:-14} dumps. Credentials never leave the container.
set -euo pipefail

OUT_DIR="${1:-./backups}"
DB_NAME="${DB_NAME:-hisobnavo}"
DB_USER="${DB_USER:-hisobnavo}"
KEEP="${BACKUP_KEEP:-14}"
COMPOSE="${COMPOSE:-docker compose}"

mkdir -p "$OUT_DIR"
umask 077
stamp="$(date -u +%Y%m%dT%H%M%SZ)"
file="$OUT_DIR/hisobnavo-$stamp.dump"
tmp="$file.partial"

# Custom format (-Fc): compressed, restorable selectively with pg_restore.
$COMPOSE exec -T db pg_dump -U "$DB_USER" -d "$DB_NAME" --format=custom --no-owner --no-privileges > "$tmp"

# A dump that pg_restore cannot list is not a backup.
$COMPOSE exec -T db pg_restore --list < "$tmp" > /dev/null
mv "$tmp" "$file"
echo "backup: $file ($(wc -c < "$file") bytes)"

# Retention: delete the oldest dumps beyond KEEP.
ls -1t "$OUT_DIR"/hisobnavo-*.dump 2>/dev/null | tail -n +"$((KEEP + 1))" | xargs -r rm -f --
