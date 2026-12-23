using System.Globalization;

namespace Lurp.Workspace;

/// <summary>
///     The single owner for the freshness object in CLI and MCP output (B22).
///     <see cref="Cheap" /> keeps the eight-key shape the read-only surfaces have
///     always emitted; the two <see cref="ForStatus" /> overloads emit the thirteen-key
///     shape <c>lurp_status</c> uses, with every key always present.
///     <c>full_check_error</c> is null unless a requested full check failed or could not run.
/// </summary>
internal static class FreshnessJson
{
    public static object Cheap(FreshnessStamp stamp, int maxDocuments = 50)
    {
        var sample = CapSample(stamp.ChangedDocumentsSample, maxDocuments, out var truncated);
        return new
        {
            state = stamp.State,
            method = stamp.Method,
            changed_document_count = stamp.ChangedDocumentCount,
            changed_documents_sample = sample,
            changed_documents_sample_truncated = truncated,
            checked_at_utc = FormatCheckedAt(stamp.CheckedAtUtc),
            snapshot_id = stamp.SnapshotId,
            scope = stamp.Scope
        };
    }

    /// <summary>The text <c>full_check_error</c> carries when the full check was asked for but no solution is available.</summary>
    public const string FullCheckNotRun = "full check not run: no solution is available (start serve with --solution=)";

    /// <summary>Sets <c>full_check_error</c> when a requested full check failed or could not run.</summary>
    public static void SetFullCheckError(Dictionary<string, object?> freshness, string? error)
    {
        freshness["full_check_error"] = error;
    }

    /// <summary>
    ///     Describes a failed full check: <c>"&lt;TypeName&gt;: &lt;message&gt;"</c>, or the message
    ///     alone for a <see cref="WorkspaceUnreadableException" />; capped at 500 characters.
    /// </summary>
    public static string DescribeFullCheckFailure(Exception ex)
    {
        var text = ex is WorkspaceUnreadableException ? ex.Message : $"{ex.GetType().Name}: {ex.Message}";
        return text.Length > 500 ? text[..500] + "..." : text;
    }

    public readonly record struct CappedMismatches(IReadOnlyList<object> Rows, bool Truncated, int Total);

    public static CappedMismatches CapMismatches(IReadOnlyList<SnapshotMismatch> mismatches, int max)
    {
        var rows = mismatches
            .Take(max)
            .Select(m => (object)new
            {
                kind = m.Kind.ToString(),
                description = m.Description,
                document = m.Document?.ToString(),
                detail = m.Detail
            })
            .ToList();
        return new CappedMismatches(rows, mismatches.Count > rows.Count, mismatches.Count);
    }

    public static Dictionary<string, object?> ForStatus(FreshnessStamp stamp, int maxDocuments)
    {
        var sample = CapSample(stamp.ChangedDocumentsSample, maxDocuments, out var truncated);
        return Build(
            stamp.State,
            stamp.Method,
            stamp.Scope,
            stamp.SnapshotId,
            stamp.CheckedAtUtc,
            stamp.ChangedDocumentCount,
            sample,
            truncated,
            IsFresh(stamp.State),
            null,
            null,
            null);
    }

    public static Dictionary<string, object?> ForStatus(string snapshotId, WorkspaceFreshness.FreshnessResult result, DateTime checkedAtUtc, int maxDocuments, int maxMismatches, bool includeMismatches)
    {
        var documents = result.Mismatches
            .Where(m => m.Document != null)
            .Select(m => m.Document!.Value.ToString())
            .Distinct(StringComparer.Ordinal)
            .ToList();

        List<string>? sample;
        bool sampleTruncated;
        if (includeMismatches && result.Mismatches.Count > 0)
        {
            // The sample is redundant when the mismatch rows themselves are present.
            sample = null;
            sampleTruncated = false;
        }
        else
        {
            sample = CapSample(documents, maxDocuments, out sampleTruncated);
        }

        var capped = CapMismatches(result.Mismatches, maxMismatches);
        return Build(
            result.IsFresh ? "fresh" : "stale",
            "full",
            "full",
            snapshotId,
            checkedAtUtc,
            documents.Count,
            sample,
            sampleTruncated,
            result.IsFresh,
            includeMismatches ? capped.Rows : null,
            includeMismatches ? capped.Truncated : (bool?)null,
            result.Mismatches.Count);
    }

    private static string FormatCheckedAt(DateTime value) => value.ToString("O", CultureInfo.InvariantCulture);

    private static List<string> CapSample(IReadOnlyList<string> full, int max, out bool truncated)
    {
        var capped = full.Take(max).ToList();
        truncated = full.Count > capped.Count;
        return capped;
    }

    private static bool? IsFresh(string state)
    {
        return state switch
        {
            "fresh" => true,
            "stale" => false,
            _ => null
        };
    }

    private static Dictionary<string, object?> Build(
        string state,
        string method,
        string scope,
        string snapshotId,
        DateTime checkedAtUtc,
        int changedDocumentCount,
        IReadOnlyList<string>? sample,
        bool? sampleTruncated,
        bool? isFresh,
        object? mismatches,
        object? mismatchesTruncated,
        object? mismatchesTotal,
        string? fullCheckError = null)
    {
        return new Dictionary<string, object?>
        {
            ["state"] = state,
            ["method"] = method,
            ["scope"] = scope,
            ["snapshot_id"] = snapshotId,
            ["checked_at_utc"] = FormatCheckedAt(checkedAtUtc),
            ["changed_document_count"] = changedDocumentCount,
            ["changed_documents_sample"] = sample,
            ["changed_documents_sample_truncated"] = sample == null ? null : sampleTruncated,
            ["is_fresh"] = isFresh,
            ["mismatches"] = mismatches,
            ["mismatches_truncated"] = mismatchesTruncated,
            ["mismatches_total"] = mismatchesTotal,
            ["full_check_error"] = fullCheckError
        };
    }
}
