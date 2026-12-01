#!/usr/bin/env bash
# A private PostgreSQL 18 on tmpfs with the statistics the tracer reads. Port 32789 (PGPORT).
docker rm -f trace-pg >/dev/null 2>&1
docker run -d --name trace-pg --tmpfs /var/lib/postgresql -p 127.0.0.1:${PGPORT:-32789}:5432 -e POSTGRES_PASSWORD=pg postgres:18 \
  -c shared_preload_libraries=pg_stat_statements -c pg_stat_statements.track=all -c track_io_timing=on -c track_functions=all >/dev/null
until docker exec trace-pg pg_isready -U postgres -q; do sleep 1; done
docker exec trace-pg psql -U postgres -qc "CREATE EXTENSION IF NOT EXISTS pg_stat_statements"
