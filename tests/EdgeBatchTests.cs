using System.Text;
using Lurp.Storage;
using Lurp.Workspace;

namespace Lurp.Tests;

public sealed class EdgeBatchTests : IDisposable
{
    private const string WorkspaceId = "w1";
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"lurp-edge-batch-{Guid.NewGuid():N}.db");

    public void Dispose() => TestDatabase.Delete(_dbPath);

    private SqliteIndexStore OpenStore(params string[] snapshotIds)
    {
        var store = new SqliteIndexStore(_dbPath);
        store.Open();
        store.RunMigrations();
        store.SaveWorkspace(WorkspaceId, "gitroot", "solution.sln");
        foreach (var snapshotId in snapshotIds)
            store.SaveSnapshot(new SnapshotRow
            {
                SnapshotId = snapshotId,
                WorkspaceId = WorkspaceId,
                GitRoot = "gitroot",
                SolutionPath = "solution.sln",
                CreatedAtUtc = DateTime.UtcNow
            });
        return store;
    }

    private static int CompareSqliteBinary(string left, string right) =>
        Encoding.UTF8.GetBytes(left).AsSpan().SequenceCompareTo(Encoding.UTF8.GetBytes(right));

    private static EdgeRecord MakeEdge(string source, string target, string kind,
        string provenance = Provenance.CompilerProved, bool crossGenerated = false,
        string? document = null, string? typeArgs = null, string? receiver = null)
    {
        return new EdgeRecord
        {
            SourceSymbolId = source,
            TargetSymbolId = target,
            Kind = kind,
            Provenance = provenance,
            ExtractorVersion = VersionConstants.ExtractorVersion,
            SourceDocumentPath = document ?? "src/Test.cs",
            SourceStartLine = 1,
            SourceStartColumn = 2,
            SourceEndLine = 3,
            SourceEndColumn = 4,
            IsCrossGenerated = crossGenerated,
            TypeArgumentsJson = typeArgs,
            ReceiverTypeConstraintsJson = receiver
        };
    }

    private static string SourceName(int index) => index switch
    {
        0 => "M:Ns.😀",
        1 => "M:Ns.é",
        2 => "M:Ns.\uE000",
        _ => $"M:Ns.S{index:D4}"
    };

    private static string TargetName(int index) => index switch
    {
        0 => "M:Ns.😀",
        1 => "M:Ns.é",
        2 => "M:Ns.\uE000",
        _ => $"M:Ns.T{index:D4}"
    };

    private static (string Source, string Target, string Kind, string Provenance, string Extractor,
        string? Document, int? SourceLine, int? SourceColumn, int? EndLine, int? EndColumn,
        bool CrossGenerated, string? TypeArgs, string? Receiver) Project(EdgeRecord edge) =>
        (edge.SourceSymbolId, edge.TargetSymbolId, edge.Kind, edge.Provenance, edge.ExtractorVersion,
            edge.SourceDocumentPath, edge.SourceStartLine, edge.SourceStartColumn, edge.SourceEndLine,
            edge.SourceEndColumn, edge.IsCrossGenerated, edge.TypeArgumentsJson, edge.ReceiverTypeConstraintsJson);

    private static List<EdgeRecord> DrainIncoming(SqliteIndexStore store, string snapshotId, string[] owners,
        IReadOnlyCollection<string>? kinds, List<EdgeRecord> expected)
    {
        var actual = new List<EdgeRecord>();
        var position = 0;
        IncomingEdgeContinuation? after = null;
        var requested = owners.ToHashSet(StringComparer.Ordinal);
        do
        {
            var page = store.ReadIncomingPage(snapshotId, owners, kinds, after);
            var pageRows = new List<EdgeRecord>();
            var pageOwners = new HashSet<string>(StringComparer.Ordinal);
            foreach (var group in page.Groups)
            {
                Assert.NotEmpty(group.Edges);
                Assert.Contains(group.OwnerId, requested);
                Assert.True(pageOwners.Add(group.OwnerId));
                Assert.All(group.Edges, edge => Assert.Equal(group.OwnerId, edge.TargetSymbolId));
                pageRows.AddRange(group.Edges);
            }
            Assert.True(pageRows.Count <= EdgeOperationsStore.EdgePageSize);
            Assert.All(pageRows, edge => Assert.Equal(snapshotId, edge.SnapshotId));
            var remaining = expected.Count - position;
            var take = Math.Min(remaining, EdgeOperationsStore.EdgePageSize);
            Assert.Equal(expected.Skip(position).Take(take).Select(Project), pageRows.Select(Project));
            position += take;
            if (position < expected.Count)
                Assert.Equal(new IncomingEdgeContinuation(pageRows[^1].TargetSymbolId, pageRows[^1].Kind, pageRows[^1].SourceSymbolId), page.Next);
            else
                Assert.Null(page.Next);
            after = page.Next;
            actual.AddRange(pageRows);
        } while (after != null);
        Assert.Equal(expected.Select(Project), actual.Select(Project));
        Assert.Equal(expected.Count, actual.Count);
        return actual;
    }

    private static List<EdgeRecord> DrainOutgoing(SqliteIndexStore store, string snapshotId, string[] owners,
        IReadOnlyCollection<string>? kinds, List<EdgeRecord> expected)
    {
        var actual = new List<EdgeRecord>();
        var position = 0;
        OutgoingEdgeContinuation? after = null;
        var requested = owners.ToHashSet(StringComparer.Ordinal);
        do
        {
            var page = store.ReadOutgoingPage(snapshotId, owners, kinds, after);
            var pageRows = new List<EdgeRecord>();
            var pageOwners = new HashSet<string>(StringComparer.Ordinal);
            foreach (var group in page.Groups)
            {
                Assert.NotEmpty(group.Edges);
                Assert.Contains(group.OwnerId, requested);
                Assert.True(pageOwners.Add(group.OwnerId));
                Assert.All(group.Edges, edge => Assert.Equal(group.OwnerId, edge.SourceSymbolId));
                pageRows.AddRange(group.Edges);
            }
            Assert.True(pageRows.Count <= EdgeOperationsStore.EdgePageSize);
            Assert.All(pageRows, edge => Assert.Equal(snapshotId, edge.SnapshotId));
            var remaining = expected.Count - position;
            var take = Math.Min(remaining, EdgeOperationsStore.EdgePageSize);
            Assert.Equal(expected.Skip(position).Take(take).Select(Project), pageRows.Select(Project));
            position += take;
            if (position < expected.Count)
                Assert.Equal(new OutgoingEdgeContinuation(pageRows[^1].SourceSymbolId, pageRows[^1].TargetSymbolId, pageRows[^1].Kind), page.Next);
            else
                Assert.Null(page.Next);
            after = page.Next;
            actual.AddRange(pageRows);
        } while (after != null);
        Assert.Equal(expected.Select(Project), actual.Select(Project));
        Assert.Equal(expected.Count, actual.Count);
        return actual;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(255)]
    [InlineData(256)]
    [InlineData(257)]
    [InlineData(703)]
    [InlineData(1025)]
    public void GroupPages_SingleOwner_AllPageSizes(int count)
    {
        using var store = OpenStore("s1");
        var owner = "M:Ns.Owner|é😀";
        var edges = new List<EdgeRecord>();
        for (var index = 0; index < count; index++)
            edges.Add(MakeEdge(SourceName(index), owner, nameof(EdgeKind.Calls)));
        for (var index = 0; index < 3; index++)
            edges.Add(MakeEdge(SourceName(index), owner, nameof(EdgeKind.Reads)));
        store.SaveEdges("s1", edges);

        var expectedIncoming = edges
            .Where(edge => edge.Kind == nameof(EdgeKind.Calls) && edge.TargetSymbolId == owner)
            .OrderBy(edge => edge.TargetSymbolId, Comparer<string>.Create(CompareSqliteBinary))
            .ThenBy(edge => edge.Kind, Comparer<string>.Create(CompareSqliteBinary))
            .ThenBy(edge => edge.SourceSymbolId, Comparer<string>.Create(CompareSqliteBinary))
            .ToList();
        DrainIncoming(store, "s1", [owner, owner], [nameof(EdgeKind.Calls)], expectedIncoming);

        var outgoingOwner = "M:Ns.Outgoing|é😀";
        var outgoingEdges = new List<EdgeRecord>();
        for (var index = 0; index < count; index++)
            outgoingEdges.Add(MakeEdge(outgoingOwner, TargetName(index), nameof(EdgeKind.Calls)));
        outgoingEdges.Add(MakeEdge(outgoingOwner, "M:Ns.Other", nameof(EdgeKind.Writes)));
        store.SaveEdges("s1", outgoingEdges);
        var expectedOutgoing = outgoingEdges
            .Where(edge => edge.Kind == nameof(EdgeKind.Calls) && edge.SourceSymbolId == outgoingOwner)
            .OrderBy(edge => edge.SourceSymbolId, Comparer<string>.Create(CompareSqliteBinary))
            .ThenBy(edge => edge.TargetSymbolId, Comparer<string>.Create(CompareSqliteBinary))
            .ThenBy(edge => edge.Kind, Comparer<string>.Create(CompareSqliteBinary))
            .ToList();
        DrainOutgoing(store, "s1", [outgoingOwner, outgoingOwner], [nameof(EdgeKind.Calls)], expectedOutgoing);
    }

    [Fact]
    public void EqualOwnersKindsEndpointsUnicodeMultipleSnapshots_KeepExactRowsAndFields()
    {
        using var store = OpenStore("s1", "s2");
        var owners = new[] { "M:Ns.😀", "M:Ns.é", "M:Ns.\uE000", "M:Ns.A", "M:Ns.Z" };
        var allEdges = new List<EdgeRecord>();
        foreach (var owner in owners)
        {
            foreach (var kind in new[] { nameof(EdgeKind.Calls), nameof(EdgeKind.Reads), nameof(EdgeKind.Writes) })
                foreach (var source in new[] { "M:Ns.😀", "M:Ns.é", "M:Ns.A", "M:Ns.Z" })
                    allEdges.Add(MakeEdge(source, owner, kind, Provenance.NameCandidate, document: "src/😀.cs"));
        }
        allEdges.Add(MakeEdge("M:Ns.Fields", "M:Ns.A", nameof(EdgeKind.MayDispatchTo), Provenance.Possible,
            crossGenerated: true, document: "src/Fields.cs", typeArgs: """[["T"]]""", receiver: """[["R"]]"""));
        store.SaveEdges("s1", allEdges);
        store.SaveEdges("s2", [MakeEdge("M:Ns.Fields", "M:Ns.A", nameof(EdgeKind.MayDispatchTo), Provenance.CompilerProved)]);

        var requested = new[] { "M:Ns.A", "M:Ns.A", "M:Ns.é", "M:Ns.absent", "M:Ns.😀", "M:Ns.\uE000", "M:Ns.Z" };
        var expectedIncoming = allEdges
            .OrderBy(edge => edge.TargetSymbolId, Comparer<string>.Create(CompareSqliteBinary))
            .ThenBy(edge => edge.Kind, Comparer<string>.Create(CompareSqliteBinary))
            .ThenBy(edge => edge.SourceSymbolId, Comparer<string>.Create(CompareSqliteBinary))
            .ToList();
        DrainIncoming(store, "s1", requested, null, expectedIncoming);
        var expectedOutgoing = allEdges
            .Where(edge => requested.Contains(edge.SourceSymbolId, StringComparer.Ordinal))
            .OrderBy(edge => edge.SourceSymbolId, Comparer<string>.Create(CompareSqliteBinary))
            .ThenBy(edge => edge.TargetSymbolId, Comparer<string>.Create(CompareSqliteBinary))
            .ThenBy(edge => edge.Kind, Comparer<string>.Create(CompareSqliteBinary))
            .ToList();
        DrainOutgoing(store, "s1", requested, null, expectedOutgoing);

        var filteredIncoming = expectedIncoming
            .Where(edge => edge.Kind is nameof(EdgeKind.Calls) or nameof(EdgeKind.Reads))
            .ToList();
        DrainIncoming(store, "s1", requested, [nameof(EdgeKind.Reads), nameof(EdgeKind.Calls)], filteredIncoming);
        var filteredOutgoing = expectedOutgoing
            .Where(edge => edge.Kind is nameof(EdgeKind.Calls) or nameof(EdgeKind.Reads))
            .ToList();
        DrainOutgoing(store, "s1", requested, [nameof(EdgeKind.Reads), nameof(EdgeKind.Calls)], filteredOutgoing);

        var s2Rows = DrainIncoming(store, "s2", ["M:Ns.A"], null,
            [new EdgeRecord
            {
                SourceSymbolId = "M:Ns.Fields",
                TargetSymbolId = "M:Ns.A",
                Kind = nameof(EdgeKind.MayDispatchTo),
                Provenance = Provenance.CompilerProved,
                SnapshotId = "s2",
                ExtractorVersion = VersionConstants.ExtractorVersion,
                SourceDocumentPath = "src/Test.cs",
                SourceStartLine = 1,
                SourceStartColumn = 2,
                SourceEndLine = 3,
                SourceEndColumn = 4
            }]);
        Assert.Single(s2Rows);

        var fieldRow = DrainIncoming(store, "s1", ["M:Ns.A"], [nameof(EdgeKind.MayDispatchTo)],
            [
                new EdgeRecord
                {
                    SourceSymbolId = "M:Ns.Fields",
                    TargetSymbolId = "M:Ns.A",
                    Kind = nameof(EdgeKind.MayDispatchTo),
                    Provenance = Provenance.Possible,
                    SnapshotId = "s1",
                    ExtractorVersion = VersionConstants.ExtractorVersion,
                    SourceDocumentPath = "src/Fields.cs",
                    SourceStartLine = 1,
                    SourceStartColumn = 2,
                    SourceEndLine = 3,
                    SourceEndColumn = 4,
                    IsCrossGenerated = true,
                    TypeArgumentsJson = """[["T"]]""",
                    ReceiverTypeConstraintsJson = """[["R"]]"""
                }
            ]).Single();
        Assert.Equal(Provenance.Possible, fieldRow.Provenance);
        Assert.True(fieldRow.IsCrossGenerated);
        Assert.Equal("""[["T"]]""", fieldRow.TypeArgumentsJson);
        Assert.Equal("""[["R"]]""", fieldRow.ReceiverTypeConstraintsJson);
        Assert.Equal("src/Fields.cs", fieldRow.SourceDocumentPath);
    }

    [Fact]
    public void SeekBranches_SameKindLaterKindsLaterOwners_WithAndWithoutKinds()
    {
        using var store = OpenStore("s1");
        var owner1 = "M:Ns.O1";
        var owner2 = "M:Ns.O2";
        var edges = new List<EdgeRecord>();
        for (var index = 0; index < 256; index++)
            edges.Add(MakeEdge($"M:Ns.C{index:D3}", owner1, nameof(EdgeKind.Calls)));
        for (var index = 0; index < 5; index++)
            edges.Add(MakeEdge($"M:Ns.R{index:D3}", owner1, nameof(EdgeKind.Reads)));
        for (var index = 0; index < 3; index++)
            edges.Add(MakeEdge($"M:Ns.A{index:D3}", owner2, nameof(EdgeKind.Calls)));
        for (var index = 0; index < 2; index++)
            edges.Add(MakeEdge($"M:Ns.W{index:D3}", owner2, nameof(EdgeKind.Writes)));
        store.SaveEdges("s1", edges);

        var orderedIncoming = edges
            .OrderBy(edge => edge.TargetSymbolId, Comparer<string>.Create(CompareSqliteBinary))
            .ThenBy(edge => edge.Kind, Comparer<string>.Create(CompareSqliteBinary))
            .ThenBy(edge => edge.SourceSymbolId, Comparer<string>.Create(CompareSqliteBinary))
            .ToList();
        DrainIncoming(store, "s1", [owner2, owner1], null, orderedIncoming);
        var filteredIncoming = orderedIncoming
            .Where(edge => edge.Kind is nameof(EdgeKind.Calls) or nameof(EdgeKind.Reads))
            .ToList();
        DrainIncoming(store, "s1", [owner2, owner1], [nameof(EdgeKind.Calls), nameof(EdgeKind.Reads)], filteredIncoming);
        DrainIncoming(store, "s1", [owner2, owner1], [nameof(EdgeKind.Reads)], orderedIncoming.Where(edge => edge.Kind == nameof(EdgeKind.Reads)).ToList());

        var outgoingEdges = new List<EdgeRecord>();
        for (var index = 0; index < 256; index++)
            outgoingEdges.Add(MakeEdge(owner1, $"M:Ns.C{index:D3}", nameof(EdgeKind.Calls)));
        for (var index = 0; index < 5; index++)
            outgoingEdges.Add(MakeEdge(owner1, $"M:Ns.R{index:D3}", nameof(EdgeKind.Reads)));
        for (var index = 0; index < 3; index++)
            outgoingEdges.Add(MakeEdge(owner2, $"M:Ns.A{index:D3}", nameof(EdgeKind.Calls)));
        for (var index = 0; index < 2; index++)
            outgoingEdges.Add(MakeEdge(owner2, $"M:Ns.W{index:D3}", nameof(EdgeKind.Writes)));
        store.SaveEdges("s1", outgoingEdges);
        var orderedOutgoing = outgoingEdges
            .OrderBy(edge => edge.SourceSymbolId, Comparer<string>.Create(CompareSqliteBinary))
            .ThenBy(edge => edge.TargetSymbolId, Comparer<string>.Create(CompareSqliteBinary))
            .ThenBy(edge => edge.Kind, Comparer<string>.Create(CompareSqliteBinary))
            .ToList();
        DrainOutgoing(store, "s1", [owner2, owner1], null, orderedOutgoing);
        DrainOutgoing(store, "s1", [owner2, owner1], [nameof(EdgeKind.Calls), nameof(EdgeKind.Reads)],
            orderedOutgoing.Where(edge => edge.Kind is nameof(EdgeKind.Calls) or nameof(EdgeKind.Reads)).ToList());

        for (var index = 0; index < 300; index++)
            store.SaveEdges("s1", [MakeEdge("M:Ns.Many", $"M:Ns.T{index:D3}", nameof(EdgeKind.Calls))]);
        var manyExpected = Enumerable.Range(0, 300)
            .Select(index => new { Source = "M:Ns.Many", Target = $"M:Ns.T{index:D3}" })
            .OrderBy(edge => edge.Source, Comparer<string>.Create(CompareSqliteBinary))
            .ThenBy(edge => edge.Target, Comparer<string>.Create(CompareSqliteBinary))
            .Select(edge => edge.Target)
            .ToList();
        var collected = new List<string>();
        OutgoingEdgeContinuation? after = null;
        do
        {
            var page = store.ReadOutgoingPage("s1", ["M:Ns.Many"], [nameof(EdgeKind.Calls)], after);
            collected.AddRange(page.Groups.SelectMany(group => group.Edges).Select(edge => edge.TargetSymbolId));
            after = page.Next;
        } while (after != null);
        Assert.Equal(manyExpected, collected);
    }
}
