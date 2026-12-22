using System.Text.Json;

namespace Lurp.Workspace;

internal sealed class JsonListCost
{
    internal int Count { get; private set; }

    internal long ItemBytes { get; private set; }

    internal long Bytes => 2 + ItemBytes + Math.Max(0, Count - 1);

    internal static JsonListCost Of<T>(List<T> items)
    {
        var cost = new JsonListCost();
        cost.Add(items.Count, CapsuleFillLedger.SerializedBytes(items) - 2 - Math.Max(0, items.Count - 1));
        return cost;
    }

    internal void Add(int count, long itemBytes)
    {
        Count += count;
        ItemBytes += itemBytes;
    }
}

internal sealed record CapsuleRowCharge(
    string? Section,
    long RowBytes,
    int SourceCount,
    long SourceBytes,
    long HeaderBytes,
    string SymbolId,
    int ConstraintCount,
    long ConstraintBytes,
    (string Key, long Bytes)? ChangeSite,
    (int Rank, long? Bytes)? Surface,
    bool MissingFriendFacts);

internal sealed class CapsuleFillLedger
{
    private const int EmptyLists = 4;

    private readonly long _fixedBytes;
    private readonly Dictionary<string, SectionCost> _sections = new(StringComparer.Ordinal);
    private readonly JsonListCost _tests = new();
    private readonly JsonListCost _constraints;
    private readonly JsonListCost _changeSites;
    private readonly JsonListCost _surfaces;
    private readonly HashSet<string> _constraintSymbols;
    private readonly HashSet<string> _changeSiteKeys;
    private readonly Dictionary<string, (int Rank, long? Bytes)> _surfaceRanks = new(StringComparer.Ordinal);

    internal CapsuleFillLedger(ContextCapsule emptyCapsule, long fixedBytes, HashSet<string> constraintSymbols,
        HashSet<string> changeSiteKeys, bool missingFriendFacts)
    {
        _fixedBytes = fixedBytes + SerializedBytes(emptyCapsule.Uncertainties)
                                 + SerializedBytes(emptyCapsule.SuggestedVerification);
        foreach (var name in ContextAssembler.MappedSectionNames)
            _sections[name] = new SectionCost
            {
                HeaderBytes = HeaderBytesOf(ContextAssembler.SectionFor(emptyCapsule, name))
            };
        _constraints = JsonListCost.Of(emptyCapsule.Constraints);
        _changeSites = JsonListCost.Of(emptyCapsule.LikelyChangeSites);
        _surfaces = JsonListCost.Of(emptyCapsule.AffectedPublicSurfaces);
        _constraintSymbols = constraintSymbols;
        _changeSiteKeys = changeSiteKeys;
        _surfaceRanks[emptyCapsule.Anchor.SymbolId] = (0, null);
        MissingFriendFacts = missingFriendFacts;
    }

    internal long Bytes => _fixedBytes + _tests.Bytes + _constraints.Bytes + _changeSites.Bytes + _surfaces.Bytes
                           + _sections.Values.Sum(static section =>
                               section.HeaderBytes + section.Rows.Bytes + section.Sources.Bytes);

    internal bool HasSurfaces => _surfaces.Count > 0;

    internal bool MissingFriendFacts { get; private set; }

    internal int SourceCount(string section) => _sections[section].Sources.Count;

    internal bool NeedsConstraints(string symbolId) => !_constraintSymbols.Contains(symbolId);

    internal bool NeedsChangeSite(string key) => !_changeSiteKeys.Contains(key);

    internal bool NeedsSurface(string symbolId, int rank) =>
        !_surfaceRanks.TryGetValue(symbolId, out var known) || rank < known.Rank;

    internal static long SerializedBytes<T>(T value) =>
        PageByteCap.Utf8Bytes(JsonSerializer.Serialize(value, LurpJsonOptions.CompactIgnoreNull));

    internal static long HeaderBytesOf(CapsuleSection emptySection) => SerializedBytes(emptySection) - EmptyLists;

    internal Action Apply(CapsuleRowCharge charge)
    {
        var undo = new Stack<Action>();
        if (charge.Section is { } name)
        {
            var section = _sections[name];
            var header = section.HeaderBytes;
            section.HeaderBytes = charge.HeaderBytes;
            undo.Push(() => section.HeaderBytes = header);
            Add(section.Rows, 1, charge.RowBytes);
            Add(section.Sources, charge.SourceCount, charge.SourceBytes);
        }
        else
        {
            Add(_tests, 1, charge.RowBytes);
        }

        if (_constraintSymbols.Add(charge.SymbolId))
        {
            undo.Push(() => _constraintSymbols.Remove(charge.SymbolId));
            Add(_constraints, charge.ConstraintCount, charge.ConstraintBytes);
        }

        if (charge.ChangeSite is { } site && _changeSiteKeys.Add(site.Key))
        {
            undo.Push(() => _changeSiteKeys.Remove(site.Key));
            Add(_changeSites, 1, site.Bytes);
        }

        if (charge.Surface is { } surface)
        {
            if (_surfaceRanks.TryGetValue(charge.SymbolId, out var previous))
            {
                undo.Push(() => _surfaceRanks[charge.SymbolId] = previous);
                if (previous.Bytes is { } replaced)
                    Add(_surfaces, -1, -replaced);
            }
            else
            {
                undo.Push(() => _surfaceRanks.Remove(charge.SymbolId));
            }
            _surfaceRanks[charge.SymbolId] = surface;
            if (surface.Bytes is { } added)
                Add(_surfaces, 1, added);
        }

        var missing = MissingFriendFacts;
        MissingFriendFacts |= charge.MissingFriendFacts;
        undo.Push(() => MissingFriendFacts = missing);

        return () =>
        {
            while (undo.TryPop(out var step))
                step();
        };

        void Add(JsonListCost list, int count, long bytes)
        {
            list.Add(count, bytes);
            undo.Push(() => list.Add(-count, -bytes));
        }
    }

    private sealed class SectionCost
    {
        internal long HeaderBytes { get; set; }

        internal JsonListCost Rows { get; } = new();

        internal JsonListCost Sources { get; } = new();
    }
}
