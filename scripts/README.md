# scripts/

- `r1-compare/`: the R1 comparison. It calls the same snapshot comparison as the parity tests.
- `r1-verify-enote.sh`: eleven-cycle incremental convergence gate for eNoteV2. It first stops when the solution directory is not at the eNoteV2 commit that `parity/targets.json` pins, or has uncommitted changes (needs `jq`; set `R1_ALLOW_UNPINNED=1` for a copy without `.git`). It restores its copy of the solution, fails when an index run reports unrestored projects, and compares the incremental index with a full index after every cycle. Runs the local Debug build by default; set `LURP_CMD` to run the packed tool instead (`LURP_CMD='/c/tools/lurp/lurp.exe'`).
- `ci/`: CI helper PowerShell module and its tests (`LurpCi.psm1`, `LurpCi.Tests.ps1`).
- `parity/`: real-parity harness projects — `gate/` (console gate), `oracle-b/` (independent symbol oracle), `shared/` (MCP stdio client and sampling fixtures).
- `smoke/packed-tool-smoke.ps1`: smoke test of an installed packed tool (`-Lurp <tool>/lurp` (`lurp.exe` on Windows)). Runs every CLI mode and every MCP tool against `tests/Fixtures/Smoke`, then kills stdin mid-`lurp_index` and checks the next index recovers. It also round-trips `Café — Δ` through the MCP pipe, checks that `serve`'s stderr is drained past 16 KB, and (on Windows only) stops `serve` mid-index and checks that a restart and the output-directory deletion succeed; each step has a time limit. The smoke renders `MODEL_VIEW.html` from the Smoke index and from a copy with no edges. Needs Python 3. Use `-SkipKillTest` to skip the repo index and recovery check.
- `smoke/runtime-only-smoke.ps1`: same packed tool, run with `DOTNET_ROOT`/`PATH` pointed at a runtime-only .NET install. Read modes must work and `--mode=index` must exit 2 with the diagnosed "requires a .NET SDK" message.
- `smoke/snapshot-state.py`: prints `{failed, incomplete_unpruned}` snapshot counts for one `index.db`; used by the smoke script.
- `model-view/generate.py`: regenerates `docs/MODEL_VIEW.html` from one index. The evidence ladder comes from section 4.2 of [ARCHITECTURE.md](../docs/ARCHITECTURE.md). Python 3 standard library only. With `--solution`, it runs a full index into an empty `--work-dir` and renders the page; with `--db` and `--index-log`, it renders from an index you already have. The page styles come from the first `<style>` block of the current page. Restore the solution first (`dotnet restore`); the script stops when Lurp reports an unrestored project. For a trial run, pass a scratch file to `--out`. On Windows, the executable is `Lurp.exe`.

  ```bash
  dotnet build src/Lurp.csproj -c Release
  python scripts/model-view/generate.py --lurp src/bin/Release/net10.0/Lurp --solution <eNoteV2>/eNote/eNote.sln --work-dir <empty folder> --out docs/MODEL_VIEW.html
  ```
- `perf/gen/`: deterministic generator of synthetic C# solutions for performance measurement. `--size=<1|4|16>` (5, 20, or 80 projects; 50 `.cs` files each) and `--out=<dir>` are required; `--seed=<int>` defaults to 1. `--out` must be outside the Lurp repository; the generator refuses an in-repo path and never deletes. The same size and seed always write byte-identical files. The generator refuses a marked directory if the manifest is unreadable or its size or seed differs.

  ```bash
  dotnet run --project scripts/perf/gen -c Release -- --size=<1|4|16> --out=<outside-repo-dir>
  ```
- `perf/harness/`: performance measurement harness. Runs the tool under test as a child process and records wall time, exact peak working set bytes and the index-time `peak_working_set_bytes` metric for full/incremental index, edit, impact, context, search/grep/find-symbol, diff, freshness, dead-candidate and MCP `lurp_status` runs. The reports show MiB. With `--evaluate` it checks the 4x/16x growth gate. With `--baseline` and `--candidate` it checks a result file against `perf/baselines/<ImageOS>.json`. A fixture run may edit a generated tree (`.lurp-perf-gen` marker only); a `--solution` run never edits and says so. Put `--work` and `--out` outside all Lurp checkouts. The harness returns 0 for success, 1 for a failed run or gate, 2 for a usage or data error, and 3 for a harness defect. Tool resolution: `--lurp-cmd`, else `LURP_CMD`, else the local Release build. Command lines, JSON schema and peak-measurement limits: `scripts/perf/README.md`.

  ```powershell
  dotnet run --project scripts/perf/harness -c Release -- --fixture=<generated dir> --work=<outside-repo-dir> --out=<result.json> --runs=5 --warmup=1
  ```
