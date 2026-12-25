using System.Globalization;
using System.Text;

namespace Lurp.Mcp.Formatting;

internal static class McpIndexFormatter
{
    internal static string Format(IndexOperationSnapshot snapshot)
    {
        var sb = new StringBuilder();
        sb.Append("index operation=").Append(snapshot.OperationId)
          .Append(" status=").Append(snapshot.Status);
        if (snapshot.CancelRequested)
            sb.Append(" cancel_requested");
        sb.Append('\n');
        sb.Append("started: ").Append(snapshot.StartedAtUtc.ToString("O", CultureInfo.InvariantCulture)).Append('\n');
        if (snapshot.FinishedAtUtc.HasValue)
            sb.Append("finished: ").Append(snapshot.FinishedAtUtc.Value.ToString("O", CultureInfo.InvariantCulture)).Append('\n');
        if (!string.IsNullOrEmpty(snapshot.PreviousSnapshotId))
            sb.Append("previous_snapshot: ").Append(snapshot.PreviousSnapshotId).Append('\n');
        if (!string.IsNullOrEmpty(snapshot.ResultSnapshotId))
            sb.Append("result_snapshot: ").Append(snapshot.ResultSnapshotId).Append('\n');
        if (snapshot.ErrorMessage is not null)
        {
            sb.Append("error: ");
            if (!string.IsNullOrEmpty(snapshot.ErrorCode))
                sb.Append('[').Append(snapshot.ErrorCode).Append("] ");
            sb.Append(McpTextPrimitives.SanitizeInline(snapshot.ErrorMessage)).Append('\n');
        }
        if (snapshot.ErrorData is McpReasonPayload reason && !string.IsNullOrEmpty(reason.remediation))
            sb.Append("remediation: ").Append(McpTextPrimitives.SanitizeInline(reason.remediation)).Append('\n');
        sb.Append("progress: offset=").Append(snapshot.ProgressOffset.ToString(CultureInfo.InvariantCulture))
          .Append(" next=").Append(snapshot.NextProgressOffset.ToString(CultureInfo.InvariantCulture));
        if (snapshot.ProgressOmitted != 0)
            sb.Append(" omitted=").Append(snapshot.ProgressOmitted.ToString(CultureInfo.InvariantCulture));
        sb.Append('\n');
        foreach (var line in snapshot.Progress)
            sb.Append("  ").Append(McpTextPrimitives.SanitizeInline(line)).Append('\n');
        return McpTextPrimitives.Finish(sb);
    }
}
