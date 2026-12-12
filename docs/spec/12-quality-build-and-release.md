# 12 · Quality, build and release

## 1. Build

| Item | Rule |
|------|------|
| Toolchain | .NET 11 SDK, single project `Gekpull.csproj` |
| Warnings | **0**. CI builds with `-warnaserror` (Avalonia XAML obsolete warnings, AVLN5001, count too). |
| Bindings | compiled (`x:DataType`) in every view |
| Generators | CommunityToolkit.Mvvm source generators; System.Text.Json source generation for the workspace |

Commands: `dotnet build`, `dotnet run`, `dotnet test tests/Gekpull.Tests`.

## 2. Tests

Project `tests/Gekpull.Tests`: xunit v3, with Avalonia.Headless.XUnit for tests that need the UI dispatcher. Tests
run one at a time, because they share the dispatcher and bind ports.

| Suite | Covers |
|-------|--------|
| Codec / Format tests | every data format and byte order, encode ⇄ decode round trips, BCD, Float16, strings, Unix time |
| Frame tests | CRC16, LRC, MBAP, framing and unwrapping, the decoder for every function code |
| Device function tests | the slave engine (reads, writes, exceptions, broadcast, FC07, FC08 counters and listen-only, FC11, FC17, FC20/21 file records, FC22, FC23, FC24, FC43 pages); request/response builders and parsers; RTU frame lengths and decoding |
| File tests | workspace round trip, loading older files with defaults, refusing newer versions; CSV |
| Tool tests | address display/parsing, converter, serial timing, Send Packet builders |
| Map tests | the .xlsx reader/writer (including files as spreadsheet apps save them), poll and simulator map import checks, round trips |
| Integration tests | the app's real view models against the simulator on a free TCP port: polling, two polls on one connection, writes, exceptions, a slave restart, the scanner with identification, scripts, workspaces, UDP, grouped tables, strings and byte formats, graphs across polls, device functions, script device functions, read-only connections, frame gap and response times, timeout warnings. Broadcast and RTU framing are tested through an in-test RTU-over-TCP gateway backed by the slave engine. |

Requirements:

| # | Requirement |
|---|-------------|
| T-1 | Every function code the master sends or the simulator serves has an engine unit test and an end-to-end test. |
| T-2 | Every data format has a round-trip test in every byte order that applies. |
| T-3 | Workspace changes add a test that loads a file from the previous version. |
| T-4 | Tests need no hardware. Serial paths are checked by hand with a pseudo-terminal pair (macOS/Linux) or a com0com pair (Windows) before a release. Planned: an automated pty-based test on macOS/Linux CI. |
| T-5 | The full suite runs in under 30 seconds (about 5 s today). |

## 3. Continuous integration

- `.github/workflows/ci.yml`: on every push to `main` and every pull request, on Ubuntu, build with `-warnaserror`
  and run all tests.
- `.github/workflows/release.yml`: on a `v*` tag, build each platform in its own job and publish one GitHub Release,
  with `docs/releases/<tag>.md` as the notes.

## 4. Packaging

| Platform | Installer | Built on |
|----------|-----------|----------|
| win-x64, win-arm64 | `Gekpull-<rid>-Setup.exe` + portable zip | any OS (cross-packed) |
| osx-arm64, osx-x64 | `Gekpull-<rid>-Setup.pkg` + portable zip | macOS |
| linux-x64, linux-arm64 | `Gekpull-<rid>.AppImage` | any OS (needs `mksquashfs`) |

`scripts/publish.sh <rid> [version]` writes to `releases/<rid>/`.

## 5. Updates

- Velopack, with each platform as its own channel (= rid).
- A packaged app checks GitHub Releases 5 s after starting and downloads in the background. It offers
  **Restart to update**; otherwise the update applies at the next start.
- Each release shall include `releases.<rid>.json` and `*-full.nupkg` for every rid.
- To test locally, run an older portable build with `GEKPULL_UPDATE_SOURCE=<folder>`.

## 6. Versioning

- Semantic versioning: the minor version for features, the patch version for fixes.
- Release notes go in `docs/releases/v<version>.md`.
- The workspace format has its own version ([10](10-files-workspace-and-csv.md)), which changes only for incompatible
  changes.

## 7. Website (GitHub Pages)

- The site is built from `docs/` by `.github/workflows/pages.yml` on every push to `main` that touches `docs/`, using
  GitHub's own Jekyll build (`actions/jekyll-build-pages`), and published at `https://nakasato.github.io/Gekpull/`.
  One-time setup: repository **Settings > Pages > Source: GitHub Actions**.
- `docs/index.html` is the landing page: features, screenshots (`docs/images/`) and download links. The links point
  at `releases/latest/download/<file>`, so they follow each release as long as the installer names stay
  `Gekpull-<rid>-Setup.exe|pkg`, `Gekpull-<rid>-Portable.zip` and `Gekpull-linux-<arch>.AppImage`.
- Every file in `docs/spec/` becomes a page with a sidebar (`docs/_layouts/doc.html`). Links between spec files stay
  `.md` (they work on GitHub too) and are rewritten by the build. `docs/releases/` and design notes aren't published.
- **Also on Cloudflare Pages** at `https://gekpull.pages.dev`, deployed from a local machine with
  `scripts/deploy-site.sh` (no CI needed): it builds with the same github-pages gem in Docker, adding
  `docs/_config.cloudflare.yml` (served from the domain root, not `/Gekpull/`), then runs `wrangler pages deploy`.
  `--preview` deploys to a preview URL, `--build` only builds. Sign in once with `npx wrangler login`.
- To preview locally: `docker run --rm -v "$PWD/docs":/src -v "$PWD/_site":/out ruby:3.3 bash -c "gem install github-pages --no-document && github-pages build --source /src --destination /out/Gekpull"`, then serve `_site/` and open `/Gekpull/`.
