#!/usr/bin/env bash
# The AppHost's `home` resource: scripts/home-dev.sh <dir>
# Serves the portal in <dir> (the ready-made one is "."; Codex builds one in another folder).
# The folder may still be empty when the AppHost starts, so wait for package.json, install once,
# then start Vite on $PORT. Both folders carry the lockfile (the recorded scenario writes it too),
# so both get `npm ci`; --prefer-offline uses the npm cache when it is warm.
set -u
dir="${1:-.}"
cd "$dir" || { echo "home-dev: no folder $dir" >&2; exit 1; }
while [ ! -f package.json ]; do
  echo "home-dev: waiting for package.json in $(pwd) (Codex has not written it yet)"
  sleep 3
done
if [ ! -d node_modules ]; then
  if [ -f package-lock.json ]; then
    npm ci --prefer-offline --no-audit --no-fund || exit 1
  else
    npm install --prefer-offline --no-audit --no-fund || exit 1
  fi
fi
exec npm run dev -- --port "${PORT:-7373}" --strictPort
