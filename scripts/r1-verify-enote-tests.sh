#!/usr/bin/env bash
set -euo pipefail

ARCHIVE="${1:?Usage: $0 <pin.tar.gz> [case]}"
CASE="${2:-all}"
SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
DRIVER="$SCRIPT_DIR/r1-verify-enote.sh"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"

if grep -q -- '--timing' "$DRIVER"; then
    NEW_DRIVER=1
else
    NEW_DRIVER=0
fi

if [[ ! -f "$ARCHIVE" || -d "$ARCHIVE" ]]; then
    echo "TEST FAIL: archive is missing or not a regular file: $ARCHIVE" >&2
    exit 1
fi

TESTS_ROOT="$(mktemp -d "${TMPDIR:-/var/tmp}/r1-tests.XXXXXXXX")"
trap 'rm -rf "$TESTS_ROOT"' EXIT
TOOLS="$TESTS_ROOT/tools"
mkdir -p "$TOOLS/bin"
OBSERVER_DLL="$TOOLS/observer.dll"
printf 'observer\n' > "$OBSERVER_DLL"
chmod 755 "$OBSERVER_DLL"

write_checker() {
    cat > "$TOOLS/checker.py" <<'PY'
import hashlib
import json
import os
import re
import shutil
import sqlite3
import sys
import tarfile
import urllib.parse

EXPECTED_PIN = "4ba9901a527b12978d3d86996026ce16fe2475e1"
EXPECTED_DIGEST = "b61e857700035262e405be32fb2cda1f93567075e1bc4ededa4fb6150db02fe8"


def fail(message):
    print("TEST FAIL: " + message, file=sys.stderr)
    sys.exit(1)


def sha_file(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        while True:
            chunk = f.read(1 << 20)
            if not chunk:
                break
            h.update(chunk)
    return h.hexdigest()


def read_jsonl(path):
    if not os.path.isfile(path):
        fail("missing file " + path)
    with open(path, "r", encoding="utf-8") as f:
        return [json.loads(line) for line in f if line.strip()]


def open_ro(path):
    uri = "file:" + urllib.parse.quote(os.path.abspath(path), safe="/") + "?mode=ro&immutable=1"
    return sqlite3.connect(uri, uri=True)


def cmd_make_seed(args):
    path = args[0]
    if os.path.exists(path):
        os.remove(path)
    conn = sqlite3.connect(path)
    conn.executescript("""
        CREATE TABLE workspaces (workspace_id TEXT PRIMARY KEY, git_root TEXT NOT NULL, solution_path TEXT NOT NULL);
        CREATE TABLE snapshots (snapshot_id TEXT PRIMARY KEY, workspace_id TEXT NOT NULL, built_at_utc TEXT NOT NULL, selected_at_utc TEXT, status TEXT NOT NULL, build_strategy TEXT NOT NULL, previous_snapshot_id TEXT);
        CREATE TABLE snapshot_timings (snapshot_id TEXT NOT NULL, step_name TEXT NOT NULL, elapsed_ms INTEGER NOT NULL, created_at_utc TEXT NOT NULL);
        CREATE TABLE projects (project_id INTEGER PRIMARY KEY AUTOINCREMENT, snapshot_id TEXT NOT NULL, name TEXT NOT NULL, target_framework TEXT);
        CREATE TABLE project_references (project_id INTEGER NOT NULL, referenced_project_name TEXT NOT NULL);
        CREATE TABLE documents (document_id TEXT PRIMARY KEY, relative_path TEXT NOT NULL);
        CREATE TABLE document_versions (document_version_id TEXT PRIMARY KEY, document_id TEXT NOT NULL, content_hash TEXT NOT NULL, content BLOB, encoding TEXT, byte_count INTEGER);
        CREATE TABLE snapshot_documents (snapshot_id TEXT NOT NULL, document_version_id TEXT NOT NULL);
        CREATE TABLE bloat (x BLOB);
    """)
    conn.execute("INSERT INTO workspaces VALUES ('W1', '/tmp/eNote', '/tmp/eNote/eNote.sln')")
    conn.execute("INSERT INTO snapshots VALUES ('S-INIT', 'W1', '2020-01-01T00:00:00Z', '2020-01-01T00:00:00Z', 'complete', 'full', NULL)")
    conn.execute("INSERT INTO snapshot_timings VALUES ('S-INIT', 'test', 1, '2020-01-01T00:00:00Z')")
    p1 = conn.execute("INSERT INTO projects(snapshot_id, name, target_framework) VALUES ('S-INIT', 'P1', 'net10.0')").lastrowid
    p2 = conn.execute("INSERT INTO projects(snapshot_id, name, target_framework) VALUES ('S-INIT', 'P2', 'net10.0')").lastrowid
    conn.execute("INSERT INTO project_references VALUES (?, 'P1')", (p2,))
    docs = [("D1", "a/A.cs"), ("D2", "b/B.cs"), ("D3", "b/C.cs")]
    for doc_id, rel in docs:
        conn.execute("INSERT INTO documents VALUES (?, ?)", (doc_id, rel))
        version = "V-" + doc_id
        conn.execute("INSERT INTO document_versions VALUES (?, ?, ?, ?, 'utf-8', ?)", (version, doc_id, sha_file.__name__, b"x", 1))
        conn.execute("INSERT INTO snapshot_documents VALUES ('S-INIT', ?)", (version,))
    for i in range(120):
        conn.execute("INSERT INTO bloat VALUES (?)", (b"x" * 2500,))
    conn.commit()
    conn.execute("DELETE FROM bloat")
    conn.commit()
    conn.close()
    conn = open_ro(path)
    freelist = conn.execute("PRAGMA freelist_count").fetchone()[0]
    conn.close()
    if freelist <= 0:
        fail("seed did not create a nonzero freelist")


def cmd_extract_valid(args):
    archive, dest_root = args
    with tarfile.open(archive, "r:gz") as tar:
        comment = tar.pax_headers.get("comment")
        if comment != EXPECTED_PIN:
            fail("archive PAX comment does not match expected pin")
        root = "eNoteV2-" + EXPECTED_PIN
        files = {}
        for member in tar.getmembers():
            norm = member.name.rstrip("/")
            if norm == root or not norm.startswith(root + "/"):
                continue
            if not member.isfile():
                continue
            rel = norm[len(root) + 1:]
            if rel.startswith("eNote/"):
                files[rel[len("eNote/"):]] = tar.extractfile(member).read()
        digest = hashlib.sha256()
        for rel in sorted(files, key=lambda s: s.encode("utf-8")):
            digest.update(rel.encode("utf-8"))
            digest.update(b"\0")
            digest.update(hashlib.sha256(files[rel]).digest())
        if digest.hexdigest() != EXPECTED_DIGEST:
            fail("archive digest differs from the recorded digest")
        base = os.path.join(dest_root, "eNote")
        os.makedirs(base, exist_ok=True)
        for rel, data in files.items():
            path = os.path.join(base, rel)
            os.makedirs(os.path.dirname(path), exist_ok=True)
            with open(path, "wb") as f:
                f.write(data)


def cmd_tamper_archive(args):
    archive, out, mode = args
    if mode == "crc":
        with open(archive, "rb") as f:
            data = f.read()
        with open(out, "wb") as f:
            f.write(data[:-1000])
        return
    if mode == "content":
        with tarfile.open(archive, "r:gz") as src:
            members = src.getmembers()
            with tarfile.open(out, "w:gz", pax_headers={"comment": EXPECTED_PIN}) as dst:
                for member in members:
                    if member.isfile():
                        data = bytearray(src.extractfile(member).read())
                        if member.name.endswith("eNote/eNote.sln") and data:
                            data[0] = (data[0] + 1) % 256
                        import io
                        info = tarfile.TarInfo(member.name)
                        info.size = len(data)
                        info.mode = member.mode
                        info.mtime = 0
                        dst.addfile(info, io.BytesIO(bytes(data)))
                    elif member.isdir():
                        info = tarfile.TarInfo(member.name)
                        info.type = tarfile.DIRTYPE
                        info.mode = member.mode
                        dst.addfile(info)
        return
    fail("unknown tamper mode " + mode)


def cmd_targets_variant(args):
    base, out, mode = args
    with open(base, "r", encoding="utf-8") as f:
        data = json.load(f)
    entry = data["solutions"][0]
    if mode == "wrong-pin":
        entry["sha"] = "0" * 40
    elif mode == "no-entry":
        data["solutions"] = []
    elif mode == "missing-solution":
        entry.pop("solution", None)
    elif mode == "malformed":
        with open(out, "w", encoding="utf-8") as f:
            f.write("{ not json\n")
        return
    else:
        fail("unknown targets mode " + mode)
    with open(out, "w", encoding="utf-8") as f:
        json.dump(data, f)


def cmd_no_events(args):
    events_path, forbidden = args[0], set(args[1:])
    events = read_jsonl(events_path) if os.path.isfile(events_path) else []
    bad = [e for e in events if e.get("kind") in forbidden]
    if bad:
        fail("events occurred before refusal: " + repr([e.get("kind") for e in bad]))


def event_map(events):
    result = {}
    for event in events:
        if event.get("kind") == "lurp":
            output = event.get("output_dir")
            if output:
                result[os.path.abspath(output)] = event
    return result


def check_pair_event_readiness(events):
    for event in events:
        if event.get("kind") != "lurp":
            continue
        output = event.get("output_dir", "")
        if event.get("strategy_arg") == "full" and not event.get("pre_index_exists"):
            if "/refs/" not in output and "/initial-full" not in output and "initial-full" not in output:
                fail("full run started from an empty output directory instead of a pre-edit seed copy: " + output)


def cmd_check_same_seed(args):
    phase_root, events_path = args
    events = read_jsonl(events_path)
    check_pair_event_readiness(events)
    pre = read_jsonl(os.path.join(phase_root, "pre_edits.jsonl"))
    edits = read_jsonl(os.path.join(phase_root, "edits.jsonl"))
    runs = read_jsonl(os.path.join(phase_root, "runs.jsonl"))
    pairs = read_jsonl(os.path.join(phase_root, "pairs.jsonl"))
    live_pre = [row for row in pre if row["history"] == "live"]
    if sorted(row["cycle"] for row in live_pre) != list(range(1, 12)):
        fail("missing pre-edit records for every live cycle")
    for row in live_pre:
        labels = row["copy_labels"]
        if len(labels) != 9:
            fail("expected nine pre-edit copies per history and cycle")
        hashes = row["hashes"]
        if set(hashes.keys()) != set(["seed"] + labels):
            fail("pre-edit hash record does not cover seed and nine copies")
        if len(set(hashes.values())) != 1 or hashes["seed"] != row["seed_hash"]:
            fail("pre-edit copy hashes are not all equal to the seed hash")
        inodes = row["inodes"]
        if len(set(inodes.values())) != 10:
            fail("pre-edit seed and copies do not have ten independent inodes")
        if any(os.path.islink(path) for path in row["copy_paths"].values()):
            fail("pre-edit copy path is a link")
    if len(live_pre) != 11 or len(edits) < 11:
        fail("missing per-cycle edit records")
    if len(runs) != 88 or len(pairs) != 44:
        fail("expected 88 timed runs and 44 pairs for baseline")
    emap = event_map(events)
    solution_paths = set()
    for row in runs:
        output = os.path.dirname(row["copy_path"])
        event = emap.get(os.path.abspath(output))
        if event is None:
            fail("no command invocation recorded for timed run " + row["run_id"])
        if not event.get("pre_index_exists"):
            fail("timed run did not start from a pre-edit seed copy: " + row["run_id"])
        if event.get("pre_index_sha256") != row["seed_hash"]:
            fail("pre-run copy bytes differ from recorded seed hash for " + row["run_id"])
        if row["copy_hash"] != row["seed_hash"]:
            fail("timed copy hash differs from seed hash for " + row["run_id"])
        argv = event.get("argv", [])
        flags = [a for a in argv if a.startswith("--")]
        required = ["--mode=index", "--solution=" + event.get("solution", ""), "--output-dir=" + event.get("output_dir", ""), "--strategy=" + row["side"]]
        for flag in required:
            if flag not in argv:
                fail("timed run is missing argument " + flag + " for " + row["run_id"])
        if any(a == "--force" or a.startswith("--skip-") for a in argv):
            fail("timed run carries a forbidden flag for " + row["run_id"])
        solution_paths.add(event.get("solution"))
    if len(solution_paths) != 1:
        fail("timed runs used more than one solution path")
    live_edits = [row for row in edits if row["history"] == "live"]
    if sorted(row["cycle"] for row in live_edits) != list(range(1, 12)):
        fail("missing edit records for every live cycle")
    by_cycle = {}
    for row in runs:
        by_cycle.setdefault(row["cycle"], set()).add(row["edit_hash"])
    if any(len(values) != 1 for values in by_cycle.values()):
        fail("edited input hash differs across runs in one cycle")
    if len(set(next(iter(v)) for v in by_cycle.values())) < 2:
        fail("edit hash did not change across cycles")
    live_pre_by_cycle = {row["cycle"]: row for row in live_pre}
    run_by_key = {(row["history"], row["cycle"], row["pair"], row["side"]): row for row in runs}
    for cycle in range(1, 12):
        ref_dir = os.path.join(phase_root, "refs", "cycle-%02d" % cycle, "full")
        ref_events = [e for e in events if e.get("kind") == "lurp" and os.path.abspath(e.get("output_dir", "")) == os.path.abspath(ref_dir)]
        if len(ref_events) != 1:
            fail("expected one fresh full reference run for cycle " + str(cycle))
        if ref_events[0].get("pre_files"):
            fail("reference full directory was not empty before cycle " + str(cycle))
    for cycle in range(2, 12):
        previous_inc = run_by_key[("live", cycle - 1, 1, "incremental")]
        previous_full = run_by_key[("live", cycle - 1, 1, "full")]
        inc_event = emap[os.path.abspath(os.path.dirname(previous_inc["copy_path"]))]
        full_event = emap[os.path.abspath(os.path.dirname(previous_full["copy_path"]))]
        if live_pre_by_cycle[cycle]["seed_hash"] != inc_event["post_index_sha256"]:
            fail("next live seed is not the previous live pair 1 incremental result")
        if live_pre_by_cycle[cycle]["seed_hash"] == full_event["post_index_sha256"]:
            fail("next live seed came from the full side")
        if len({inc_event["post_index_sha256"], full_event["post_index_sha256"]}) < 2:
            fail("full and incremental sides did not produce distinct sentinels")


def cmd_check_both_mode_rows(args):
    phase_root, events_path = args
    events = read_jsonl(events_path)
    runs = read_jsonl(os.path.join(phase_root, "runs.jsonl"))
    pairs = read_jsonl(os.path.join(phase_root, "pairs.jsonl"))
    emap = event_map(events)
    run_by_id = {row["run_id"]: row for row in runs}
    if len(pairs) != 44:
        fail("expected 44 pair rows")
    any_freelist = False
    for row in pairs:
        if row["incremental_elapsed_ms"] <= 0 or row["full_elapsed_ms"] <= 0:
            fail("nonpositive elapsed reading in pair row")
        if row["difference_ms"] != row["incremental_elapsed_ms"] - row["full_elapsed_ms"]:
            fail("signed elapsed subtraction differs in pair row")
        for side in ("incremental", "full"):
            run = run_by_id[row[side + "_run_id"]]
            event = emap.get(os.path.abspath(os.path.dirname(run["copy_path"])))
            if event is None:
                fail("missing run event for independent database check")
            if event["post_db_bytes"] != row[side + "_db_bytes"]:
                fail("recorded database bytes differ from the closed file")
            if event["post_freelist_count"] != row[side + "_freelist_count"]:
                fail("recorded freelist count differs from the closed file")
            if event["post_page_size"] != row[side + "_page_size"]:
                fail("recorded page size differs from the closed file")
            if event["post_freelist_count"] > 0:
                any_freelist = True
    if not any_freelist:
        fail("fixture produced no nonzero freelist count")


def cmd_check_eleven_clean(args):
    phase_root, events_path, run_log = args
    events = read_jsonl(events_path)
    comparisons = read_jsonl(os.path.join(phase_root, "comparisons.jsonl"))
    primary = [row for row in comparisons if row["kind"] == "primary"]
    auxiliary = [row for row in comparisons if row["kind"] == "auxiliary"]
    if [row["cycle"] for row in primary] != list(range(1, 12)):
        fail("primary comparisons are not ordered cycles 1 through 11")
    if len(primary) != 11 or any(not row["equal"] or row["result_code"] != 0 for row in primary):
        fail("primary comparisons did not all succeed")
    if len(auxiliary) != 77 or any(not row["equal"] or row["result_code"] != 0 for row in auxiliary):
        fail("auxiliary comparisons did not all succeed or are miscounted")
    for row in primary:
        if row["history"] != "live" or row["pair"] != 1 or row["side"] != "incremental":
            fail("primary comparison is not the live pair 1 incremental result")
        if not os.path.isfile(row["log_path"]) or "PASS" not in open(row["log_path"], encoding="utf-8", errors="replace").read():
            fail("primary comparison log lacks a success line")
    ref_dirs = set()
    for cycle in range(1, 12):
        ref_dir = os.path.join(phase_root, "refs", "cycle-%02d" % cycle, "full")
        ref_events = [e for e in events if e.get("kind") == "lurp" and os.path.abspath(e.get("output_dir", "")) == os.path.abspath(ref_dir)]
        if len(ref_events) != 1 or ref_events[0].get("pre_files"):
            fail("fresh full reference directory is not separate and empty for cycle " + str(cycle))
        ref_dirs.add(os.path.abspath(ref_dir))
    if len(ref_dirs) != 11:
        fail("reference directories are not distinct across cycles")
    text = open(run_log, encoding="utf-8", errors="replace").read()
    if text.count("=== R1-eNote COMPLETE (11/11 cycles matched) ===") != 1:
        fail("success banner count is not one in " + run_log)


def cmd_check_pair_schedule(args):
    phase_root, events_path = args
    events = read_jsonl(events_path)
    runs = read_jsonl(os.path.join(phase_root, "runs.jsonl"))
    pairs = read_jsonl(os.path.join(phase_root, "pairs.jsonl"))
    expected = [(1, "incremental"), (1, "full"), (2, "full"), (2, "incremental"), (3, "full"), (3, "incremental"), (4, "incremental"), (4, "full")]
    for cycle in range(1, 12):
        rows = [row for row in runs if row["history"] == "live" and row["cycle"] == cycle]
        rows.sort(key=lambda row: row["position"])
        got = [(row["pair"], row["side"]) for row in rows]
        if got != expected:
            fail("unexpected run order for cycle " + str(cycle) + ": " + repr(got))
        if len({row["copy_path"] for row in rows}) != 8:
            fail("runs did not each use their own pre-edit copy in cycle " + str(cycle))
        cycle_events = [e for e in events if e.get("kind") == "lurp" and "/cycle-%02d/" % cycle in e.get("output_dir", "") and "/history-live/pair-" in e.get("output_dir", "")]
        got_order = [(int(re.search(r"pair-(\d+)-", e["output_dir"]).group(1)), "incremental" if "-incremental" in e["output_dir"] else "full") for e in cycle_events]
        if got_order != expected:
            fail("recorded invocation order differs for cycle " + str(cycle))
    for row in pairs:
        should = bool(row["history"] == "live" and row["pair"] == 1)
        if row["carries_chain"] != should:
            fail("wrong pair carries the chain in cycle " + str(row["cycle"]))


def cmd_check_replay(args):
    baseline_root, optimized_root, events_path, baseline_manifest = args
    events = read_jsonl(events_path)
    with open(baseline_manifest, "r", encoding="utf-8") as f:
        manifest = json.load(f)
    if set(manifest.keys()) != set("cycle-%02d.db" % n for n in range(1, 12)):
        fail("baseline seed manifest does not contain eleven cycle hashes")
    pre = read_jsonl(os.path.join(optimized_root, "pre_edits.jsonl"))
    runs = read_jsonl(os.path.join(optimized_root, "runs.jsonl"))
    pairs = read_jsonl(os.path.join(optimized_root, "pairs.jsonl"))
    if len(pre) != 22:
        fail("optimized phase did not record both histories for every cycle")
    if len(runs) != 176 or len(pairs) != 88:
        fail("optimized phase did not record two full histories")
    live_pre = {row["cycle"]: row for row in pre if row["history"] == "live"}
    replay_pre = {row["cycle"]: row for row in pre if row["history"] == "replay"}
    if sorted(live_pre) != list(range(1, 12)) or sorted(replay_pre) != list(range(1, 12)):
        fail("missing live or replay pre-edit rows")
    emap = event_map(events)
    run_by_key = {(row["history"], row["cycle"], row["pair"], row["side"]): row for row in runs}
    for cycle in range(1, 12):
        expected_key = "cycle-%02d.db" % cycle
        if replay_pre[cycle]["seed_source"] != "baseline_seed_cycle_%d" % cycle:
            fail("replay history did not record baseline seed source for cycle " + str(cycle))
        if replay_pre[cycle]["seed_hash"] != manifest[expected_key]:
            fail("replay seed hash differs from baseline manifest in cycle " + str(cycle))
    if live_pre[1]["seed_source"] != "initial_full":
        fail("live cycle 1 did not start from its own initial full build")
    for cycle in range(2, 12):
        previous_inc = run_by_key[("live", cycle - 1, 1, "incremental")]
        previous_replay = run_by_key[("replay", cycle - 1, 1, "incremental")]
        inc_event = emap[os.path.abspath(os.path.dirname(previous_inc["copy_path"]))]
        replay_event = emap[os.path.abspath(os.path.dirname(previous_replay["copy_path"]))]
        if live_pre[cycle]["seed_source"] != "live_pair1_incremental_cycle_%d" % (cycle - 1):
            fail("live carry source is wrong in cycle " + str(cycle))
        if live_pre[cycle]["seed_hash"] != inc_event["post_index_sha256"]:
            fail("live chain did not carry the previous live pair 1 incremental result")
        if live_pre[cycle]["seed_hash"] == replay_event["post_index_sha256"]:
            fail("live chain carried a replay result in cycle " + str(cycle))
        if replay_pre[cycle]["seed_hash"] == replay_event["post_index_sha256"]:
            fail("replay chain carried its own previous result in cycle " + str(cycle))
    if len({row["edit_hash"] for row in runs if row["cycle"] == 3}) > 1:
        fail("live and replay histories used different edited inputs in cycle 3")


def cmd_check_observer(args):
    phase_root, events_path = args
    events = read_jsonl(events_path)
    runs = read_jsonl(os.path.join(phase_root, "runs.jsonl"))
    pre = read_jsonl(os.path.join(phase_root, "pre_edits.jsonl"))
    scopes = read_jsonl(os.path.join(phase_root, "scope.jsonl"))
    pre_by = {(row["history"], row["cycle"]): row for row in pre}
    observer_events = []
    for idx, event in enumerate(events):
        if event.get("kind") == "observer":
            scope = event.get("r1_scope_file") or ""
            match = re.search(r"cycle-(\d+)-(live|replay)\.json$", scope)
            if not match:
                fail("observer event has no cycle/history scope path")
            observer_events.append((idx, int(match.group(1)), match.group(2), event))
        else:
            if event.get("r1_scope_file_present"):
                fail("non-observer child received R1_SCOPE_FILE")
    keys = [(cycle, history) for _, cycle, history, _ in observer_events]
    expected_keys = [(cycle, history) for history in ("live", "replay") for cycle in range(1, 12)]
    if sorted(keys) != sorted(expected_keys):
        fail("expected one observer run for every history and cycle")
    run_outputs = {os.path.abspath(os.path.dirname(row["copy_path"])) for row in runs}
    for idx, cycle, history, event in observer_events:
        output = os.path.abspath(event["output_dir"])
        if "/history-%s/observer" % history not in output:
            fail("observer did not run on the reserved copy")
        if output in run_outputs:
            fail("observer output directory is used by a timed run")
        if event.get("pre_index_sha256") != pre_by[(history, cycle)]["seed_hash"]:
            fail("reserved observer copy differs from the pre-edit seed")
        for pair_idx, other in enumerate(events):
            if other.get("kind") == "lurp" and "/history-%s/pair-" % history in other.get("output_dir", "") and "/cycle-%02d/" % cycle in other.get("output_dir", ""):
                if pair_idx > idx:
                    fail("observer ran before its history's pairs finished")
    if len(scopes) != 22:
        fail("expected 22 observer scope rows")
    for row in scopes:
        if row["affected"] != len(row["affected_paths"]) or row["current"] != len(row["current_paths"]):
            fail("scope counts disagree with path lists")
        if row["affected"] > row["current"] or row["current"] <= 0:
            fail("scope counts are invalid")
        if row["share"] != "%d/%d" % (row["affected"], row["current"]):
            fail("scope share string is not exact A/N")
    timing_text = open(os.path.join(phase_root, "runs.jsonl"), encoding="utf-8").read() + open(os.path.join(phase_root, "pairs.jsonl"), encoding="utf-8").read()
    if "OBSERVER-SENTINEL" in timing_text:
        fail("observer output entered timing rows")
    scope_text = open(os.path.join(phase_root, "scope.jsonl"), encoding="utf-8").read()
    if "OBSERVER-SENTINEL" in scope_text:
        fail("observer stdout entered scope rows")
    logs = os.listdir(os.path.join(phase_root, "observer-logs"))
    if not any("OBSERVER-SENTINEL" in open(os.path.join(phase_root, "observer-logs", name), encoding="utf-8", errors="replace").read() for name in logs):
        fail("observer sentinel was not captured in observer logs")


def cmd_check_comment_only(args):
    captured, valid = args
    rel = "eNote.Application/Features/Rentals/ReferenceData/IReferenceCrudService.cs"
    cap_file = os.path.join(captured, rel)
    src_file = os.path.join(valid, rel)
    cap_bytes = open(cap_file, "rb").read()
    src_bytes = open(src_file, "rb").read()
    if not cap_bytes.endswith(b"\n"):
        fail("captured interface file does not end with a newline")
    if not src_bytes.endswith(b"\n"):
        fail("valid interface file does not end with a newline")
    needle = b"Task<TDto> GetByIdAsync(int id, CancellationToken cancellationToken = default);"
    src_lines = src_bytes.split(b"\n")
    cap_lines = cap_bytes.split(b"\n")
    matches = [i for i, line in enumerate(src_lines) if line.lstrip(b" \t").rstrip(b"\r") == needle]
    if len(matches) != 1:
        fail("valid interface file does not contain exactly one declaration")
    index = matches[0]
    line = src_lines[index]
    indent = line[:len(line) - len(line.lstrip(b" \t"))]
    cr = b"\r" if line.endswith(b"\r") else b""
    expected = src_lines[:index] + [indent + b"/// <summary>Retrieves a single entity by its unique identifier.</summary>" + cr] + src_lines[index:]
    if b"\n".join(expected) != cap_bytes:
        fail("captured edited interface differs from the independent expected insertion")
    if cap_lines[index + 1].lstrip(b" \t").rstrip(b"\r") != needle:
        fail("declaration line is not immediately below the inserted summary")
    if cap_bytes.replace(indent + b"/// <summary>Retrieves a single entity by its unique identifier.</summary>" + cr + b"\n", b"", 1) != src_bytes:
        fail("removing the inserted line does not reproduce the original file bytes")
    src_paths = set()
    cap_paths = set()
    for root, dirs, files in os.walk(valid):
        dirs[:] = [d for d in dirs if d not in ("bin", "obj", ".git")]
        for name in files:
            src_paths.add(os.path.relpath(os.path.join(root, name), valid))
    for root, dirs, files in os.walk(captured):
        dirs[:] = [d for d in dirs if d not in ("bin", "obj", ".git")]
        for name in files:
            cap_paths.add(os.path.relpath(os.path.join(root, name), captured))
    if src_paths != cap_paths:
        fail("captured tree inventory differs from the valid tree")
    for path in src_paths:
        a = open(os.path.join(valid, path), "rb").read()
        b = open(os.path.join(captured, path), "rb").read()
        if path == rel:
            if a == b:
                fail("interface file did not change")
        elif a != b:
            fail("edit changed another file: " + path)


def cmd_check_capture_exists(args):
    if not os.path.isdir(args[0]):
        fail("first incremental run did not capture an edited tree")


def main():
    if len(sys.argv) < 2:
        fail("checker subcommand required")
    command = sys.argv[1]
    args = sys.argv[2:]
    if command == "make-seed":
        cmd_make_seed(args)
    elif command == "extract-valid":
        cmd_extract_valid(args)
    elif command == "tamper-archive":
        cmd_tamper_archive(args)
    elif command == "targets-variant":
        cmd_targets_variant(args)
    elif command == "no-events":
        cmd_no_events(args)
    elif command == "check-same-seed":
        cmd_check_same_seed(args)
    elif command == "check-both-mode-rows":
        cmd_check_both_mode_rows(args)
    elif command == "check-eleven-clean":
        cmd_check_eleven_clean(args)
    elif command == "check-pair-schedule":
        cmd_check_pair_schedule(args)
    elif command == "check-replay":
        cmd_check_replay(args)
    elif command == "check-observer":
        cmd_check_observer(args)
    elif command == "check-comment-only":
        cmd_check_comment_only(args)
    elif command == "check-capture-exists":
        cmd_check_capture_exists(args)
    else:
        fail("unknown checker subcommand " + command)


if __name__ == "__main__":
    main()
PY
    cat > "$TOOLS/fake_lurp.py" <<'PY'
import hashlib
import json
import os
import sqlite3
import sys
import time
import urllib.parse

args = sys.argv[1:]
via = os.environ.get("FAKE_VIA", "lurp")


def getarg(prefix):
    for arg in args:
        if arg.startswith(prefix + "="):
            return arg[len(prefix) + 1:]
    return None


def sha_file(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        while True:
            chunk = f.read(1 << 20)
            if not chunk:
                break
            h.update(chunk)
    return h.hexdigest()


def record(event):
    with open(os.environ["FAKE_EVENT_LOG"], "a", encoding="utf-8") as f:
        f.write(json.dumps(event, sort_keys=True) + "\n")


def finish_event(event):
    record(event)


output_dir = getarg("--output-dir")
solution = getarg("--solution")
mode = getarg("--mode")
strategy_arg = getarg("--strategy")
strategy = strategy_arg or "incremental"
scope_env = os.environ.get("R1_SCOPE_FILE")
inject = os.environ.get("FAKE_INJECT", "")
pre_files = []
pre_exists = False
pre_sha = None
if output_dir and os.path.isdir(output_dir):
    pre_files = sorted(os.listdir(output_dir))
    db = os.path.join(output_dir, "index.db")
    if os.path.isfile(db):
        pre_exists = True
        pre_sha = sha_file(db)
if os.environ.get("FAKE_CAPTURE_FIRST_INCR") and strategy != "full" and solution:
    capture_root = os.environ.get("FAKE_CAPTURE_ROOT")
    if capture_root:
        marker = os.path.join(capture_root, ".captured")
        if not os.path.exists(marker):
            os.makedirs(capture_root, exist_ok=True)
            source_dir = os.path.dirname(solution)
            destination = os.path.join(capture_root, "first-incr")
            if os.path.exists(destination):
                import shutil
                shutil.rmtree(destination)
            for root, dirs, files in os.walk(source_dir):
                dirs[:] = [d for d in dirs if d not in ("bin", "obj", ".git")]
                rel = os.path.relpath(root, source_dir)
                target_dir = destination if rel == "." else os.path.join(destination, rel)
                os.makedirs(target_dir, exist_ok=True)
                for name in files:
                    with open(os.path.join(root, name), "rb") as src, open(os.path.join(target_dir, name), "wb") as dst:
                        dst.write(src.read())
            with open(marker, "w", encoding="utf-8") as f:
                f.write("captured\n")
base_event = {
    "kind": via,
    "argv": args,
    "mode": mode,
    "solution": solution,
    "output_dir": output_dir,
    "strategy_arg": strategy_arg,
    "strategy_requested": strategy,
    "pre_files": pre_files,
    "pre_index_exists": pre_exists,
    "pre_index_sha256": pre_sha,
    "r1_scope_file_present": scope_env is not None,
    "r1_scope_file": scope_env,
}
if inject == "fail" and "initial-full" not in (output_dir or ""):
    base_event["exit_status"] = 3
    finish_event(base_event)
    print("ERROR: injected index failure", file=sys.stderr)
    sys.exit(3)
if output_dir is None or solution is None:
    base_event["exit_status"] = 2
    finish_event(base_event)
    print("ERROR: missing arguments", file=sys.stderr)
    sys.exit(2)
os.makedirs(output_dir, exist_ok=True)
db_path = os.path.join(output_dir, "index.db")
if not os.path.exists(db_path):
    with open(os.environ["FAKE_SEED_TEMPLATE"], "rb") as src, open(db_path, "wb") as dst:
        dst.write(src.read())
apply_strategy = os.environ.get("FAKE_FORCE_STRATEGY") or strategy
conn = sqlite3.connect(db_path)
conn.row_factory = sqlite3.Row
previous = conn.execute("SELECT snapshot_id FROM snapshots ORDER BY rowid DESC LIMIT 1").fetchone()
prev_id = previous[0] if previous else None
count = conn.execute("SELECT COUNT(*) FROM snapshots").fetchone()[0]
tag = hashlib.sha1(output_dir.encode("utf-8")).hexdigest()[:10]
sid = "S-%s-%d-%s" % (apply_strategy[0].upper(), count + 1, tag)
prev_link = prev_id if apply_strategy == "incremental" else None
stamp = "2020-01-01T00:%02d:%02dZ" % (count // 60, count % 60)
conn.execute(
    "INSERT INTO snapshots(snapshot_id, workspace_id, built_at_utc, selected_at_utc, status, build_strategy, previous_snapshot_id) VALUES (?, 'W1', ?, ?, 'complete', ?, ?)",
    (sid, stamp, stamp, apply_strategy, prev_link))
conn.execute("INSERT INTO snapshot_timings VALUES (?, 'test', 1, ?)", (sid, stamp))
if prev_id is not None:
    old_projects = conn.execute("SELECT project_id, name, target_framework FROM projects WHERE snapshot_id = ? ORDER BY project_id", (prev_id,)).fetchall()
    idmap = {}
    for project in old_projects:
        new_id = conn.execute("INSERT INTO projects(snapshot_id, name, target_framework) VALUES (?, ?, ?)", (sid, project["name"], project["target_framework"])).lastrowid
        idmap[project["project_id"]] = new_id
    for old_id, new_id in idmap.items():
        for ref in conn.execute("SELECT referenced_project_name FROM project_references WHERE project_id = ?", (old_id,)).fetchall():
            conn.execute("INSERT INTO project_references VALUES (?, ?)", (new_id, ref["referenced_project_name"]))
    for doc in conn.execute("SELECT dv.document_version_id FROM snapshot_documents sd JOIN document_versions dv ON dv.document_version_id = sd.document_version_id WHERE sd.snapshot_id = ? ORDER BY dv.document_version_id", (prev_id,)).fetchall():
        conn.execute("INSERT INTO snapshot_documents VALUES (?, ?)", (sid, doc["document_version_id"]))
conn.commit()
conn.close()
if inject == "journal":
    with open(db_path + "-journal", "wb") as f:
        f.write(b"hot journal")
post_freelist = 0
post_page_size = 0
post_bytes = os.path.getsize(db_path)
try:
    uri = "file:" + urllib.parse.quote(os.path.abspath(db_path), safe="/") + "?mode=ro&immutable=1"
    ro = sqlite3.connect(uri, uri=True)
    post_freelist = ro.execute("PRAGMA freelist_count").fetchone()[0]
    post_page_size = ro.execute("PRAGMA page_size").fetchone()[0]
    ro.close()
except sqlite3.Error:
    pass
if scope_env:
    conn = sqlite3.connect(db_path)
    conn.row_factory = sqlite3.Row
    docs = sorted(row["relative_path"] for row in conn.execute(
        "SELECT d.relative_path FROM snapshot_documents sd JOIN document_versions dv ON dv.document_version_id = sd.document_version_id JOIN documents d ON d.document_id = dv.document_id WHERE sd.snapshot_id = ?", (sid,)).fetchall())
    projects = sorted(row["name"] for row in conn.execute("SELECT name FROM projects WHERE snapshot_id = ?", (sid,)).fetchall())
    conn.close()
    affected = ["b/B.cs"] if "b/B.cs" in docs else (docs[:1] if docs else [])
    wide_projects = projects[:1]
    scope = {
        "affected": len(affected),
        "current": len(docs),
        "affected_paths": affected,
        "current_paths": docs,
        "current_projects": projects,
        "wide_projects": wide_projects,
        "wide_paths": affected,
        "declaration_triggers": affected,
        "closure_fallback": False,
        "closure_narrowed": True,
        "closure_widened": False,
    }
    os.makedirs(os.path.dirname(scope_env), exist_ok=True)
    with open(scope_env, "w", encoding="utf-8") as f:
        json.dump(scope, f, sort_keys=True)
    print("OBSERVER-SENTINEL-" + tag)
sleep_ms = float(os.environ.get("FAKE_SLEEP_MS", "0") or "0")
if sleep_ms > 0:
    time.sleep(sleep_ms / 1000.0)
print("Strategy: " + strategy)
if inject == "unrestored":
    print("WARNING: 1 of 1 project(s) have not been restored:")
print("Index complete. Snapshot: " + sid)
kind = "full rebuild" if strategy == "full" else "incremental"
print("  Total time (%s): 1 ms" % kind)
base_event.update({
    "strategy_actual": apply_strategy,
    "snapshot_id": sid,
    "post_index_sha256": sha_file(db_path),
    "post_db_bytes": post_bytes,
    "post_freelist_count": post_freelist,
    "post_page_size": post_page_size,
    "scope_written": bool(scope_env and os.path.isfile(scope_env)),
    "exit_status": 0,
})
finish_event(base_event)
PY
    cat > "$TOOLS/fake_compare.py" <<'PY'
import json
import os
import sys

args = sys.argv[1:]
rc = int(os.environ.get("FAKE_COMPARE_RC", "0"))
with open(os.environ["FAKE_EVENT_LOG"], "a", encoding="utf-8") as f:
    f.write(json.dumps({"kind": "compare", "argv": args, "exit_status": rc}, sort_keys=True) + "\n")
if rc == 0:
    print("PASS: fake comparator")
elif rc == 1:
    print("difference", file=sys.stderr)
else:
    print("input error", file=sys.stderr)
sys.exit(rc)
PY
    cat > "$TOOLS/fake_event.py" <<'PY'
import json
import os
import sys

record = {
    "kind": sys.argv[1] if len(sys.argv) > 1 else "event",
    "argv": sys.argv[2:],
    "r1_scope_file_present": "R1_SCOPE_FILE" in os.environ,
    "r1_scope_file": os.environ.get("R1_SCOPE_FILE"),
}
with open(os.environ["FAKE_EVENT_LOG"], "a", encoding="utf-8") as f:
    f.write(json.dumps(record, sort_keys=True) + "\n")
PY
    cat > "$TOOLS/bin/fake-lurp" <<'SH'
#!/usr/bin/env bash
FAKE_VIA=lurp exec python3 "$FAKE_TOOLS/fake_lurp.py" "$@"
SH
    cat > "$TOOLS/bin/fake-compare" <<'SH'
#!/usr/bin/env bash
FAKE_VIA=compare exec python3 "$FAKE_TOOLS/fake_compare.py" "$@"
SH
    cat > "$TOOLS/bin/dotnet" <<'SH'
#!/usr/bin/env bash
if [[ "${1:-}" == "restore" ]]; then
    python3 "$FAKE_TOOLS/fake_event.py" restore "$@" || exit 1
    exit 0
fi
FAKE_VIA=observer exec python3 "$FAKE_TOOLS/fake_lurp.py" "$@"
SH
    chmod 755 "$TOOLS/bin/fake-lurp" "$TOOLS/bin/fake-compare" "$TOOLS/bin/dotnet"
}

write_checker

python3 "$TOOLS/checker.py" make-seed "$TOOLS/seed.db"
python3 "$TOOLS/checker.py" extract-valid "$ARCHIVE" "$TESTS_ROOT/valid"
VALID_TREE="$TESTS_ROOT/valid/eNote"

fail_test() {
    echo "TEST FAIL [$CASE]: $*" >&2
    exit 1
}

new_scenario() {
    local name="$1"
    SCENARIO="$TESTS_ROOT/scenarios/$name"
    rm -rf "$SCENARIO"
    mkdir -p "$SCENARIO/tmp" "$SCENARIO/capture" "$SCENARIO/bin"
    SCEN_TMP="$SCENARIO/tmp"
    SCEN_EVENTS="$SCENARIO/events.jsonl"
    SCEN_CAPTURE="$SCENARIO/capture"
    : > "$SCEN_EVENTS"
}

run_driver() {
    local log="$1"
    shift
    set +e
    env TMPDIR="$SCEN_TMP" PATH="$TOOLS/bin:$PATH" FAKE_TOOLS="$TOOLS" FAKE_EVENT_LOG="$SCEN_EVENTS" \
        FAKE_CAPTURE_ROOT="$SCEN_CAPTURE" FAKE_SEED_TEMPLATE="$TOOLS/seed.db" \
        LURP_CMD="$TOOLS/bin/fake-lurp" R1_COMPARE_CMD="$TOOLS/bin/fake-compare" \
        bash "$DRIVER" "$@" >"$log" 2>&1
    local rc=$?
    set -e
    return $rc
}

invoke_timing() {
    local log="$1" phase="$2" observer="$3" seedroot="${4:-}"
    local args=()
    if [[ "$NEW_DRIVER" == 1 ]]; then
        args=("$ARCHIVE" eNote.sln --timing "$phase" "$observer")
    else
        export R1_ALLOW_UNPINNED=1
        args=("$VALID_TREE" eNote.sln --timing "$phase" "$observer")
    fi
    if [[ -n "$seedroot" ]]; then
        args+=("$seedroot")
    fi
    local rc=0
    run_driver "$log" "${args[@]}" || rc=$?
    if [[ "$NEW_DRIVER" != 1 ]]; then
        unset R1_ALLOW_UNPINNED
    fi
    return $rc
}

case_TimingRejectsOverride() {
    new_scenario timing_rejects
    local log="$SCENARIO/override.log"
    local rc=0
    if [[ "$NEW_DRIVER" == 1 ]]; then
        set +e
        env TMPDIR="$SCEN_TMP" PATH="$TOOLS/bin:$PATH" FAKE_TOOLS="$TOOLS" FAKE_EVENT_LOG="$SCEN_EVENTS" FAKE_SEED_TEMPLATE="$TOOLS/seed.db" R1_ALLOW_UNPINNED=1 LURP_CMD="$TOOLS/bin/fake-lurp" R1_COMPARE_CMD="$TOOLS/bin/fake-compare" bash "$DRIVER" "$ARCHIVE" eNote.sln --timing baseline "$OBSERVER_DLL" >"$log" 2>&1
        rc=$?
        set -e
    else
        invoke_timing "$log" baseline "$OBSERVER_DLL" || rc=$?
    fi
    if [[ "$NEW_DRIVER" == 0 ]]; then
        if [[ "$rc" -eq 0 ]] && grep -q '"kind": "restore"' "$SCEN_EVENTS"; then
            fail_test "old driver accepted R1_ALLOW_UNPINNED=1 in timing mode and reached restore"
        fi
        fail_test "expected refusal before restore for R1_ALLOW_UNPINNED=1 in timing mode (rc=$rc)"
    fi
    if [[ "$rc" -eq 0 ]]; then
        fail_test "timing mode accepted R1_ALLOW_UNPINNED=1"
    fi
    grep -q "R1_ALLOW_UNPINNED=1 is rejected in timing mode" "$log" || fail_test "wrong refusal reason for override: $(cat "$log")"
    python3 "$TOOLS/checker.py" no-events "$SCEN_EVENTS" restore lurp || fail_test "override rejection happened after restore or index"
    log="$SCENARIO/directory.log"
    rc=0
    run_driver "$log" "$VALID_TREE" eNote.sln --timing baseline "$OBSERVER_DLL" || rc=$?
    [[ "$rc" -ne 0 ]] || fail_test "timing mode accepted a supplied directory"
    grep -q "timing source must be" "$log" || fail_test "wrong refusal reason for directory source"
    python3 "$TOOLS/checker.py" no-events "$SCEN_EVENTS" restore lurp || fail_test "directory source reached restore"
    local base_targets="$REPO_ROOT/parity/targets.json"
    local fake_repo="$SCENARIO/repo"
    mkdir -p "$fake_repo/scripts" "$fake_repo/parity"
    cp "$DRIVER" "$fake_repo/scripts/r1-verify-enote.sh"
    python3 "$TOOLS/checker.py" targets-variant "$base_targets" "$fake_repo/parity/targets.json" wrong-pin
    log="$SCENARIO/wrong-pin-driver.log"
    rc=0
    set +e
    env TMPDIR="$SCEN_TMP" PATH="$TOOLS/bin:$PATH" FAKE_TOOLS="$TOOLS" FAKE_EVENT_LOG="$SCEN_EVENTS" FAKE_SEED_TEMPLATE="$TOOLS/seed.db" LURP_CMD="$TOOLS/bin/fake-lurp" R1_COMPARE_CMD="$TOOLS/bin/fake-compare" bash "$fake_repo/scripts/r1-verify-enote.sh" "$ARCHIVE" eNote.sln --timing baseline "$OBSERVER_DLL" >"$log" 2>&1
    rc=$?
    set -e
    [[ "$rc" -ne 0 ]] || fail_test "timing mode accepted wrong pin in targets manifest"
    grep -q "differs from bound pin" "$log" || fail_test "wrong refusal reason for wrong pin: $(cat "$log")"
    python3 "$TOOLS/checker.py" targets-variant "$base_targets" "$fake_repo/parity/targets.json" no-entry
    rc=0; set +e
    env TMPDIR="$SCEN_TMP" PATH="$TOOLS/bin:$PATH" FAKE_TOOLS="$TOOLS" FAKE_EVENT_LOG="$SCEN_EVENTS" FAKE_SEED_TEMPLATE="$TOOLS/seed.db" LURP_CMD="$TOOLS/bin/fake-lurp" R1_COMPARE_CMD="$TOOLS/bin/fake-compare" bash "$fake_repo/scripts/r1-verify-enote.sh" "$ARCHIVE" eNote.sln --timing baseline "$OBSERVER_DLL" >"$SCENARIO/no-entry.log" 2>&1
    rc=$?; set -e
    [[ "$rc" -ne 0 ]] || fail_test "timing mode accepted absent eNoteV2 metadata"
    grep -q "exactly one eNoteV2 entry" "$SCENARIO/no-entry.log" || fail_test "wrong refusal reason for absent metadata"
    python3 "$TOOLS/checker.py" targets-variant "$base_targets" "$fake_repo/parity/targets.json" malformed
    rc=0; set +e
    env TMPDIR="$SCEN_TMP" PATH="$TOOLS/bin:$PATH" FAKE_TOOLS="$TOOLS" FAKE_EVENT_LOG="$SCEN_EVENTS" FAKE_SEED_TEMPLATE="$TOOLS/seed.db" LURP_CMD="$TOOLS/bin/fake-lurp" R1_COMPARE_CMD="$TOOLS/bin/fake-compare" bash "$fake_repo/scripts/r1-verify-enote.sh" "$ARCHIVE" eNote.sln --timing baseline "$OBSERVER_DLL" >"$SCENARIO/malformed.log" 2>&1
    rc=$?; set -e
    [[ "$rc" -ne 0 ]] || fail_test "timing mode accepted malformed targets manifest"
    grep -q "malformed targets manifest" "$SCENARIO/malformed.log" || fail_test "wrong refusal reason for malformed manifest"
    python3 "$TOOLS/checker.py" tamper-archive "$ARCHIVE" "$SCENARIO/tampered-crc.tar.gz" crc
    rc=0; set +e
    env TMPDIR="$SCEN_TMP" PATH="$TOOLS/bin:$PATH" FAKE_TOOLS="$TOOLS" FAKE_EVENT_LOG="$SCEN_EVENTS" FAKE_SEED_TEMPLATE="$TOOLS/seed.db" LURP_CMD="$TOOLS/bin/fake-lurp" R1_COMPARE_CMD="$TOOLS/bin/fake-compare" bash "$DRIVER" "$SCENARIO/tampered-crc.tar.gz" eNote.sln --timing baseline "$OBSERVER_DLL" >"$SCENARIO/tampered-crc.log" 2>&1
    rc=$?; set -e
    [[ "$rc" -ne 0 ]] || fail_test "timing mode accepted tampered archive bytes"
    grep -q "R1 FAIL" "$SCENARIO/tampered-crc.log" || fail_test "missing refusal reason for tampered archive bytes"
    python3 "$TOOLS/checker.py" tamper-archive "$ARCHIVE" "$SCENARIO/tampered-content.tar.gz" content
    rc=0; set +e
    env TMPDIR="$SCEN_TMP" PATH="$TOOLS/bin:$PATH" FAKE_TOOLS="$TOOLS" FAKE_EVENT_LOG="$SCEN_EVENTS" FAKE_SEED_TEMPLATE="$TOOLS/seed.db" LURP_CMD="$TOOLS/bin/fake-lurp" R1_COMPARE_CMD="$TOOLS/bin/fake-compare" bash "$DRIVER" "$SCENARIO/tampered-content.tar.gz" eNote.sln --timing baseline "$OBSERVER_DLL" >"$SCENARIO/tampered-content.log" 2>&1
    rc=$?; set -e
    [[ "$rc" -ne 0 ]] || fail_test "timing mode accepted archive with changed content"
    grep -q "content digest" "$SCENARIO/tampered-content.log" || fail_test "wrong refusal reason for changed content digest: $(cat "$SCENARIO/tampered-content.log")"
    python3 "$TOOLS/checker.py" no-events "$SCEN_EVENTS" restore lurp || fail_test "failed validation reached restore"
    local fake_git="$SCENARIO/bin/git"
    cat > "$fake_git" <<'SH'
#!/usr/bin/env bash
if [[ "${1:-}" == "-C" ]]; then shift 2; fi
if [[ "${1:-}" == "rev-parse" ]]; then
    if [[ "${FAKE_GIT_MODE:-}" == "nogit" ]]; then exit 128; fi
    echo "4ba9901a527b12978d3d86996026ce16fe2475e1"
    exit 0
fi
if [[ "${1:-}" == "status" ]]; then
    if [[ "${FAKE_GIT_MODE:-}" == "statusfail" ]]; then exit 128; fi
    if [[ "${FAKE_GIT_MODE:-}" == "dirty" ]]; then echo " M file"; fi
    exit 0
fi
exit 0
SH
    chmod 755 "$fake_git"
    local correct_copy="$SCENARIO/correct-tree"
    cp -a "$VALID_TREE" "$correct_copy"
    local git_case
    for git_case in dirty statusfail; do
        local glog="$SCENARIO/git-$git_case.log"
        rc=0; set +e
        env TMPDIR="$SCEN_TMP" PATH="$SCENARIO/bin:$TOOLS/bin:$PATH" FAKE_TOOLS="$TOOLS" FAKE_EVENT_LOG="$SCEN_EVENTS" FAKE_SEED_TEMPLATE="$TOOLS/seed.db" FAKE_GIT_MODE="$git_case" R1_ALLOW_UNPINNED=1 LURP_CMD="$TOOLS/bin/fake-lurp" R1_COMPARE_CMD="$TOOLS/bin/fake-compare" bash "$DRIVER" "$correct_copy" eNote.sln >"$glog" 2>&1
        rc=$?; set -e
        [[ "$rc" -ne 0 ]] || fail_test "checkout cleanliness failure was accepted for $git_case"
        if [[ "$NEW_DRIVER" == 1 && "$git_case" == "statusfail" ]]; then
            grep -q "cannot check working tree cleanliness" "$glog" || fail_test "git status failure did not fail closed"
        fi
        if [[ "$NEW_DRIVER" == 1 && "$git_case" == "dirty" ]]; then
            grep -q "uncommitted changes" "$glog" || fail_test "dirty checkout was not reported"
        fi
    done
    new_scenario timing_positive
    log="$SCENARIO/baseline.log"
    rc=0
    invoke_timing "$log" baseline "$OBSERVER_DLL" || rc=$?
    [[ "$rc" -eq 0 ]] || fail_test "valid archive timing baseline failed: $(cat "$log")"
    grep -q "=== R1-eNote COMPLETE (11/11 cycles matched) ===" "$log" || fail_test "valid timing baseline did not print success banner"
}

case_CommentOnly() {
    new_scenario comment_only
    local cap="$SCEN_CAPTURE/first-incr"
    local log="$SCENARIO/valid.log"
    export FAKE_CAPTURE_FIRST_INCR=1
    local rc=0; set +e
    env TMPDIR="$SCEN_TMP" PATH="$TOOLS/bin:$PATH" FAKE_TOOLS="$TOOLS" FAKE_EVENT_LOG="$SCEN_EVENTS" FAKE_CAPTURE_ROOT="$SCEN_CAPTURE" FAKE_SEED_TEMPLATE="$TOOLS/seed.db" FAKE_CAPTURE_FIRST_INCR=1 R1_ALLOW_UNPINNED=1 LURP_CMD="$TOOLS/bin/fake-lurp" R1_COMPARE_CMD="$TOOLS/bin/fake-compare" bash "$DRIVER" "$VALID_TREE" eNote.sln >"$log" 2>&1
    rc=$?; set -e
    unset FAKE_CAPTURE_FIRST_INCR
    [[ "$rc" -eq 0 ]] || fail_test "correctness run on valid tree failed: $(cat "$log")"
    python3 "$TOOLS/checker.py" check-capture-exists "$cap" || fail_test "no captured first edit tree"
    python3 "$TOOLS/checker.py" check-comment-only "$cap" "$VALID_TREE" || fail_test "cycle 1 comment edit changed bytes or paths"
    local missing="$SCENARIO/missing-tree"
    cp -a "$VALID_TREE" "$missing"
    rm -f "$missing/eNote.Application/Features/Rentals/ReferenceData/IReferenceCrudService.cs"
    local before_missing_events="$(wc -l < "$SCEN_EVENTS")"
    local missing_capture="$SCENARIO/capture-missing"
    mkdir -p "$missing_capture"
    local mlog="$SCENARIO/missing.log"
    rc=0; set +e
    env TMPDIR="$SCEN_TMP" PATH="$TOOLS/bin:$PATH" FAKE_TOOLS="$TOOLS" FAKE_EVENT_LOG="$SCEN_EVENTS" FAKE_CAPTURE_ROOT="$missing_capture" FAKE_CAPTURE_FIRST_INCR=1 FAKE_SEED_TEMPLATE="$TOOLS/seed.db" R1_ALLOW_UNPINNED=1 LURP_CMD="$TOOLS/bin/fake-lurp" R1_COMPARE_CMD="$TOOLS/bin/fake-compare" bash "$DRIVER" "$missing" eNote.sln >"$mlog" 2>&1
    rc=$?; set -e
    if [[ -e "$missing_capture/first-incr/eNote.Application/Features/Rentals/ReferenceData/IReferenceCrudService.cs" ]]; then
        fail_test "driver created the missing cycle 1 target"
    fi
    if [[ -e "$missing/eNote.Application/Features/Rentals/ReferenceData/IReferenceCrudService.cs" ]]; then
        fail_test "driver created the missing cycle 1 target"
    fi
    if [[ "$rc" -eq 0 ]]; then
        fail_test "driver accepted a missing cycle 1 target"
    fi
    grep -q "cycle 1 target is missing" "$mlog" || fail_test "wrong refusal reason for missing cycle 1 target: $(cat "$mlog")"
    local after_missing_events="$(wc -l < "$SCEN_EVENTS")"
    [[ "$before_missing_events" == "$after_missing_events" ]] || fail_test "missing target run reached command substitutes"
    local ambiguous="$SCENARIO/ambiguous-tree"
    cp -a "$VALID_TREE" "$ambiguous"
    python3 -c 'import sys; p=sys.argv[1]; lines=open(p,"rb").read().split(b"\n"); idx=next(i for i,l in enumerate(lines) if b"GetByIdAsync" in l); lines.insert(idx, lines[idx]); open(p,"wb").write(b"\n".join(lines))' "$ambiguous/eNote.Application/Features/Rentals/ReferenceData/IReferenceCrudService.cs"
    local alog="$SCENARIO/ambiguous.log"
    rc=0; set +e
    env TMPDIR="$SCEN_TMP" PATH="$TOOLS/bin:$PATH" FAKE_TOOLS="$TOOLS" FAKE_EVENT_LOG="$SCEN_EVENTS" FAKE_SEED_TEMPLATE="$TOOLS/seed.db" R1_ALLOW_UNPINNED=1 LURP_CMD="$TOOLS/bin/fake-lurp" R1_COMPARE_CMD="$TOOLS/bin/fake-compare" bash "$DRIVER" "$ambiguous" eNote.sln >"$alog" 2>&1
    rc=$?; set -e
    [[ "$rc" -ne 0 ]] || fail_test "driver accepted an ambiguous cycle 1 target"
    grep -q "exactly one GetByIdAsync declaration" "$alog" || fail_test "wrong refusal reason for ambiguous cycle 1 target: $(cat "$alog")"
}

case_SameSeedBeforeEachEdit() {
    new_scenario same_seed
    local log="$SCENARIO/baseline.log"
    local rc=0
    invoke_timing "$log" baseline "$OBSERVER_DLL" || rc=$?
    [[ "$rc" -eq 0 ]] || fail_test "timing baseline failed: $(cat "$log")"
    python3 "$TOOLS/checker.py" check-same-seed "$SCEN_TMP/r1-baseline" "$SCEN_EVENTS" || fail_test "pre-edit seed or copy protocol differs"
}

case_BothModeRows() {
    new_scenario both_mode_rows
    local log="$SCENARIO/baseline.log"
    local rc=0
    invoke_timing "$log" baseline "$OBSERVER_DLL" || rc=$?
    [[ "$rc" -eq 0 ]] || fail_test "timing baseline failed: $(cat "$log")"
    python3 "$TOOLS/checker.py" check-both-mode-rows "$SCEN_TMP/r1-baseline" "$SCEN_EVENTS" || fail_test "mode rows are incomplete or wrong"
}

case_ElevenCleanComparisons() {
    new_scenario eleven_clean
    local log="$SCENARIO/baseline.log"
    local rc=0
    invoke_timing "$log" baseline "$OBSERVER_DLL" || rc=$?
    [[ "$rc" -eq 0 ]] || fail_test "timing baseline failed: $(cat "$log")"
    python3 "$TOOLS/checker.py" check-eleven-clean "$SCEN_TMP/r1-baseline" "$SCEN_EVENTS" "$log" || fail_test "clean comparison proof failed"
    local scenario_name inject_var inject_value reason
    for scenario_name in unrestored journal wrongstrategy fail compare1 compare2; do
        new_scenario "inject_$scenario_name"
        local ilog="$SCENARIO/inject.log"
        case "$scenario_name" in
            unrestored) inject_var="FAKE_INJECT=unrestored" ;;
            journal) inject_var="FAKE_INJECT=journal" ;;
            wrongstrategy) inject_var="FAKE_FORCE_STRATEGY=full" ;;
            fail) inject_var="FAKE_INJECT=fail" ;;
            compare1) inject_var="FAKE_COMPARE_RC=1" ;;
            compare2) inject_var="FAKE_COMPARE_RC=2" ;;
        esac
        rc=0; set +e
        if [[ "$NEW_DRIVER" == 1 ]]; then
            env TMPDIR="$SCEN_TMP" PATH="$TOOLS/bin:$PATH" FAKE_TOOLS="$TOOLS" FAKE_EVENT_LOG="$SCEN_EVENTS" FAKE_SEED_TEMPLATE="$TOOLS/seed.db" "$inject_var" LURP_CMD="$TOOLS/bin/fake-lurp" R1_COMPARE_CMD="$TOOLS/bin/fake-compare" bash "$DRIVER" "$ARCHIVE" eNote.sln --timing baseline "$OBSERVER_DLL" >"$ilog" 2>&1
        else
            env TMPDIR="$SCEN_TMP" PATH="$TOOLS/bin:$PATH" FAKE_TOOLS="$TOOLS" FAKE_EVENT_LOG="$SCEN_EVENTS" FAKE_SEED_TEMPLATE="$TOOLS/seed.db" "$inject_var" R1_ALLOW_UNPINNED=1 LURP_CMD="$TOOLS/bin/fake-lurp" R1_COMPARE_CMD="$TOOLS/bin/fake-compare" bash "$DRIVER" "$VALID_TREE" eNote.sln --timing baseline "$OBSERVER_DLL" >"$ilog" 2>&1
        fi
        rc=$?; set -e
        [[ "$rc" -ne 0 ]] || fail_test "injected failure $scenario_name was accepted"
        if grep -q "=== R1-eNote COMPLETE" "$ilog"; then
            fail_test "success banner printed after $scenario_name failure"
        fi
        case "$scenario_name" in
            unrestored) grep -q "reports rejected condition" "$ilog" || fail_test "unrestored warning not rejected: $(cat "$ilog")" ;;
            journal) grep -q "nonempty -journal" "$ilog" || fail_test "stale journal not rejected: $(cat "$ilog")" ;;
            wrongstrategy) grep -q "strategy mismatch" "$ilog" || fail_test "wrong strategy not rejected: $(cat "$ilog")" ;;
            fail) grep -q "index command failed" "$ilog" || fail_test "index failure not propagated: $(cat "$ilog")" ;;
            compare1) grep -q "exit 1" "$ilog" || fail_test "comparison exit 1 not reported" ;;
            compare2) grep -q "exit 2" "$ilog" || fail_test "comparison exit 2 not reported" ;;
        esac
        if [[ "$scenario_name" == compare1 || "$scenario_name" == compare2 ]]; then
            local expected_code="${scenario_name#compare}"
            grep -q "\"result_code\": $expected_code" "$SCEN_TMP/r1-baseline/comparisons.jsonl" || fail_test "comparison exit $expected_code was not recorded"
        fi
    done
    new_scenario interruption
    local ilog="$SCENARIO/interrupt.log"
    rc=0; set +e
    env TMPDIR="$SCEN_TMP" PATH="$TOOLS/bin:$PATH" FAKE_TOOLS="$TOOLS" FAKE_EVENT_LOG="$SCEN_EVENTS" FAKE_SEED_TEMPLATE="$TOOLS/seed.db" FAKE_SLEEP_MS=3000 LURP_CMD="$TOOLS/bin/fake-lurp" R1_COMPARE_CMD="$TOOLS/bin/fake-compare" timeout --signal=INT 1 bash "$DRIVER" "$ARCHIVE" eNote.sln --timing baseline "$OBSERVER_DLL" >"$ilog" 2>&1
    rc=$?; set -e
    [[ "$rc" -ne 0 ]] || fail_test "interrupted run exited zero"
    if grep -q "=== R1-eNote COMPLETE" "$ilog"; then
        fail_test "success banner printed after interruption"
    fi
    local leftover
    leftover="$(find "$SCEN_TMP" -maxdepth 1 -name 'r1-helper.*' -print -quit)"
    [[ -z "$leftover" ]] || fail_test "interruption left a helper file: $leftover"
}

case_PairScheduleAndOrder() {
    new_scenario pair_schedule
    local log="$SCENARIO/baseline.log"
    local rc=0
    invoke_timing "$log" baseline "$OBSERVER_DLL" || rc=$?
    [[ "$rc" -eq 0 ]] || fail_test "timing baseline failed: $(cat "$log")"
    python3 "$TOOLS/checker.py" check-pair-schedule "$SCEN_TMP/r1-baseline" "$SCEN_EVENTS" || fail_test "pair schedule or order differs"
}

case_ReplayFromFrozenBaseline() {
    new_scenario replay
    local log="$SCENARIO/baseline-arg.log"
    local rc=0
    if [[ "$NEW_DRIVER" == 1 ]]; then
        set +e
        env TMPDIR="$SCEN_TMP" PATH="$TOOLS/bin:$PATH" FAKE_TOOLS="$TOOLS" FAKE_EVENT_LOG="$SCEN_EVENTS" FAKE_SEED_TEMPLATE="$TOOLS/seed.db" LURP_CMD="$TOOLS/bin/fake-lurp" R1_COMPARE_CMD="$TOOLS/bin/fake-compare" bash "$DRIVER" "$ARCHIVE" eNote.sln --timing baseline "$OBSERVER_DLL" "$SCEN_TMP/r1-baseline/seeds" >"$log" 2>&1
        rc=$?; set -e
        [[ "$rc" -ne 0 ]] || fail_test "baseline accepted a sixth argument"
        grep -q "baseline phase rejects a sixth argument" "$log" || fail_test "wrong refusal for sixth argument in baseline"
        rc=0; set +e
        env TMPDIR="$SCEN_TMP" PATH="$TOOLS/bin:$PATH" FAKE_TOOLS="$TOOLS" FAKE_EVENT_LOG="$SCEN_EVENTS" FAKE_SEED_TEMPLATE="$TOOLS/seed.db" LURP_CMD="$TOOLS/bin/fake-lurp" R1_COMPARE_CMD="$TOOLS/bin/fake-compare" bash "$DRIVER" "$ARCHIVE" eNote.sln --timing optimized "$OBSERVER_DLL" >"$log" 2>&1
        rc=$?; set -e
        [[ "$rc" -ne 0 ]] || fail_test "optimized accepted a missing baseline seed root"
        grep -q "requires the baseline seed root" "$log" || fail_test "wrong refusal for missing seed root"
    fi
    new_scenario replay_positive
    log="$SCENARIO/baseline.log"
    rc=0
    invoke_timing "$log" baseline "$OBSERVER_DLL" || rc=$?
    [[ "$rc" -eq 0 ]] || fail_test "baseline timing failed: $(cat "$log")"
    local baseline_manifest="$SCEN_TMP/r1-baseline/seeds/sha256.json"
    [[ -f "$baseline_manifest" ]] || fail_test "baseline did not write its seed hash manifest"
    new_scenario replay_missing
    cp -a "$TESTS_ROOT/scenarios/replay_positive/tmp/r1-baseline" "$SCEN_TMP/r1-baseline"
    rm -f "$SCEN_TMP/r1-baseline/seeds/cycle-03.db"
    rc=0
    invoke_timing "$log" optimized "$OBSERVER_DLL" "$SCEN_TMP/r1-baseline/seeds" || rc=$?
    [[ "$rc" -ne 0 ]] || fail_test "optimized accepted a missing frozen baseline seed"
    grep -q "missing frozen seed" "$log" || fail_test "wrong refusal for missing baseline seed"
    new_scenario replay_altered
    cp -a "$TESTS_ROOT/scenarios/replay_positive/tmp/r1-baseline" "$SCEN_TMP/r1-baseline"
    chmod u+w "$SCEN_TMP/r1-baseline/seeds/cycle-05.db"
    printf 'tamper' >> "$SCEN_TMP/r1-baseline/seeds/cycle-05.db"
    chmod 444 "$SCEN_TMP/r1-baseline/seeds/cycle-05.db"
    rc=0
    invoke_timing "$log" optimized "$OBSERVER_DLL" "$SCEN_TMP/r1-baseline/seeds" || rc=$?
    [[ "$rc" -ne 0 ]] || fail_test "optimized accepted an altered frozen baseline seed"
    grep -q "frozen seed hash changed" "$log" || fail_test "wrong refusal for altered baseline seed"
    new_scenario replay_optimized
    cp -a "$TESTS_ROOT/scenarios/replay_positive/tmp/r1-baseline" "$SCEN_TMP/r1-baseline"
    log="$SCENARIO/optimized.log"
    rc=0
    invoke_timing "$log" optimized "$OBSERVER_DLL" "$SCEN_TMP/r1-baseline/seeds" || rc=$?
    [[ "$rc" -eq 0 ]] || fail_test "optimized timing failed: $(cat "$log")"
    python3 "$TOOLS/checker.py" check-replay "$TESTS_ROOT/scenarios/replay_positive/tmp/r1-baseline" "$SCEN_TMP/r1-optimized" "$SCEN_EVENTS" "$SCEN_TMP/r1-baseline/seeds/sha256.json" || fail_test "replay history protocol failed"
}

case_ObserverOnReservedCopy() {
    new_scenario observer
    local log="$SCENARIO/baseline.log"
    local rc=0
    invoke_timing "$log" baseline "$OBSERVER_DLL" || rc=$?
    [[ "$rc" -eq 0 ]] || fail_test "baseline timing failed: $(cat "$log")"
    new_scenario observer_optimized
    cp -a "$TESTS_ROOT/scenarios/observer/tmp/r1-baseline" "$SCEN_TMP/r1-baseline"
    log="$SCENARIO/optimized.log"
    rc=0
    invoke_timing "$log" optimized "$OBSERVER_DLL" "$SCEN_TMP/r1-baseline/seeds" || rc=$?
    [[ "$rc" -eq 0 ]] || fail_test "optimized timing failed: $(cat "$log")"
    python3 "$TOOLS/checker.py" check-observer "$SCEN_TMP/r1-optimized" "$SCEN_EVENTS" || fail_test "observer protocol failed"
}

case_FinalPhaseRejectsStrategyFallback() {
    new_scenario final_fallback_baseline
    local log="$SCENARIO/baseline.log"
    local rc=0
    invoke_timing "$log" baseline "$OBSERVER_DLL" || rc=$?
    [[ "$rc" -eq 0 ]] || fail_test "baseline timing failed: $(cat "$log")"
    new_scenario final_fallback
    cp -a "$TESTS_ROOT/scenarios/final_fallback_baseline/tmp/r1-baseline" "$SCEN_TMP/r1-baseline"
    local ilog="$SCENARIO/final.log"
    rc=0; set +e
    env TMPDIR="$SCEN_TMP" PATH="$TOOLS/bin:$PATH" FAKE_TOOLS="$TOOLS" FAKE_EVENT_LOG="$SCEN_EVENTS" FAKE_SEED_TEMPLATE="$TOOLS/seed.db" FAKE_FORCE_STRATEGY=full LURP_CMD="$TOOLS/bin/fake-lurp" R1_COMPARE_CMD="$TOOLS/bin/fake-compare" bash "$DRIVER" "$ARCHIVE" eNote.sln --timing final "$OBSERVER_DLL" "$SCEN_TMP/r1-baseline/seeds" >"$ilog" 2>&1
    rc=$?; set -e
    [[ "$rc" -ne 0 ]] || fail_test "final phase accepted strategy fallback from incremental to full"
    grep -q "strategy mismatch" "$ilog" || fail_test "wrong refusal reason for final strategy fallback: $(cat "$ilog")"
}

case_Unknown() {
    fail_test "unknown case: $CASE"
}

if [[ "$CASE" == "all" ]]; then
    for name in TimingRejectsOverride CommentOnly SameSeedBeforeEachEdit BothModeRows ElevenCleanComparisons PairScheduleAndOrder ReplayFromFrozenBaseline ObserverOnReservedCopy FinalPhaseRejectsStrategyFallback; do
        CASE="$name"
        echo "=== CASE $name ==="
        "case_$name"
    done
    echo "ALL R1 SCRIPT TESTS PASSED"
else
    if declare -F "case_$CASE" >/dev/null 2>&1; then
        "case_$CASE"
        echo "CASE $CASE PASSED"
    else
        case_Unknown
    fi
fi
