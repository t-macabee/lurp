#!/usr/bin/env bash
# R1: Eleven-cycle incremental convergence on eNoteV2 (7 projects).
# Usage: ./scripts/r1-verify-enote.sh <solution-dir> <solution-file>
# Example (Windows): ./scripts/r1-verify-enote.sh /c/Users/Tarik/Desktop/eNoteV2/eNote eNote.sln
# Example (Linux):   ./scripts/r1-verify-enote.sh /home/user/eNoteV2/eNote eNote.sln
set -euo pipefail

SOLUTION_DIR="${1:?Usage: $0 <solution-dir> <solution-file>}"
SOLUTION_FILE="${2:?}"

native_path() {
    if command -v cygpath >/dev/null 2>&1; then
        cygpath -w "$1"
    else
        printf '%s\n' "$1"
    fi
}

REPO_ROOT="$(cd "$(dirname "$0")/.." && pwd)"


IFACE="eNote.Application/Features/Rentals/ReferenceData/IReferenceCrudService.cs"
BASE="eNote.Application/Features/Rentals/ReferenceData/ReferenceCrudService.cs"
SVC="eNote.Application/Features/Rentals/ReferenceData/InstrumentTypes/InstrumentTypeService.cs"
REQ="eNote.Application/Features/Rentals/ReferenceData/InstrumentTypes/InstrumentTypeRequest.cs"
UPSERT="eNote.Application/Features/Rentals/ReferenceData/InstrumentTypes/InstrumentTypeUpsertRequest.cs"
NEW_SVC="eNote.Application/Features/Rentals/ReferenceData/InstrumentTypes/VirtualInstrumentTypeService.cs"
COURSE_DTO="eNote.Application/Features/Academic/Courses/CourseRankingEntryDto.cs"
GLOBAL_USINGS="eNote.Application/GlobalUsings.cs"
TRACK_EXT="eNote.Domain/QueryTrackingExtensions.cs"
MUSIC_SEARCH="eNote.Application/Features/Rentals/ReferenceData/MusicStores/MusicStoreSearchObject.cs"

MODE="correctness"
EDIT_STARTED=0
CYCLE=1
PRIMARY_COUNT=0
LIVE_SEED=""
NEXT_LIVE_SEED_HASH=""
LIVE_SEED_SOURCE=""
EDIT_HASH=""
PY_HELPER=""
EXPECTED_PIN="4ba9901a527b12978d3d86996026ce16fe2475e1"
EXPECTED_DIGEST="b61e857700035262e405be32fb2cda1f93567075e1bc4ededa4fb6150db02fe8"

fail() {
    echo "R1 FAIL: $*" >&2
    exit 1
}

tree_manifest() {
    local root="$1" out="$2"
    (cd "$root" && find . -type f ! -path '*/bin/*' ! -path '*/obj/*' ! -path './bin/*' ! -path './obj/*' ! -path './.git/*' -print0 | LC_ALL=C sort -z | xargs -0 -r sha256sum) > "$out"
}

manifest_hash_for() {
    awk -v p="$2" '$2 == p { print $1; found = 1 } END { if (!found) print "" }' "$1"
}

check_cycle1_signature() {
    local file="$1"
    if [[ ! -f "$file" || -L "$file" || -d "$file" ]]; then
        echo "R1 FAIL: cycle 1 target is missing or not a regular file: $file" >&2
        return 1
    fi
    awk '
        {
            check = $0
            sub(/\r$/, "", check)
            match(check, /^[ \t]*/)
            rest = substr(check, RLENGTH + 1)
            if (rest == "Task<TDto> GetByIdAsync(int id, CancellationToken cancellationToken = default);") count++
        }
        END {
            if (count != 1) {
                print "R1 FAIL: cycle 1 target must contain exactly one GetByIdAsync declaration (found " count ")" > "/dev/stderr"
                exit 1
            }
        }
    ' "$file"
}

validate_cycle_targets() {
    local cycle="$1"
    local file
    case "$cycle" in
        1)
            check_cycle1_signature "$SOURCE_ROOT/$IFACE" ;;
        2|3|4)
            for file in "$IFACE" "$BASE"; do
                if [[ ! -f "$SOURCE_ROOT/$file" || -L "$SOURCE_ROOT/$file" ]]; then
                    fail "cycle $cycle target is missing or not a regular file: $file"
                fi
            done ;;
        5)
            if [[ ! -f "$SOURCE_ROOT/$REQ" || -L "$SOURCE_ROOT/$REQ" ]]; then
                fail "cycle 5 rename source is missing or not a regular file: $REQ"
            fi
            if [[ -e "$SOURCE_ROOT/$UPSERT" || -L "$SOURCE_ROOT/$UPSERT" ]]; then
                fail "cycle 5 rename destination already exists: $UPSERT"
            fi ;;
        6)
            if [[ -e "$SOURCE_ROOT/$NEW_SVC" || -L "$SOURCE_ROOT/$NEW_SVC" ]]; then
                fail "cycle 6 target already exists: $NEW_SVC"
            fi
            if [[ ! -d "$(dirname "$SOURCE_ROOT/$NEW_SVC")" ]]; then
                fail "cycle 6 target directory is missing"
            fi ;;
        7)
            if [[ ! -f "$SOURCE_ROOT/$SVC" || -L "$SOURCE_ROOT/$SVC" ]]; then
                fail "cycle 7 target is missing or not a regular file: $SVC"
            fi ;;
        8)
            if [[ ! -f "$SOURCE_ROOT/$COURSE_DTO" || -L "$SOURCE_ROOT/$COURSE_DTO" ]]; then
                fail "cycle 8 target is missing or not a regular file: $COURSE_DTO"
            fi ;;
        9)
            if [[ ! -f "$SOURCE_ROOT/$GLOBAL_USINGS" || -L "$SOURCE_ROOT/$GLOBAL_USINGS" ]]; then
                fail "cycle 9 target is missing or not a regular file: $GLOBAL_USINGS"
            fi ;;
        10)
            if [[ -e "$SOURCE_ROOT/$TRACK_EXT" || -L "$SOURCE_ROOT/$TRACK_EXT" ]]; then
                fail "cycle 10 target already exists: $TRACK_EXT"
            fi
            if [[ ! -d "$(dirname "$SOURCE_ROOT/$TRACK_EXT")" ]]; then
                fail "cycle 10 target directory is missing"
            fi ;;
        11)
            if [[ ! -f "$SOURCE_ROOT/$MUSIC_SEARCH" || -L "$SOURCE_ROOT/$MUSIC_SEARCH" ]]; then
                fail "cycle 11 target is missing or not a regular file: $MUSIC_SEARCH"
            fi ;;
        *)
            fail "unknown edit cycle: $cycle" ;;
    esac
}

apply_stage_to_root() {
    local root="$1"
    local old new dest rel
    if [[ -f "$EDIT_DIR/renames.tsv" ]]; then
        while IFS=$'\t' read -r old new; do
            [[ -n "$old" ]] || continue
            dest="$root/$new"
            mkdir -p "$(dirname "$dest")"
            mv "$root/$old" "$dest"
        done < "$EDIT_DIR/renames.tsv"
    fi
    if [[ -d "$EDIT_DIR/files" ]]; then
        while IFS= read -r rel; do
            rel="${rel#./}"
            [[ -n "$rel" ]] || continue
            dest="$root/$rel"
            mkdir -p "$(dirname "$dest")"
            cp "$EDIT_DIR/files/$rel" "$dest"
        done < <(cd "$EDIT_DIR/files" && find . -type f | LC_ALL=C sort)
    fi
}

begin_edit() {
    local cycle="$1"
    validate_cycle_targets "$cycle"
    mkdir -p "$WORK_TMP"
    EDIT_DIR="$(mktemp -d "$WORK_TMP/edit-XXXXXX")"
    EDIT_EXPECTED_DIR="$EDIT_DIR/expected"
    mkdir -p "$EDIT_DIR/files" "$EDIT_EXPECTED_DIR"
    tar -C "$SOURCE_ROOT" --exclude='*/bin' --exclude='*/obj' --exclude='./bin' --exclude='./obj' --exclude='./.git' -cf - . | tar -C "$EDIT_EXPECTED_DIR" -xf -
    tree_manifest "$SOURCE_ROOT" "$EDIT_DIR/pre.sha256"
    if [[ "$MODE" == timing ]]; then
        local cy
        cy="$(printf '%02d' "$cycle")"
        local cycle_work="$PHASE_ROOT/work/cycle-$cy"
        mkdir -p "$cycle_work"
        local histories=(live)
        if [[ "$PHASE" != baseline ]]; then
            histories+=(replay)
        fi
        local hist seed expected seed_source
        for hist in "${histories[@]}"; do
            seed_source=""
            if [[ "$hist" == live ]]; then
                seed="$LIVE_SEED"
                seed_source="$LIVE_SEED_SOURCE"
                expected="$NEXT_LIVE_SEED_HASH"
            else
                seed="$BASELINE_SEEDS/cycle-$cy.db"
                expected="$(python3 "$PY_HELPER" manifest-check-one "$BASELINE_SEEDS/sha256.json" "cycle-$cy.db" "$seed")"
                seed_source="baseline_seed_cycle_$cycle"
            fi
            if [[ -z "$seed" || ! -f "$seed" || -L "$seed" ]]; then
                fail "$hist seed is missing or not a regular file for cycle $cycle"
            fi
            if [[ -z "$expected" ]]; then
                fail "$hist seed has no recorded hash for cycle $cycle"
            fi
            python3 "$PY_HELPER" copies "$PHASE_ROOT" "$PHASE" "$cycle" "$hist" "$seed" "$EDIT_DIR" "$cycle_work" "$seed_source" "$expected"
            echo "PREPARE phase=$PHASE cycle=$cycle history=$hist seed_hash=$expected"
        done
    fi
    EDIT_STARTED=1
}

ensure_edit_started() {
    if [[ "$EDIT_STARTED" -ne 1 ]]; then
        begin_edit "$CYCLE"
    fi
}

edit_file() {
    local rel="$1"
    ensure_edit_started
    local out="$EDIT_DIR/files/$rel"
    mkdir -p "$(dirname "$out")"
    cat > "$out"
}

rename_file() {
    local old="$1" new="$2"
    ensure_edit_started
    printf '%s\t%s\n' "$old" "$new" >> "$EDIT_DIR/renames.tsv"
}

stage_cycle1_comment() {
    ensure_edit_started
    local src="$SOURCE_ROOT/$IFACE"
    local out="$EDIT_DIR/files/$IFACE"
    mkdir -p "$(dirname "$out")"
    awk '
        {
            line = $0
            check = line
            cr = ""
            if (sub(/\r$/, "", check)) cr = "\r"
            if (check ~ /^[ \t]*Task<TDto> GetByIdAsync\(int id, CancellationToken cancellationToken = default\);$/) {
                count++
                if (count == 1) {
                    match(check, /^[ \t]*/)
                    indent = substr(check, 1, RLENGTH)
                    printf "%s/// <summary>Retrieves a single entity by its unique identifier.</summary>%s\n", indent, cr
                }
            }
            print line
        }
        END {
            if (count != 1) {
                print "R1 FAIL: cycle 1 target must contain exactly one GetByIdAsync declaration (found " count ")" > "/dev/stderr"
                exit 1
            }
        }
    ' "$src" > "$out"
}

execute_pending_edit() {
    local cycle="$1"
    if [[ "$EDIT_STARTED" -ne 1 ]]; then
        fail "no staged edit for cycle $cycle"
    fi
    tree_manifest "$SOURCE_ROOT" "$EDIT_DIR/pre-check.sha256"
    if ! cmp -s "$EDIT_DIR/pre.sha256" "$EDIT_DIR/pre-check.sha256"; then
        fail "source tree changed before edit cycle $cycle"
    fi
    apply_stage_to_root "$EDIT_EXPECTED_DIR"
    tree_manifest "$EDIT_EXPECTED_DIR" "$EDIT_DIR/expected.sha256"
    if cmp -s "$EDIT_DIR/pre.sha256" "$EDIT_DIR/expected.sha256"; then
        fail "edit cycle $cycle produced no change"
    fi
    local rel pre_hash expected_hash
    if [[ -d "$EDIT_DIR/files" ]]; then
        while IFS= read -r rel; do
            rel="${rel#./}"
            [[ -n "$rel" ]] || continue
            pre_hash="$(manifest_hash_for "$EDIT_DIR/pre.sha256" "./$rel")"
            expected_hash="$(manifest_hash_for "$EDIT_DIR/expected.sha256" "./$rel")"
            if [[ -z "$expected_hash" ]]; then
                fail "edit cycle $cycle did not stage $rel"
            fi
            if [[ "$pre_hash" == "$expected_hash" ]]; then
                fail "edit cycle $cycle made no change to $rel"
            fi
        done < <(cd "$EDIT_DIR/files" && find . -type f | LC_ALL=C sort)
    fi
    if [[ -f "$EDIT_DIR/renames.tsv" ]]; then
        local old new pre_old expected_old pre_new expected_new
        while IFS=$'\t' read -r old new; do
            [[ -n "$old" ]] || continue
            pre_old="$(manifest_hash_for "$EDIT_DIR/pre.sha256" "./$old")"
            expected_old="$(manifest_hash_for "$EDIT_DIR/expected.sha256" "./$old")"
            pre_new="$(manifest_hash_for "$EDIT_DIR/pre.sha256" "./$new")"
            expected_new="$(manifest_hash_for "$EDIT_DIR/expected.sha256" "./$new")"
            if [[ -z "$pre_old" || -n "$expected_old" ]]; then
                fail "edit cycle $cycle rename did not remove $old"
            fi
            if [[ -n "$pre_new" || -z "$expected_new" ]]; then
                fail "edit cycle $cycle rename did not add $new"
            fi
        done < "$EDIT_DIR/renames.tsv"
    fi
    apply_stage_to_root "$SOURCE_ROOT"
    tree_manifest "$SOURCE_ROOT" "$EDIT_DIR/post.sha256"
    if ! cmp -s "$EDIT_DIR/expected.sha256" "$EDIT_DIR/post.sha256"; then
        fail "edit cycle $cycle changed unexpected files or bytes"
    fi
    if [[ "$MODE" == timing ]]; then
        EDIT_HASH="$(sha256sum "$EDIT_DIR/post.sha256" | awk '{ print $1 }')"
        local histories=(live)
        if [[ "$PHASE" != baseline ]]; then
            histories+=(replay)
        fi
        local hist
        for hist in "${histories[@]}"; do
            python3 "$PY_HELPER" append-edit "$EDIT_DIR/pre-$hist.json" "$PHASE_ROOT/edits.jsonl" "$EDIT_HASH" "$PHASE" "$cycle" "$hist"
        done
    else
        rm -rf -- "$EDIT_DIR"
    fi
    EDIT_STARTED=0
}

write_timing_helper() {
    cat > "$PY_HELPER" <<'PY'
import hashlib
import json
import os
import re
import sqlite3
import subprocess
import sys
import tarfile
import time
import urllib.parse


def fail(message):
    print("R1 FAIL: " + message, file=sys.stderr)
    sys.exit(1)


def sha_bytes(data):
    return hashlib.sha256(data).hexdigest()


def sha_file(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        while True:
            chunk = f.read(1 << 20)
            if not chunk:
                break
            h.update(chunk)
    return h.hexdigest()


def open_ro(path):
    uri = "file:" + urllib.parse.quote(os.path.abspath(path), safe="/") + "?mode=ro&immutable=1"
    return sqlite3.connect(uri, uri=True)


def check_closed(path):
    if not os.path.isfile(path) or os.path.islink(path):
        fail("database is missing or not a regular file: " + path)
    for suffix in ("-journal", "-wal"):
        side = path + suffix
        if os.path.exists(side):
            try:
                size = os.path.getsize(side)
            except OSError:
                size = 1
            if size > 0:
                fail("unclean close for " + path + ": nonempty " + suffix)
    try:
        conn = open_ro(path)
    except sqlite3.Error as ex:
        fail("cannot open database read-only " + path + ": " + str(ex))
    try:
        integrity = conn.execute("PRAGMA integrity_check").fetchall()
        if integrity != [("ok",)]:
            fail("integrity check failed for " + path + ": " + repr(integrity))
        freelist = conn.execute("PRAGMA freelist_count").fetchone()[0]
        page_size = conn.execute("PRAGMA page_size").fetchone()[0]
        workspaces = conn.execute("SELECT COUNT(*) FROM workspaces").fetchone()[0]
        if workspaces != 1:
            fail("seed or result must have one workspace, found " + str(workspaces) + " in " + path)
        snapshots = conn.execute("SELECT snapshot_id, status, build_strategy, previous_snapshot_id FROM snapshots").fetchall()
        if not snapshots:
            fail("database has no snapshot: " + path)
        bad = [row for row in snapshots if row[1] != "complete"]
        if bad:
            fail("database has a non-complete snapshot: " + path + " " + repr(bad))
        return {
            "freelist_count": int(freelist),
            "page_size": int(page_size),
            "workspace_count": int(workspaces),
            "snapshots": snapshots,
            "db_bytes": int(os.path.getsize(path)),
        }
    except sqlite3.Error as ex:
        fail("database read failed for " + path + ": " + str(ex))
    finally:
        conn.close()


REJECT_PATTERNS = [
    "have not been restored",
    "skipping incremental index",
    "workspace load skipped",
    "no changes detected",
    "identical complete snapshot",
    "reusing it",
    "snapshot reused",
    "reused, nothing rebuilt",
    "no previous snapshot found",
    "falling back to full index",
    "unreadable:",
    "warning: failed",
    "could not check restore assets",
    "warning: unknown adapter",
]


def check_output(log_path, db_path, requested, phase):
    try:
        with open(log_path, "r", encoding="utf-8", errors="replace") as f:
            text = f.read()
    except OSError as ex:
        fail("cannot read log " + log_path + ": " + str(ex))
    low = text.lower()
    for pattern in REJECT_PATTERNS:
        if pattern in low:
            fail("log " + log_path + " reports rejected condition: " + pattern)
    if re.search(r"(?m)^FAILED:", text):
        fail("log " + log_path + " reports a failed project")
    if re.search(r"(?m)^ERROR:", text):
        fail("log " + log_path + " reports an error")
    if not re.search(r"(?m)^Strategy: " + re.escape(requested) + r"$", text):
        fail("log " + log_path + " does not report requested strategy " + requested)
    completions = re.findall(r"(?m)^Index complete\. Snapshot: (\S+)\s*$", text)
    if len(completions) != 1:
        fail("incomplete output in " + log_path + ": expected one completion line, found " + str(len(completions)))
    if len(re.findall(r"(?m)^  Total time \([^)]*\): \d+ ms\s*$", text)) != 1:
        fail("incomplete output in " + log_path + ": missing total time line")
    completion_id = completions[0]
    info = check_closed(db_path)
    snapshots = info["snapshots"]
    by_id = {row[0]: row for row in snapshots}
    if completion_id not in by_id:
        fail("completion snapshot " + completion_id + " is absent from " + db_path)
    row = by_id[completion_id]
    actual = row[2]
    if actual not in ("incremental", "full"):
        fail("completed snapshot has invalid strategy " + repr(actual))
    if actual != requested:
        if not (phase == "final" and requested == "incremental" and actual == "full"):
            fail("strategy mismatch for " + db_path + ": requested " + requested + ", built " + actual)
    conn = open_ro(db_path)
    try:
        timings = conn.execute("SELECT COUNT(*) FROM snapshot_timings WHERE snapshot_id = ?", (completion_id,)).fetchone()[0]
    except sqlite3.Error as ex:
        fail("cannot read timings for " + db_path + ": " + str(ex))
    finally:
        conn.close()
    if timings <= 0:
        fail("missing timing rows for snapshot " + completion_id + " in " + db_path)
    return {
        "completion_id": completion_id,
        "strategy_actual": actual,
        "previous_snapshot_id": row[3],
        "retained_snapshots": sorted(r[0] for r in snapshots),
        "retained_snapshot_count": len(snapshots),
        "timings_count": int(timings),
        "workspace_count": info["workspace_count"],
        "db_bytes": info["db_bytes"],
        "freelist_count": info["freelist_count"],
        "page_size": info["page_size"],
    }


def cmd_validate_archive(args):
    archive, pin, expected_digest, extract_root, solution_file = args
    root_expected = "eNoteV2-" + pin
    try:
        tar = tarfile.open(archive, "r:gz")
    except Exception as ex:
        fail("cannot read archive " + archive + ": " + str(ex))
    files = {}
    try:
        with tar:
            comment = tar.pax_headers.get("comment")
            if comment != pin:
                fail("archive PAX comment " + repr(comment) + " does not match pinned commit " + pin)
            names = set()
            roots = set()
            for member in tar.getmembers():
                name = member.name
                norm = name.rstrip("/")
                if not norm or norm.startswith("/") or "\\" in norm:
                    fail("unsafe archive path: " + repr(name))
                parts = norm.split("/")
                if any(part in ("", ".", "..") for part in parts):
                    fail("unsafe archive path: " + repr(name))
                if norm in names:
                    fail("duplicate archive member: " + repr(name))
                names.add(norm)
                roots.add(parts[0])
                if member.issym() or member.islnk() or not (member.isfile() or member.isdir()):
                    fail("archive member is a link or unsupported type: " + repr(name))
                if member.isdir():
                    continue
                if norm.startswith(root_expected + "/eNote/"):
                    rel = norm[len(root_expected) + len("/eNote/"):]
                    extracted = tar.extractfile(member).read()
                    files[rel] = extracted
            if roots != {root_expected}:
                fail("archive root names " + repr(sorted(roots)) + " do not match pinned commit root " + root_expected)
    except SystemExit:
        raise
    except Exception as ex:
        fail("cannot read archive " + archive + ": " + str(ex))
    if solution_file not in files:
        fail("archive is missing solution " + solution_file)
    digest = hashlib.sha256()
    for rel in sorted(files, key=lambda s: s.encode("utf-8")):
        digest.update(rel.encode("utf-8"))
        digest.update(b"\0")
        digest.update(hashlib.sha256(files[rel]).digest())
    if digest.hexdigest() != expected_digest:
        fail("archive content digest " + digest.hexdigest() + " does not match recorded digest " + expected_digest)
    os.makedirs(extract_root, exist_ok=True)
    base = os.path.join(extract_root, "eNote")
    for rel in sorted(files):
        dest = os.path.join(base, rel)
        os.makedirs(os.path.dirname(dest), exist_ok=True)
        with open(dest, "wb") as f:
            f.write(files[rel])


def manifest_keys():
    return ["cycle-%02d.db" % n for n in range(1, 12)]


def cmd_write_manifest(args):
    seeds_dir, manifest_path = args
    result = {}
    for key in manifest_keys():
        path = os.path.join(seeds_dir, key)
        if not os.path.isfile(path) or os.path.islink(path):
            fail("missing frozen seed " + path)
        check_closed(path)
        result[key] = sha_file(path)
    with open(manifest_path, "w", encoding="utf-8") as f:
        json.dump(result, f, sort_keys=True)
        f.write("\n")


def cmd_verify_manifest(args):
    seeds_dir, manifest_path = args
    try:
        with open(manifest_path, "r", encoding="utf-8") as f:
            manifest = json.load(f)
    except Exception as ex:
        fail("cannot read seed manifest " + manifest_path + ": " + str(ex))
    if set(manifest.keys()) != set(manifest_keys()):
        fail("seed manifest does not list exactly eleven cycle seeds")
    for key in manifest_keys():
        path = os.path.join(seeds_dir, key)
        if not os.path.isfile(path) or os.path.islink(path):
            fail("missing frozen seed " + path)
        check_closed(path)
        actual = sha_file(path)
        if actual != manifest[key]:
            fail("frozen seed hash changed for " + key + ": expected " + manifest[key] + ", found " + actual)


def cmd_manifest_check_one(args):
    manifest_path, key, path = args
    try:
        with open(manifest_path, "r", encoding="utf-8") as f:
            manifest = json.load(f)
    except Exception as ex:
        fail("cannot read seed manifest " + manifest_path + ": " + str(ex))
    if key not in manifest:
        fail("seed manifest has no entry for " + key)
    if not os.path.isfile(path) or os.path.islink(path):
        fail("missing frozen seed " + path)
    check_closed(path)
    actual = sha_file(path)
    if actual != manifest[key]:
        fail("frozen seed hash changed for " + key + ": expected " + manifest[key] + ", found " + actual)
    print(manifest[key])


def cmd_hash_file(args):
    path = args[0]
    if not os.path.isfile(path) or os.path.islink(path):
        fail("missing file: " + path)
    print(sha_file(path))


def cmd_validate_closed(args):
    check_closed(args[0])


def cmd_write_meta(args):
    out = args[0]
    obj = {}
    for item in args[1:]:
        if "=" not in item:
            fail("malformed metadata item: " + item)
        key, value = item.split("=", 1)
        obj[key] = value
    with open(out, "w", encoding="utf-8") as f:
        json.dump(obj, f, sort_keys=True)
        f.write("\n")


def cmd_copies(args):
    phase_root, phase, cycle, history, seed, edit_dir, cycle_work, seed_source, expected_hash = args
    info = check_closed(seed)
    with open(seed, "rb") as f:
        seed_bytes = f.read()
    seed_hash = sha_bytes(seed_bytes)
    if seed_hash != expected_hash:
        fail("seed hash mismatch for " + history + " cycle " + cycle + ": expected " + expected_hash + ", found " + seed_hash)
    labels = [
        "pair-1-incremental", "pair-1-full", "pair-2-full", "pair-2-incremental",
        "pair-3-full", "pair-3-incremental", "pair-4-incremental", "pair-4-full", "observer",
    ]
    hist_root = os.path.join(cycle_work, "history-" + history)
    os.makedirs(os.path.dirname(hist_root), exist_ok=True)
    os.mkdir(hist_root)
    seed_inode = os.stat(seed).st_ino
    hashes = {"seed": seed_hash}
    inodes = {"seed": seed_inode}
    paths = {"seed": os.path.abspath(seed)}
    used = {seed_inode}
    for label in labels:
        directory = os.path.join(hist_root, label)
        os.mkdir(directory)
        path = os.path.join(directory, "index.db")
        with open(path, "wb") as f:
            f.write(seed_bytes)
        os.chmod(path, 0o644)
        if os.path.islink(path) or not os.path.isfile(path):
            fail("copy is not a regular file: " + path)
        with open(path, "rb") as f:
            copied = f.read()
        if copied != seed_bytes:
            fail("copy differs byte-for-byte from seed: " + path)
        inode = os.stat(path).st_ino
        if inode in used:
            fail("copy shares an inode: " + path)
        used.add(inode)
        hashes[label] = sha_bytes(copied)
        inodes[label] = inode
        paths[label] = os.path.abspath(path)
    row = {
        "phase": phase,
        "cycle": int(cycle),
        "history": history,
        "seed_path": os.path.abspath(seed),
        "seed_source": seed_source,
        "seed_hash": seed_hash,
        "hashes": hashes,
        "inodes": inodes,
        "copy_paths": paths,
        "copy_labels": labels,
    }
    os.makedirs(edit_dir, exist_ok=True)
    with open(os.path.join(edit_dir, "pre-" + history + ".json"), "w", encoding="utf-8") as f:
        json.dump(row, f, sort_keys=True)
    with open(os.path.join(phase_root, "pre_edits.jsonl"), "a", encoding="utf-8") as f:
        f.write(json.dumps(row, sort_keys=True) + "\n")


def cmd_append_edit(args):
    pre_path, out_path, edit_hash, phase, cycle, history = args
    with open(pre_path, "r", encoding="utf-8") as f:
        row = json.load(f)
    row["edit_hash"] = edit_hash
    del row["copy_paths"]
    del row["copy_labels"]
    row["phase"] = phase
    row["history"] = history
    row["cycle"] = int(cycle)
    with open(out_path, "a", encoding="utf-8") as f:
        f.write(json.dumps(row, sort_keys=True) + "\n")


def cmd_timed_run(args):
    log_path, meta_path, command = args[0], args[1], args[2:]
    env = dict(os.environ)
    env.pop("R1_SCOPE_FILE", None)
    with open(log_path, "w", encoding="utf-8", errors="replace") as log_file:
        start = time.monotonic_ns()
        completed = subprocess.run(command, stdout=log_file, stderr=subprocess.STDOUT, env=env)
        end = time.monotonic_ns()
    elapsed_ns = end - start
    elapsed_ms = (elapsed_ns + 999999) // 1000000 if elapsed_ns > 0 else 0
    if elapsed_ms < 1:
        elapsed_ms = 1
    with open(meta_path, "w", encoding="utf-8") as f:
        json.dump({"elapsed_ns": int(elapsed_ns), "elapsed_ms": int(elapsed_ms), "exit_status": int(completed.returncode)}, f, sort_keys=True)
    sys.exit(completed.returncode)


def cmd_finish_run(args):
    (phase_root, phase, history, cycle, pair, side, order, position, edit_hash, pre_path, log_path, meta_path, db_path, row_out) = args
    with open(meta_path, "r", encoding="utf-8") as f:
        meta = json.load(f)
    if meta["exit_status"] != 0:
        fail("index command failed for " + history + " cycle " + cycle + " pair " + pair + " " + side + " with status " + str(meta["exit_status"]))
    if meta["elapsed_ms"] <= 0 or meta["elapsed_ns"] <= 0:
        fail("nonpositive elapsed time for " + history + " cycle " + cycle + " pair " + pair + " " + side)
    with open(pre_path, "r", encoding="utf-8") as f:
        pre = json.load(f)
    label = "pair-" + pair + "-" + side
    if label not in pre["copy_paths"]:
        fail("run output is not a pre-edit copy: " + label)
    if os.path.abspath(db_path) != pre["copy_paths"][label]:
        fail("run output path differs from pre-edit copy for " + label)
    info = check_output(log_path, db_path, side, phase)
    run_id = "%s-%s-c%02d-p%s-%s" % (phase, history, int(cycle), pair, side)
    row = {
        "run_id": run_id,
        "phase": phase,
        "history": history,
        "cycle": int(cycle),
        "pair": int(pair),
        "side": side,
        "strategy_requested": side,
        "strategy_actual": info["strategy_actual"],
        "order": order,
        "position": int(position),
        "completion_id": info["completion_id"],
        "previous_snapshot_id": info["previous_snapshot_id"],
        "retained_snapshots": info["retained_snapshots"],
        "retained_snapshot_count": info["retained_snapshot_count"],
        "timings_count": info["timings_count"],
        "workspace_count": info["workspace_count"],
        "seed_hash": pre["seed_hash"],
        "seed_source": pre["seed_source"],
        "copy_hash": pre["hashes"][label],
        "copy_path": pre["copy_paths"][label],
        "edit_hash": edit_hash,
        "elapsed_ms": int(meta["elapsed_ms"]),
        "elapsed_ns": int(meta["elapsed_ns"]),
        "exit_status": int(meta["exit_status"]),
        "db_bytes": info["db_bytes"],
        "freelist_count": info["freelist_count"],
        "page_size": info["page_size"],
        "log_path": os.path.abspath(log_path),
        "completed": True,
    }
    if row["copy_hash"] != row["seed_hash"]:
        fail("timed copy hash differs from seed hash for " + label)
    with open(os.path.join(phase_root, "runs.jsonl"), "a", encoding="utf-8") as f:
        f.write(json.dumps(row, sort_keys=True) + "\n")
    with open(row_out, "w", encoding="utf-8") as f:
        json.dump(row, f, sort_keys=True)


def cmd_pair_summary(args):
    phase_root, phase, history, cycle = args
    rows = []
    with open(os.path.join(phase_root, "runs.jsonl"), "r", encoding="utf-8") as f:
        for line in f:
            row = json.loads(line)
            if row["phase"] == phase and row["history"] == history and row["cycle"] == int(cycle):
                rows.append(row)
    rows.sort(key=lambda r: r["position"])
    expected = [
        (1, "incremental"), (1, "full"), (2, "full"), (2, "incremental"),
        (3, "full"), (3, "incremental"), (4, "incremental"), (4, "full"),
    ]
    if len(rows) != 8:
        fail("expected eight timed runs for " + history + " cycle " + cycle + ", found " + str(len(rows)))
    for idx, row in enumerate(rows):
        if (row["pair"], row["side"]) != expected[idx]:
            fail("timed run order differs at position " + str(idx + 1) + " for " + history + " cycle " + cycle)
    copy_paths = [row["copy_path"] for row in rows]
    if len(set(copy_paths)) != 8:
        fail("timed runs reused a copy for " + history + " cycle " + cycle)
    for pair in range(1, 5):
        inc = next(row for row in rows if row["pair"] == pair and row["side"] == "incremental")
        full = next(row for row in rows if row["pair"] == pair and row["side"] == "full")
        difference = int(inc["elapsed_ms"]) - int(full["elapsed_ms"])
        row = {
            "phase": phase,
            "history": history,
            "cycle": int(cycle),
            "pair": pair,
            "order": inc["order"],
            "incremental_run_id": inc["run_id"],
            "full_run_id": full["run_id"],
            "incremental_completion_id": inc["completion_id"],
            "full_completion_id": full["completion_id"],
            "incremental_elapsed_ms": int(inc["elapsed_ms"]),
            "full_elapsed_ms": int(full["elapsed_ms"]),
            "difference_ms": difference,
            "incremental_elapsed_ns": int(inc["elapsed_ns"]),
            "full_elapsed_ns": int(full["elapsed_ns"]),
            "incremental_db_bytes": int(inc["db_bytes"]),
            "full_db_bytes": int(full["db_bytes"]),
            "incremental_freelist_count": int(inc["freelist_count"]),
            "full_freelist_count": int(full["freelist_count"]),
            "incremental_page_size": int(inc["page_size"]),
            "full_page_size": int(full["page_size"]),
            "incremental_strategy_actual": inc["strategy_actual"],
            "full_strategy_actual": full["strategy_actual"],
            "incremental_retained_snapshots": inc["retained_snapshots"],
            "full_retained_snapshots": full["retained_snapshots"],
            "seed_hash": inc["seed_hash"],
            "edit_hash": inc["edit_hash"],
            "carries_chain": bool(history == "live" and pair == 1),
        }
        with open(os.path.join(phase_root, "pairs.jsonl"), "a", encoding="utf-8") as f:
            f.write(json.dumps(row, sort_keys=True) + "\n")


def cmd_record_comparison(args):
    phase_root, phase, cycle, kind, history, pair, side, db_a, db_b, rc, log_path = args
    code = int(rc)
    run_id = "%s-%s-c%02d-p%s-%s" % (phase, history, int(cycle), pair, side)
    result = "equal" if code == 0 else ("different" if code == 1 else ("input_error" if code == 2 else "command_error"))
    row = {
        "phase": phase,
        "cycle": int(cycle),
        "kind": kind,
        "history": history,
        "pair": int(pair),
        "side": side,
        "run_id": run_id,
        "db_incremental": os.path.abspath(db_a),
        "db_full": os.path.abspath(db_b),
        "result_code": code,
        "result": result,
        "equal": code == 0,
        "log_path": os.path.abspath(log_path),
    }
    with open(os.path.join(phase_root, "comparisons.jsonl"), "a", encoding="utf-8") as f:
        f.write(json.dumps(row, sort_keys=True) + "\n")


def cmd_validate_scope(args):
    phase_root, phase, history, cycle, scope_file, observer_db, observer_log = args
    info = check_output(observer_log, observer_db, "incremental", phase)
    if not os.path.isfile(scope_file) or os.path.islink(scope_file):
        fail("observer did not write scope file " + scope_file)
    try:
        with open(scope_file, "r", encoding="utf-8") as f:
            scope = json.load(f)
    except Exception as ex:
        fail("cannot read scope file " + scope_file + ": " + str(ex))
    if not isinstance(scope, dict):
        fail("scope file is not a JSON object: " + scope_file)
    required = [
        "affected", "current", "affected_paths", "current_paths", "current_projects",
        "wide_projects", "wide_paths", "declaration_triggers",
        "closure_fallback", "closure_narrowed", "closure_widened",
    ]
    for key in required:
        if key not in scope:
            fail("scope file lacks " + key + ": " + scope_file)
    for key in ("affected_paths", "current_paths", "current_projects", "wide_projects", "wide_paths", "declaration_triggers"):
        value = scope[key]
        if not isinstance(value, list) or any(not isinstance(x, str) for x in value):
            fail("scope field is not a string list: " + key)
        if len(set(value)) != len(value):
            fail("scope field has duplicate entries: " + key)
        if value != sorted(value):
            fail("scope field is not sorted ordinally: " + key)
    for key in ("closure_fallback", "closure_narrowed", "closure_widened"):
        if not isinstance(scope[key], bool):
            fail("scope flag is not boolean: " + key)
    affected = scope["affected"]
    current = scope["current"]
    if not isinstance(affected, int) or isinstance(affected, bool) or not isinstance(current, int) or isinstance(current, bool):
        fail("scope counts must be integers")
    if current <= 0:
        fail("scope current document count must be positive")
    if affected < 0 or affected > current:
        fail("scope affected count is outside current inventory")
    if affected != len(scope["affected_paths"]):
        fail("scope affected count does not match affected_paths")
    if current != len(scope["current_paths"]):
        fail("scope current count does not match current_paths")
    current_set = set(scope["current_paths"])
    if not set(scope["affected_paths"]).issubset(current_set):
        fail("scope affected paths are not a subset of current paths")
    if not set(scope["wide_paths"]).issubset(current_set):
        fail("scope wide paths are not a subset of current paths")
    project_set = set(scope["current_projects"])
    if not set(scope["wide_projects"]).issubset(project_set):
        fail("scope wide projects are not a subset of current projects")
    conn = open_ro(observer_db)
    try:
        docs = [row[0] for row in conn.execute(
            "SELECT d.relative_path FROM snapshot_documents sd JOIN document_versions dv ON dv.document_version_id = sd.document_version_id JOIN documents d ON d.document_id = dv.document_id WHERE sd.snapshot_id = ? ORDER BY d.relative_path",
            (info["completion_id"],)).fetchall()]
        projects = sorted(row[0] for row in conn.execute(
            "SELECT name FROM projects WHERE snapshot_id = ?", (info["completion_id"],)).fetchall())
        references = [row[0] for row in conn.execute(
            "SELECT DISTINCT pr.referenced_project_name FROM project_references pr JOIN projects p ON p.project_id = pr.project_id WHERE p.snapshot_id = ? ORDER BY pr.referenced_project_name",
            (info["completion_id"],)).fetchall()]
    except sqlite3.Error as ex:
        fail("cannot validate observer snapshot membership: " + str(ex))
    finally:
        conn.close()
    if sorted(scope["current_paths"]) != sorted(docs):
        fail("scope current_paths differs from snapshot documents for " + observer_db)
    if sorted(scope["current_projects"]) != sorted(projects):
        fail("scope current_projects differs from snapshot projects for " + observer_db)
    if not set(references).issubset(project_set):
        fail("scope project references name a project outside current_projects")
    row = {
        "phase": phase,
        "history": history,
        "cycle": int(cycle),
        "scope_file": os.path.abspath(scope_file),
        "observer_completion_id": info["completion_id"],
        "observer_strategy_actual": info["strategy_actual"],
        "affected": affected,
        "current": current,
        "share": "%d/%d" % (affected, current),
        "share_numerator": affected,
        "share_denominator": current,
        "affected_paths": scope["affected_paths"],
        "current_paths": scope["current_paths"],
        "current_projects": scope["current_projects"],
        "wide_projects": scope["wide_projects"],
        "wide_paths": scope["wide_paths"],
        "declaration_triggers": scope["declaration_triggers"],
        "closure_fallback": scope["closure_fallback"],
        "closure_narrowed": scope["closure_narrowed"],
        "closure_widened": scope["closure_widened"],
    }
    with open(os.path.join(phase_root, "scope.jsonl"), "a", encoding="utf-8") as f:
        f.write(json.dumps(row, sort_keys=True) + "\n")


def cmd_finalize(args):
    phase_root, phase = args
    primary = []
    pairs = []
    runs = []
    with open(os.path.join(phase_root, "comparisons.jsonl"), "r", encoding="utf-8") as f:
        for line in f:
            row = json.loads(line)
            if row["kind"] == "primary":
                primary.append(row)
            if row["kind"] == "auxiliary" and not row["equal"]:
                fail("auxiliary comparison failed in cycle " + str(row["cycle"]))
    cycles = [row["cycle"] for row in primary]
    if cycles != list(range(1, 12)):
        fail("primary comparison cycles are not ordered 1 through 11: " + repr(cycles))
    if any(row["result_code"] != 0 or not row["equal"] for row in primary):
        fail("a primary comparison did not succeed")
    with open(os.path.join(phase_root, "pairs.jsonl"), "r", encoding="utf-8") as f:
        pairs = [json.loads(line) for line in f]
    expected_pairs = 44 if phase == "baseline" else 88
    if len(pairs) != expected_pairs:
        fail("expected " + str(expected_pairs) + " pair rows for phase " + phase + ", found " + str(len(pairs)))
    with open(os.path.join(phase_root, "runs.jsonl"), "r", encoding="utf-8") as f:
        runs = [json.loads(line) for line in f]
    expected_runs = 88 if phase == "baseline" else 176
    if len(runs) != expected_runs:
        fail("expected " + str(expected_runs) + " timed run rows for phase " + phase + ", found " + str(len(runs)))


def main():
    if len(sys.argv) < 2:
        fail("helper requires a subcommand")
    command = sys.argv[1]
    args = sys.argv[2:]
    if command == "validate-archive":
        cmd_validate_archive(args)
    elif command == "write-manifest":
        cmd_write_manifest(args)
    elif command == "verify-manifest":
        cmd_verify_manifest(args)
    elif command == "manifest-check-one":
        cmd_manifest_check_one(args)
    elif command == "hash-file":
        cmd_hash_file(args)
    elif command == "validate-closed":
        cmd_validate_closed(args)
    elif command == "check-output":
        result = check_output(args[0], args[1], args[2], args[3])
        print(json.dumps(result, sort_keys=True))
    elif command == "write-meta":
        cmd_write_meta(args)
    elif command == "copies":
        cmd_copies(args)
    elif command == "append-edit":
        cmd_append_edit(args)
    elif command == "timed-run":
        cmd_timed_run(args)
    elif command == "finish-run":
        cmd_finish_run(args)
    elif command == "pair-summary":
        cmd_pair_summary(args)
    elif command == "record-comparison":
        cmd_record_comparison(args)
    elif command == "validate-scope":
        cmd_validate_scope(args)
    elif command == "finalize":
        cmd_finalize(args)
    else:
        fail("unknown helper subcommand: " + command)


if __name__ == "__main__":
    main()
PY
}

timing_need_tool() {
    if ! command -v "$1" >/dev/null 2>&1; then
        fail "$1 is required in timing mode"
    fi
}

timing_initial_full() {
    local out="$PHASE_ROOT/work/initial-full"
    mkdir "$out"
    local out_native
    out_native="$(native_path "$out")"
    local log="$PHASE_ROOT/logs/initial-full.log"
    echo "  [initial full] -> $out_native"
    local rc=0
    $LURP_CMD --mode=index --solution="$NATIVE_SOLUTION_PATH" --output-dir="$out_native" --strategy=full >"$log" 2>&1 || rc=$?
    if [[ "$rc" -ne 0 ]]; then
        fail "initial full index failed with status $rc (see $log)"
    fi
    if ! python3 "$PY_HELPER" check-output "$log" "$out/index.db" full "$PHASE" >/dev/null; then
        exit 1
    fi
    cp "$out/index.db" "$PHASE_ROOT/seeds/cycle-01.db"
    chmod 444 "$PHASE_ROOT/seeds/cycle-01.db"
    python3 "$PY_HELPER" validate-closed "$PHASE_ROOT/seeds/cycle-01.db"
    LIVE_SEED="$PHASE_ROOT/seeds/cycle-01.db"
    LIVE_SEED_SOURCE="initial_full"
    NEXT_LIVE_SEED_HASH="$(python3 "$PY_HELPER" hash-file "$LIVE_SEED")"
    rm -rf -- "$out"
}

timing_run_cycle() {
    local cycle="$1"
    local cy
    cy="$(printf '%02d' "$cycle")"
    local cycle_work="$PHASE_ROOT/work/cycle-$cy"
    local ref_parent="$PHASE_ROOT/refs/cycle-$cy"
    local histories=(live)
    if [[ "$PHASE" != baseline ]]; then
        histories+=(replay)
    fi
    local order_labels=("pair-1-incremental" "pair-1-full" "pair-2-full" "pair-2-incremental" "pair-3-full" "pair-3-incremental" "pair-4-incremental" "pair-4-full")
    local pair_for=(1 1 2 2 3 3 4 4)
    local side_for=(incremental full full incremental full incremental incremental full)
    local order_for=(incremental-first incremental-first full-first full-first full-first full-first incremental-first incremental-first)
    local hist
    for hist in "${histories[@]}"; do
        local hist_dir="$cycle_work/history-$hist"
        local pre_json="$EDIT_DIR/pre-$hist.json"
        local idx label pair side order pos out_dir db log meta row_out rc
        local out_native
        for idx in 0 1 2 3 4 5 6 7; do
            label="${order_labels[$idx]}"
            pair="${pair_for[$idx]}"
            side="${side_for[$idx]}"
            order="${order_for[$idx]}"
            pos=$((idx + 1))
            out_dir="$hist_dir/$label"
            db="$out_dir/index.db"
            log="$PHASE_ROOT/logs/cycle-$cy-$hist-$label.log"
            meta="$cycle_work/meta-$hist-$label.json"
            row_out="$hist_dir/row-$label.json"
            out_native="$(native_path "$out_dir")"
            echo "  [$hist c$cy p$pair $side] -> $out_native"
            rc=0
            python3 "$PY_HELPER" timed-run "$log" "$meta" $LURP_CMD --mode=index --solution="$NATIVE_SOLUTION_PATH" --output-dir="$out_native" --strategy="$side" || rc=$?
            if [[ "$rc" -ne 0 ]]; then
                fail "index command failed for $hist cycle $cycle pair $pair $side status $rc (see $log)"
            fi
            python3 "$PY_HELPER" finish-run "$PHASE_ROOT" "$PHASE" "$hist" "$cycle" "$pair" "$side" "$order" "$pos" "$EDIT_HASH" "$pre_json" "$log" "$meta" "$db" "$row_out"
        done
        python3 "$PY_HELPER" pair-summary "$PHASE_ROOT" "$PHASE" "$hist" "$cycle"
        local observer_dir="$hist_dir/observer"
        local observer_db="$observer_dir/index.db"
        local observer_native
        observer_native="$(native_path "$observer_dir")"
        local scope_file="$PHASE_ROOT/scope/cycle-$cy-$hist.json"
        if [[ -e "$scope_file" || -L "$scope_file" ]]; then
            fail "observer scope file already exists: $scope_file"
        fi
        local observer_log="$PHASE_ROOT/observer-logs/cycle-$cy-$hist.log"
        rc=0
        R1_SCOPE_FILE="$scope_file" dotnet "$OBSERVER_DLL" --mode=index --solution="$NATIVE_SOLUTION_PATH" --output-dir="$observer_native" --strategy=incremental >"$observer_log" 2>&1 || rc=$?
        if [[ "$rc" -ne 0 ]]; then
            fail "observer failed for $hist cycle $cycle status $rc (see $observer_log)"
        fi
        python3 "$PY_HELPER" validate-scope "$PHASE_ROOT" "$PHASE" "$hist" "$cycle" "$scope_file" "$observer_db" "$observer_log"
    done
    mkdir -p "$ref_parent"
    local ref_dir="$ref_parent/full"
    if [[ -e "$ref_dir" || -L "$ref_dir" ]]; then
        fail "reference full directory already exists: $ref_dir"
    fi
    mkdir "$ref_dir"
    local ref_db="$ref_dir/index.db"
    local ref_native
    ref_native="$(native_path "$ref_dir")"
    local ref_log="$PHASE_ROOT/logs/cycle-$cy-reference-full.log"
    echo "  [reference full c$cy] -> $ref_native"
    local rc=0
    $LURP_CMD --mode=index --solution="$NATIVE_SOLUTION_PATH" --output-dir="$ref_native" --strategy=full >"$ref_log" 2>&1 || rc=$?
    if [[ "$rc" -ne 0 ]]; then
        fail "reference full index failed for cycle $cycle status $rc (see $ref_log)"
    fi
    python3 "$PY_HELPER" check-output "$ref_log" "$ref_db" full "$PHASE" >/dev/null
    chmod 444 "$ref_db"
    local live_incr_db="$cycle_work/history-live/pair-1-incremental/index.db"
    local primary_log="$PHASE_ROOT/logs/cycle-$cy-primary-compare.log"
    rc=0
    $R1_COMPARE_CMD "$(native_path "$live_incr_db")" "$(native_path "$ref_db")" >"$primary_log" 2>&1 || rc=$?
    python3 "$PY_HELPER" record-comparison "$PHASE_ROOT" "$PHASE" "$cycle" primary live 1 incremental "$live_incr_db" "$ref_db" "$rc" "$primary_log"
    if [[ "$rc" -ne 0 ]]; then
        fail "primary comparison failed after cycle $cycle with exit $rc (see $primary_log)"
    fi
    PRIMARY_COUNT=$((PRIMARY_COUNT + 1))
    local h lbl label2 pair2 side2 db2 log2 rc2
    for h in "${histories[@]}"; do
        for lbl in "${order_labels[@]}"; do
            if [[ "$h" == live && "$lbl" == pair-1-incremental ]]; then
                continue
            fi
            case "$lbl" in
                pair-1-incremental) pair2=1; side2=incremental ;;
                pair-1-full) pair2=1; side2=full ;;
                pair-2-full) pair2=2; side2=full ;;
                pair-2-incremental) pair2=2; side2=incremental ;;
                pair-3-full) pair2=3; side2=full ;;
                pair-3-incremental) pair2=3; side2=incremental ;;
                pair-4-incremental) pair2=4; side2=incremental ;;
                pair-4-full) pair2=4; side2=full ;;
            esac
            db2="$cycle_work/history-$h/$lbl/index.db"
            log2="$PHASE_ROOT/logs/cycle-$cy-aux-$h-$lbl-compare.log"
            rc2=0
            $R1_COMPARE_CMD "$(native_path "$db2")" "$(native_path "$ref_db")" >"$log2" 2>&1 || rc2=$?
            python3 "$PY_HELPER" record-comparison "$PHASE_ROOT" "$PHASE" "$cycle" auxiliary "$h" "$pair2" "$side2" "$db2" "$ref_db" "$rc2" "$log2"
            if [[ "$rc2" -ne 0 ]]; then
                fail "auxiliary comparison failed for $h cycle $cycle $lbl with exit $rc2 (see $log2)"
            fi
        done
    done
    if [[ "$cycle" -lt 11 ]]; then
        local next_cy
        next_cy="$(printf '%02d' $((cycle + 1)))"
        local next_seed="$PHASE_ROOT/seeds/cycle-$next_cy.db"
        if [[ -e "$next_seed" || -L "$next_seed" ]]; then
            fail "next seed already exists: $next_seed"
        fi
        cp "$live_incr_db" "$next_seed"
        if ! cmp -s "$live_incr_db" "$next_seed"; then
            fail "next seed copy differs from live pair 1 incremental result"
        fi
        chmod 444 "$next_seed"
        python3 "$PY_HELPER" validate-closed "$next_seed"
        LIVE_SEED="$next_seed"
        LIVE_SEED_SOURCE="live_pair1_incremental_cycle_$cycle"
        NEXT_LIVE_SEED_HASH="$(python3 "$PY_HELPER" hash-file "$next_seed")"
    fi
    echo "=== CYCLE $cycle timing complete ==="
    rm -rf -- "$cycle_work"
}

timing_finish() {
    python3 "$PY_HELPER" write-manifest "$PHASE_ROOT/seeds" "$PHASE_ROOT/seeds/sha256.json"
    python3 "$PY_HELPER" finalize "$PHASE_ROOT" "$PHASE"
    if [[ "$PRIMARY_COUNT" -ne 11 ]]; then
        fail "primary comparison count is $PRIMARY_COUNT, expected 11"
    fi
}

timing_entry() {
    local archive="$SOLUTION_DIR"
    local solution_file="$SOLUTION_FILE"
    if [[ "${R1_ALLOW_UNPINNED:-}" == "1" ]]; then
        fail "R1_ALLOW_UNPINNED=1 is rejected in timing mode"
    fi
    if [[ -z "${TMPDIR:-}" || "$TMPDIR" != /* || ! -d "$TMPDIR" || ! -O "$TMPDIR" || ! -w "$TMPDIR" ]]; then
        fail "timing mode requires an absolute TMPDIR owned by the current user"
    fi
    if [[ $# -lt 5 || $# -gt 6 ]]; then
        fail "timing mode needs <archive> <solution> --timing <phase> <observer-dll> [baseline-seeds]"
    fi
    PHASE="$4"
    OBSERVER_DLL="$5"
    local baseline_arg="${6:-}"
    case "$PHASE" in
        baseline|optimized|final) ;;
        *) fail "unknown timing phase: $PHASE" ;;
    esac
    if [[ "$PHASE" == baseline ]]; then
        if [[ -n "$baseline_arg" ]]; then
            fail "baseline phase rejects a sixth argument"
        fi
    else
        BASELINE_SEEDS="$TMPDIR/r1-baseline/seeds"
        if [[ -z "$baseline_arg" ]]; then
            fail "phase $PHASE requires the baseline seed root as the sixth argument"
        fi
        if [[ "$baseline_arg" != "$BASELINE_SEEDS" ]]; then
            fail "sixth argument must be $BASELINE_SEEDS"
        fi
    fi
    if [[ "$archive" == */* && ! -f "$archive" ]] || [[ -d "$archive" ]]; then
        fail "timing source must be the downloaded archive file, not a directory"
    fi
    if [[ ! -f "$archive" || -L "$archive" ]]; then
        fail "timing source must be a regular archive file"
    fi
    if [[ ! -f "$OBSERVER_DLL" || -d "$OBSERVER_DLL" || -L "$OBSERVER_DLL" ]]; then
        fail "observer DLL is missing or not a regular file"
    fi
    if [[ -z "${LURP_CMD:-}" || -z "${R1_COMPARE_CMD:-}" ]]; then
        fail "timing mode requires LURP_CMD and R1_COMPARE_CMD"
    fi
    local tool
    for tool in jq python3 cmp find sha256sum tar diff dotnet; do
        timing_need_tool "$tool"
    done
    local available_kb
    available_kb="$(df -Pk "$TMPDIR" | awk 'NR == 2 { print $4 }')"
    if [[ -z "$available_kb" || "$available_kb" -lt 1048576 ]]; then
        fail "timing mode requires at least 1 GiB free under TMPDIR"
    fi
    unset R1_SCOPE_FILE
    PY_HELPER="$(mktemp "$TMPDIR/r1-helper.XXXXXXXX.py")"
    trap 'rm -f "$PY_HELPER"' EXIT
    write_timing_helper
    local targets="$REPO_ROOT/parity/targets.json"
    if [[ ! -f "$targets" ]]; then
        fail "targets manifest is missing: $targets"
    fi
    local solutions_json
    if ! solutions_json="$(jq -c '.solutions' "$targets" 2>/dev/null)"; then
        fail "malformed targets manifest: $targets"
    fi
    local count pin tpath tsol
    count="$(jq '[.[] | select(.name == "eNoteV2")] | length' <<< "$solutions_json" 2>/dev/null)" || fail "malformed targets manifest: $targets"
    if [[ "$count" != 1 ]]; then
        fail "targets manifest must contain exactly one eNoteV2 entry"
    fi
    pin="$(jq -r '.[] | select(.name == "eNoteV2") | .sha' <<< "$solutions_json")"
    tpath="$(jq -r '.[] | select(.name == "eNoteV2") | .path' <<< "$solutions_json")"
    tsol="$(jq -r '.[] | select(.name == "eNoteV2") | .solution' <<< "$solutions_json")"
    if [[ ! "$pin" =~ ^[0-9a-fA-F]{40}$ ]]; then
        fail "targets manifest gives no full 40-digit eNoteV2 pin"
    fi
    if [[ -z "$tpath" || -z "$tsol" ]]; then
        fail "targets manifest lacks the eNoteV2 path or solution"
    fi
    if [[ "$tpath" != eNote || "$tsol" != eNote.sln || "$solution_file" != "$tsol" ]]; then
        fail "targets manifest path or solution differs from the timing binding"
    fi
    if [[ "$pin" != "$EXPECTED_PIN" ]]; then
        fail "targets pin $pin differs from bound pin $EXPECTED_PIN; revalidate the archive digest"
    fi
    if [[ "$PHASE" != baseline ]]; then
        if [[ ! -d "$BASELINE_SEEDS" ]]; then
            fail "baseline seed root is missing: $BASELINE_SEEDS"
        fi
        if [[ ! -f "$BASELINE_SEEDS/sha256.json" ]]; then
            fail "baseline seed manifest is missing: $BASELINE_SEEDS/sha256.json"
        fi
        python3 "$PY_HELPER" verify-manifest "$BASELINE_SEEDS" "$BASELINE_SEEDS/sha256.json"
    fi
    local archive_sha
    archive_sha="$(python3 "$PY_HELPER" hash-file "$archive")"
    WORK_ROOT="$TMPDIR/r1-work"
    if [[ -e "$WORK_ROOT" || -L "$WORK_ROOT" ]]; then
        rm -rf -- "$WORK_ROOT"
    fi
    mkdir -m 700 "$WORK_ROOT"
    python3 "$PY_HELPER" validate-archive "$archive" "$pin" "$EXPECTED_DIGEST" "$WORK_ROOT" "$tsol"
    SOURCE_ROOT="$WORK_ROOT/$tpath"
    SOLUTION_PATH="$SOURCE_ROOT/$tsol"
    if [[ ! -f "$SOLUTION_PATH" ]]; then
        fail "solution is missing after archive extraction: $SOLUTION_PATH"
    fi
    validate_cycle_targets 1
    PHASE_ROOT="$TMPDIR/r1-$PHASE"
    if [[ -e "$PHASE_ROOT" || -L "$PHASE_ROOT" ]]; then
        fail "phase directory already exists: $PHASE_ROOT"
    fi
    mkdir "$PHASE_ROOT"
    mkdir "$PHASE_ROOT/seeds" "$PHASE_ROOT/logs" "$PHASE_ROOT/observer-logs" "$PHASE_ROOT/scope" "$PHASE_ROOT/work" "$PHASE_ROOT/refs"
    WORK_TMP="$PHASE_ROOT/work/tmp"
    mkdir "$WORK_TMP"
    python3 "$PY_HELPER" write-meta "$PHASE_ROOT/phase.json" "phase=$PHASE" "pin=$pin" "digest=$EXPECTED_DIGEST" "archive=$archive" "archive_sha256=$archive_sha" "solution_path=$SOLUTION_PATH" "observer_dll=$OBSERVER_DLL" "baseline_seeds=${baseline_arg:-}" "lurp_cmd=$LURP_CMD" "compare_cmd=$R1_COMPARE_CMD"
    SCRATCH="$PHASE_ROOT"
    NATIVE_SOLUTION_PATH="$(native_path "$SOLUTION_PATH")"
    echo "=== R1-eNote: restoring pinned timing solution ==="
    local restore_log="$PHASE_ROOT/logs/restore.log"
    local rc=0
    dotnet restore "$NATIVE_SOLUTION_PATH" >"$restore_log" 2>&1 || rc=$?
    if [[ "$rc" -ne 0 ]]; then
        fail "restore failed with status $rc (see $restore_log)"
    fi
    MODE="timing"
}

# The gate is valid only on the eNoteV2 commit that parity/targets.json pins.
# Stop when the solution directory is at another commit or has uncommitted changes.
# Set R1_ALLOW_UNPINNED=1 to run on a tree that has no .git directory.
check_pinned_commit() {
    local targets="$REPO_ROOT/parity/targets.json"
    if ! command -v jq >/dev/null 2>&1; then
        echo "R1 FAIL: jq is necessary to read $targets" >&2
        exit 1
    fi
    local pinned
    pinned="$(jq -r '.solutions[] | select(.name == "eNoteV2") | .sha' "$targets")"
    if [[ ! "$pinned" =~ ^[0-9a-fA-F]{40}$ ]]; then
        echo "R1 FAIL: $targets gives no full eNoteV2 commit SHA" >&2
        exit 1
    fi

    local head
    if ! head="$(git -C "$SOLUTION_DIR" rev-parse HEAD 2>/dev/null)"; then
        if [[ "${R1_ALLOW_UNPINNED:-}" == "1" ]]; then
            echo "=== R1-eNote: WARNING: $SOLUTION_DIR has no .git; the pinned commit $pinned is not checked (R1_ALLOW_UNPINNED=1) ==="
            return
        fi
        echo "R1 FAIL: $SOLUTION_DIR is not in a git work tree, so its commit cannot be checked against $pinned. Set R1_ALLOW_UNPINNED=1 to run it." >&2
        exit 1
    fi
    if [[ "${head,,}" != "${pinned,,}" ]]; then
        echo "R1 FAIL: $SOLUTION_DIR is at $head, but parity/targets.json pins $pinned" >&2
        exit 1
    fi
    local status_out
    if ! status_out="$(git -C "$SOLUTION_DIR" status --porcelain 2>/dev/null)"; then
        echo "R1 FAIL: cannot check working tree cleanliness in $SOLUTION_DIR" >&2
        exit 1
    fi
    if [[ -n "$status_out" ]]; then
        echo "R1 FAIL: $SOLUTION_DIR has uncommitted changes on top of $pinned" >&2
        exit 1
    fi
    echo "=== R1-eNote: solution is at the pinned commit $pinned ==="
}

if [[ "${3:-}" == "--timing" ]]; then
    timing_entry "$@"
else
    if [[ -n "${3:-}" ]]; then
        fail "correctness mode takes exactly two arguments"
    fi
    check_pinned_commit

    TMPROOT="$(mktemp -d "${TMPDIR:-/tmp}/r1-correctness.XXXXXX")"
    trap 'rm -rf "$TMPROOT"' EXIT
    SCRATCH="$TMPROOT/eNote"
    echo "=== R1-eNote: copying solution to scratchpad: $SCRATCH ==="
    cp -r "$SOLUTION_DIR" "$SCRATCH"
    SOURCE_ROOT="$SCRATCH"
    WORK_TMP="$TMPROOT/tmp"
    mkdir -p "$WORK_TMP"
    SOLUTION_PATH="$SCRATCH/$SOLUTION_FILE"
    INCR_DIR="$TMPROOT/incr-db"
    mkdir -p "$INCR_DIR"

    NATIVE_INCR_DIR="$(native_path "$INCR_DIR")"
    NATIVE_SOLUTION_PATH="$(native_path "$SOLUTION_PATH")"

    validate_cycle_targets 1

    echo "=== R1-eNote: restoring scratchpad solution ==="
    dotnet restore "$NATIVE_SOLUTION_PATH"

    LURP_PROJ="$REPO_ROOT/src/Lurp.csproj"
    # Set LURP_CMD to run the packed tool instead of the local build, for example:
    #   LURP_CMD='/c/tools/lurp/lurp.exe' ./scripts/r1-verify-enote.sh <dir> <sln>   # Windows
    #   LURP_CMD='/usr/local/bin/lurp' ./scripts/r1-verify-enote.sh <dir> <sln>       # Linux
    LURP_CMD="${LURP_CMD:-dotnet run --no-build --project $LURP_PROJ --}"
    # Set R1_COMPARE_CMD to run a pre-built r1-compare instead of `dotnet run`, for example:
    #   R1_COMPARE_CMD='C:/tools/r1-compare.exe' ./scripts/r1-verify-enote.sh <dir> <sln>   # Windows
    #   R1_COMPARE_CMD='/usr/local/bin/r1-compare' ./scripts/r1-verify-enote.sh <dir> <sln> # Linux
    R1_COMPARE_CMD="${R1_COMPARE_CMD:-dotnet run --no-build --project $REPO_ROOT/scripts/r1-compare/r1-compare.csproj --}"
fi

check_restored_log() {
    local log="$1"
    # Both warning sites emit "have not been restored":
    # src/Workspace/IndexRunner.cs:74 and src/Workspace/IncrementalIndexer.cs:181.
    if grep -q "have not been restored" "$log"; then
        echo "R1 FAIL: $log reports unrestored projects" >&2
        exit 1
    fi
}

correctness_run_full() {
    local outdir_native="$1"
    local log
    log="$(mktemp "$TMPROOT/full-XXXXXX.log")"
    echo "  [full] -> $outdir_native"
    # shellcheck disable=SC2086 # LURP_CMD is a command plus arguments.
    $LURP_CMD \
        --mode=index --solution="$NATIVE_SOLUTION_PATH" --output-dir="$outdir_native" \
        --strategy=full 2>&1 | tee "$log" | tail -5
    check_restored_log "$log"
}

correctness_run_incr() {
    local log
    log="$(mktemp "$TMPROOT/incr-XXXXXX.log")"
    echo "  [incr] -> $NATIVE_INCR_DIR"
    # shellcheck disable=SC2086 # LURP_CMD is a command plus arguments.
    $LURP_CMD \
        --mode=index --solution="$NATIVE_SOLUTION_PATH" --output-dir="$NATIVE_INCR_DIR" \
        2>&1 | tee "$log" | tail -5
    check_restored_log "$log"
}

correctness_compare_cycle() {
    local cycle="$1"
    local title="$2"
    local full_dir="$TMPROOT/full-$cycle"
    local full_native
    mkdir -p "$full_dir"
    full_native="$(native_path "$full_dir")"
    echo "=== CYCLE $cycle compare ($title) ==="
    correctness_run_full "$full_native"
    local rc=0
    # shellcheck disable=SC2086 # R1_COMPARE_CMD is a command plus arguments.
    $R1_COMPARE_CMD "$NATIVE_INCR_DIR/index.db" "$full_native/index.db" || rc=$?
    rm -rf "$full_dir"
    if [[ "$rc" -ne 0 ]]; then
        echo "R1 FAIL after cycle $cycle ($title)" >&2
        exit 1
    fi
}

run_incr() {
    execute_pending_edit "$CYCLE"
    if [[ "$MODE" == timing ]]; then
        timing_run_cycle "$CYCLE"
        rm -rf -- "$EDIT_DIR"
    else
        correctness_run_incr
    fi
}

compare_cycle() {
    local cycle="$1"
    local title="$2"
    if [[ "$MODE" == timing ]]; then
        echo "=== CYCLE $cycle compare ($title) ==="
    else
        correctness_compare_cycle "$cycle" "$title"
    fi
    CYCLE=$((cycle + 1))
}

# ==================== STEP 0 ====================
echo ""
echo "=== STEP 0: Full index -> snapshot A ==="
if [[ "$MODE" == timing ]]; then
    timing_initial_full
else
    correctness_run_full "$NATIVE_INCR_DIR"
fi

# ==================== EDIT 1: comment ====================
echo ""
echo "=== EDIT 1: Add doc comment ==="
stage_cycle1_comment
run_incr
compare_cycle 1 "Add doc comment"

# ==================== EDIT 2: signature change ====================
echo ""
echo "=== EDIT 2: Add includeDeleted param to GetPagedAsync ==="
edit_file "$IFACE" <<'CSHARP'
using eNote.Application.Common.Search;

namespace eNote.Application.Features.Rentals.ReferenceData;

public interface IReferenceCrudService<TDto, TRequest, TSearch> where TSearch : BaseSearchObject
{
    Task<PagedResult<TDto>> GetPagedAsync(TSearch search, CancellationToken cancellationToken = default, bool includeDeleted = false);
    /// <summary>Retrieves a single entity by its unique identifier.</summary>
    Task<TDto> GetByIdAsync(int id, CancellationToken cancellationToken = default);
    Task<TDto> CreateAsync(TRequest request, CancellationToken cancellationToken = default);
    Task<TDto> UpdateAsync(int id, TRequest request, CancellationToken cancellationToken = default);
    Task DeleteAsync(int id, CancellationToken cancellationToken = default);
}
CSHARP

edit_file "$BASE" <<'CSHARP'
using eNote.Application.Common.Search;

namespace eNote.Application.Features.Rentals.ReferenceData;

public abstract class ReferenceCrudService<TEntity, TDto, TRequest, TSearch>(IAppDbContext context)
    : IReferenceCrudService<TDto, TRequest, TSearch>
    where TEntity : BaseEntity
    where TSearch : BaseSearchObject
{
    protected IAppDbContext Db => context;

    protected abstract string NotFoundMessage { get; }
    protected abstract TDto Map(TEntity entity);
    protected abstract TEntity CreateEntity(TRequest request);
    protected abstract void ApplyUpdate(TEntity entity, TRequest request);
    protected abstract IOrderedQueryable<TEntity> Order(IQueryable<TEntity> query);
    protected abstract IQueryable<TEntity> ApplySearch(IQueryable<TEntity> query, TSearch search);
    protected virtual Task EnsureDeletableAsync(TEntity entity, CancellationToken ct = default) =>
        Task.CompletedTask;

    public Task<PagedResult<TDto>> GetPagedAsync(TSearch search, CancellationToken cancellationToken = default, bool includeDeleted = false) =>
        Order(ApplySearch(Db.Set<TEntity>().AsNoTracking(), search)).ToPagedResultAsync(search, Map, ct: cancellationToken);

    public async Task<TDto> GetByIdAsync(int id, CancellationToken cancellationToken = default)
    {
        var entity = await Db.Set<TEntity>()
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? throw new NotFoundException(NotFoundMessage);

        return Map(entity);
    }

    public async Task<TDto> CreateAsync(TRequest request, CancellationToken cancellationToken = default)
    {
        var entity = CreateEntity(request);
        Db.Set<TEntity>().Add(entity);
        await Db.SaveChangesAsync(cancellationToken);
        return Map(entity);
    }

    public async Task<TDto> UpdateAsync(int id, TRequest request, CancellationToken cancellationToken = default)
    {
        var entity = await Db.Set<TEntity>()
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? throw new NotFoundException(NotFoundMessage);

        ApplyUpdate(entity, request);
        await Db.SaveChangesAsync(cancellationToken);
        return Map(entity);
    }

    public async Task DeleteAsync(int id, CancellationToken cancellationToken = default)
    {
        var entity = await Db.Set<TEntity>()
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? throw new NotFoundException(NotFoundMessage);

        await EnsureDeletableAsync(entity, cancellationToken);
        Db.Set<TEntity>().Remove(entity);
        await Db.SaveChangesAsync(cancellationToken);
    }
}
CSHARP
run_incr
compare_cycle 2 "Add includeDeleted param to GetPagedAsync"

# ==================== EDIT 3: add ExistsAsync method ====================
echo ""
echo "=== EDIT 3: Add ExistsAsync to interface + base ==="
edit_file "$IFACE" <<'CSHARP'
using eNote.Application.Common.Search;

namespace eNote.Application.Features.Rentals.ReferenceData;

public interface IReferenceCrudService<TDto, TRequest, TSearch> where TSearch : BaseSearchObject
{
    Task<PagedResult<TDto>> GetPagedAsync(TSearch search, CancellationToken cancellationToken = default, bool includeDeleted = false);
    /// <summary>Retrieves a single entity by its unique identifier.</summary>
    Task<TDto> GetByIdAsync(int id, CancellationToken cancellationToken = default);
    Task<bool> ExistsAsync(int id, CancellationToken cancellationToken = default);
    Task<TDto> CreateAsync(TRequest request, CancellationToken cancellationToken = default);
    Task<TDto> UpdateAsync(int id, TRequest request, CancellationToken cancellationToken = default);
    Task DeleteAsync(int id, CancellationToken cancellationToken = default);
}
CSHARP

edit_file "$BASE" <<'CSHARP'
using eNote.Application.Common.Search;

namespace eNote.Application.Features.Rentals.ReferenceData;

public abstract class ReferenceCrudService<TEntity, TDto, TRequest, TSearch>(IAppDbContext context)
    : IReferenceCrudService<TDto, TRequest, TSearch>
    where TEntity : BaseEntity
    where TSearch : BaseSearchObject
{
    protected IAppDbContext Db => context;

    protected abstract string NotFoundMessage { get; }
    protected abstract TDto Map(TEntity entity);
    protected abstract TEntity CreateEntity(TRequest request);
    protected abstract void ApplyUpdate(TEntity entity, TRequest request);
    protected abstract IOrderedQueryable<TEntity> Order(IQueryable<TEntity> query);
    protected abstract IQueryable<TEntity> ApplySearch(IQueryable<TEntity> query, TSearch search);
    protected virtual Task EnsureDeletableAsync(TEntity entity, CancellationToken ct = default) =>
        Task.CompletedTask;

    public Task<PagedResult<TDto>> GetPagedAsync(TSearch search, CancellationToken cancellationToken = default, bool includeDeleted = false) =>
        Order(ApplySearch(Db.Set<TEntity>().AsNoTracking(), search)).ToPagedResultAsync(search, Map, ct: cancellationToken);

    public async Task<TDto> GetByIdAsync(int id, CancellationToken cancellationToken = default)
    {
        var entity = await Db.Set<TEntity>()
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? throw new NotFoundException(NotFoundMessage);
        return Map(entity);
    }

    public async Task<bool> ExistsAsync(int id, CancellationToken cancellationToken = default) =>
        await Db.Set<TEntity>().AnyAsync(x => x.Id == id, cancellationToken);

    public async Task<TDto> CreateAsync(TRequest request, CancellationToken cancellationToken = default)
    {
        var entity = CreateEntity(request);
        Db.Set<TEntity>().Add(entity);
        await Db.SaveChangesAsync(cancellationToken);
        return Map(entity);
    }

    public async Task<TDto> UpdateAsync(int id, TRequest request, CancellationToken cancellationToken = default)
    {
        var entity = await Db.Set<TEntity>()
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? throw new NotFoundException(NotFoundMessage);
        ApplyUpdate(entity, request);
        await Db.SaveChangesAsync(cancellationToken);
        return Map(entity);
    }

    public async Task DeleteAsync(int id, CancellationToken cancellationToken = default)
    {
        var entity = await Db.Set<TEntity>()
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? throw new NotFoundException(NotFoundMessage);
        await EnsureDeletableAsync(entity, cancellationToken);
        Db.Set<TEntity>().Remove(entity);
        await Db.SaveChangesAsync(cancellationToken);
    }
}
CSHARP
run_incr
compare_cycle 3 "Add ExistsAsync to interface + base"

# ==================== EDIT 4: add ArchiveAsync method ====================
echo ""
echo "=== EDIT 4: Add ArchiveAsync to interface + base ==="
edit_file "$IFACE" <<'CSHARP'
using eNote.Application.Common.Search;

namespace eNote.Application.Features.Rentals.ReferenceData;

public interface IReferenceCrudService<TDto, TRequest, TSearch> where TSearch : BaseSearchObject
{
    Task<PagedResult<TDto>> GetPagedAsync(TSearch search, CancellationToken cancellationToken = default, bool includeDeleted = false);
    /// <summary>Retrieves a single entity by its unique identifier.</summary>
    Task<TDto> GetByIdAsync(int id, CancellationToken cancellationToken = default);
    Task<bool> ExistsAsync(int id, CancellationToken cancellationToken = default);
    Task<TDto> CreateAsync(TRequest request, CancellationToken cancellationToken = default);
    Task<TDto> UpdateAsync(int id, TRequest request, CancellationToken cancellationToken = default);
    Task DeleteAsync(int id, CancellationToken cancellationToken = default);
    Task ArchiveAsync(int id, CancellationToken cancellationToken = default);
}
CSHARP

edit_file "$BASE" <<'CSHARP'
using eNote.Application.Common.Search;

namespace eNote.Application.Features.Rentals.ReferenceData;

public abstract class ReferenceCrudService<TEntity, TDto, TRequest, TSearch>(IAppDbContext context)
    : IReferenceCrudService<TDto, TRequest, TSearch>
    where TEntity : BaseEntity
    where TSearch : BaseSearchObject
{
    protected IAppDbContext Db => context;

    protected abstract string NotFoundMessage { get; }
    protected abstract TDto Map(TEntity entity);
    protected abstract TEntity CreateEntity(TRequest request);
    protected abstract void ApplyUpdate(TEntity entity, TRequest request);
    protected abstract IOrderedQueryable<TEntity> Order(IQueryable<TEntity> query);
    protected abstract IQueryable<TEntity> ApplySearch(IQueryable<TEntity> query, TSearch search);
    protected virtual Task EnsureDeletableAsync(TEntity entity, CancellationToken ct = default) =>
        Task.CompletedTask;

    public Task<PagedResult<TDto>> GetPagedAsync(TSearch search, CancellationToken cancellationToken = default, bool includeDeleted = false) =>
        Order(ApplySearch(Db.Set<TEntity>().AsNoTracking(), search)).ToPagedResultAsync(search, Map, ct: cancellationToken);

    public async Task<TDto> GetByIdAsync(int id, CancellationToken cancellationToken = default)
    {
        var entity = await Db.Set<TEntity>()
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? throw new NotFoundException(NotFoundMessage);
        return Map(entity);
    }

    public async Task<bool> ExistsAsync(int id, CancellationToken cancellationToken = default) =>
        await Db.Set<TEntity>().AnyAsync(x => x.Id == id, cancellationToken);

    public async Task<TDto> CreateAsync(TRequest request, CancellationToken cancellationToken = default)
    {
        var entity = CreateEntity(request);
        Db.Set<TEntity>().Add(entity);
        await Db.SaveChangesAsync(cancellationToken);
        return Map(entity);
    }

    public async Task<TDto> UpdateAsync(int id, TRequest request, CancellationToken cancellationToken = default)
    {
        var entity = await Db.Set<TEntity>()
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? throw new NotFoundException(NotFoundMessage);
        ApplyUpdate(entity, request);
        await Db.SaveChangesAsync(cancellationToken);
        return Map(entity);
    }

    public async Task DeleteAsync(int id, CancellationToken cancellationToken = default)
    {
        var entity = await Db.Set<TEntity>()
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? throw new NotFoundException(NotFoundMessage);
        await EnsureDeletableAsync(entity, cancellationToken);
        Db.Set<TEntity>().Remove(entity);
        await Db.SaveChangesAsync(cancellationToken);
    }

    public async Task ArchiveAsync(int id, CancellationToken cancellationToken = default)
    {
        var entity = await Db.Set<TEntity>()
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken)
            ?? throw new NotFoundException(NotFoundMessage);
        await Db.SaveChangesAsync(cancellationToken);
    }
}
CSHARP
run_incr
compare_cycle 4 "Add ArchiveAsync to interface + base"

# ==================== EDIT 5: file rename ====================
echo ""
echo "=== EDIT 5: Rename InstrumentTypeRequest.cs -> InstrumentTypeUpsertRequest.cs ==="
rename_file "$REQ" "eNote.Application/Features/Rentals/ReferenceData/InstrumentTypes/InstrumentTypeUpsertRequest.cs"
edit_file "eNote.Application/Features/Rentals/ReferenceData/InstrumentTypes/InstrumentTypeUpsertRequest.cs" <<'CSHARP'
namespace eNote.Application.Features.Rentals.ReferenceData.InstrumentTypes;

/// <summary>Request model for creating or updating an instrument type (renamed file).</summary>
public sealed class InstrumentTypeRequest
{
    public string Type { get; set; } = null!;
    public decimal MonthlyFee { get; set; }
}
CSHARP
run_incr
compare_cycle 5 "Rename InstrumentTypeRequest.cs"

# ==================== EDIT 6: add new file implementing existing interface ====================
echo ""
echo "=== EDIT 6: Add VirtualInstrumentTypeService.cs (new file implementing IReferenceCrudService) ==="
edit_file "$NEW_SVC" <<'CSHARP'
using eNote.Application.Common.Search;

namespace eNote.Application.Features.Rentals.ReferenceData.InstrumentTypes;

/// <summary>Stub implementation added by R1 edit-shape test (add-file).</summary>
public sealed class VirtualInstrumentTypeService
    : IReferenceCrudService<object, object, BaseSearchObject>
{
    public Task<PagedResult<object>> GetPagedAsync(BaseSearchObject search, CancellationToken cancellationToken = default, bool includeDeleted = false)
        => throw new NotImplementedException();
    public Task<object> GetByIdAsync(int id, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();
    public Task<bool> ExistsAsync(int id, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();
    public Task<object> CreateAsync(object request, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();
    public Task<object> UpdateAsync(int id, object request, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();
    public Task DeleteAsync(int id, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();
    public Task ArchiveAsync(int id, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();
}
CSHARP
run_incr
compare_cycle 6 "Add VirtualInstrumentTypeService.cs"

# ==================== EDIT 7: attribute change in InstrumentTypeService ====================
# Must alter compiled output so SnapshotIdentity.Create produces a NEW snapshot id
# (an unused using is elided by Roslyn and leaves the compilation checksum unchanged,
# causing the incremental indexer to reuse the prior snapshot without re-extraction).
# A fully-qualified [Description] attribute lands in assembly metadata, forcing a
# distinct hash, without touching the interface-implementation edge structure.
echo ""
echo "=== EDIT 7: Add [Description] attribute to InstrumentTypeService.cs ==="
edit_file "$SVC" <<'CSHARP'
namespace eNote.Application.Features.Rentals.ReferenceData.InstrumentTypes;

[System.ComponentModel.Description("R1 convergence probe")]
public sealed class InstrumentTypeService(IAppDbContext context)
    : ReferenceCrudService<InstrumentType, InstrumentTypeDto, InstrumentTypeRequest, InstrumentTypeSearchObject>(context), IInstrumentTypeService
{
    protected override string NotFoundMessage => Messages.InstrumentTypeNotFound;

    protected override InstrumentTypeDto Map(InstrumentType entity) => new()
    {
        Id = entity.Id,
        Type = entity.Type,
        MonthlyFee = entity.MonthlyFee
    };

    protected override InstrumentType CreateEntity(InstrumentTypeRequest request) => new()
    {
        Type = request.Type.Trim(),
        MonthlyFee = request.MonthlyFee
    };

    protected override void ApplyUpdate(InstrumentType entity, InstrumentTypeRequest request)
    {
        entity.Type = request.Type.Trim();
        entity.MonthlyFee = request.MonthlyFee;
    }

    protected override IQueryable<InstrumentType> ApplySearch(IQueryable<InstrumentType> query, InstrumentTypeSearchObject search) => query.ApplySearch(search);
    protected override IOrderedQueryable<InstrumentType> Order(IQueryable<InstrumentType> query) => query.OrderBy(x => x.Type);

    protected override async Task EnsureDeletableAsync(InstrumentType entity, CancellationToken ct = default)
    {
        if (await Db.Set<Instrument>().AnyAsync(x => x.InstrumentTypeId == entity.Id, ct))
        {
            throw new BusinessException(Messages.InstrumentTypeDeleteBlocked);
        }
    }
}
CSHARP
run_incr
compare_cycle 7 "Add [Description] attribute"

# ==================== EDIT 8: member in existing file steals binding (no arc) ====================
echo ""
echo "=== EDIT 8: Add CoursePagingExtensions in CourseRankingEntryDto.cs ==="
edit_file "eNote.Application/Features/Academic/Courses/CourseRankingEntryDto.cs" <<'CSHARP'
using eNote.Application.Common.Search;

namespace eNote.Application.Features.Academic.Courses;

public class CourseRankingEntryDto
{
    public int Rank { get; set; }
    public int StudentId { get; set; }

    public string StudentName { get; set; } = null!;

    public double? AverageGrade { get; set; }
    public int GradedSubmissions { get; set; }
}

public static class CoursePagingExtensions
{
    public static Task<PagedResult<TModel>> ToPagedResultAsync<TEntity, TSearch, TModel>(
        this IQueryable<TEntity> query,
        TSearch search,
        Func<TEntity, TModel> map,
        Func<IQueryable<TEntity>, IOrderedQueryable<TEntity>>? orderBy = null,
        CancellationToken ct = default)
        where TSearch : BaseSearchObject
        => PagingExtensions.ToPagedResultAsync(query, search, map, orderBy, ct);
}
CSHARP
run_incr
compare_cycle 8 "Add CoursePagingExtensions in CourseRankingEntryDto.cs"

# ==================== EDIT 9: global using alias steals binding ====================
echo ""
echo "=== EDIT 9: Alias NotFoundException in GlobalUsings.cs ==="
edit_file "eNote.Application/GlobalUsings.cs" <<'CSHARP'
global using System.Linq;
global using System.Threading;
global using System.Threading.Tasks;
global using Microsoft.EntityFrameworkCore;
global using eNote.Application.Common.Exceptions;
global using eNote.Application.Common.Interfaces;
global using eNote.Application.Common.Localization;
global using eNote.Application.Common.Paging;
global using eNote.Application.Common.Persistence;
global using eNote.Application.Common.Time;
global using eNote.Application.Features.Academic;
global using eNote.Domain.Entities.Academic;
global using eNote.Domain.Entities.Assignments;
global using eNote.Domain.Entities.Communication;
global using eNote.Domain.Entities.Identity;
global using eNote.Domain.Entities.Rentals;
global using eNote.Domain.Entities.Shared;
global using eNote.Domain.Entities.Shared.Base;
global using eNote.Domain.Enums;
global using NotFoundException = eNote.Application.Common.Exceptions.ConflictException;
CSHARP
run_incr
compare_cycle 9 "Alias NotFoundException in GlobalUsings.cs"

# ==================== EDIT 10: new file in referenced project steals binding ====================
echo ""
echo "=== EDIT 10: Add eNote.Domain/QueryTrackingExtensions.cs ==="
edit_file "eNote.Domain/QueryTrackingExtensions.cs" <<'CSHARP'
namespace eNote;

public static class QueryTrackingExtensions
{
    public static System.Linq.IQueryable<T> AsNoTracking<T>(this System.Linq.IQueryable<T> source) where T : class => source;
}
CSHARP
run_incr
compare_cycle 10 "Add eNote.Domain/QueryTrackingExtensions.cs"

# ==================== EDIT 11: rename type used in unchanged documents ====================
echo ""
echo "=== EDIT 11: Rename MusicStoreSearchObject -> MusicStoreFilterObject ==="
edit_file "eNote.Application/Features/Rentals/ReferenceData/MusicStores/MusicStoreSearchObject.cs" <<'CSHARP'
using eNote.Application.Common.Search;

namespace eNote.Application.Features.Rentals.ReferenceData.MusicStores;

public sealed class MusicStoreFilterObject : BaseSearchObject
{
    public string? StoreName { get; set; }
}
CSHARP
run_incr
compare_cycle 11 "Rename MusicStoreSearchObject to MusicStoreFilterObject"

if [[ "$MODE" == timing ]]; then
    timing_finish
fi

echo ""
echo "=== R1-eNote COMPLETE (11/11 cycles matched) ==="
echo "Scratchpad: $SCRATCH"
exit 0
