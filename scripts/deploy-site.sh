#!/usr/bin/env bash
# Builds the website (docs/: landing page + specification) and deploys it to Cloudflare Pages.
#   scripts/deploy-site.sh            build and deploy to production (https://gekpull.pages.dev)
#   scripts/deploy-site.sh --preview  build and deploy a preview (its own URL; production unchanged)
#   scripts/deploy-site.sh --build    build only, into _site/
# Needs Docker (the build uses the github-pages gem, the same Jekyll and plugins as GitHub Pages) and Node (npx).
# Sign in to Cloudflare once with: npx wrangler login
set -euo pipefail
cd "$(dirname "$0")/.."

PROJECT="${CF_PAGES_PROJECT:-gekpull}"
OUT="$PWD/_site"
mode="${1:-}"

rm -rf "$OUT"
mkdir -p "$OUT"
docker run --rm -v "$PWD/docs":/src:ro -v "$OUT":/out ruby:3.3 bash -c '
  gem install github-pages --no-document -q >/dev/null 2>&1
  jekyll build --source /src --destination /out --config /src/_config.yml,/src/_config.cloudflare.yml' \
  | grep -vE "faraday|^$"
rm -rf "$OUT"/spec/*.md "$OUT"/spec/README.md # raw copies of the spec pages (the .html are what's linked)
echo "Built $(find "$OUT" -type f | wc -l | tr -d ' ') files in _site/"

[[ "$mode" == "--build" ]] && exit 0

# Create the project on first use. --force makes a classic Pages project (newer wrangler otherwise tries to turn it
# into a Worker); it's only needed for this one create, and every later command runs against Pages directly.
if ! npx --yes wrangler@latest pages project list 2>/dev/null | grep -qw "$PROJECT"; then
  npx --yes wrangler@latest pages project create "$PROJECT" --production-branch main --force
fi
if [[ "$mode" == "--preview" ]]; then
  npx --yes wrangler@latest pages deploy "$OUT" --project-name "$PROJECT" --branch preview --commit-dirty=true
else
  npx --yes wrangler@latest pages deploy "$OUT" --project-name "$PROJECT" --branch main --commit-dirty=true
fi
