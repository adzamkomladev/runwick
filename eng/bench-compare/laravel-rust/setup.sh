#!/usr/bin/env bash
# Builds a Laravel for Rust app (CLI: curl -fsSL https://laravel.com/install.sh | sh; Rust 1.99+) next to this script, with the benchmark job and producer
# from overlay/, SQLite instead of PostgreSQL for the unused app database, and the Redis queue driver. The app is a release build: app/target/release/app.
set -euo pipefail; cd "$(dirname "$0")"; export PATH="$HOME/.laravel/bin:$HOME/.cargo/bin:$PATH"
if [[ ! -d app ]]; then laravel new --rust app < /dev/null; fi
cd app
sed -i 's/features = \["database-postgres", "redis", "sqs"\]/features = ["database-sqlite", "redis"]/' Cargo.toml
grep -q '^sha2 ' Cargo.toml || sed -i 's/^tracing = "0.1"/tracing = "0.1"\nsha2 = "0.10"/' Cargo.toml
mkdir -p src/jobs; cp ../overlay/src/jobs/mod.rs src/jobs/mod.rs; cp ../overlay/src/console/produce.rs src/console/produce.rs; cp ../overlay/env .env; cp ../overlay/src/config/queue.rs src/config/queue.rs
grep -q '^mod queue;' src/config/mod.rs || sed -i 's/^mod database;/mod database;\nmod queue;/' src/config/mod.rs
grep -q '^mod produce;' src/console/mod.rs || sed -i 's/^mod inspire;/mod inspire;\nmod produce;/' src/console/mod.rs
grep -q '^pub mod jobs;' src/lib.rs || sed -i 's/^pub mod http;/pub mod http;\npub mod jobs;/' src/lib.rs
cargo build --release -q
