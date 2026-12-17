using System.Text.Json;

namespace Lurp.Storage;

public static class EdgeMerge
{
    /// <summary>
    ///     Combines records of each edge key. Keeps all evidence and the union of the payloads.
    ///     Projects the fields and shown sites of the highest provenance (D209).
    /// </summary>
    public static List<EdgeRecord> CollapseBatch(IEnumerable<EdgeRecord> edges)
    {
        var builders = new Dictionary<(string source, string target, string kind), BatchEdgeBuilder>();

        foreach (var edge in edges)
        {
            var key = (edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind);
            if (builders.TryGetValue(key, out var builder))
                builder.Add(edge);
            else
                builders[key] = new BatchEdgeBuilder(edge);
        }

        var result = new List<EdgeRecord>(builders.Count);
        foreach (var builder in builders.Values)
            result.Add(builder.Build());
        return result;
    }

    private static bool TryGetPrimarySite(EdgeRecord edge, out EdgeSite site)
    {
        if (edge.SourceDocumentPath != null &&
            edge.SourceStartLine.HasValue &&
            edge.SourceStartColumn.HasValue &&
            edge.SourceEndLine.HasValue &&
            edge.SourceEndColumn.HasValue)
        {
            site = new EdgeSite(
                edge.SourceDocumentPath,
                edge.SourceStartLine.Value,
                edge.SourceStartColumn.Value,
                edge.SourceEndLine.Value,
                edge.SourceEndColumn.Value);
            return true;
        }

        site = default!;
        return false;
    }

    internal static int CompareSites(EdgeSite a, EdgeSite b)
    {
        var cmp = StringComparer.Ordinal.Compare(a.DocumentPath, b.DocumentPath);
        if (cmp != 0) return cmp;
        cmp = a.StartLine.CompareTo(b.StartLine);
        if (cmp != 0) return cmp;
        cmp = a.StartColumn.CompareTo(b.StartColumn);
        if (cmp != 0) return cmp;
        cmp = a.EndLine.CompareTo(b.EndLine);
        return cmp != 0 ? cmp : a.EndColumn.CompareTo(b.EndColumn);
    }

    private static int CompareEvidence(EdgeSiteEvidence a, EdgeSiteEvidence b)
    {
        var cmp = ProvenanceRank(b.Provenance).CompareTo(ProvenanceRank(a.Provenance));
        if (cmp != 0) return cmp;
        cmp = CompareSites(a.Site, b.Site);
        if (cmp != 0) return cmp;
        cmp = string.CompareOrdinal(a.Provenance, b.Provenance);
        if (cmp != 0) return cmp;
        cmp = string.CompareOrdinal(a.ExtractorVersion, b.ExtractorVersion);
        return cmp != 0 ? cmp : a.IsCrossGenerated.CompareTo(b.IsCrossGenerated);
    }

    private sealed class BatchEdgeBuilder
    {
        private readonly EdgeRecord _first;
        private readonly List<EdgeSiteEvidence> _evidence = [];
        private EdgeRecord? _unlocated;
        private string? _typeArguments;
        private string? _constraints;

        public BatchEdgeBuilder(EdgeRecord first)
        {
            _first = first;
            _typeArguments = first.TypeArgumentsJson;
            _constraints = first.ReceiverTypeConstraintsJson;
            AddEvidence(first);
        }

        public void Add(EdgeRecord edge)
        {
            _typeArguments = MergeTypeArguments(_typeArguments, edge.TypeArgumentsJson);
            _constraints = CanonicalSetJson.Merge(_constraints, edge.ReceiverTypeConstraintsJson);
            AddEvidence(edge);
        }

        public EdgeRecord Build()
        {
            if (_evidence.Count > 1)
            {
                _evidence.Sort(CompareEvidence);
                var count = 1;
                for (var i = 1; i < _evidence.Count; i++)
                {
                    var current = _evidence[i];
                    var previous = _evidence[count - 1];
                    if (current.Site == previous.Site && current.Provenance == previous.Provenance)
                    {
                        _evidence[count - 1] = MergeSitePayload(previous, current);
                        continue;
                    }
                    _evidence[count++] = current;
                }
                _evidence.RemoveRange(count, _evidence.Count - count);
            }

            var typeArguments = _evidence.Count > 0
                ? MergeTypeArgumentsMany(_evidence.Select(static evidence => evidence.TypeArgumentsJson))
                : _typeArguments;
            var constraints = _evidence.Count > 0
                ? CanonicalSetJson.MergeMany(_evidence.Select(static evidence => evidence.ReceiverTypeConstraintsJson))
                : _constraints;

            if (_unlocated != null && (_evidence.Count == 0 ||
                ProvenanceRank(_unlocated.Provenance) > ProvenanceRank(_evidence[0].Provenance)))
                return _unlocated.WithSites([], typeArguments, constraints, _evidence, null);

            var winner = _evidence[0];
            var sites = _evidence.Count == 1
                ? [winner.Site]
                : _evidence.Where(e => e.Provenance == winner.Provenance).Select(e => e.Site).ToArray();
            return _first.WithSites(sites, typeArguments, constraints, _evidence, winner);
        }

        private void AddEvidence(EdgeRecord edge)
        {
            if (edge.Evidence.Count > 0)
                _evidence.AddRange(edge.Evidence);
            else if (edge.Sites.Count > 0)
            {
                var hasPrimary = TryGetPrimarySite(edge, out var primarySite);
                for (var index = 0; index < edge.Sites.Count; index++)
                {
                    var site = edge.Sites[index];
                    AddSite(edge, site, hasPrimary ? site == primarySite : index == 0);
                }
            }
            else if (TryGetPrimarySite(edge, out var site))
            {
                AddSite(edge, site, true);
                return;
            }

            if (edge.Sites.Count == 0 &&
                (_unlocated == null || ProvenanceRank(edge.Provenance) > ProvenanceRank(_unlocated.Provenance)))
                _unlocated = edge;
        }

        private void AddSite(EdgeRecord edge, EdgeSite site, bool primary) =>
            _evidence.Add(new EdgeSiteEvidence(site, edge.Provenance ?? "", edge.ExtractorVersion ?? "", edge.IsCrossGenerated,
                primary ? edge.CatchFilterJson : null, primary ? edge.RegistrationJson : null,
                primary ? edge.TypeArgumentsJson : null, primary ? edge.ReceiverTypeConstraintsJson : null));

        private static EdgeSiteEvidence MergeSitePayload(EdgeSiteEvidence left, EdgeSiteEvidence right) =>
            left with
            {
                CatchFilterJson = Coalesce(left.CatchFilterJson, right.CatchFilterJson),
                RegistrationJson = RegistrationFacts.Merge(left.RegistrationJson, right.RegistrationJson),
                TypeArgumentsJson = MergeTypeArguments(left.TypeArgumentsJson, right.TypeArgumentsJson),
                ReceiverTypeConstraintsJson = CanonicalSetJson.Merge(left.ReceiverTypeConstraintsJson, right.ReceiverTypeConstraintsJson)
            };

        private static string? Coalesce(string? left, string? right)
        {
            if (left == null) return right;
            if (right == null) return left;
            return string.CompareOrdinal(left, right) <= 0 ? left : right;
        }
    }

    public static string? MergeTypeArguments(string? leftJson, string? rightJson) =>
        MergeTypeArgumentsMany([leftJson, rightJson]);

    public static string? MergeTypeArgumentsMany(IEnumerable<string?> jsons)
    {
        var variants = new List<List<string>>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var variant in jsons.SelectMany(DeserializeTypeArguments))
            if (seen.Add(TupleKey(variant)))
                variants.Add(variant);

        if (variants.Count == 0)
            return null;

        variants.Sort(CompareTuples);
        return JsonSerializer.Serialize(variants);
    }

    public static List<List<string>> DeserializeTypeArguments(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() == 0)
                return [];

            var elements = root.EnumerateArray().ToList();
            if (elements.All(static element => element.ValueKind == JsonValueKind.String))
            {
                var tuple = ReadTuple(elements);
                return tuple == null ? [] : [tuple];
            }

            if (!elements.All(static element => element.ValueKind == JsonValueKind.Array))
                return [];

            var result = new List<List<string>>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var element in elements)
            {
                var tuple = ReadTuple(element.EnumerateArray().ToList());
                if (tuple == null || !seen.Add(TupleKey(tuple)))
                    continue;
                result.Add(tuple);
            }

            result.Sort(CompareTuples);
            return result;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static List<string>? ReadTuple(List<JsonElement> elements)
    {
        if (elements.Count == 0)
            return null;

        var tuple = new List<string>(elements.Count);
        foreach (var element in elements)
        {
            if (element.ValueKind != JsonValueKind.String)
                return null;
            var value = element.GetString();
            if (string.IsNullOrWhiteSpace(value))
                return null;
            tuple.Add(value);
        }

        return tuple;
    }

    private static string TupleKey(IEnumerable<string> tuple) =>
        string.Concat(tuple.Select(static part => $"{part.Length}:{part}"));

    private static int CompareTuples(List<string> left, List<string> right)
    {
        var shared = Math.Min(left.Count, right.Count);
        for (var index = 0; index < shared; index++)
        {
            var comparison = StringComparer.Ordinal.Compare(left[index], right[index]);
            if (comparison != 0)
                return comparison;
        }

        return left.Count.CompareTo(right.Count);
    }

    public static string SerializeTypeArguments(IEnumerable<IEnumerable<string>> variants)
    {
        var canonical = new List<List<string>>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var variant in variants)
        {
            var list = variant.ToList();
            if (list.Count == 0 || list.Any(static part => string.IsNullOrWhiteSpace(part)))
                continue;
            if (seen.Add(TupleKey(list)))
                canonical.Add(list);
        }

        canonical.Sort(CompareTuples);
        return JsonSerializer.Serialize(canonical);
    }

    public static int ProvenanceRank(string? provenance)
    {
        return provenance switch
        {
            Provenance.CompilerProved => 6,
            Provenance.FrameworkDerived => 5,
            Provenance.Possible => 3,
            Provenance.Convention => 2,
            Provenance.NameCandidate => 1,
            Provenance.RuntimeUnknown => 0,
            _ => -1
        };
    }
}
