#!/usr/bin/env bash
# Builds the Laravel app next to this script: laravel/framework 12 (the package requires illuminate ^10|^11|^12) and malak4web/laravel-rust-queue
# pinned to one commit, PHP 8.3+ with phpredis. The Rust daemon is built from the package's own source when cargo exists, else its shipped binary is used.
set -euo pipefail; cd "$(dirname "$0")"; export COMPOSER_ALLOW_SUPERUSER=1
C="${COMPOSER_CMD:-php $HOME/sdk/composer/composer.phar}"; PIN=882ccb72e90134cfe165709df8dbd31d8bdfdc61
if [[ ! -d app/vendor ]]; then
  $C create-project laravel/laravel app "12.*" --no-interaction --no-scripts -q
  (cd app && $C config minimum-stability dev && $C config prefer-stable true && $C require "malak4web/laravel-rust-queue:dev-main#$PIN" --no-interaction -q)
fi
cp overlay/queue.php app/config/queue.php; cp overlay/env app/.env
cp -r overlay/app/. app/app/
PKG=app/vendor/malak4web/laravel-rust-queue
if command -v cargo >/dev/null; then (cd $PKG/rust && cargo build --release -q) && cp $PKG/rust/target/release/$(grep -m1 '^name' $PKG/rust/Cargo.toml | cut -d'"' -f2) $PKG/bin/rust-worker-linux-x64 && echo "daemon: built from source"; else echo "daemon: shipped binary"; fi
chmod +x $PKG/bin/rust-worker-linux-x64
(cd app && php artisan config:clear >/dev/null)
