# scripts/

- `r1-compare/`: the R1 comparison. It calls the same snapshot comparison as the parity tests.
- `r1-verify-enote.sh`: eleven-cycle incremental convergence gate for eNoteV2. It first stops when the solution directory is not at the eNoteV2 commit that `parity/targets.json` pins, or has uncommitted changes (needs `jq`; set `R1_ALLOW_UNPINNED=1` for a copy without `.git`). It restores its copy of the solution, fails when an index run reports unrestored projects, and compares the incremental index with a full index after every cycle. Runs the local Debug build by default; set `LURP_CMD` to run the packed tool instead (`LURP_CMD='/c/tools/lurp/lurp.exe'`).
- `ci/`: CI helper PowerShell module and its tests (`LurpCi.psm1`, `LurpCi.Tests.ps1`).
- `parity/`: real-parity harness projects — `gate/` (console gate), `oracle-b/` (independent symbol oracle), `shared/` (MCP stdio client and sampling fixtures).
- `smoke/packed-tool-smoke.ps1`: smoke test of an installed packed tool (`-Lurp <tool>/lurp` (`lurp.exe` on Windows)). Runs every CLI mode and every MCP tool against `tests/Fixtures/Smoke`, then kills stdin mid-`lurp_index` and checks the next index recovers. It also round-trips `Café — Δ` through the MCP pipe, checks that `serve`'s stderr is drained past 16 KB, and (on Windows only) stops `serve` mid-index and checks that a restart and the output-directory deletion succeed; each step has a time limit. The smoke renders `MODEL_VIEW.html` from the Smoke index and from a copy with no edges. Needs Python 3. Use `-SkipKillTest` to skip the repo index and recovery check.
- `smoke/runtime-only-smoke.ps1`: same packed tool, run with `DOTNET_ROOT`/`PATH` pointed at a runtime-only .NET install. Read modes must work and `--mode=index` must exit 2 with the diagnosed "requires a .NET SDK" message.
- `smoke/snapshot-state.py`: prints `{failed, incomplete_unpruned}` snapshot counts for one `index.db`; used by the smoke script.
- `model-view/generate.py`: regenerates one model-view page (`docs/MODEL_VIEW*.html`) from one index (a full index from `--solution` into an empty `--work-dir`, or a render from an existing `--db` and `--index-log`). `model-view/pages.json` lists the published pages, and each listed page gets a switcher that links every listed page; `--template` names another page for its styles and `--out` writes a trial page. Index a clean clone at the commit that the README names, so the footer does not report uncommitted changes; the page takes the repository name from the clone's `origin` remote, so clone from GitHub or set `origin` to the GitHub URL. Restore the solution first (`dotnet restore`). The eNoteV2 page uses the commit in `parity/targets.json`; the CleanArchitecture page uses jasontaylordev/CleanArchitecture at `cee5565`; the Lurp page uses a clone of this repository at the commit that the README names.

  ```bash
  dotnet build src/Lurp.csproj -c Release
  python scripts/model-view/generate.py --lurp src/bin/Release/net10.0/Lurp --solution <eNoteV2>/eNote/eNote.sln --work-dir <empty folder> --out docs/MODEL_VIEW.html
  python scripts/model-view/generate.py --lurp src/bin/Release/net10.0/Lurp --solution <CleanArchitecture>/CleanArchitecture.slnx --work-dir <empty folder> --out docs/MODEL_VIEW_CLEAN_ARCHITECTURE.html
  python scripts/model-view/generate.py --lurp src/bin/Release/net10.0/Lurp --solution <Lurp clone>/Lurp.slnx --work-dir <empty folder> --out docs/MODEL_VIEW_LURP.html
  ```
- `perf/gen/`: deterministic generator of synthetic C# solutions for performance measurement. The same `--size`, `--out` and `--seed` always write byte-identical files; see [scripts/perf/README.md](perf/README.md).

  ```bash
  dotnet run --project scripts/perf/gen -c Release -- --size=<1|4|16> --out=<outside-repo-dir>
  ```
- `perf/harness/`: performance measurement harness over a generated fixture or a solution, recording wall time and peak working set (put `--work` and `--out` outside all Lurp checkouts). Command lines, JSON schema, exit codes, peak-measurement limits and the `--evaluate` growth gate: [scripts/perf/README.md](perf/README.md).

  ```powershell
  dotnet run --project scripts/perf/harness -c Release -- --fixture=<generated dir> --work=<outside-repo-dir> --out=<result.json> --runs=5 --warmup=1
  ```
