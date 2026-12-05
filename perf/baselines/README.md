# perf/baselines/

Committed perf baselines for the baseline gate in `real-parity.yml`, one file per runner OS
(`<ImageOS>.json`). Each file is a harness result file: the `enotev2.json` from a
`real-parity.yml` `perf-enotev2-<OS>` artifact, reviewed before it is committed.

The gate, its runner-label pins, its comparison rules, and its tool version warnings are in
[scripts/perf/README.md](../../scripts/perf/README.md#baseline-gate). For the byte values,
the schema 1 range, and the whole-MiB display value, see
[Peak working set](../../scripts/perf/README.md#peak-working-set).

Put each baseline refresh in its own reviewed commit.

For a baseline refresh, dispatch `real-parity.yml` with `-f measure_only=true`. Both runner
legs still run R1, integrity, recall, and performance measurement. The workflow skips the
baseline comparison, commit status, and attestation, so the run cannot qualify a release.
Use a dispatch ref with a SHA outside `main` to keep its job checks off `main`. Set `sha` to
the `main` commit that provides the CI package. Download `enotev2.json` from each
`perf-enotev2-<OS>` artifact.

Before accepting either artifact, check the runner and solution pin.
Require schema 2 and valid byte samples for every measured operation. To check the hard caps
on all candidate operations, pass the same artifact path to `--baseline` and `--candidate`.
Expect exit 1 with the self-check as the only failure. Review the time warnings. Stop on any
other failure. Run real parity again with the reviewed baselines. The release still requires
a passing gate on that commit.
