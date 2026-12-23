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

EDIT_STARTED=0
CYCLE=1

fail() {
    echo "R1 FAIL: $*" >&2
    exit 1
}

tree_manifest() {
    local root="$1" out="$2"
    (cd "$root" && find . -type f ! -path '*/bin/*' ! -path '*/obj/*' ! -path './bin/*' ! -path './obj/*' ! -path './.git/*' -print0 | LC_ALL=C sort -z | xargs -0 -r sha256sum) > "$out"
}

manifest_hash_for() {
    awk -v p="$2" '{ f = substr($0, 67); sub(/\r$/, "", f); if (f == p) { print $1; found = 1 } } END { if (!found) print "" }' "$1"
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
    rm -rf -- "$EDIT_DIR"
    EDIT_STARTED=0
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

if [[ -n "${3:-}" ]]; then
    fail "takes exactly two arguments"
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

check_restored_log() {
    local log="$1"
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
    correctness_run_incr
}

compare_cycle() {
    local cycle="$1"
    local title="$2"
    correctness_compare_cycle "$cycle" "$title"
    CYCLE=$((cycle + 1))
}

# ==================== STEP 0 ====================
echo ""
echo "=== STEP 0: Full index -> snapshot A ==="
correctness_run_full "$NATIVE_INCR_DIR"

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

echo ""
echo "=== R1-eNote COMPLETE (11/11 cycles matched) ==="
echo "Scratchpad: $SCRATCH"
exit 0
