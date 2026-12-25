using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lurp.Storage;
using ModelContextProtocol.Protocol;

namespace Lurp.Tests.Mcp;

internal static class McpReplyReader
{
    private static readonly Regex NumberedLine = new(@"^(\d+)\|(.*)$", RegexOptions.Compiled);
    private static readonly Regex LocLine = new(@"^(\S+):(\d+):(\d+)-(\d+):(\d+)( \[gen\])?$", RegexOptions.Compiled);
    private static readonly Regex DocSpan = new(@"^(.*):(\d+)(?:-(\d+))?$", RegexOptions.Compiled);
    private static readonly Regex DocRange = new(@"^(.*):(\d+)-(\d+)$", RegexOptions.Compiled);
    private static readonly Regex TargetLine = new(@"^(.*):(\d+)-(\d+)$", RegexOptions.Compiled);

    internal static string CompactId(string symbolId)
    {
        if (string.IsNullOrEmpty(symbolId) || BoundaryNodeInfo.IsNodeId(symbolId))
            return symbolId;
        return SymbolId.DocCommentIdOf(symbolId);
    }

    internal static string StripGlobal(string? value) =>
        string.IsNullOrEmpty(value) ? string.Empty : value.Replace("global::", string.Empty, StringComparison.Ordinal);

    internal sealed record TransitionFact(string? From12, string To12);
    internal sealed record PageFact(int Returned, int? Total, int? Remaining, string? PageEnd, string? NextCursor);
    internal sealed record ContinueFact(string Tool, Dictionary<string, string> RawArgs)
    {
        internal Dictionary<string, object?> ToMcpArguments()
        {
            var result = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var (key, value) in RawArgs)
            {
                result[key] = key switch
                {
                    "relations" or "dispatch" or "projects" or "group_by" or "kinds" => value.Split(',', StringSplitOptions.RemoveEmptyEntries),
                    "start_line" or "end_line" or "line" or "limit" or "max_depth" or "max_hops" => int.Parse(value, CultureInfo.InvariantCulture),
                    "exclude_tests" or "include_generated" or "exclude_generated" => bool.Parse(value),
                    _ => value
                };
            }
            return result;
        }
    }

    internal sealed record Segment(string? Key, string Value);

    internal sealed record NavigateTargetFact(string SymbolId, string DocumentPath, int StartLine, int EndLine);
    internal sealed record SymbolLocationFact(string DocumentPath, int StartLine, int StartColumn, int EndLine, int EndColumn, bool IsGenerated);

    internal sealed record SymbolSummaryFact(
        string SymbolId, string DocCommentId, string FullyQualifiedName, string Kind,
        int DeclarationCount, bool IsPartial, SymbolLocationFact[] Locations)
    {
        public bool Equals(SymbolSummaryFact? other) =>
            other is not null
            && SymbolId == other.SymbolId
            && DocCommentId == other.DocCommentId
            && FullyQualifiedName == other.FullyQualifiedName
            && Kind == other.Kind
            && DeclarationCount == other.DeclarationCount
            && IsPartial == other.IsPartial
            && Locations.SequenceEqual(other.Locations);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(SymbolId);
            hash.Add(DocCommentId);
            hash.Add(FullyQualifiedName);
            hash.Add(Kind);
            hash.Add(DeclarationCount);
            hash.Add(IsPartial);
            foreach (var location in Locations)
                hash.Add(location);
            return hash.ToHashCode();
        }
    }

    internal sealed record AnnotationFact(string Kind, string Value, string? DocumentPath);
    internal sealed record SourceSegmentFact(string DocumentPath, int StartLine, int EndLine, string Text, int[] LineNumbers);

    internal sealed record SymbolItemFact(
        bool IsError,
        string[] Requested,
        string? Error,
        string SymbolId,
        string Kind,
        string? FullyQualifiedName,
        string? Project,
        bool IsPartial,
        int DeclarationCount,
        SymbolLocationFact[] Locations,
        string? Signature,
        Dictionary<string, string> Meta,
        AnnotationFact[] Annotations,
        SourceSegmentFact[] SourceSegments,
        string? SourceText,
        bool SourceTruncated,
        ContinueFact? Continue);

    internal sealed record GetSymbolFacts(
        string SnapshotId, TransitionFact? Transition, string Freshness, string FreshnessState, bool IsActive,
        string? Mode, string? Document, NavigateTargetFact? NavigateTarget, bool HasTargetLine,
        SymbolItemFact[] Items, PageFact? Page);

    internal sealed record OutlineDeclarationFact(
        string SymbolId, string Kind, int StartLine, int EndLine,
        int? SignatureStartLine, int? NameStartLine, bool IsPartial, bool IsGenerated);

    internal sealed record OutlineFacts(
        string SnapshotId, TransitionFact? Transition, string Freshness, string FreshnessState, bool IsActive,
        string Document, OutlineDeclarationFact[] Declarations, PageFact Page);

    internal sealed record LineWindowFacts(
        string SnapshotId, TransitionFact? Transition, string Freshness, string FreshnessState, bool IsActive,
        string Document, int StartLine, int EndLine, int TotalLines, bool Truncated,
        string SourceText, int[] LineNumbers, ContinueFact? Continue);

    internal sealed record SearchSourceFact(string DocumentPath, string Snippet);
    internal sealed record SearchSymbolFact(string SymbolId, string Kind, string? DocumentPath, int? StartLine, bool IsGenerated);
    internal sealed record SearchFacts(
        string SnapshotId, TransitionFact? Transition, string Freshness, string FreshnessState, bool IsActive,
        string Query, string Type, SearchSourceFact[] Sources, SearchSymbolFact[] Symbols, PageFact Page);

    internal sealed record QuerySpanFact(string Document, int StartLine, int EndLine);
    internal sealed record QueryAnchorFact(
        string Kind, string SymbolId, string? Fqn, string? Project, bool External, int LineCount,
        string? Signature, QuerySpanFact[] Spans);
    internal sealed record QueryFacetFact(string Direction, string Relation, int Symbols, int Relationships, int Sites);
    internal sealed record QuerySiteFact(string Document, int Line, int Column, int EndLine, int EndColumn);
    internal sealed record QueryEvidenceFact(string View, string[]? SourceIds, string? Reason, int? Site);
    internal sealed record QueryRowFact(
        string Direction, string DispatchRoute, string Relation, string Provenance, string SymbolId,
        string? SymbolKind, string? Fqn, string? Project, int SiteCount, bool Unlocated, bool Shortened,
        string? RelationshipSourceId, string? RelationshipTargetId,
        QuerySiteFact[] Sites, QueryEvidenceFact[] Evidence);
    internal sealed record QueryGroupFact(
        string Direction, string DispatchRoute, string Project, int Symbols, int Relationships, int Sites);
    internal sealed record QuerySourceRangeFact(int StartLine, int EndLine, bool Delivered);
    internal sealed record QuerySourceFact(
        string Id, string Document, int StartLine, int EndLine, string Text,
        QuerySourceRangeFact[] Ranges, int[] LineNumbers);
    internal sealed record QueryCountFact(int Matched, int Excluded, int Shown, int Shortened, int Remaining, bool Exact);
    internal sealed record QueryCountsFact(QueryCountFact Symbols, QueryCountFact Relationships, QueryCountFact Sites);
    internal sealed record QueryUnresolvedGroupFact(string Subject, string? Form, int Sites);
    internal sealed record QueryUnresolvedFact(int Sites, int Relationships, int Unlocated, bool Exact, QueryUnresolvedGroupFact[] By);
    internal sealed record QueryUnmodeledFact(string Source, string Scope, int Sites, bool Exact, string[] Reasons);
    internal sealed record QueryScanFact(string? StopReason, long ExaminedEdges, long PendingEdges, int Nodes);

    internal sealed record QueryFacts(
        string SnapshotId, TransitionFact? Transition, bool Pinned, string Freshness, string FreshnessState, bool IsActive,
        QueryAnchorFact Anchor,
        QueryFacetFact[]? Facets, QueryRowFact[]? Rows,
        QueryGroupFact[]? Groups, QuerySourceFact[]? Sources,
        QueryCountsFact? Counts, QueryUnresolvedFact Unresolved, QueryUnmodeledFact[] Unmodeled,
        QueryScanFact Scan, PageFact Page)
    {
        public string AnchorSymbolId => Anchor.SymbolId;
        public string? AnchorFqn => Anchor.Fqn;
        public string AnchorKind => Anchor.Kind;
    }

    internal sealed record ImpactHopFact(string SourceSymbolId, string TargetSymbolId, string EdgeKind, string Provenance);
    internal sealed record ImpactHopDetailFact(
        int Index, string SourceSymbolId, string TargetSymbolId, string EdgeKind, string Provenance,
        string? Document, int? StartLine, int? EndLine, int SiteCount, (string Document, int Line)[] Sites);
    internal sealed record ImpactSymbolFact(
        string SymbolId, int Depth, int ShortestPathCount, bool Frontier,
        int[] HopIndexes, ImpactHopFact[] WitnessHops)
    {
        public bool Equals(ImpactSymbolFact? other) =>
            other is not null
            && SymbolId == other.SymbolId
            && Depth == other.Depth
            && ShortestPathCount == other.ShortestPathCount
            && Frontier == other.Frontier
            && HopIndexes.SequenceEqual(other.HopIndexes)
            && WitnessHops.SequenceEqual(other.WitnessHops);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(SymbolId);
            hash.Add(Depth);
            hash.Add(ShortestPathCount);
            hash.Add(Frontier);
            foreach (var index in HopIndexes)
                hash.Add(index);
            foreach (var hop in WitnessHops)
                hash.Add(hop);
            return hash.ToHashCode();
        }
    }
    internal sealed record ImpactGroupFact(
        string FirstHopSourceSymbolId, string FirstHopTargetSymbolId, string EdgeKind,
        string Provenance, int SymbolCount, int MaxDepth);
    internal sealed record ImpactImplementerFact(string SymbolId, string Provenance, string Document, int Line);
    internal sealed record SemanticCauseFact(string ChangeType, string SymbolId, string? Detail);
    internal sealed record ImpactFacts(
        string SnapshotId, TransitionFact? Transition, string Freshness, string FreshnessState, bool IsActive,
        string SymbolId, string Direction, int MaxDepth, int? Limit, int FrontierCount, int Returned,
        ImpactSymbolFact[] Symbols, ImpactGroupFact[] Groups, ImpactGroupFact[]? AllGroups,
        int? GroupsTotal, bool GroupsTruncated,
        SemanticCauseFact[] SemanticCauses, bool SemanticCausesTruncated,
        ImpactHopDetailFact[] Hops,
        ImpactImplementerFact[] Implementers, int ImplementersTotal, PageFact Page);

    internal sealed record ContextTestFact(
        string SymbolId, string Kind, string EdgeKind, string Provenance, string? Document, int? StartLine, int? EndLine);
    internal sealed record ContextHopFact(string SourceSymbolId, string TargetSymbolId, string EdgeKind, string Provenance);
    internal sealed record ContextPathFact(ContextHopFact[] Hops);
    internal sealed record ContextTopologyFact(int InSymbols, int InPaths, int OutSymbols, int OutPaths, int TotalHops);
    internal sealed record ContextConstraintFact(string Origin, string? AnnotationKind, string Value, string? SymbolId);
    internal sealed record LikelyChangeSiteFact(int Rank, string SymbolId, string Path, string Role);
    internal sealed record AffectedSurfaceFact(string SymbolId, string Kind, string FromTier, string? Document, int? StartLine, int? EndLine);
    internal sealed record UncertaintyEntryFact(string RelationshipKind, string[] SymbolIds, string Description);
    internal sealed record UncertaintyGroupFact(string Kind, int Count, UncertaintyEntryFact[] Items);
    internal sealed record VerificationSuggestionFact(string TestName, string Reason, string Description, string? Command);
    internal sealed record CompletenessFact(
        Dictionary<string, string> Tfms, string[] SkippedAdapters, int? IncompleteTotal,
        Dictionary<string, int> IncompleteByReason, string[] DetailLines);
    internal sealed record ContextSectionFact(
        string Name, int Returned, int? Total, int? Remaining, bool LowerBound,
        QueryRowFact[] Rows, QuerySourceFact[] Sources, ContinueFact[] Continuations);

    internal sealed record ContextFacts(
        string SnapshotId, TransitionFact? Transition, string Freshness, string FreshnessState, bool IsActive,
        int EnvelopeBytes, int CapsuleBytes, int Budget, bool Truncated,
        string Intention, string AnchorSymbolId, string AnchorFqn, string AnchorKind, int? AnchorMaxHops,
        SymbolLocationFact[] AnchorLocations, string? AnchorSource, ContinueFact? AnchorContinue,
        Dictionary<string, ContextSectionFact> Sections,
        ContextTestFact[] RelevantTestItems,
        ContextPathFact[] IncomingPaths, ContextPathFact[] OutgoingPaths,
        ContextTopologyFact? Topology,
        SemanticCauseFact[] SemanticCauses,
        ContextConstraintFact[] Constraints,
        LikelyChangeSiteFact[] LikelyChangeSites,
        AffectedSurfaceFact[] AffectedSurfaceItems,
        UncertaintyGroupFact[] Uncertainties,
        VerificationSuggestionFact[] SuggestedVerification,
        CompletenessFact? Completeness,
        (string Category, string Reason)[] OmittedTiers)
    {
        public string Intent => Intention;
        public string[] DirectCallers => SectionSymbols("direct_callers");
        public string[] Contracts => SectionSymbols("contracts");
        public string[] DirectCallees => SectionSymbols("direct_callees");
        public string[] RelevantTests => RelevantTestItems.Select(t => t.SymbolId).ToArray();
        public string[] RegisteredImplementations => SectionSymbols("registered_implementations");
        public string[] AffectedPublicSurfaces => AffectedSurfaceItems.Select(s => s.SymbolId).ToArray();
        internal string[] SectionSymbols(string name) =>
            Sections.TryGetValue(name, out var section)
                ? section.Rows.Select(r => r.SymbolId).ToArray()
                : [];
    }

    internal sealed record DiffChangeFact(string ChangeType, string SymbolId, string? Detail);
    internal sealed record DiffFacts(
        string FromSnapshot, string ToSnapshot, TransitionFact? Transition, string FreshnessState,
        bool IsActive, int SkippedComparisons, DiffChangeFact[] Changes, PageFact Page)
    {
        public int Returned => Page.Returned;
    }

    internal sealed record DiagnosticFact(
        string Severity, string Id, string? Project, string? Document, int? StartLine, int? StartColumn,
        int? EndLine, int? EndColumn, bool External, string Message);
    internal sealed record DiagnosticsFacts(
        string SnapshotId, TransitionFact? Transition, string FreshnessState, bool IsActive,
        bool AnalyzersSkipped, DiagnosticFact[] Diagnostics, PageFact Page);

    internal sealed record DeadUncertaintyFact(string RelationshipKind, string Description, string[] SymbolIds);
    internal sealed record DeadCandidateFact(
        string Status, string Reason, string Kind, string SymbolId, string? Fqn, string? Project,
        string? Accessibility, string? EffectiveAccessibility, string? Document, int StartLine, int EndLine,
        int DeclarationCount, bool IsGenerated, SymbolLocationFact[] Locations,
        SymbolLocationFact[]? ExtraLocations, int LiveWeak, Dictionary<string, int> ProvenanceBreakdown,
        DeadUncertaintyFact[] Uncertainties);
    internal sealed record DeadCandidatesFacts(
        string SnapshotId, TransitionFact? Transition, string FreshnessState, bool IsActive,
        int DeadCount, int UncertainCount, int UnresolvedCount, int Total,
        DeadCandidateFact[] Candidates, PageFact Page);

    internal sealed record StatusFreshnessDetailFact(
        string State, string Method, string Scope, bool? IsFresh, int Changed,
        int? MismatchesTotal, bool SampleTruncated, bool MismatchesTruncated);
    internal sealed record StatusMismatchFact(string Kind, string? Document, string Description, string? Detail);
    internal sealed record StatusDocumentFreshnessFact(string Document, string State);
    internal sealed record StatusDetailFact(
        string? DatabasePath, int? SchemaVersion, string? LatestSnapshotId, string? SolutionPath, string? SolutionRoot,
        int MaxBytes, string[] Projects, string? Error, string? ErrorMessage, string? Note, string[] ManifestLines);
    internal sealed record StatusFacts(
        bool Indexed, string? SnapshotId, TransitionFact? Transition, int ContractVersion,
        string Freshness, string FreshnessState, bool IsActive, bool AnalyzersSkipped, bool Truncated,
        string? Note, StatusFreshnessDetailFact? FreshnessDetail, string? FullCheckError,
        string[] ChangedDocuments, StatusMismatchFact[] Mismatches,
        StatusDocumentFreshnessFact[] DocumentFreshness, StatusDetailFact? Detail);

    internal sealed record IndexFacts(
        string OperationId, string Status, bool CancelRequested, DateTime StartedAtUtc, DateTime? FinishedAtUtc,
        string? PreviousSnapshotId, string? ResultSnapshotId, string? ErrorCode, string? Error,
        string? Remediation, long ProgressOffset, long NextProgressOffset, long ProgressOmitted,
        string[] ProgressLines);

    internal static (TransitionFact? Transition, string HeaderLine, string[] BodyLines) SplitReply(string text)
    {
        var lines = text.Split('\n');
        var index = 0;
        TransitionFact? transition = null;
        if (lines.Length > 0 && lines[0].StartsWith("snapshot_updated: ", StringComparison.Ordinal))
        {
            var rest = lines[0]["snapshot_updated: ".Length..];
            var parts = rest.Split(" -> ");
            transition = new TransitionFact(parts[0] == "none" ? null : parts[0], parts[1]);
            index = 1;
        }
        var header = index < lines.Length ? lines[index] : string.Empty;
        var body = lines.Length > index + 1 ? lines[(index + 1)..] : [];
        return (transition, header, body);
    }

    internal static (string Tool, Dictionary<string, string> Fields, HashSet<string> Flags) ParseHeader(string line)
    {
        var space = line.IndexOf(' ');
        var tool = space < 0 ? line : line[..space];
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var flags = new HashSet<string>(StringComparer.Ordinal);
        if (space < 0)
            return (tool, fields, flags);
        var rest = line[(space + 1)..];
        var i = 0;
        while (i < rest.Length)
        {
            while (i < rest.Length && char.IsWhiteSpace(rest[i]))
                i++;
            if (i >= rest.Length)
                break;
            if (rest[i] == '"')
            {
                flags.Add(ReadQuoted(rest, ref i));
                continue;
            }
            var start = i;
            var eq = -1;
            var j = i;
            while (j < rest.Length && !char.IsWhiteSpace(rest[j]))
            {
                if (rest[j] == '=' && eq < 0)
                    eq = j;
                j++;
            }
            if (eq < 0)
            {
                flags.Add(rest[start..j]);
                i = j;
                continue;
            }
            var key = rest[start..eq];
            i = eq + 1;
            string value;
            if (i < rest.Length && rest[i] == '"')
            {
                value = ReadQuoted(rest, ref i);
            }
            else
            {
                var vs = i;
                while (i < rest.Length && !char.IsWhiteSpace(rest[i]))
                    i++;
                value = rest[vs..i];
            }
            if (key == "freshness" && value == "stale" && i + 1 < rest.Length && rest[i] == ' ' && rest[i + 1] == '(')
            {
                var close = rest.IndexOf(')', i);
                if (close > i)
                {
                    value += rest[i..(close + 1)];
                    i = close + 1;
                }
            }
            fields[key] = value;
        }
        return (tool, fields, flags);
    }

    internal static PageFact ParsePageLine(string line)
    {
        var segments = ScanSegments(line["page: ".Length..]);
        var first = segments[0].Value;
        int returned;
        int? total = null;
        var slash = first.IndexOf('/');
        if (slash >= 0)
        {
            returned = int.Parse(first[..slash], CultureInfo.InvariantCulture);
            total = int.Parse(first[(slash + 1)..], CultureInfo.InvariantCulture);
        }
        else
        {
            returned = int.Parse(first, CultureInfo.InvariantCulture);
        }
        int? remaining = null;
        string? pageEnd = null;
        string? nextCursor = null;
        foreach (var seg in segments.Skip(1))
        {
            if (seg.Key == "remaining")
                remaining = int.Parse(seg.Value, CultureInfo.InvariantCulture);
            else if (seg.Key == "page_end")
                pageEnd = seg.Value;
            else if (seg.Key == "next_cursor")
                nextCursor = seg.Value;
        }
        return new PageFact(returned, total, remaining, pageEnd, nextCursor);
    }

    internal static ContinueFact ParseContinueLine(string line)
    {
        var segments = ScanSegments(line["continue: ".Length..]);
        var tool = segments[0].Value;
        var args = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var seg in segments.Skip(1))
            if (seg.Key != null)
                args[seg.Key] = seg.Value;
        return new ContinueFact(tool, args);
    }

    internal static List<Segment> ScanSegments(string text)
    {
        var result = new List<Segment>();
        var i = 0;
        while (i < text.Length)
        {
            while (i < text.Length && char.IsWhiteSpace(text[i]))
                i++;
            if (i >= text.Length)
                break;
            if (text[i] == '"')
            {
                result.Add(new Segment(null, ReadQuoted(text, ref i)));
                continue;
            }
            var start = i;
            while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] != '=' && text[i] != '"')
                i++;
            if (i < text.Length && text[i] == '=')
            {
                var key = text[start..i];
                i++;
                string value;
                if (i < text.Length && text[i] == '"')
                    value = ReadQuoted(text, ref i);
                else
                {
                    var vs = i;
                    while (i < text.Length && !char.IsWhiteSpace(text[i]))
                        i++;
                    value = text[vs..i];
                }
                result.Add(new Segment(key, value));
            }
            else
            {
                if (i == start)
                {
                    result.Add(new Segment(null, text[i].ToString()));
                    i++;
                    continue;
                }
                var bare = text[start..i];
                result.Add(new Segment(null, bare));
            }
        }
        return result;
    }

    internal static string ReadQuoted(string text, ref int index)
    {
        index++;
        var sb = new StringBuilder();
        while (index < text.Length && text[index] != '"')
        {
            if (text[index] == '\\' && index + 1 < text.Length)
            {
                index++;
                sb.Append(text[index]);
            }
            else
            {
                sb.Append(text[index]);
            }
            index++;
        }
        if (index < text.Length && text[index] == '"')
            index++;
        return sb.ToString();
    }

    internal static List<(string Key, string? Value)> ParsePairSegment(string text)
    {
        var result = new List<(string Key, string? Value)>();
        foreach (var seg in ScanSegments(text))
            result.Add(seg.Key is null ? (seg.Value, null) : (seg.Key, seg.Value));
        return result;
    }

    internal static string FreshnessStateOf(string freshness)
    {
        var space = freshness.IndexOf(" (", StringComparison.Ordinal);
        return space >= 0 ? freshness[..space] : freshness;
    }

    private static (string[] Requested, string Error) ParseItemError(string rest)
    {
        var requested = new List<string>();
        var i = 0;
        while (true)
        {
            while (i < rest.Length && char.IsWhiteSpace(rest[i]))
                i++;
            string token;
            if (i < rest.Length && rest[i] == '"')
            {
                token = ReadQuoted(rest, ref i);
            }
            else
            {
                var start = i;
                while (i < rest.Length)
                {
                    if ((rest[i] == ':' || rest[i] == ',') && i + 1 < rest.Length && rest[i + 1] == ' ')
                        break;
                    i++;
                }
                token = rest[start..i].Trim();
            }
            requested.Add(token);
            if (i + 1 < rest.Length && rest[i] == ',' && rest[i + 1] == ' ')
            {
                i += 2;
                continue;
            }
            break;
        }
        var error = i + 1 < rest.Length && rest[i] == ':' && rest[i + 1] == ' '
            ? rest[(i + 2)..]
            : string.Empty;
        return ([.. requested], error);
    }

    private static string[] ParseRequestedList(string text)
    {
        var result = new List<string>();
        var i = 0;
        while (i < text.Length)
        {
            while (i < text.Length && char.IsWhiteSpace(text[i]))
                i++;
            if (i >= text.Length)
                break;
            if (text[i] == '"')
            {
                result.Add(ReadQuoted(text, ref i));
            }
            else
            {
                var start = i;
                while (i < text.Length && text[i] != '\n')
                {
                    if (text[i] == ',' && i + 1 < text.Length && text[i + 1] == ' ')
                        break;
                    i++;
                }
                result.Add(text[start..i].Trim());
            }
            if (i < text.Length && text[i] == ',')
                i++;
        }
        return [.. result];
    }

    private static int[] ReadNumberedLines(string[] lines, int startIndex, out string text, out int consumed)
    {
        var numbers = new List<int>();
        var texts = new List<string>();
        var i = startIndex;
        while (i < lines.Length)
        {
            var match = NumberedLine.Match(lines[i]);
            if (!match.Success)
                break;
            numbers.Add(int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture));
            texts.Add(match.Groups[2].Value);
            i++;
        }
        text = string.Join("\n", texts);
        consumed = i - startIndex;
        return [.. numbers];
    }

    internal static SearchFacts ReadSearch(CallToolResult result) => ReadSearch(McpToolText.Of(result));

    internal static SearchFacts ReadSearch(string text)
    {
        var (transition, headerLine, body) = SplitReply(text);
        var (_, fields, flags) = ParseHeader(headerLine);
        var sources = new List<SearchSourceFact>();
        var symbols = new List<SearchSymbolFact>();
        var page = new PageFact(0, null, null, null, null);
        foreach (var line in body)
        {
            if (line.StartsWith("source ", StringComparison.Ordinal))
            {
                var rest = line["source ".Length..];
                var colon = rest.IndexOf(": ", StringComparison.Ordinal);
                sources.Add(new SearchSourceFact(rest[..colon], rest[(colon + 2)..]));
            }
            else if (line.StartsWith("symbol ", StringComparison.Ordinal))
            {
                var segs = ScanSegments(line);
                var kind = segs[1].Value;
                var symbolId = segs[2].Value;
                string? document = null;
                int? startLine = null;
                var generated = false;
                foreach (var seg in segs.Skip(3))
                {
                    if (seg.Key == null && seg.Value == "[gen]")
                    {
                        generated = true;
                        continue;
                    }
                    var colon = seg.Value.LastIndexOf(':');
                    if (colon > 0 && int.TryParse(seg.Value[(colon + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var start))
                    {
                        document = seg.Value[..colon];
                        startLine = start;
                    }
                    else if (seg.Key == null)
                    {
                        document = seg.Value;
                    }
                }
                symbols.Add(new SearchSymbolFact(symbolId, kind, document, startLine, generated));
            }
            else if (line.StartsWith("page: ", StringComparison.Ordinal))
            {
                page = ParsePageLine(line);
            }
        }
        var freshness = fields.GetValueOrDefault("freshness", string.Empty);
        return new SearchFacts(
            fields.GetValueOrDefault("snapshot", string.Empty), transition, freshness, FreshnessStateOf(freshness),
            !flags.Contains("historical"), fields.GetValueOrDefault("query", string.Empty),
            fields.GetValueOrDefault("type", string.Empty), [.. sources], [.. symbols], page);
    }

    internal static GetSymbolFacts ReadSymbol(CallToolResult result) => ReadSymbol(McpToolText.Of(result));

    internal static GetSymbolFacts ReadSymbol(string text)
    {
        var (transition, headerLine, body) = SplitReply(text);
        var (_, fields, flags) = ParseHeader(headerLine);
        var items = new List<SymbolItemFact>();
        var page = (PageFact?)null;
        NavigateTargetFact? target = null;
        var hasTargetLine = false;
        SymbolBuilder? current = null;

        void Finish()
        {
            if (current is not null)
            {
                items.Add(current.Build());
                current = null;
            }
        }

        for (var i = 0; i < body.Length; i++)
        {
            var line = body[i];
            if (line.StartsWith("target: ", StringComparison.Ordinal))
            {
                hasTargetLine = true;
                var rest = line["target: ".Length..];
                if (rest == "none")
                {
                    target = null;
                    continue;
                }
                var segs = ScanSegments(rest);
                var sym = segs[0].Value;
                var loc = segs[1].Value;
                var colon = loc.LastIndexOf(':');
                var doc = loc[..colon];
                var range = loc[(colon + 1)..].Split('-');
                target = new NavigateTargetFact(sym, doc, int.Parse(range[0], CultureInfo.InvariantCulture), int.Parse(range[1], CultureInfo.InvariantCulture));
            }
            else if (line.StartsWith("item_error requested=", StringComparison.Ordinal))
            {
                Finish();
                var rest = line["item_error requested=".Length..];
                var (requested, error) = ParseItemError(rest);
                current = new SymbolBuilder { IsError = true, Requested = requested, Error = error };
                Finish();
            }
            else if (line.StartsWith("item ", StringComparison.Ordinal))
            {
                Finish();
                var segs = ScanSegments(line);
                current = new SymbolBuilder { SymbolId = segs[1].Value };
                foreach (var seg in segs.Skip(2))
                {
                    switch (seg.Key)
                    {
                        case "kind": current.Kind = seg.Value; break;
                        case "name": current.FullyQualifiedName = seg.Value; break;
                        case "project": current.Project = seg.Value; break;
                        case "decls": current.DeclarationCount = int.Parse(seg.Value, CultureInfo.InvariantCulture); break;
                        case null when seg.Value == "partial": current.IsPartial = true; break;
                    }
                }
            }
            else if (line.StartsWith("  requested: ", StringComparison.Ordinal))
            {
                current!.Requested = ParseRequestedList(line["  requested: ".Length..]);
            }
            else if (line.StartsWith("  loc: ", StringComparison.Ordinal))
            {
                var rest = line["  loc: ".Length..];
                var match = LocLine.Match(rest);
                if (match.Success)
                {
                    current!.Locations.Add(new SymbolLocationFact(
                        match.Groups[1].Value,
                        int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture),
                        int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture),
                        int.Parse(match.Groups[4].Value, CultureInfo.InvariantCulture),
                        int.Parse(match.Groups[5].Value, CultureInfo.InvariantCulture),
                        match.Groups[6].Success));
                }
            }
            else if (line.StartsWith("  sig: ", StringComparison.Ordinal))
            {
                current!.Signature = line["  sig: ".Length..];
            }
            else if (line.StartsWith("  meta: ", StringComparison.Ordinal))
            {
                foreach (var (key, value) in ParsePairSegment(line["  meta: ".Length..]))
                    current!.Meta[key] = value ?? "true";
            }
            else if (line.StartsWith("  note: ", StringComparison.Ordinal))
            {
                var rest = line["  note: ".Length..];
                var closeBracket = rest.IndexOf(']');
                var kind = rest[1..closeBracket];
                var remainder = rest[(closeBracket + 2)..];
                string? doc = null;
                if (remainder.EndsWith(')'))
                {
                    var open = remainder.LastIndexOf(" (", StringComparison.Ordinal);
                    if (open >= 0)
                    {
                        doc = remainder[(open + 2)..^1];
                        remainder = remainder[..open];
                    }
                }
                current!.Annotations.Add(new AnnotationFact(kind, remainder, doc));
            }
            else if (line.StartsWith("source ", StringComparison.Ordinal) && line.EndsWith(':'))
            {
                var header = line["source ".Length..^1];
                var match = DocRange.Match(header);
                var doc = match.Groups[1].Value;
                var start = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
                var end = int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
                var numbers = ReadNumberedLines(body, i + 1, out var sourceText, out var consumed);
                i += consumed;
                current!.SourceSegments.Add(new SourceSegmentFact(doc, start, end, sourceText, numbers));
            }
            else if (line.StartsWith("source_truncated: ", StringComparison.Ordinal))
            {
                current!.SourceTruncated = true;
            }
            else if (line.StartsWith("continue: ", StringComparison.Ordinal))
            {
                current!.Continue = ParseContinueLine(line);
            }
            else if (line.StartsWith("page: ", StringComparison.Ordinal))
            {
                page = ParsePageLine(line);
            }
        }
        Finish();
        var freshness = fields.GetValueOrDefault("freshness", string.Empty);
        return new GetSymbolFacts(
            fields.GetValueOrDefault("snapshot", string.Empty), transition, freshness, FreshnessStateOf(freshness),
            !flags.Contains("historical"), fields.GetValueOrDefault("mode"), fields.GetValueOrDefault("file"),
            target, hasTargetLine, [.. items], page);
    }

    internal static (string SnapshotId, bool Pinned, SymbolSummaryFact Item) ReadSymbolSummary(CallToolResult result) =>
        ReadSymbolSummary(McpToolText.Of(result));

    internal static (string SnapshotId, bool Pinned, SymbolSummaryFact Item) ReadSymbolSummary(string text)
    {
        var facts = ReadSymbol(text);
        var item = facts.Items[0];
        var summary = new SymbolSummaryFact(
            item.SymbolId,
            CompactId(item.SymbolId),
            item.FullyQualifiedName ?? string.Empty,
            item.Kind,
            item.DeclarationCount,
            item.IsPartial,
            item.Locations);
        return (facts.SnapshotId, facts.IsActive, summary);
    }

    internal static (string SnapshotId, NavigateTargetFact? Target) ReadNavigate(CallToolResult result)
    {
        var facts = ReadSymbol(result);
        return (facts.SnapshotId, facts.NavigateTarget);
    }

    internal static OutlineFacts ReadOutline(CallToolResult result) => ReadOutline(McpToolText.Of(result));

    internal static OutlineFacts ReadOutline(string text)
    {
        var (transition, headerLine, body) = SplitReply(text);
        var (_, fields, flags) = ParseHeader(headerLine);
        var declarations = new List<OutlineDeclarationFact>();
        var page = new PageFact(0, null, null, null, null);
        foreach (var line in body)
        {
            if (line.StartsWith("page: ", StringComparison.Ordinal))
            {
                page = ParsePageLine(line);
                continue;
            }
            var segs = ScanSegments(line);
            if (segs.Count < 3)
                continue;
            var kind = segs[0].Value;
            var symbolId = segs[1].Value;
            var range = segs[2].Value.Split('-');
            var start = int.Parse(range[0], CultureInfo.InvariantCulture);
            var end = int.Parse(range[1], CultureInfo.InvariantCulture);
            int? sig = null;
            int? name = null;
            var partial = false;
            var generated = false;
            foreach (var seg in segs.Skip(3))
            {
                if (seg.Key == "sig")
                    sig = int.Parse(seg.Value, CultureInfo.InvariantCulture);
                else if (seg.Key == "name")
                    name = int.Parse(seg.Value, CultureInfo.InvariantCulture);
                else if (seg.Key == null && seg.Value == "partial")
                    partial = true;
                else if (seg.Key == null && seg.Value == "[gen]")
                    generated = true;
            }
            declarations.Add(new OutlineDeclarationFact(symbolId, kind, start, end, sig ?? start, name ?? start, partial, generated));
        }
        var freshness = fields.GetValueOrDefault("freshness", string.Empty);
        return new OutlineFacts(fields.GetValueOrDefault("snapshot", string.Empty), transition, freshness,
            FreshnessStateOf(freshness), !flags.Contains("historical"), fields.GetValueOrDefault("file", string.Empty),
            [.. declarations], page);
    }

    internal static LineWindowFacts ReadSourceFacts(CallToolResult result) => ReadSourceFacts(McpToolText.Of(result));

    internal static LineWindowFacts ReadSourceFacts(string text)
    {
        var (transition, headerLine, body) = SplitReply(text);
        var (_, fields, flags) = ParseHeader(headerLine);
        var linesSpec = fields.GetValueOrDefault("lines", string.Empty);
        var slash = linesSpec.IndexOf('/');
        var total = int.Parse(linesSpec[(slash + 1)..], CultureInfo.InvariantCulture);
        var range = linesSpec[..slash].Split('-');
        var start = int.Parse(range[0], CultureInfo.InvariantCulture);
        var end = int.Parse(range[1], CultureInfo.InvariantCulture);
        var i = 0;
        var numbers = ReadNumberedLines(body, i, out var sourceText, out var consumed);
        i += consumed;
        ContinueFact? continuation = null;
        while (i < body.Length)
        {
            if (body[i].StartsWith("continue: ", StringComparison.Ordinal))
                continuation = ParseContinueLine(body[i]);
            i++;
        }
        var freshness = fields.GetValueOrDefault("freshness", string.Empty);
        return new LineWindowFacts(fields.GetValueOrDefault("snapshot", string.Empty), transition, freshness,
            FreshnessStateOf(freshness), !flags.Contains("historical"), fields.GetValueOrDefault("file", string.Empty),
            start, end, total, flags.Contains("truncated"), sourceText, numbers, continuation);
    }

    internal static (string SnapshotId, string Source) ReadSource(CallToolResult result)
    {
        var facts = ReadSourceFacts(result);
        return (facts.SnapshotId, facts.SourceText);
    }

    internal static QueryFacts ReadQuery(CallToolResult result) => ReadQuery(McpToolText.Of(result));

    internal static QueryFacts ReadQuery(string text)
    {
        var (transition, headerLine, body) = SplitReply(text);
        var (_, fields, flags) = ParseHeader(headerLine);
        string anchorKind = string.Empty, anchorSymbol = string.Empty, anchorFqn = null, anchorProject = null, anchorSignature = null;
        var anchorExternal = false;
        var anchorLineCount = 0;
        var spans = new List<QuerySpanFact>();
        QueryFacetFact[]? facets = null;
        QueryRowFact[]? rows = null;
        QueryGroupFact[]? groups = null;
        QuerySourceFact[]? sources = null;
        QueryCountsFact? counts = null;
        QueryUnresolvedFact unresolved = new(0, 0, 0, true, []);
        var unresolvedBy = new List<QueryUnresolvedGroupFact>();
        var unmodeled = new List<QueryUnmodeledFact>();
        string? stopReason = null;
        long examined = 0, pending = 0;
        var nodes = 0;
        PageFact? page = null;
        var section = string.Empty;
        var groupRows = new List<List<QueryRowFact>>();
        var groupHeaders = new List<QueryGroupFact>();
        var rowList = new List<QueryRowFact>();
        var sourceList = new List<QuerySourceFact>();
        QueryRowFact? currentRow = null;
        List<QueryRowFact>? activeRowList = null;

        QueryRowFact ParseRowLine(string line)
        {
            var trimmed = line.TrimStart();
            var segs = ScanSegments(trimmed);
            var direction = segs[0].Value;
            var relation = segs[1].Value;
            var idx = 2;
            var route = "direct";
            if (idx < segs.Count && segs[idx].Key is null && segs[idx].Value is "via_contract" or "via_override" or "via_framework")
            {
                route = segs[idx].Value;
                idx++;
            }
            if (idx < segs.Count && segs[idx].Key is null && segs[idx].Value == "direct")
                idx++;
            var symbolId = idx < segs.Count ? segs[idx].Value : string.Empty;
            idx++;
            string? kind = null;
            string? provenance = "compiler_proved";
            int siteCount = 0;
            var unlocated = false;
            var shortened = false;
            string? relSource = null;
            string? relTarget = null;
            for (; idx < segs.Count; idx++)
            {
                var seg = segs[idx];
                var value = seg.Value;
                if (seg.Key == null && value.StartsWith('(') && value.EndsWith(')'))
                    kind = value[1..^1];
                else if (seg.Key == null && value.StartsWith('[') && value.EndsWith(']'))
                    provenance = value[1..^1];
                else if (seg.Key == "sites")
                    siteCount = int.Parse(value, CultureInfo.InvariantCulture);
                else if (seg.Key == null && value == "unlocated")
                    unlocated = true;
                else if (seg.Key == null && value == "shortened")
                    shortened = true;
                else if (seg.Key == "src")
                    relSource = value;
                else if (seg.Key == "dst")
                    relTarget = value;
            }
            return new QueryRowFact(direction, route, relation, provenance, symbolId, kind, null, null,
                siteCount, unlocated, shortened, relSource, relTarget, [], []);
        }

        for (var i = 0; i < body.Length; i++)
        {
            var line = body[i];
            if (line.StartsWith("anchor: ", StringComparison.Ordinal))
            {
                var segs = ScanSegments(line["anchor: ".Length..]);
                anchorKind = segs[0].Value;
                anchorSymbol = segs[1].Value;
                for (var s = 2; s < segs.Count; s++)
                {
                    var seg = segs[s];
                    if (seg.Key == "name") anchorFqn = seg.Value;
                    else if (seg.Key == "project") anchorProject = seg.Value;
                    else if (seg.Key == "lines") anchorLineCount = int.Parse(seg.Value, CultureInfo.InvariantCulture);
                    else if (seg.Key == null && seg.Value == "external") anchorExternal = true;
                }
            }
            else if (line.StartsWith("  sig: ", StringComparison.Ordinal))
            {
                anchorSignature = line["  sig: ".Length..];
            }
            else if (line.StartsWith("  loc: ", StringComparison.Ordinal))
            {
                var match = DocSpan.Match(line["  loc: ".Length..]);
                if (match.Success)
                {
                    var start = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
                    var end = match.Groups[3].Success ? int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture) : start;
                    spans.Add(new QuerySpanFact(match.Groups[1].Value, start, end));
                }
            }
            else if (line == "facets:")
            {
                section = "facets";
                facets = [];
            }
            else if (line.StartsWith("counts: ", StringComparison.Ordinal))
            {
                section = string.Empty;
                counts = ParseCounts(line["counts: ".Length..]);
            }
            else if (line == "groups:")
            {
                section = "groups";
                groups = [];
                groupHeaders = [];
                groupRows = [];
            }
            else if (line == "rows:")
            {
                section = "rows";
                rows = [];
                rowList = [];
            }
            else if (line.StartsWith("unresolved: ", StringComparison.Ordinal))
            {
                section = string.Empty;
                var segs = ScanSegments(line["unresolved: ".Length..]);
                int sites = 0, relationships = 0, unlocated = 0;
                for (var s = 0; s < segs.Count; s++)
                {
                    if (segs[s].Key == null && segs[s].Value == "rel") relationships = int.Parse(segs[s - 1].Value, CultureInfo.InvariantCulture);
                    else if (segs[s].Key == null && segs[s].Value == "site") sites = int.Parse(segs[s - 1].Value, CultureInfo.InvariantCulture);
                    else if (segs[s].Key == null && segs[s].Value == "unlocated") unlocated = int.Parse(segs[s - 1].Value, CultureInfo.InvariantCulture);
                }
                var exact = !line.Contains("(lower bound)");
                unresolvedBy = [];
                unresolved = new QueryUnresolvedFact(sites, relationships, unlocated, exact, []);
            }
            else if (line.StartsWith("  ") && section == string.Empty && unresolvedBy != null && line.Contains(": ") && line.TrimEnd().EndsWith(" site", StringComparison.Ordinal))
            {
                var trimmed = line.Trim();
                var colon = trimmed.LastIndexOf(": ", StringComparison.Ordinal);
                var left = trimmed[..colon];
                var siteCount = int.Parse(trimmed[(colon + 2)..].Split(' ')[0], CultureInfo.InvariantCulture);
                string? form = null;
                var open = left.LastIndexOf(" (", StringComparison.Ordinal);
                if (open > 0 && left.EndsWith(')'))
                {
                    form = left[(open + 2)..^1];
                    left = left[..open];
                }
                unresolvedBy.Add(new QueryUnresolvedGroupFact(left, form, siteCount));
            }
            else if (line.StartsWith("unmodeled: ", StringComparison.Ordinal))
            {
                section = string.Empty;
                var rest = line["unmodeled: ".Length..];
                var colon = rest.IndexOf(": ", StringComparison.Ordinal);
                var head = rest[..colon].Split(' ', 2);
                var tail = rest[(colon + 2)..];
                var exact = !tail.Contains("(lower bound)");
                var reasons = Array.Empty<string>();
                var reasonsIdx = tail.IndexOf(" reasons=", StringComparison.Ordinal);
                if (reasonsIdx >= 0)
                {
                    reasons = tail[(reasonsIdx + " reasons=".Length)..].Split(',', StringSplitOptions.RemoveEmptyEntries);
                    tail = tail[..reasonsIdx];
                }
                var siteCount = int.Parse(tail.Split(' ')[0], CultureInfo.InvariantCulture);
                unmodeled.Add(new QueryUnmodeledFact(head[0], head[1], siteCount, exact, reasons));
            }
            else if (line.StartsWith("scan_stopped: ", StringComparison.Ordinal))
            {
                section = string.Empty;
                var segs = ScanSegments(line);
                stopReason = segs[1].Value;
                foreach (var seg in segs.Skip(2))
                {
                    if (seg.Key == "examined") examined = long.Parse(seg.Value, CultureInfo.InvariantCulture);
                    else if (seg.Key == "pending") pending = long.Parse(seg.Value, CultureInfo.InvariantCulture);
                    else if (seg.Key == "nodes") nodes = int.Parse(seg.Value, CultureInfo.InvariantCulture);
                }
            }
            else if (line.StartsWith("source ", StringComparison.Ordinal) && line.EndsWith(':'))
            {
                var detail = ParseSourceHeader(line, body, ref i);
                sourceList.Add(detail);
            }
            else if (line.StartsWith("      sites: ", StringComparison.Ordinal) || line.StartsWith("    sites: ", StringComparison.Ordinal))
            {
                var indent = line.TakeWhile(c => c == ' ').Count();
                var prefixLen = indent + "sites: ".Length;
                var sites = ParseSites(line[prefixLen..]);
                if (currentRow != null)
                {
                    var updated = currentRow with { Sites = sites };
                    currentRow = updated;
                    if (activeRowList != null) ReplaceLast(activeRowList, updated);
                    if (section == "groups" && groupRows.Count > 0) ReplaceLast(groupRows[^1], updated);
                }
            }
            else if (line.StartsWith("      evidence: ", StringComparison.Ordinal) || line.StartsWith("    evidence: ", StringComparison.Ordinal))
            {
                var indent = line.TakeWhile(c => c == ' ').Count();
                var prefixLen = indent + "evidence: ".Length;
                var evidence = ParseEvidence(line[prefixLen..]);
                if (currentRow != null)
                {
                    var updated = currentRow with { Evidence = [.. currentRow.Evidence, evidence] };
                    currentRow = updated;
                    if (activeRowList != null) ReplaceLast(activeRowList, updated);
                    if (section == "groups" && groupRows.Count > 0) ReplaceLast(groupRows[^1], updated);
                }
            }
            else if (line.StartsWith("page: ", StringComparison.Ordinal))
            {
                section = string.Empty;
                page = ParsePageLine(line);
            }
            else if (section == "facets" && line.StartsWith("  ", StringComparison.Ordinal))
            {
                var match = Regex.Match(line, @"^\s+(\S+)\s+(\S+):\s+(\d+)\s+sym,\s+(\d+)\s+rel,\s+(\d+)\s+site");
                if (match.Success)
                {
                    var facet = new QueryFacetFact(match.Groups[1].Value, match.Groups[2].Value,
                        int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture),
                        int.Parse(match.Groups[4].Value, CultureInfo.InvariantCulture),
                        int.Parse(match.Groups[5].Value, CultureInfo.InvariantCulture));
                    facets = [.. facets!, facet];
                }
            }
            else if (section == "groups" && line.StartsWith("  ", StringComparison.Ordinal))
            {
                var indent = line.TakeWhile(c => c == ' ').Count();
                if (indent == 2 && line.Contains(": "))
                {
                    var colon = line.IndexOf(": ", StringComparison.Ordinal);
                    var head = ScanSegments(line[2..colon]);
                    var direction = head[0].Value;
                    string? project = null, route = null, relation = null;
                    foreach (var seg in head.Skip(1))
                    {
                        if (seg.Key == "project") project = seg.Value;
                        else if (seg.Key == "relation") relation = seg.Value;
                        else if (seg.Key == "route") route = seg.Value;
                    }
                    var match = Regex.Match(line[(colon + 2)..], @"^(\d+)\s+sym,\s+(\d+)\s+rel,\s+(\d+)\s+site");
                    if (match.Success)
                    {
                        groupHeaders.Add(new QueryGroupFact(direction, route ?? string.Empty, project ?? string.Empty,
                            int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture),
                            int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture),
                            int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture)));
                        groupRows.Add([]);
                        currentRow = null;
                        activeRowList = null;
                    }
                }
                else if (indent == 4)
                {
                    var row = ParseRowLine(line);
                    if (groupRows.Count > 0)
                    {
                        groupRows[^1].Add(row);
                        currentRow = row;
                        activeRowList = groupRows[^1];
                    }
                }
            }
            else if (section == "rows" && line.StartsWith("  ", StringComparison.Ordinal))
            {
                var indent = line.TakeWhile(c => c == ' ').Count();
                if (indent == 2)
                {
                    var row = ParseRowLine(line);
                    rowList.Add(row);
                    currentRow = row;
                    activeRowList = rowList;
                }
            }
        }

        if (groups != null)
        {
            groups = [];
            for (var g = 0; g < groupHeaders.Count; g++)
                groups = [.. groups, groupHeaders[g]];
        }
        if (rows != null)
            rows = [.. rowList];
        if (sourceList.Count > 0)
            sources = [.. sourceList];
        unresolved = unresolved with { By = [.. unresolvedBy] };
        var freshness = fields.GetValueOrDefault("freshness", string.Empty);
        return new QueryFacts(
            fields.GetValueOrDefault("snapshot", string.Empty), transition, !flags.Contains("historical"),
            freshness, FreshnessStateOf(freshness), !flags.Contains("historical"),
            new QueryAnchorFact(anchorKind, anchorSymbol, anchorFqn, anchorProject, anchorExternal, anchorLineCount, anchorSignature, [.. spans]),
            facets, rows, groups, sources, counts, unresolved, [.. unmodeled],
            new QueryScanFact(stopReason, examined, pending, nodes), page ?? new PageFact(0, null, null, null, null));
    }

    private static void ReplaceLast<T>(List<T> list, T value)
    {
        if (list.Count > 0)
            list[^1] = value;
    }

    private static QueryCountsFact ParseCounts(string text)
    {
        int matchedS = 0, matchedR = 0, matchedT = 0, exclS = 0, exclR = 0, exclT = 0;
        int shownS = 0, shownR = 0, shownT = 0, shortS = 0, shortR = 0, shortT = 0, remS = 0, remR = 0, remT = 0;
        var exact = true;
        foreach (var seg in ScanSegments(text))
        {
            if (seg.Key == "exact" && seg.Value == "false")
            {
                exact = false;
                continue;
            }
            if (seg.Key == null)
                continue;
            var parts = seg.Value.Split('/');
            switch (seg.Key)
            {
                case "matched":
                    matchedS = int.Parse(parts[0], CultureInfo.InvariantCulture);
                    matchedR = int.Parse(parts[1], CultureInfo.InvariantCulture);
                    matchedT = int.Parse(parts[2], CultureInfo.InvariantCulture);
                    break;
                case "excl":
                    exclS = int.Parse(parts[0], CultureInfo.InvariantCulture);
                    exclR = int.Parse(parts[1], CultureInfo.InvariantCulture);
                    exclT = int.Parse(parts[2], CultureInfo.InvariantCulture);
                    break;
                case "shown":
                    shownS = int.Parse(parts[0], CultureInfo.InvariantCulture);
                    shownR = int.Parse(parts[1], CultureInfo.InvariantCulture);
                    shownT = int.Parse(parts[2], CultureInfo.InvariantCulture);
                    break;
                case "shortened":
                    shortS = int.Parse(parts[0], CultureInfo.InvariantCulture);
                    shortR = int.Parse(parts[1], CultureInfo.InvariantCulture);
                    shortT = int.Parse(parts[2], CultureInfo.InvariantCulture);
                    break;
                case "remaining":
                    remS = int.Parse(parts[0], CultureInfo.InvariantCulture);
                    remR = int.Parse(parts[1], CultureInfo.InvariantCulture);
                    remT = int.Parse(parts[2], CultureInfo.InvariantCulture);
                    break;
            }
        }
        return new QueryCountsFact(
            new QueryCountFact(matchedS, exclS, shownS, shortS, remS, exact),
            new QueryCountFact(matchedR, exclR, shownR, shortR, remR, exact),
            new QueryCountFact(matchedT, exclT, shownT, shortT, remT, exact));
    }

    private static QuerySourceFact ParseSourceHeader(string line, string[] body, ref int index)
    {
        var header = line["source ".Length..^1];
        var segs = ScanSegments(header);
        var id = segs[0].Value;
        var loc = segs[1].Value;
        var colon = loc.IndexOf(':');
        var doc = loc[..colon];
        var range = loc[(colon + 1)..].Split('-');
        var start = int.Parse(range[0], CultureInfo.InvariantCulture);
        var end = int.Parse(range[1], CultureInfo.InvariantCulture);
        QuerySourceRangeFact[] ranges = [];
        if (segs.Count > 2 && segs[2].Key == "ranges")
        {
            ranges = segs[2].Value.Split(',').Select(part =>
            {
                var delivered = part.EndsWith('*');
                if (delivered)
                    part = part[..^1];
                var bounds = part.Split('-');
                return new QuerySourceRangeFact(
                    int.Parse(bounds[0], CultureInfo.InvariantCulture),
                    int.Parse(bounds[1], CultureInfo.InvariantCulture), delivered);
            }).ToArray();
        }
        var numbers = ReadNumberedLines(body, index + 1, out var text, out var consumed);
        index += consumed;
        return new QuerySourceFact(id, doc, start, end, text, ranges, numbers);
    }

    private static QuerySiteFact[] ParseSites(string text)
    {
        var result = new List<QuerySiteFact>();
        foreach (var part in text.Split(", ", StringSplitOptions.RemoveEmptyEntries))
        {
            var match = Regex.Match(part, @"^(.*):(\d+):(\d+)-(\d+):(\d+)$");
            if (!match.Success)
                continue;
            result.Add(new QuerySiteFact(match.Groups[1].Value,
                int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture),
                int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture),
                int.Parse(match.Groups[4].Value, CultureInfo.InvariantCulture),
                int.Parse(match.Groups[5].Value, CultureInfo.InvariantCulture)));
        }
        return [.. result];
    }

    private static QueryEvidenceFact ParseEvidence(string text)
    {
        var segs = ScanSegments(text);
        string view;
        string[]? sourceIds = null;
        if (segs[0].Key != null)
        {
            view = segs[0].Key!;
            sourceIds = segs[0].Value.Split(',', StringSplitOptions.RemoveEmptyEntries);
        }
        else
        {
            view = segs[0].Value;
        }
        string? reason = null;
        int? site = null;
        foreach (var seg in segs.Skip(1))
        {
            if (seg.Key == "reason") reason = seg.Value;
            else if (seg.Key == "site") site = int.Parse(seg.Value, CultureInfo.InvariantCulture);
        }
        return new QueryEvidenceFact(view, sourceIds, reason, site);
    }

    private sealed class SymbolBuilder
    {
        public bool IsError;
        public string[] Requested = [];
        public string? Error;
        public string SymbolId = string.Empty;
        public string Kind = string.Empty;
        public string? FullyQualifiedName;
        public string? Project;
        public bool IsPartial;
        public int DeclarationCount = 1;
        public List<SymbolLocationFact> Locations = [];
        public string? Signature;
        public Dictionary<string, string> Meta = new(StringComparer.Ordinal);
        public List<AnnotationFact> Annotations = [];
        public List<SourceSegmentFact> SourceSegments = [];
        public bool SourceTruncated;
        public ContinueFact? Continue;

        public SymbolItemFact Build()
        {
            var sourceText = SourceSegments.Count == 0
                ? null
                : string.Join("\n\n", SourceSegments.Select(s => s.Text));
            return new SymbolItemFact(IsError, Requested, Error, SymbolId, Kind, FullyQualifiedName, Project,
                IsPartial, DeclarationCount, [.. Locations], Signature, Meta, [.. Annotations],
                [.. SourceSegments], sourceText, SourceTruncated, Continue);
        }
    }

    internal static ImpactFacts ReadImpact(CallToolResult result) => ReadImpact(McpToolText.Of(result));

    internal static ImpactFacts ReadImpact(string text)
    {
        var (transition, headerLine, body) = SplitReply(text);
        var (_, fields, flags) = ParseHeader(headerLine);
        var hops = new List<ImpactHopDetailFact>();
        var groups = new List<ImpactGroupFact>();
        var implementers = new List<ImpactImplementerFact>();
        var causes = new List<SemanticCauseFact>();
        var symbols = new List<ImpactSymbolFact>();
        var page = new PageFact(0, null, null, null, null);
        int? implementersTotal = null;
        int? groupsTotal = null;
        var groupsTruncated = false;
        var causesTruncated = false;
        var section = string.Empty;

        for (var i = 0; i < body.Length; i++)
        {
            var line = body[i];
            if (line.StartsWith("implementers (", StringComparison.Ordinal))
            {
                section = "implementers";
                var inside = line[(line.IndexOf('(') + 1)..line.LastIndexOf(')')];
                var slash = inside.Split('/');
                if (slash.Length == 2)
                    implementersTotal = int.Parse(slash[1], CultureInfo.InvariantCulture);
                continue;
            }
            if (line.StartsWith("groups (", StringComparison.Ordinal))
            {
                section = "groups";
                var inside = line[(line.IndexOf('(') + 1)..line.LastIndexOf(')')];
                groupsTruncated = inside.EndsWith(" truncated", StringComparison.Ordinal);
                if (groupsTruncated)
                    inside = inside[..^" truncated".Length];
                var slash = inside.Split('/');
                if (slash.Length == 2)
                    groupsTotal = int.Parse(slash[1], CultureInfo.InvariantCulture);
                continue;
            }
            if (line.StartsWith("semantic_causes", StringComparison.Ordinal))
            {
                section = "semantic_causes";
                causesTruncated = line.Contains("(truncated)");
                continue;
            }
            if (line == "hops:")
            {
                section = "hops";
                continue;
            }
            if (line == "symbols:")
            {
                section = "symbols";
                continue;
            }
            if (line.StartsWith("page: ", StringComparison.Ordinal))
            {
                page = ParsePageLine(line);
                continue;
            }
            if (line.StartsWith("  ", StringComparison.Ordinal))
            {
                var content = line[2..];
                if (section == "implementers")
                {
                    var segs = ScanSegments(content);
                    var sym = segs[0].Value;
                    var provenance = "compiler_proved";
                    string? doc = null;
                    var lineNo = 0;
                    foreach (var seg in segs.Skip(1))
                    {
                        if (seg.Key == null && seg.Value.StartsWith('[') && seg.Value.EndsWith(']'))
                            provenance = seg.Value[1..^1];
                        else if (seg.Key == null)
                        {
                            var colon = seg.Value.LastIndexOf(':');
                            if (colon > 0 && int.TryParse(seg.Value[(colon + 1)..], out var n))
                            {
                                doc = seg.Value[..colon];
                                lineNo = n;
                            }
                            else doc = seg.Value;
                        }
                    }
                    implementers.Add(new ImpactImplementerFact(sym, provenance, doc ?? string.Empty, lineNo));
                }
                else if (section == "groups")
                {
                    var segs = ScanSegments(content);
                    var src = segs[0].Value;
                    var edge = segs[1].Value.StartsWith("->") ? segs[1].Value[2..] : segs[1].Value;
                    var dst = segs[2].Value;
                    var provenance = "compiler_proved";
                    int symbolCount = 0, maxDepth = 0;
                    foreach (var seg in segs.Skip(3))
                    {
                        if (seg.Key == null && seg.Value.StartsWith('[') && seg.Value.EndsWith(']'))
                            provenance = seg.Value[1..^1];
                        else if (seg.Key == "symbols") symbolCount = int.Parse(seg.Value, CultureInfo.InvariantCulture);
                        else if (seg.Key == "max_depth") maxDepth = int.Parse(seg.Value, CultureInfo.InvariantCulture);
                    }
                    groups.Add(new ImpactGroupFact(src, dst, edge, provenance, symbolCount, maxDepth));
                }
                else if (section == "semantic_causes")
                {
                    var segs = ScanSegments(content);
                    var changeType = segs[0].Value;
                    var sym = segs[1].Value;
                    var detailStart = content.IndexOf(segs[1].Value, StringComparison.Ordinal) + segs[1].Value.Length;
                    var detail = detailStart < content.Length ? content[detailStart..].Trim() : null;
                    if (string.IsNullOrEmpty(detail)) detail = null;
                    causes.Add(new SemanticCauseFact(changeType, sym, detail));
                }
                else if (section == "hops")
                {
                    var detail = ParseHop(content);
                    hops.Add(detail);
                }
                else if (section == "symbols")
                {
                    var segs = ScanSegments(content);
                    var sym = segs[0].Value;
                    var depth = 0;
                    var paths = 1;
                    var frontier = false;
                    var indexes = Array.Empty<int>();
                    foreach (var seg in segs.Skip(1))
                    {
                        if (seg.Key == "depth") depth = int.Parse(seg.Value, CultureInfo.InvariantCulture);
                        else if (seg.Key == "paths") paths = int.Parse(seg.Value, CultureInfo.InvariantCulture);
                        else if (seg.Key == "via") indexes = seg.Value.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(v => int.Parse(v, CultureInfo.InvariantCulture)).ToArray();
                        else if (seg.Key == null && seg.Value == "frontier") frontier = true;
                    }
                    symbols.Add(new ImpactSymbolFact(sym, depth, paths, frontier, indexes, []));
                }
            }
        }

        var hopFacts = hops.Select(h => new ImpactHopFact(h.SourceSymbolId, h.TargetSymbolId, h.EdgeKind, h.Provenance)).ToArray();
        symbols = symbols.Select(s => s with
        {
            WitnessHops = s.HopIndexes.Where(idx => idx >= 0 && idx < hopFacts.Length).Select(idx => hopFacts[idx]).ToArray()
        }).ToList();

        var freshness = fields.GetValueOrDefault("freshness", string.Empty);
        return new ImpactFacts(
            fields.GetValueOrDefault("snapshot", string.Empty), transition, freshness, FreshnessStateOf(freshness),
            !flags.Contains("historical"), fields.GetValueOrDefault("symbol", string.Empty),
            fields.GetValueOrDefault("direction", string.Empty),
            int.Parse(fields.GetValueOrDefault("max_depth", "0"), CultureInfo.InvariantCulture),
            fields.TryGetValue("limit", out var limitText) ? int.Parse(limitText, CultureInfo.InvariantCulture) : null,
            int.Parse(fields.GetValueOrDefault("frontier", "0"), CultureInfo.InvariantCulture),
            page.Returned, [.. symbols], [.. groups], [.. groups], groupsTotal, groupsTruncated,
            [.. causes], causesTruncated, [.. hops], [.. implementers], implementersTotal ?? 0, page);
    }

    private static ImpactHopDetailFact ParseHop(string content)
    {
        var segs = ScanSegments(content);
        var index = int.Parse(segs[0].Value.Trim('[', ']'), CultureInfo.InvariantCulture);
        var src = segs[1].Value;
        var edge = segs[2].Value.StartsWith("->") ? segs[2].Value[2..] : segs[2].Value;
        var dst = segs[3].Value;
        var provenance = "compiler_proved";
        string? doc = null;
        int? startLine = null;
        int? endLine = null;
        var siteCount = 1;
        var siteList = new List<(string, int)>();
        for (var i = 4; i < segs.Count; i++)
        {
            var seg = segs[i];
            if (seg.Key == null && seg.Value.StartsWith('[') && seg.Value.EndsWith(']'))
            {
                provenance = seg.Value[1..^1];
            }
            else if (seg.Key == "sites")
            {
                siteCount = int.Parse(seg.Value, CultureInfo.InvariantCulture);
            }
            else if (seg.Key == null)
            {
                var match = DocSpan.Match(seg.Value);
                if (match.Success)
                {
                    doc = match.Groups[1].Value;
                    startLine = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
                    endLine = match.Groups[3].Success ? int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture) : startLine;
                }
            }
        }
        var openParen = content.LastIndexOf(" (", StringComparison.Ordinal);
        if (openParen >= 0 && content.EndsWith(')'))
        {
            var inner = content[(openParen + 2)..^1];
            foreach (var part in inner.Split(", ", StringSplitOptions.RemoveEmptyEntries))
            {
                var colon = part.LastIndexOf(':');
                if (colon > 0)
                    siteList.Add((part[..colon], int.Parse(part[(colon + 1)..], CultureInfo.InvariantCulture)));
            }
        }
        return new ImpactHopDetailFact(index, src, dst, edge, provenance, doc, startLine, endLine, siteCount, [.. siteList]);
    }

    internal static ImpactSymbolFact[] CliImpactSymbols(JsonElement root)
    {
        var hops = root.GetProperty("hops").EnumerateArray().Select(hop => new ImpactHopFact(
            CompactId(hop.GetProperty("source_symbol_id").GetString()!),
            CompactId(hop.GetProperty("target_symbol_id").GetString()!),
            hop.GetProperty("edge_kind").GetString()!,
            hop.GetProperty("provenance").GetString()!)).ToArray();
        return root.GetProperty("symbols").EnumerateArray().Select(symbol =>
        {
            var indexes = symbol.GetProperty("witness_path").GetProperty("hop_indexes")
                .EnumerateArray().Select(index => index.GetInt32()).ToArray();
            return new ImpactSymbolFact(
                CompactId(symbol.GetProperty("symbol_id").GetString()!),
                symbol.GetProperty("depth").GetInt32(),
                symbol.GetProperty("shortest_path_count").GetInt32(),
                symbol.GetProperty("frontier").GetBoolean(),
                indexes,
                indexes.Select(i => hops[i]).ToArray());
        }).ToArray();
    }

    internal static ImpactGroupFact[] CliImpactGroups(JsonElement root) =>
        root.GetProperty("groups").EnumerateArray()
            .Select(group => new ImpactGroupFact(
                CompactId(group.GetProperty("first_hop_source_symbol_id").GetString()!),
                CompactId(group.GetProperty("first_hop_target_symbol_id").GetString()!),
                group.GetProperty("edge_kind").GetString()!,
                group.GetProperty("provenance").GetString()!,
                group.GetProperty("symbol_count").GetInt32(),
                group.GetProperty("max_depth").GetInt32()))
            .ToArray();

    internal static ContextFacts ReadContext(CallToolResult result) => ReadContext(McpToolText.Of(result));

    internal static ContextFacts ReadContext(string text)
    {
        var (transition, headerLine, body) = SplitReply(text);
        var (_, fields, flags) = ParseHeader(headerLine);
        string anchorKind = string.Empty, anchorSymbol = string.Empty, anchorFqn = string.Empty;
        int? maxHops = null;
        var anchorLocations = new List<SymbolLocationFact>();
        string? anchorSource = null;
        ContinueFact? anchorContinue = null;
        var sections = new Dictionary<string, ContextSectionFact>(StringComparer.Ordinal);
        var relevantTests = new List<ContextTestFact>();
        var incomingPaths = new List<ContextPathFact>();
        var outgoingPaths = new List<ContextPathFact>();
        ContextTopologyFact? topology = null;
        var semanticCauses = new List<SemanticCauseFact>();
        var constraints = new List<ContextConstraintFact>();
        var likelyChangeSites = new List<LikelyChangeSiteFact>();
        var affectedSurfaces = new List<AffectedSurfaceFact>();
        var uncertainties = new List<UncertaintyGroupFact>();
        var suggestions = new List<VerificationSuggestionFact>();
        CompletenessFact? completeness = null;
        var omittedTiers = new List<(string, string)>();

        var currentSectionName = string.Empty;
        List<QueryRowFact>? sectionRows = null;
        List<QuerySourceFact>? sectionSources = null;
        List<ContinueFact>? sectionContinues = null;
        int sectionReturned = 0;
        int? sectionTotal = null;
        int? sectionRemaining = null;
        var sectionLowerBound = false;
        QueryRowFact? currentRow = null;
        string? currentGroupKind = null;
        List<UncertaintyEntryFact> currentUncertainties = [];
        int currentUncertaintyCount = 0;

        void FinishSection()
        {
            if (currentSectionName.Length > 0)
            {
                sections[currentSectionName] = new ContextSectionFact(
                    currentSectionName, sectionReturned, sectionTotal, sectionRemaining, sectionLowerBound,
                    [.. sectionRows ?? []], [.. sectionSources ?? []], [.. sectionContinues ?? []]);
            }
            currentSectionName = string.Empty;
            sectionRows = null;
            sectionSources = null;
            sectionContinues = null;
            currentRow = null;
        }

        for (var i = 0; i < body.Length; i++)
        {
            var line = body[i];
            if (line.StartsWith("anchor: ", StringComparison.Ordinal))
            {
                var segs = ScanSegments(line["anchor: ".Length..]);
                anchorKind = segs[0].Value;
                anchorSymbol = segs[1].Value;
                foreach (var seg in segs.Skip(2))
                {
                    if (seg.Key == "name") anchorFqn = seg.Value;
                    else if (seg.Key == "max_hops") maxHops = int.Parse(seg.Value, CultureInfo.InvariantCulture);
                }
            }
            else if (line.StartsWith("  loc: ", StringComparison.Ordinal))
            {
                var rest = line["  loc: ".Length..];
                var isGen = rest.EndsWith(" [gen]", StringComparison.Ordinal);
                if (isGen) rest = rest[..^" [gen]".Length];
                var match = DocRange.Match(rest);
                int start, end;
                string doc;
                if (match.Success)
                {
                    doc = match.Groups[1].Value;
                    start = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
                    end = int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
                }
                else
                {
                    var span = DocSpan.Match(rest);
                    doc = span.Groups[1].Value;
                    start = int.Parse(span.Groups[2].Value, CultureInfo.InvariantCulture);
                    end = start;
                }
                anchorLocations.Add(new SymbolLocationFact(doc, start, 0, end, 0, isGen));
            }
            else if (line.StartsWith("source ", StringComparison.Ordinal) && line.EndsWith(':'))
            {
                var header = line["source ".Length..^1];
                var spanMatch = DocSpan.Match(header);
                if (spanMatch.Success && currentSectionName.Length == 0)
                {
                    var numbers = ReadNumberedLines(body, i + 1, out var sourceText, out var consumed);
                    i += consumed;
                    anchorSource = sourceText;
                }
                else
                {
                    var source = ParseSourceHeader(line, body, ref i);
                    sectionSources!.Add(source);
                }
            }
            else if (IsContextSectionHeader(line, out var secName, out var secReturned, out var secTotal, out var secRemaining, out var secLower))
            {
                FinishSection();
                currentSectionName = secName;
                sectionReturned = secReturned;
                sectionTotal = secTotal;
                sectionRemaining = secRemaining;
                sectionLowerBound = secLower;
                sectionRows = [];
                sectionSources = [];
                sectionContinues = [];
            }
            else if (line.StartsWith("relevant_tests (", StringComparison.Ordinal))
            {
                FinishSection();
                currentSectionName = "relevant_tests";
            }
            else if (line == "incoming_paths (" || line.StartsWith("incoming_paths (", StringComparison.Ordinal))
            {
                FinishSection();
                currentSectionName = "incoming_paths";
            }
            else if (line.StartsWith("outgoing_paths (", StringComparison.Ordinal))
            {
                FinishSection();
                currentSectionName = "outgoing_paths";
            }
            else if (line.StartsWith("topology: ", StringComparison.Ordinal))
            {
                FinishSection();
                var segs = ScanSegments(line["topology: ".Length..]);
                int inSyms = 0, inPathsCount = 0, outSyms = 0, outPathsCount = 0, totalHops = 0;
                for (var s = 0; s < segs.Count; s++)
                {
                    if (segs[s].Key == "in") inSyms = int.Parse(segs[s].Value, CultureInfo.InvariantCulture);
                    else if (segs[s].Key == "out") outSyms = int.Parse(segs[s].Value, CultureInfo.InvariantCulture);
                    else if (segs[s].Key == "hops") totalHops = int.Parse(segs[s].Value, CultureInfo.InvariantCulture);
                    else if (segs[s].Key == null && segs[s].Value == "sym")
                    {
                        if (segs[s + 1].Value.StartsWith('('))
                        {
                            var paths = int.Parse(segs[s + 1].Value.Trim('(', ')'), CultureInfo.InvariantCulture);
                            if (s < segs.Count / 2) inPathsCount = paths; else outPathsCount = paths;
                        }
                    }
                }
                topology = new ContextTopologyFact(inSyms, inPathsCount, outSyms, outPathsCount, totalHops);
            }
            else if (line == "semantic_causes:")
            {
                FinishSection();
                currentSectionName = "semantic_causes";
            }
            else if (line == "constraints:")
            {
                FinishSection();
                currentSectionName = "constraints";
            }
            else if (line == "likely_change_sites:")
            {
                FinishSection();
                currentSectionName = "likely_change_sites";
            }
            else if (line.StartsWith("affected_public_surfaces (", StringComparison.Ordinal))
            {
                FinishSection();
                currentSectionName = "affected_public_surfaces";
            }
            else if (line == "uncertainties:")
            {
                FinishSection();
                currentSectionName = "uncertainties";
            }
            else if (line == "suggested_verification:")
            {
                FinishSection();
                currentSectionName = "suggested_verification";
            }
            else if (line.StartsWith("completeness: ", StringComparison.Ordinal))
            {
                FinishSection();
                currentSectionName = "completeness";
                completeness = ParseCompleteness(line["completeness: ".Length..]);
            }
            else if (line.StartsWith("omitted_tiers: ", StringComparison.Ordinal))
            {
                FinishSection();
                currentSectionName = string.Empty;
                var rest = line["omitted_tiers: ".Length..];
                foreach (var part in rest.Split(", ", StringSplitOptions.RemoveEmptyEntries))
                {
                    var eq = part.IndexOf('=');
                    omittedTiers.Add((part[..eq], part[(eq + 1)..]));
                }
            }
            else if (line.StartsWith("page: ", StringComparison.Ordinal))
            {
                FinishSection();
                currentSectionName = string.Empty;
            }
            else if (currentSectionName == "contracts" || currentSectionName == "direct_callees" || currentSectionName == "direct_callers"
                     || currentSectionName == "registered_implementations" || currentSectionName == "surrounding_source")
            {
                if (line.StartsWith("      sites: ", StringComparison.Ordinal) || line.StartsWith("    sites: ", StringComparison.Ordinal))
                {
                    var indent = line.TakeWhile(c => c == ' ').Count();
                    var sites = ParseSites(line[(indent + "sites: ".Length)..]);
                    currentRow = currentRow! with { Sites = sites };
                    ReplaceLast(sectionRows!, currentRow);
                }
                else if (line.StartsWith("      evidence: ", StringComparison.Ordinal) || line.StartsWith("    evidence: ", StringComparison.Ordinal))
                {
                    var indent = line.TakeWhile(c => c == ' ').Count();
                    var ev = ParseEvidence(line[(indent + "evidence: ".Length)..]);
                    currentRow = currentRow! with { Evidence = [.. currentRow.Evidence, ev] };
                    ReplaceLast(sectionRows!, currentRow);
                }
                else if (line.StartsWith("  continue: ", StringComparison.Ordinal))
                {
                    sectionContinues!.Add(ParseContinueLine(line["  ".Length..]));
                }
                else if (line.StartsWith("  ", StringComparison.Ordinal))
                {
                    var indent = line.TakeWhile(c => c == ' ').Count();
                    if (indent == 2)
                    {
                        var row = ParseContextRow(line.TrimStart());
                        sectionRows!.Add(row);
                        currentRow = row;
                    }
                }
            }
            else if (currentSectionName.Length == 0 && line.StartsWith("  continue: ", StringComparison.Ordinal))
            {
                anchorContinue = ParseContinueLine(line["  ".Length..]);
            }
            else if (currentSectionName == "relevant_tests" && line.StartsWith("  continue: ", StringComparison.Ordinal))
            {
                sectionContinues ??= [];
                sectionContinues.Add(ParseContinueLine(line["  ".Length..]));
            }
            else if (currentSectionName == "relevant_tests" && line.StartsWith("  ", StringComparison.Ordinal))
            {
                relevantTests.Add(ParseRelevantTest(line.TrimStart()));
            }
            else if ((currentSectionName == "incoming_paths" || currentSectionName == "outgoing_paths") && line.StartsWith("  ", StringComparison.Ordinal))
            {
                var path = new ContextPathFact(ParseHopChain(line.TrimStart()));
                if (currentSectionName == "incoming_paths") incomingPaths.Add(path);
                else outgoingPaths.Add(path);
            }
            else if (currentSectionName == "semantic_causes" && line.StartsWith("  ", StringComparison.Ordinal))
            {
                var content = line.TrimStart();
                var segs = ScanSegments(content);
                var changeType = segs[0].Value;
                var sym = segs[1].Value;
                var idx = content.IndexOf(sym, StringComparison.Ordinal) + sym.Length;
                var detail = idx < content.Length ? content[idx..].Trim() : null;
                if (string.IsNullOrEmpty(detail)) detail = null;
                semanticCauses.Add(new SemanticCauseFact(changeType, sym, detail));
            }
            else if (currentSectionName == "constraints" && line.StartsWith("  ", StringComparison.Ordinal))
            {
                constraints.Add(ParseConstraint(line.TrimStart()));
            }
            else if (currentSectionName == "likely_change_sites" && line.StartsWith("  ", StringComparison.Ordinal))
            {
                likelyChangeSites.Add(ParseLikelyChangeSite(line.TrimStart()));
            }
            else if (currentSectionName == "affected_public_surfaces" && line.StartsWith("  ", StringComparison.Ordinal))
            {
                affectedSurfaces.Add(ParseAffectedSurface(line.TrimStart()));
            }
            else if (currentSectionName == "uncertainties" && line.StartsWith("  ", StringComparison.Ordinal))
            {
                var content = line.TrimStart();
                var match = Regex.Match(content, @"^(\S+)\s+\((\d+)\):$");
                if (match.Success)
                {
                    if (currentGroupKind is not null)
                        uncertainties.Add(new UncertaintyGroupFact(currentGroupKind, currentUncertaintyCount, [.. currentUncertainties]));
                    currentGroupKind = match.Groups[1].Value;
                    currentUncertaintyCount = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
                    currentUncertainties = [];
                }
                else if (line.StartsWith("    ", StringComparison.Ordinal))
                {
                    currentUncertainties.Add(ParseUncertaintyEntry(line.TrimStart()));
                }
            }
            else if (currentSectionName == "suggested_verification" && line.StartsWith("  ", StringComparison.Ordinal))
            {
                suggestions.Add(ParseSuggestion(line.TrimStart()));
            }
            else if (currentSectionName == "completeness" && line.StartsWith("  ", StringComparison.Ordinal))
            {
                var lineTrim = line.Trim();
                if (completeness != null)
                {
                    var updated = completeness.DetailLines.Append(lineTrim).ToArray();
                    completeness = completeness with { DetailLines = updated };
                }
            }
        }
        FinishSection();
        if (currentGroupKind is not null)
            uncertainties.Add(new UncertaintyGroupFact(currentGroupKind, currentUncertaintyCount, [.. currentUncertainties]));

        var freshness = fields.GetValueOrDefault("freshness", string.Empty);
        var budget = int.Parse(fields.GetValueOrDefault("budget", "0"), CultureInfo.InvariantCulture);
        var envelopeBytes = Encoding.UTF8.GetByteCount(text);
        return new ContextFacts(
            fields.GetValueOrDefault("snapshot", string.Empty), transition, freshness, FreshnessStateOf(freshness),
            !flags.Contains("historical"), envelopeBytes, envelopeBytes, budget, flags.Contains("truncated"),
            fields.GetValueOrDefault("intent", string.Empty), anchorSymbol, anchorFqn, anchorKind, maxHops,
            [.. anchorLocations], anchorSource, anchorContinue, sections, [.. relevantTests], [.. incomingPaths], [.. outgoingPaths],
            topology, [.. semanticCauses], [.. constraints], [.. likelyChangeSites], [.. affectedSurfaces],
            [.. uncertainties], [.. suggestions], completeness, [.. omittedTiers]);
    }

    private static bool IsContextSectionHeader(string line, out string name, out int returned, out int? total, out int? remaining, out bool lower)
    {
        name = string.Empty; returned = 0; total = null; remaining = null; lower = false;
        var match = Regex.Match(line, @"^([a-z_]+) \((\d+)(?:/(\d+))?(?: remaining=(\d+))?( lower_bound)?\):$");
        if (!match.Success)
            return false;
        name = match.Groups[1].Value;
        returned = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
        if (match.Groups[3].Success) total = int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
        if (match.Groups[4].Success) remaining = int.Parse(match.Groups[4].Value, CultureInfo.InvariantCulture);
        lower = match.Groups[5].Success;
        return true;
    }

    private static QueryRowFact ParseContextRow(string content)
    {
        var segs = ScanSegments(content);
        var direction = segs[0].Value;
        var relation = segs[1].Value;
        var idx = 2;
        var route = "direct";
        if (idx < segs.Count && segs[idx].Key == null && segs[idx].Value is "via_contract" or "via_override" or "via_framework")
        {
            route = segs[idx].Value;
            idx++;
        }
        if (idx < segs.Count && segs[idx].Key == null && segs[idx].Value == "direct")
            idx++;
        var symbolId = segs[idx].Value;
        idx++;
        string? kind = null;
        var provenance = "compiler_proved";
        var siteCount = 0;
        var unlocated = false;
        var shortened = false;
        string? relSource = null, relTarget = null;
        for (; idx < segs.Count; idx++)
        {
            var seg = segs[idx];
            if (seg.Key == null && seg.Value.StartsWith('(') && seg.Value.EndsWith(')'))
                kind = seg.Value[1..^1];
            else if (seg.Key == null && seg.Value.StartsWith('[') && seg.Value.EndsWith(']'))
                provenance = seg.Value[1..^1];
            else if (seg.Key == "sites") siteCount = int.Parse(seg.Value, CultureInfo.InvariantCulture);
            else if (seg.Key == null && seg.Value == "unlocated") unlocated = true;
            else if (seg.Key == null && seg.Value == "shortened") shortened = true;
            else if (seg.Key == "src") relSource = seg.Value;
            else if (seg.Key == "dst") relTarget = seg.Value;
        }
        return new QueryRowFact(direction, route, relation, provenance, symbolId, kind, null, null,
            siteCount, unlocated, shortened, relSource, relTarget, [], []);
    }

    private static ContextTestFact ParseRelevantTest(string content)
    {
        var segs = ScanSegments(content);
        var sym = segs[0].Value;
        var kind = segs[1].Value.Trim('(', ')');
        var edge = segs[2].Value;
        var provenance = "compiler_proved";
        string? doc = null;
        int? start = null, end = null;
        foreach (var seg in segs.Skip(3))
        {
            if (seg.Key == null && seg.Value.StartsWith('[') && seg.Value.EndsWith(']'))
                provenance = seg.Value[1..^1];
            else if (seg.Key == null)
            {
                var match = DocSpan.Match(seg.Value);
                if (match.Success)
                {
                    doc = match.Groups[1].Value;
                    start = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
                    end = match.Groups[3].Success ? int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture) : start;
                }
            }
        }
        return new ContextTestFact(sym, kind, edge, provenance, doc, start, end);
    }

    private static ContextHopFact[] ParseHopChain(string content)
    {
        var hops = new List<ContextHopFact>();
        foreach (var part in content.Split(" ; ", StringSplitOptions.RemoveEmptyEntries))
        {
            var segs = ScanSegments(part);
            var src = segs[0].Value;
            var edge = segs[1].Value.StartsWith("->") ? segs[1].Value[2..] : segs[1].Value;
            var dst = segs[2].Value;
            var provenance = "compiler_proved";
            foreach (var seg in segs.Skip(3))
                if (seg.Key == null && seg.Value.StartsWith('[') && seg.Value.EndsWith(']'))
                    provenance = seg.Value[1..^1];
            hops.Add(new ContextHopFact(src, dst, edge, provenance));
        }
        return [.. hops];
    }

    private static ContextConstraintFact ParseConstraint(string content)
    {
        var close = content.IndexOf(']');
        var originPart = content[1..close];
        var slash = originPart.IndexOf('/');
        var origin = slash >= 0 ? originPart[..slash] : originPart;
        var annotation = slash >= 0 ? originPart[(slash + 1)..] : null;
        var rest = content[(close + 2)..];
        string? symbol = null;
        if (rest.EndsWith(')'))
        {
            var open = rest.LastIndexOf(" (", StringComparison.Ordinal);
            if (open >= 0)
            {
                symbol = rest[(open + 2)..^1];
                rest = rest[..open];
            }
        }
        return new ContextConstraintFact(origin, annotation, rest, symbol);
    }

    private static LikelyChangeSiteFact ParseLikelyChangeSite(string content)
    {
        var segs = ScanSegments(content);
        var rank = int.Parse(segs[0].Value[1..], CultureInfo.InvariantCulture);
        var sym = segs[1].Value;
        var path = segs[2].Value;
        var role = content[content.LastIndexOf('(')..].Trim('(', ')');
        return new LikelyChangeSiteFact(rank, sym, path, role);
    }

    private static AffectedSurfaceFact ParseAffectedSurface(string content)
    {
        var segs = ScanSegments(content);
        var sym = segs[0].Value;
        var kind = segs[1].Value.Trim('(', ')');
        var fromTier = string.Empty;
        string? doc = null;
        int? start = null, end = null;
        foreach (var seg in segs.Skip(2))
        {
            if (seg.Key == "from")
            {
                fromTier = seg.Value;
                continue;
            }
            if (seg.Key == null)
            {
                var match = DocSpan.Match(seg.Value);
                if (match.Success)
                {
                    doc = match.Groups[1].Value;
                    start = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
                    end = match.Groups[3].Success ? int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture) : start;
                }
            }
        }
        return new AffectedSurfaceFact(sym, kind, fromTier, doc, start, end);
    }

    private static UncertaintyEntryFact ParseUncertaintyEntry(string content)
    {
        var open = content.IndexOf('[');
        var close = content.IndexOf(']');
        var relation = content[..open].Trim();
        var ids = content[(open + 1)..close].Split(',', StringSplitOptions.RemoveEmptyEntries);
        var desc = content[(close + 2)..].TrimStart();
        return new UncertaintyEntryFact(relation, ids, desc);
    }

    private static VerificationSuggestionFact ParseSuggestion(string content)
    {
        string? command = null;
        var cmdIdx = content.LastIndexOf(" cmd=", StringComparison.Ordinal);
        if (cmdIdx >= 0)
        {
            command = content[(cmdIdx + 5)..];
            content = content[..cmdIdx];
        }
        var closeParen = content.IndexOf(')');
        var openParen = content.LastIndexOf('(', closeParen);
        var testName = content[..openParen].Trim();
        var reason = content[(openParen + 1)..closeParen];
        var desc = content[(closeParen + 3)..];
        return new VerificationSuggestionFact(testName, reason, desc, command);
    }

    private static IEnumerable<string> SplitUnquoted(string text, char separator)
    {
        var start = 0;
        var inQuotes = false;
        for (var i = 0; i < text.Length; i++)
        {
            if (inQuotes && text[i] == '\\' && i + 1 < text.Length)
            {
                i++;
                continue;
            }
            if (text[i] == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (text[i] == separator && !inQuotes)
            {
                yield return text[start..i];
                start = i + 1;
            }
        }
        yield return text[start..];
    }

    private static int IndexOfUnquoted(string text, char value)
    {
        var inQuotes = false;
        for (var i = 0; i < text.Length; i++)
        {
            if (inQuotes && text[i] == '\\' && i + 1 < text.Length)
            {
                i++;
                continue;
            }
            if (text[i] == '"')
                inQuotes = !inQuotes;
            else if (text[i] == value && !inQuotes)
                return i;
        }
        return -1;
    }

    private static string Unquote(string text)
    {
        text = text.Trim();
        if (text.Length >= 2 && text[0] == '"' && text[^1] == '"')
        {
            var sb = new StringBuilder();
            for (var i = 1; i < text.Length - 1; i++)
            {
                if (text[i] == '\\' && i + 1 < text.Length - 1)
                {
                    i++;
                    sb.Append(text[i]);
                }
                else
                {
                    sb.Append(text[i]);
                }
            }
            return sb.ToString();
        }
        return text;
    }

    private static CompletenessFact ParseCompleteness(string text)
    {
        var tfms = new Dictionary<string, string>(StringComparer.Ordinal);
        var skipped = Array.Empty<string>();
        int? total = null;
        var byReason = new Dictionary<string, int>(StringComparer.Ordinal);
        var head = text;
        var parenStart = text.IndexOf(" (", StringComparison.Ordinal);
        var incompleteIdx = text.IndexOf(" incomplete=", StringComparison.Ordinal);
        if (incompleteIdx >= 0)
        {
            var after = text[(incompleteIdx + " incomplete=".Length)..];
            var open = after.IndexOf('(');
            if (open >= 0)
            {
                total = int.Parse(after[..open].Trim(), CultureInfo.InvariantCulture);
                var close = after.LastIndexOf(')');
                if (close > open)
                {
                    foreach (var part in after[(open + 1)..close].Split(',', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var eq = part.IndexOf('=');
                        byReason[part[..eq]] = int.Parse(part[(eq + 1)..], CultureInfo.InvariantCulture);
                    }
                }
            }
            head = text[..incompleteIdx];
        }
        var tfmsIdx = head.IndexOf("tfms=", StringComparison.Ordinal);
        if (tfmsIdx >= 0)
        {
            var after = head[(tfmsIdx + 5)..];
            var end = after.IndexOf(" skipped_adapters=", StringComparison.Ordinal);
            var tfmText = end >= 0 ? after[..end] : after;
            foreach (var part in SplitUnquoted(tfmText.Trim(), ','))
            {
                var eq = IndexOfUnquoted(part, '=');
                if (eq > 0)
                    tfms[Unquote(part[..eq])] = Unquote(part[(eq + 1)..]);
            }
            if (end >= 0)
            {
                var skipText = Unquote(after[(end + " skipped_adapters=".Length)..]);
                skipped = skipText.Split(',', StringSplitOptions.RemoveEmptyEntries);
            }
        }
        return new CompletenessFact(tfms, skipped, total, byReason, []);
    }

    internal static DiffFacts ReadDiff(CallToolResult result) => ReadDiff(McpToolText.Of(result));

    internal static DiffFacts ReadDiff(string text)
    {
        var (transition, headerLine, body) = SplitReply(text);
        var (_, fields, flags) = ParseHeader(headerLine);
        var changes = new List<DiffChangeFact>();
        var page = new PageFact(0, null, null, null, null);
        foreach (var line in body)
        {
            if (line.StartsWith("page: ", StringComparison.Ordinal))
            {
                page = ParsePageLine(line);
                continue;
            }
            var segs = ScanSegments(line);
            if (segs.Count < 2)
                continue;
            var changeType = segs[0].Value;
            var sym = segs[1].Value;
            var idx = line.IndexOf(sym, StringComparison.Ordinal) + sym.Length;
            var detail = idx < line.Length ? line[idx..].Trim() : null;
            if (string.IsNullOrEmpty(detail)) detail = null;
            changes.Add(new DiffChangeFact(changeType, sym, detail));
        }
        var freshness = fields.GetValueOrDefault("freshness", string.Empty);
        return new DiffFacts(fields.GetValueOrDefault("from", string.Empty), fields.GetValueOrDefault("to", string.Empty),
            transition, FreshnessStateOf(freshness), !flags.Contains("historical"),
            int.Parse(fields.GetValueOrDefault("skipped", "0"), CultureInfo.InvariantCulture), [.. changes], page);
    }

    internal static DiagnosticsFacts ReadDiagnostics(CallToolResult result) => ReadDiagnostics(McpToolText.Of(result));

    internal static DiagnosticsFacts ReadDiagnostics(string text)
    {
        var (transition, headerLine, body) = SplitReply(text);
        var (_, fields, flags) = ParseHeader(headerLine);
        var diagnostics = new List<DiagnosticFact>();
        var page = new PageFact(0, null, null, null, null);
        foreach (var line in body)
        {
            if (line.StartsWith("page: ", StringComparison.Ordinal))
            {
                page = ParsePageLine(line);
                continue;
            }
            var colon = FindMessageColon(line);
            if (colon < 0)
                continue;
            var head = line[..colon];
            var message = line[(colon + 2)..];
            var segments = head.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var severity = segments[0];
            var id = segments[1];
            string? project = null;
            string? document = null;
            int? startLine = null, startCol = null, endLine = null, endCol = null;
            var external = false;
            for (var i = 2; i < segments.Length; i++)
            {
                var token = segments[i];
                if (token.StartsWith('[') && token.EndsWith(']'))
                {
                    var inner = token[1..^1];
                    if (inner == "external") external = true; else project = inner;
                }
                else
                {
                    var match = Regex.Match(token, @"^(.*):(\d+):(\d+)-(\d+):(\d+)$");
                    if (match.Success)
                    {
                        document = match.Groups[1].Value;
                        startLine = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
                        startCol = int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
                        endLine = int.Parse(match.Groups[4].Value, CultureInfo.InvariantCulture);
                        endCol = int.Parse(match.Groups[5].Value, CultureInfo.InvariantCulture);
                    }
                    else
                    {
                        document = token;
                    }
                }
            }
            diagnostics.Add(new DiagnosticFact(severity, id, project, document, startLine, startCol, endLine, endCol, external, message));
        }
        var freshness = fields.GetValueOrDefault("freshness", string.Empty);
        return new DiagnosticsFacts(fields.GetValueOrDefault("snapshot", string.Empty), transition,
            FreshnessStateOf(freshness), !flags.Contains("historical"), flags.Contains("analyzers_skipped"),
            [.. diagnostics], page);
    }

    private static int FindMessageColon(string line)
    {
        var index = 0;
        while ((index = line.IndexOf(": ", index, StringComparison.Ordinal)) >= 0)
        {
            var before = line[..index];
            if (before.Split(' ').Length >= 2)
                return index;
            index += 2;
        }
        return -1;
    }

    internal static DeadCandidatesFacts ReadDeadCandidates(CallToolResult result) => ReadDeadCandidates(McpToolText.Of(result));

    internal static DeadCandidatesFacts ReadDeadCandidates(string text)
    {
        var (transition, headerLine, body) = SplitReply(text);
        var (_, fields, flags) = ParseHeader(headerLine);
        var candidates = new List<DeadCandidateFact>();
        var page = new PageFact(0, null, null, null, null);
        DeadCandidateFact? current = null;
        List<DeadUncertaintyFact> uncertainties = [];
        int liveWeak = 0;
        var provenanceBreakdown = new Dictionary<string, int>(StringComparer.Ordinal);
        SymbolLocationFact[]? extraLocations = null;

        void Finish()
        {
            if (current is null)
                return;
            candidates.Add(current with
            {
                Uncertainties = [.. uncertainties],
                LiveWeak = liveWeak,
                ProvenanceBreakdown = new Dictionary<string, int>(provenanceBreakdown, StringComparer.Ordinal),
                ExtraLocations = extraLocations
            });
            current = null;
            uncertainties = [];
            liveWeak = 0;
            provenanceBreakdown = new Dictionary<string, int>(StringComparer.Ordinal);
            extraLocations = null;
        }

        foreach (var line in body)
        {
            if (line.StartsWith("page: ", StringComparison.Ordinal))
            {
                Finish();
                page = ParsePageLine(line);
                continue;
            }
            if (line.StartsWith("  locs: ", StringComparison.Ordinal))
            {
                var rest = line["  locs: ".Length..];
                var locs = new List<SymbolLocationFact>();
                foreach (var part in rest.Split(", ", StringSplitOptions.RemoveEmptyEntries))
                {
                    var match = DocSpan.Match(part);
                    if (match.Success)
                    {
                        var start = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
                        var end = match.Groups[3].Success ? int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture) : start;
                        locs.Add(new SymbolLocationFact(match.Groups[1].Value, start, 0, end, 0, false));
                    }
                }
                extraLocations = [.. locs];
                continue;
            }
            if (line.StartsWith("  weak_incoming: ", StringComparison.Ordinal))
            {
                var rest = line["  weak_incoming: ".Length..];
                var open = rest.IndexOf('(');
                liveWeak = int.Parse(rest[..open].Trim(), CultureInfo.InvariantCulture);
                var inner = rest[(open + 1)..rest.LastIndexOf(')')];
                foreach (var part in inner.Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    var eq = part.IndexOf('=');
                    if (eq > 0)
                        provenanceBreakdown[part[..eq]] = int.Parse(part[(eq + 1)..], CultureInfo.InvariantCulture);
                }
                continue;
            }
            if (line.StartsWith("  uncertainty: ", StringComparison.Ordinal))
            {
                var rest = line["  uncertainty: ".Length..];
                var colon = rest.IndexOf(": ", StringComparison.Ordinal);
                uncertainties.Add(new DeadUncertaintyFact(rest[..colon], rest[(colon + 2)..], []));
                continue;
            }
            if (line.StartsWith("  ", StringComparison.Ordinal))
                continue;
            Finish();
            var segs = ScanSegments(line);
            var status = segs[0].Value;
            var reason = segs[1].Value;
            var kind = segs[2].Value;
            var symbolId = segs[3].Value;
            string? project = null;
            string? accessibility = null;
            string? effective = null;
            string? document = null;
            int startLine = 0, endLine = 0;
            var decls = 1;
            var generated = false;
            for (var i = 4; i < segs.Count; i++)
            {
                var seg = segs[i];
                if (seg.Key == null && seg.Value.StartsWith('[') && seg.Value.EndsWith(']'))
                {
                    var inner = seg.Value[1..^1];
                    if (inner == "gen") generated = true; else project = inner;
                }
                else if (seg.Key == "decls")
                {
                    decls = int.Parse(seg.Value, CultureInfo.InvariantCulture);
                }
                else if (seg.Key == null)
                {
                    if (seg.Value.Contains('/'))
                    {
                        var parts = seg.Value.Split('/', 2);
                        accessibility = parts[0];
                        effective = parts[1];
                    }
                    else if (accessibility is null)
                    {
                        accessibility = seg.Value;
                    }
                    else if (document is null)
                    {
                        var match = DocSpan.Match(seg.Value);
                        if (match.Success)
                        {
                            document = match.Groups[1].Value;
                            startLine = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
                            endLine = match.Groups[3].Success ? int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture) : startLine;
                        }
                        else
                        {
                            document = seg.Value;
                        }
                    }
                }
            }
            if (effective is null)
                effective = accessibility;
            current = new DeadCandidateFact(status, reason, kind, symbolId, null, project, accessibility, effective,
                document, startLine, endLine, decls, generated,
                document != null ? [new SymbolLocationFact(document, startLine, 0, endLine, 0, generated)] : [],
                null, 0, new Dictionary<string, int>(), []);
        }
        Finish();
        var freshness = fields.GetValueOrDefault("freshness", string.Empty);
        return new DeadCandidatesFacts(fields.GetValueOrDefault("snapshot", string.Empty), transition,
            FreshnessStateOf(freshness), !flags.Contains("historical"),
            int.Parse(fields.GetValueOrDefault("dead", "0"), CultureInfo.InvariantCulture),
            int.Parse(fields.GetValueOrDefault("uncertain", "0"), CultureInfo.InvariantCulture),
            int.Parse(fields.GetValueOrDefault("unresolved", "0"), CultureInfo.InvariantCulture),
            page.Total ?? 0, [.. candidates], page);
    }

    internal static StatusFacts ReadStatus(CallToolResult result) => ReadStatus(McpToolText.Of(result));

    internal static StatusFacts ReadStatus(string text)
    {
        var (transition, headerLine, body) = SplitReply(text);
        var (_, fields, flags) = ParseHeader(headerLine);
        var indexed = !fields.TryGetValue("indexed", out var indexedText) || indexedText != "false";
        var contract = int.Parse(fields.GetValueOrDefault("contract", "0"), CultureInfo.InvariantCulture);
        string? note = null;
        StatusFreshnessDetailFact? freshnessDetail = null;
        string? fullCheckError = null;
        var changedDocuments = new List<string>();
        var mismatches = new List<StatusMismatchFact>();
        var documentFreshness = new List<StatusDocumentFreshnessFact>();
        StatusDetailFact? detail = null;
        var detailSection = false;
        string? dbPath = null, solutionPath = null, solutionRoot = null, error = null, errorMessage = null, noteDetail = null, latestSnapshot = null;
        int? schema = null;
        var filterMaxBytes = 0;
        string[] projects = [];
        var manifestLines = new List<string>();
        var section = string.Empty;
        for (var i = 0; i < body.Length; i++)
        {
            var line = body[i];
            if (line.StartsWith("note: ", StringComparison.Ordinal))
            {
                note = line["note: ".Length..];
                if (detailSection) noteDetail = note;
            }
            else if (line.StartsWith("freshness_detail: ", StringComparison.Ordinal))
            {
                section = string.Empty;
                var segs = ParsePairSegment(line["freshness_detail: ".Length..]);
                string state = string.Empty, method = string.Empty, scope = string.Empty;
                bool? isFresh = null;
                var changed = 0;
                int? mismatchesTotal = null;
                var sampleTruncated = false;
                var mismatchesTruncated = false;
                foreach (var (key, value) in segs)
                {
                    switch (key)
                    {
                        case "state": state = value ?? string.Empty; break;
                        case "method": method = value ?? string.Empty; break;
                        case "scope": scope = value ?? string.Empty; break;
                        case "is_fresh": isFresh = value == "true"; break;
                        case "changed": changed = int.Parse(value!, CultureInfo.InvariantCulture); break;
                        case "mismatches_total": mismatchesTotal = int.Parse(value!, CultureInfo.InvariantCulture); break;
                        case "sample_truncated": sampleTruncated = true; break;
                        case "mismatches_truncated": mismatchesTruncated = true; break;
                    }
                }
                freshnessDetail = new StatusFreshnessDetailFact(state, method, scope, isFresh, changed, mismatchesTotal, sampleTruncated, mismatchesTruncated);
            }
            else if (line.StartsWith("full_check_error: ", StringComparison.Ordinal))
            {
                fullCheckError = line["full_check_error: ".Length..];
            }
            else if (line == "changed_documents:")
            {
                section = "changed_documents";
            }
            else if (line == "mismatches:")
            {
                section = "mismatches";
            }
            else if (line == "document_freshness:")
            {
                section = "document_freshness";
            }
            else if (line == "detail:")
            {
                section = "detail";
                detailSection = true;
            }
            else if (line == "manifest:")
            {
                section = "manifest";
            }
            else if (section == "changed_documents" && line.StartsWith("  ", StringComparison.Ordinal))
            {
                changedDocuments.Add(line.Trim());
            }
            else if (section == "mismatches" && line.StartsWith("  ", StringComparison.Ordinal))
            {
                var content = line.Trim();
                var colon = content.IndexOf(": ", StringComparison.Ordinal);
                var head = content[..colon];
                var rest = content[(colon + 2)..];
                string? doc = null;
                var space = head.IndexOf(' ');
                var kind = space >= 0 ? head[..space] : head;
                if (space >= 0) doc = head[(space + 1)..];
                string? detailText = null;
                if (rest.EndsWith(')'))
                {
                    var open = rest.LastIndexOf(" (", StringComparison.Ordinal);
                    if (open >= 0)
                    {
                        detailText = rest[(open + 2)..^1];
                        rest = rest[..open];
                    }
                }
                mismatches.Add(new StatusMismatchFact(kind, doc, rest, detailText));
            }
            else if (section == "document_freshness" && line.StartsWith("  ", StringComparison.Ordinal))
            {
                var content = line.Trim();
                var colon = content.IndexOf(": ", StringComparison.Ordinal);
                documentFreshness.Add(new StatusDocumentFreshnessFact(content[..colon], content[(colon + 2)..]));
            }
            else if (section == "detail" && line.StartsWith("  ", StringComparison.Ordinal))
            {
                var content = line.Trim();
                if (content.StartsWith("db: ", StringComparison.Ordinal)) dbPath = content[4..];
                else if (content.StartsWith("schema: ", StringComparison.Ordinal)) schema = int.Parse(content[8..], CultureInfo.InvariantCulture);
                else if (content.StartsWith("latest_snapshot: ", StringComparison.Ordinal)) latestSnapshot = content[17..];
                else if (content.StartsWith("solution: ", StringComparison.Ordinal)) solutionPath = content[10..];
                else if (content.StartsWith("solution_root: ", StringComparison.Ordinal)) solutionRoot = content[15..];
                else if (content.StartsWith("filters: ", StringComparison.Ordinal))
                {
                    var segs = ParsePairSegment(content["filters: ".Length..]);
                    foreach (var (key, value) in segs)
                    {
                        if (key == "max_bytes" && value != null) filterMaxBytes = int.Parse(value, CultureInfo.InvariantCulture);
                        else if (key == "projects" && value != null) projects = value.Split(',', StringSplitOptions.RemoveEmptyEntries);
                    }
                }
                else if (content.StartsWith("error: ", StringComparison.Ordinal))
                {
                    var rest = content[7..];
                    var colon = rest.IndexOf(": ", StringComparison.Ordinal);
                    error = colon >= 0 ? rest[..colon] : rest;
                    errorMessage = colon >= 0 ? rest[(colon + 2)..] : null;
                }
                else if (content.StartsWith("note: ", StringComparison.Ordinal)) noteDetail = content[6..];
            }
            else if (section == "manifest" && line.StartsWith("  ", StringComparison.Ordinal))
            {
                manifestLines.Add(line[2..]);
            }
        }
        if (detailSection)
        {
            detail = new StatusDetailFact(dbPath, schema, latestSnapshot, solutionPath, solutionRoot, filterMaxBytes, projects,
                error, errorMessage, noteDetail, [.. manifestLines]);
        }
        var freshness = fields.GetValueOrDefault("freshness", string.Empty);
        return new StatusFacts(indexed, fields.GetValueOrDefault("snapshot"), transition, contract,
            freshness, FreshnessStateOf(freshness), indexed && !flags.Contains("historical"),
            flags.Contains("analyzers_skipped"), flags.Contains("truncated"), note,
            freshnessDetail, fullCheckError, [.. changedDocuments], [.. mismatches], [.. documentFreshness], detail);
    }

    internal static IndexFacts ReadIndex(CallToolResult result) => ReadIndex(McpToolText.Of(result));

    internal static IndexFacts ReadIndex(string text)
    {
        var (_, headerLine, body) = SplitReply(text);
        var (_, fields, flags) = ParseHeader(headerLine);
        DateTime started = default;
        DateTime? finished = null;
        string? previous = null, result = null, errorCode = null, error = null, remediation = null;
        long offset = 0, next = 0, omitted = 0;
        var progress = new List<string>();
        foreach (var line in body)
        {
            if (line.StartsWith("started: ", StringComparison.Ordinal))
                started = DateTime.Parse(line[9..], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            else if (line.StartsWith("finished: ", StringComparison.Ordinal))
                finished = DateTime.Parse(line[10..], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            else if (line.StartsWith("previous_snapshot: ", StringComparison.Ordinal))
                previous = line[19..];
            else if (line.StartsWith("result_snapshot: ", StringComparison.Ordinal))
                result = line[17..];
            else if (line.StartsWith("error: ", StringComparison.Ordinal))
            {
                var rest = line[7..];
                if (rest.StartsWith('['))
                {
                    var close = rest.IndexOf(']');
                    errorCode = rest[1..close];
                    error = rest[(close + 2)..];
                }
                else
                {
                    error = rest;
                }
            }
            else if (line.StartsWith("remediation: ", StringComparison.Ordinal))
                remediation = line[13..];
            else if (line.StartsWith("progress: ", StringComparison.Ordinal))
            {
                foreach (var (key, value) in ParsePairSegment(line["progress: ".Length..]))
                {
                    if (key == "offset" && value != null) offset = long.Parse(value, CultureInfo.InvariantCulture);
                    else if (key == "next" && value != null) next = long.Parse(value, CultureInfo.InvariantCulture);
                    else if (key == "omitted" && value != null) omitted = long.Parse(value, CultureInfo.InvariantCulture);
                }
            }
            else if (line.StartsWith("  ", StringComparison.Ordinal))
                progress.Add(line[2..]);
        }
        return new IndexFacts(
            fields.GetValueOrDefault("operation", string.Empty), fields.GetValueOrDefault("status", string.Empty),
            flags.Contains("cancel_requested"), started, finished, previous, result, errorCode, error, remediation,
            offset, next, omitted, [.. progress]);
    }

    internal static JsonElement ParseJson(string text)
    {
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }
}
