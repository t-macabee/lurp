using Lurp.Storage;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Lurp.Tests;

public sealed class EdgeWritePathTests : IDisposable
{
    private const string WorkspaceId = "w1";
    private const string SnapshotId = "s1";
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"lurp-edge-write-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        TestDatabase.Delete(_dbPath);
    }

    private SqliteIndexStore OpenStore()
    {
        var store = new SqliteIndexStore(_dbPath);
        store.Open();
        store.RunMigrations();
        store.SaveWorkspace(WorkspaceId, "gitroot", "solution.sln");
        store.SaveSnapshot(new SnapshotRow
        {
            SnapshotId = SnapshotId,
            WorkspaceId = WorkspaceId,
            GitRoot = "gitroot",
            SolutionPath = "solution.sln",
            CreatedAtUtc = DateTime.UtcNow
        });
        return store;
    }

    private void SaveSnapshotSymbol(string symbolId)
    {
        using var connection = new SqliteConnection($"Data Source={_dbPath}");
        connection.Open();
        using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys = OFF;";
        pragma.ExecuteNonQuery();

        using var command = connection.CreateCommand();
        command.CommandText = @"
            INSERT OR IGNORE INTO snapshot_symbols (snapshot_id, symbol_id, fqn, metadata_json)
            VALUES (@snapshotId, @symbolId, @symbolId, NULL);
        ";
        command.Parameters.AddWithValue("@snapshotId", SnapshotId);
        command.Parameters.AddWithValue("@symbolId", symbolId);
        command.ExecuteNonQuery();
    }

    private static EdgeRecord MakeEdge(string source, string target, string kind,
        string provenance = "compiler_proved", string? typeArgs = null,
        string? receiverConstraints = null,
        int? sourceStartLine = 1, int? sourceEndLine = 2)
    {
        return new EdgeRecord
        {
            SourceSymbolId = source,
            TargetSymbolId = target,
            Kind = kind,
            Provenance = provenance,
            TypeArgumentsJson = typeArgs,
            ReceiverTypeConstraintsJson = receiverConstraints,
            ExtractorVersion = "1.0.0",
            SourceDocumentPath = "src/Test.cs",
            SourceStartLine = sourceStartLine,
            SourceStartColumn = 1,
            SourceEndLine = sourceEndLine,
            SourceEndColumn = 10
        };
    }

    [Fact]
    public void SaveEdges_ReturnsTheNumberOfRelationsAfterTheCollapse()
    {
        using var store = OpenStore();

        // Hand count: (src, tgt, Calls) twice and (src, other, Calls) once are two relations.
        var written = store.SaveEdges(SnapshotId,
        [
            MakeEdge("src", "tgt", "Calls"),
            MakeEdge("src", "tgt", "Calls", "name_candidate"),
            MakeEdge("src", "other", "Calls")
        ]);

        Assert.Equal(2, written);
        Assert.Equal(2, store.GetEdges(SnapshotId).Count);
    }

    [Fact]
    public void SaveEdges_SameTripleDifferentProvenance_KeepsHigherRank()
    {
        using var store = OpenStore();

        store.SaveEdges(SnapshotId, [MakeEdge("src", "tgt", "Calls", "name_candidate", sourceStartLine: 10)]);
        store.SaveEdges(SnapshotId, [MakeEdge("src", "tgt", "Calls", sourceStartLine: 20)]);

        var persisted = store.GetEdges(SnapshotId);
        var edge = Assert.Single(persisted);
        Assert.Equal("compiler_proved", edge.Provenance);
        Assert.Equal(20, edge.SourceStartLine);
    }

    [Fact]
    public void SaveEdges_SameTripleDifferentTypeArguments_MergesVariants()
    {
        using var store = OpenStore();

        store.SaveEdges(SnapshotId, [MakeEdge("src", "tgt", "MayDispatchTo", typeArgs: """[["TA"]]""")]);
        store.SaveEdges(SnapshotId, [MakeEdge("src", "tgt", "MayDispatchTo", typeArgs: """[["TB"]]""")]);

        var persisted = store.GetEdges(SnapshotId);
        var edge = Assert.Single(persisted);
        Assert.NotNull(edge.TypeArgumentsJson);

        var variants = EdgeMerge.DeserializeTypeArguments(edge.TypeArgumentsJson);
        Assert.Equal(2, variants.Count);
    }

    [Fact]
    public void SaveEdges_CalledTwiceAcrossBatches_MergesAgainstPersistedRow()
    {
        using var store = OpenStore();

        store.SaveEdges(SnapshotId, [MakeEdge("src", "tgt", "MayDispatchTo", typeArgs: """[["A","B"]]""")]);
        store.SaveEdges(SnapshotId, [MakeEdge("src", "tgt", "MayDispatchTo", typeArgs: """[["C","D"]]""")]);

        var persisted = store.GetEdges(SnapshotId);
        var edge = Assert.Single(persisted);
        var variants = EdgeMerge.DeserializeTypeArguments(edge.TypeArgumentsJson);
        Assert.Equal(2, variants.Count);
        var allArgs = variants.SelectMany(v => v).OrderBy(s => s).ToList();
        Assert.Equal(["A", "B", "C", "D"], allArgs);
    }

    [Fact]
    public void SaveEdges_UnknownProvenance_NeverBeatsCanonical()
    {
        using var store = OpenStore();

        store.SaveEdges(SnapshotId, [MakeEdge("src", "tgt", "Calls")]);
        store.SaveEdges(SnapshotId, [MakeEdge("src", "tgt", "Calls", "unknown_provenance")]);

        var persisted = store.GetEdges(SnapshotId);
        var edge = Assert.Single(persisted);
        Assert.Equal("compiler_proved", edge.Provenance);
    }

    [Fact]
    public void SaveEdges_FlatTypeArgumentEncoding_NormalizesToNested()
    {
        using var store = OpenStore();

        store.SaveEdges(SnapshotId, [MakeEdge("src", "tgt", "MayDispatchTo", typeArgs: """["A","B"]""")]);

        var persisted = store.GetEdges(SnapshotId);
        var edge = Assert.Single(persisted);
        Assert.NotNull(edge.TypeArgumentsJson);

        var variants = EdgeMerge.DeserializeTypeArguments(edge.TypeArgumentsJson);
        Assert.Single(variants);
        Assert.Equal(["A", "B"], variants[0].OrderBy(s => s));
    }

    [Fact]
    public void SaveEdges_IncomingNullTypeArgs_DoesNotOverwritePersistedTypeArgs()
    {
        using var store = OpenStore();

        store.SaveEdges(SnapshotId, [MakeEdge("src", "tgt", "MayDispatchTo", typeArgs: """[["TA"]]""")]);
        store.SaveEdges(SnapshotId, [MakeEdge("src", "tgt", "MayDispatchTo", typeArgs: null)]);

        var persisted = store.GetEdges(SnapshotId);
        var edge = Assert.Single(persisted);
        Assert.NotNull(edge.TypeArgumentsJson);
        var variants = EdgeMerge.DeserializeTypeArguments(edge.TypeArgumentsJson);
        Assert.Single(variants);
        Assert.Contains("TA", variants[0]);
    }

    [Fact]
    public void SaveEdges_CrossProjectReemit_MergesAgainstCopiedForwardRow()
    {
        using var store = OpenStore();

        store.SaveEdges(SnapshotId, [MakeEdge("src", "tgt", "MayDispatchTo", typeArgs: """[["First"]]""")]);

        // Cross-document re-emit via same API — different project emits edge with
        // additional type-argument variant for the same triple.
        store.SaveEdges(SnapshotId, [MakeEdge("src", "tgt", "MayDispatchTo", typeArgs: """[["Second"]]""")]);

        var persisted = store.GetEdges(SnapshotId);
        var edge = Assert.Single(persisted);

        var variants = EdgeMerge.DeserializeTypeArguments(edge.TypeArgumentsJson);
        Assert.Equal(2, variants.Count);
        var allArgs = variants.SelectMany(v => v).OrderBy(s => s).ToList();
        Assert.Equal(["First", "Second"], allArgs);
    }

    // ARCH-003 regression: receiver_type_constraints_json must union-merge across
    // re-emits (split declaration / incremental pass) exactly like type_arguments_json.
    // Previously it used a rank-gated overwrite, so an equal-or-lower-rank re-emit
    // silently dropped the persisted receiver constraints.
    [Fact]
    public void SaveEdges_SameSplitEdgeDifferentReceiverConstraints_UnionMerges()
    {
        using var store = OpenStore();

        store.SaveEdges(SnapshotId, [
            MakeEdge("src", "tgt", "MayDispatchTo",
                typeArgs: """[["TA"]]""", receiverConstraints: """[["R1"]]""")
        ]);
        store.SaveEdges(SnapshotId, [
            MakeEdge("src", "tgt", "MayDispatchTo",
                typeArgs: """[["TB"]]""", receiverConstraints: """[["R2"]]""")
        ]);

        var persisted = store.GetEdges(SnapshotId);
        var edge = Assert.Single(persisted);

        var variants = EdgeMerge.DeserializeTypeArguments(edge.TypeArgumentsJson);
        Assert.Equal(2, variants.Count);

        var constraints = EdgeMerge.DeserializeTypeArguments(edge.ReceiverTypeConstraintsJson);
        Assert.Equal(2, constraints.Count);
        var allConstraints = constraints.SelectMany(c => c).OrderBy(s => s).ToList();
        Assert.Equal(["R1", "R2"], allConstraints);
    }

    // Equal-rank re-emit must still union-merge receiver constraints (matching the
    // unconditional type-argument merge) rather than dropping the incoming ones.
    [Fact]
    public void SaveEdges_EqualRankReemit_ReceiverConstraintsUnionMergedNotOverwritten()
    {
        using var store = OpenStore();

        store.SaveEdges(SnapshotId, [
            MakeEdge("src", "tgt", "MayDispatchTo",
                "compiler_proved", """[["TA"]]""", """[["R1"]]""")
        ]);
        store.SaveEdges(SnapshotId, [
            MakeEdge("src", "tgt", "MayDispatchTo",
                "compiler_proved", """[["TB"]]""", """[["R2"]]""")
        ]);

        var edge = Assert.Single(store.GetEdges(SnapshotId));

        var constraints = EdgeMerge.DeserializeTypeArguments(edge.ReceiverTypeConstraintsJson);
        Assert.Equal(2, constraints.Count);
        var allConstraints = constraints.SelectMany(c => c).OrderBy(s => s).ToList();
        Assert.Equal(["R1", "R2"], allConstraints);
    }

    // A Calls edge can carry receiver constraints without type arguments.
    // The merge must also preserve the union for this shape (ARCH-003).
    [Fact]
    public void SaveEdges_CallsEdgeNoTypeArgs_ReceiverConstraintsUnionMergeNotOverwritten()
    {
        using var store = OpenStore();

        store.SaveEdges(SnapshotId, [MakeEdge("src", "tgt", "Calls", receiverConstraints: """[["R1"]]""")]);
        store.SaveEdges(SnapshotId, [MakeEdge("src", "tgt", "Calls", receiverConstraints: """[["R2"]]""")]);

        var edge = Assert.Single(store.GetEdges(SnapshotId));
        Assert.Null(edge.TypeArgumentsJson);

        var constraints = EdgeMerge.DeserializeTypeArguments(edge.ReceiverTypeConstraintsJson);
        Assert.Equal(2, constraints.Count);
        var allConstraints = constraints.SelectMany(c => c).OrderBy(s => s).ToList();
        Assert.Equal(["R1", "R2"], allConstraints);
    }

    [Fact]
    public void PruneSnapshotGraphNodes_RemovesUnreferenced_KeepsEdgeEndpoints()
    {
        using var store = OpenStore();

        store.SaveEdges(SnapshotId,
        [
            new EdgeRecord
            {
                SourceSymbolId = "src",
                TargetSymbolId = "tgt",
                Kind = "Calls",
                Provenance = "compiler_proved",
                ExtractorVersion = "1.0.0",
                SourceDocumentPath = "src/Test.cs",
                SourceStartLine = 1,
                SourceStartColumn = 1,
                SourceEndLine = 2,
                SourceEndColumn = 10,
                SourceIsBoundary = true,
                TargetIsBoundary = true
            }
        ]);

        // Inject a stale synthetic node that no longer has any edge or declaration.
        using (var conn = new SqliteConnection($"Data Source={_dbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO snapshot_graph_nodes (snapshot_id, node_id) VALUES (@s, @n);";
            cmd.Parameters.AddWithValue("@s", SnapshotId);
            cmd.Parameters.AddWithValue("@n", "stale::synthetic::route");
            cmd.ExecuteNonQuery();
        }

        store.PruneSnapshotGraphNodes(SnapshotId);

        long staleCount, edgeNodeCount;
        using (var conn = new SqliteConnection($"Data Source={_dbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM snapshot_graph_nodes WHERE snapshot_id = @s AND node_id = @n;";
            cmd.Parameters.AddWithValue("@s", SnapshotId);
            cmd.Parameters.AddWithValue("@n", "stale::synthetic::route");
            staleCount = Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);

            using var cmd2 = conn.CreateCommand();
            cmd2.CommandText =
                "SELECT COUNT(*) FROM snapshot_graph_nodes WHERE snapshot_id = @s AND node_id IN ('src','tgt');";
            cmd2.Parameters.AddWithValue("@s", SnapshotId);
            edgeNodeCount = Convert.ToInt64(cmd2.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        Assert.Equal(0, staleCount);
        Assert.Equal(2, edgeNodeCount);
    }

    [Fact]
    public void EqualRankCollision_TakesTheFieldsOfTheFirstSite()
    {
        using var store = OpenStore();
        store.SaveEdges(SnapshotId, [MakeEdge("src", "tgt", "Calls", sourceStartLine: 10, sourceEndLine: 11)]);

        store.SaveEdges(SnapshotId,
        [
            new EdgeRecord
            {
                SourceSymbolId = "src",
                TargetSymbolId = "tgt",
                Kind = "Calls",
                Provenance = "compiler_proved",
                ExtractorVersion = "1.0.0",
                SourceDocumentPath = "src/Other.cs",
                SourceStartLine = 999,
                SourceStartColumn = 1,
                SourceEndLine = 1000,
                SourceEndColumn = 10,
                IsCrossGenerated = true
            }
        ]);

        var edge = Assert.Single(store.GetEdges(SnapshotId));

        // Ordinal order puts src/Other.cs before src/Test.cs.
        Assert.Equal("src/Other.cs", edge.SourceDocumentPath);
        Assert.Equal(999, edge.SourceStartLine);
        Assert.Equal(1000, edge.SourceEndLine);
        Assert.True(edge.IsCrossGenerated);
        Assert.Equal("1.0.0", edge.ExtractorVersion);
        Assert.Equal("compiler_proved", edge.Provenance);
    }

    [Fact]
    public void LowerRankIncoming_DoesNotOverwrite_HigherRankPersisted()
    {
        using var store = OpenStore();

        store.SaveEdges(SnapshotId, [MakeEdge("src", "tgt", "Calls", sourceStartLine: 10)]);
        store.SaveEdges(SnapshotId, [MakeEdge("src", "tgt", "Calls", "name_candidate", sourceStartLine: 999)]);

        var edge = Assert.Single(store.GetEdges(SnapshotId));
        Assert.Equal("compiler_proved", edge.Provenance);
        Assert.Equal(10, edge.SourceStartLine);
    }

    [Theory]
    [InlineData("T:System.Text.RegularExpressions.Generated.MissingRegex|asm1")]
    [InlineData("T:Microsoft.AspNetCore.OpenApi.Generated.MissingTransformer|asm1")]
    [InlineData("T:System.Runtime.CompilerServices.InterceptsLocationAttribute|asm1")]
    public void A12_OrphanCleanupDoesNotClassifyGeneratorNamesAsCompilerSynthesized(string missing)
    {
        using var store = OpenStore();
        const string declared = "T:Ns.Foo|asm1";
        SaveSnapshotSymbol(declared);
        var edges = new[]
        {
            MakeEdge(declared, missing, "References"),
            MakeEdge(missing, declared, "References")
        };

        var batch = store.FilterIndexEdges(SnapshotId, edges, new HashSet<string>());
        store.SaveFilteredEdges(SnapshotId, batch);

        Assert.Equal(2, batch.Dropped.Total);
        Assert.Equal(0, batch.Dropped.CompilerSynthesized);
        Assert.Equal(2, batch.Dropped.Other);
        Assert.Empty(store.GetEdges(SnapshotId));
    }

    [Fact]
    public void FilterIndexEdges_ExternalAssemblyEndpoint_ClassifiedExternal()
    {
        using var store = OpenStore();
        SaveSnapshotSymbol("T:Ns.Foo|asm1");

        var batch = store.FilterIndexEdges(SnapshotId,
        [
            MakeEdge("T:Ns.Foo|asm1", "T:System.Console|System.Console", "Calls")
        ], new HashSet<string>());
        store.SaveFilteredEdges(SnapshotId, batch);

        Assert.Equal(1, batch.Dropped.Total);
        Assert.Equal(1, batch.Dropped.External);
        Assert.Equal(0, batch.Dropped.CompilerSynthesized);
        Assert.Equal(0, batch.Dropped.Other);
        Assert.Empty(store.GetEdges(SnapshotId));
    }

    [Fact]
    public void FilterIndexEdges_InScopeEndpointMissing_ClassifiedOther()
    {
        using var store = OpenStore();
        SaveSnapshotSymbol("T:Ns.Foo|asm1");

        var batch = store.FilterIndexEdges(SnapshotId,
        [
            MakeEdge("T:Ns.Foo|asm1", "T:Ns.Vanished|asm1", "Calls")
        ], new HashSet<string>());
        store.SaveFilteredEdges(SnapshotId, batch);

        Assert.Equal(1, batch.Dropped.Total);
        Assert.Equal(0, batch.Dropped.External);
        Assert.Equal(0, batch.Dropped.CompilerSynthesized);
        Assert.Equal(1, batch.Dropped.Other);
        Assert.Empty(store.GetEdges(SnapshotId));
    }

    [Fact]
    public void FilterIndexEdges_TotalEqualsSumOfBuckets()
    {
        using var store = OpenStore();
        SaveSnapshotSymbol("T:Ns.Foo|asm1");

        var batch = store.FilterIndexEdges(SnapshotId,
        [
            MakeEdge("T:Ns.Foo|asm1", "T:Ns.<>c__DisplayClass0_0|asm1", "Calls"),
            MakeEdge("T:Ns.Foo|asm1", "T:System.Console|System.Console", "Calls"),
            MakeEdge("T:Ns.Foo|asm1", "T:Ns.ExcludedGen|asm1", "Calls"),
            MakeEdge("T:Ns.Foo|asm1", "T:Ns.Vanished|asm1", "Calls")
        ], new HashSet<string> { "T:Ns.ExcludedGen|asm1" });
        store.SaveFilteredEdges(SnapshotId, batch);

        var summary = batch.Dropped;
        Assert.Equal(4, summary.Total);
        Assert.Equal(1, summary.External);
        Assert.Equal(1, summary.CompilerSynthesized);
        Assert.Equal(1, summary.ExcludedDocument);
        Assert.Equal(1, summary.Other);
        Assert.Equal(summary.Total, summary.External + summary.CompilerSynthesized + summary.ExcludedDocument + summary.Other);
        Assert.Empty(store.GetEdges(SnapshotId));
    }

    private static List<(string Doc, int Sl, int Sc, int El, int Ec)> ReadSites(
        SqliteIndexStore store, string snapshotId, string source, string target, string kind)
    {
        var key = (source, target, kind);
        return store.GetEdgeSites(snapshotId, [key]).TryGetValue(key, out var sites)
            ? sites.Select(site => (site.DocumentPath, site.StartLine, site.StartColumn, site.EndLine, site.EndColumn)).ToList()
            : [];
    }

    private List<(string Provenance, string Path, int Line)> ReadEvidence(string source, string target, string kind)
    {
        using var connection = TestDatabase.OpenReadOnly(_dbPath);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT s.provenance, s.document_path, s.start_line
            FROM edges e JOIN edge_sites s ON e.edge_id = s.edge_id
            WHERE e.snapshot_id = @snapshot AND e.source_symbol_id = @source AND e.target_symbol_id = @target AND e.kind = @kind
            ORDER BY s.provenance, s.document_path, s.start_line;
            """;
        command.Parameters.AddWithValue("@snapshot", SnapshotId);
        command.Parameters.AddWithValue("@source", source);
        command.Parameters.AddWithValue("@target", target);
        command.Parameters.AddWithValue("@kind", kind);
        var evidence = new List<(string, string, int)>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            evidence.Add((reader.GetString(0), reader.GetString(1), reader.GetInt32(2)));
        return evidence;
    }

    private long CountAllEdgeSites()
    {
        using var conn = new SqliteConnection($"Data Source={_dbPath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM edge_sites;";
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static EdgeRecord MakeSiteEdge(string source, string target, string kind, string provenance,
        string? docPath, int? sl, int? sc, int? el, int? ec, string version = "1.0.0", bool crossGenerated = false)
    {
        return new EdgeRecord
        {
            SourceSymbolId = source,
            TargetSymbolId = target,
            Kind = kind,
            Provenance = provenance,
            ExtractorVersion = version,
            IsCrossGenerated = crossGenerated,
            SourceDocumentPath = docPath,
            SourceStartLine = sl,
            SourceStartColumn = sc,
            SourceEndLine = el,
            SourceEndColumn = ec
        };
    }

    private void PrepareDestination(SqliteIndexStore store, string destinationId, IReadOnlyCollection<string> scopePaths,
        string declarationDocumentPath = "src/Test.cs")
    {
        var paths = scopePaths.Concat([declarationDocumentPath]).Distinct(StringComparer.Ordinal).ToList();
        var docs = paths.Select(path => new DocumentVersion(Encoding.UTF8.GetBytes("namespace Test; class C {}\n"))
        {
            DocumentId = path,
            FilePath = path,
            ContentHash = "hash-" + path,
            Encoding = "utf-8",
            LineStarts = "[0]",
            IsGenerated = false,
            Origin = DocumentOrigins.Source
        }).ToList();
        store.SaveSnapshot(new SnapshotRow
        {
            SnapshotId = destinationId,
            WorkspaceId = WorkspaceId,
            GitRoot = "gitroot",
            SolutionPath = "solution.sln",
            CreatedAtUtc = DateTime.UtcNow,
            Documents = docs
        });
        var versionByPath = docs.ToDictionary(d => d.FilePath, d => d.DocumentId + ":" + d.ContentHash, StringComparer.Ordinal);
        var symbols = store.GetEdges(SnapshotId)
            .SelectMany(edge => new[] { edge.SourceSymbolId, edge.TargetSymbolId })
            .Distinct(StringComparer.Ordinal)
            .ToList();
        using var connection = new SqliteConnection($"Data Source={_dbPath}");
        connection.Open();
        foreach (var doc in docs)
        {
            using var docCmd = connection.CreateCommand();
            docCmd.CommandText = "INSERT OR IGNORE INTO snapshot_documents (snapshot_id, document_version_id) VALUES (@snapshotId, @versionId);";
            docCmd.Parameters.AddWithValue("@snapshotId", SnapshotId);
            docCmd.Parameters.AddWithValue("@versionId", versionByPath[doc.FilePath]);
            docCmd.ExecuteNonQuery();
        }

        var declarationVersionId = versionByPath[declarationDocumentPath];
        foreach (var symbol in symbols)
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT OR IGNORE INTO symbols (symbol_id, doc_comment_id, assembly_identity, kind) VALUES (@id, @id, 'Asm', 'Type');
                INSERT OR IGNORE INTO snapshot_symbols (snapshot_id, symbol_id, fqn, bare_fqn, metadata_json) VALUES (@old, @id, @id, @id, NULL);
                INSERT OR IGNORE INTO snapshot_symbols (snapshot_id, symbol_id, fqn, bare_fqn, metadata_json) VALUES (@dest, @id, @id, @id, NULL);
                INSERT OR IGNORE INTO declarations (symbol_id, document_version_id, full_start, full_end, signature_start, signature_end, body_start, body_end, name_start, name_end, is_partial)
                VALUES (@id, @dv, 0, 1, 0, 1, 0, 1, 0, 1, 0);
                INSERT OR IGNORE INTO snapshot_declarations (snapshot_id, declaration_id)
                SELECT @old, declaration_id FROM declarations
                WHERE symbol_id = @id AND document_version_id = @dv AND full_start = 0 AND full_end = 1;
                INSERT OR IGNORE INTO snapshot_declarations (snapshot_id, declaration_id)
                SELECT @dest, declaration_id FROM declarations
                WHERE symbol_id = @id AND document_version_id = @dv AND full_start = 0 AND full_end = 1;
                """;
            command.Parameters.AddWithValue("@id", symbol);
            command.Parameters.AddWithValue("@old", SnapshotId);
            command.Parameters.AddWithValue("@dest", destinationId);
            command.Parameters.AddWithValue("@dv", declarationVersionId);
            command.ExecuteNonQuery();
        }

        store.PrepareIncrementalSnapshot(SnapshotId, destinationId, [], scopePaths, [], [], new HashSet<string>(), false,
            CancellationToken.None);
    }

    [Fact]
    public void SaveEdges_KeepsEverySiteOfARelation_InSourceOrder()
    {
        using var store = OpenStore();

        store.SaveEdges(SnapshotId,
        [
            MakeSiteEdge("src", "tgt", "Calls", Provenance.CompilerProved, "src/A.cs", 9, 4, 9, 12),
            MakeSiteEdge("src", "tgt", "Calls", Provenance.CompilerProved, "src/A.cs", 2, 8, 2, 16),
            MakeSiteEdge("src", "tgt", "Calls", Provenance.CompilerProved, "src/A.cs", 2, 3, 2, 11)
        ]);

        var edge = Assert.Single(store.GetEdges(SnapshotId));
        Assert.Equal("src/A.cs", edge.SourceDocumentPath);
        Assert.Equal((2, 3, 2, 11), (edge.SourceStartLine, edge.SourceStartColumn, edge.SourceEndLine, edge.SourceEndColumn));

        var sites = ReadSites(store, SnapshotId, "src", "tgt", "Calls");
        Assert.Equal(
            [
                ("src/A.cs", 2, 3, 2, 11),
                ("src/A.cs", 2, 8, 2, 16),
                ("src/A.cs", 9, 4, 9, 12)
            ],
            sites);
    }

    [Fact]
    public void SaveEdges_SitesFollowProvenanceRank()
    {
        using var store = OpenStore();

        store.SaveEdges(SnapshotId,
        [
            MakeSiteEdge("src", "tgt", "Calls", Provenance.NameCandidate, "src/A.cs", 1, 0, 1, 5),
            MakeSiteEdge("src", "tgt", "Calls", Provenance.CompilerProved, "src/A.cs", 7, 0, 7, 5),
            MakeSiteEdge("src", "tgt", "Calls", Provenance.CompilerProved, "src/A.cs", 3, 0, 3, 5)
        ]);

        var edge = Assert.Single(store.GetEdges(SnapshotId));
        Assert.Equal(Provenance.CompilerProved, edge.Provenance);
        Assert.Equal((3, 0, 3, 5), (edge.SourceStartLine, edge.SourceStartColumn, edge.SourceEndLine, edge.SourceEndColumn));
        Assert.Equal(
            [
                ("src/A.cs", 3, 0, 3, 5),
                ("src/A.cs", 7, 0, 7, 5)
            ],
            ReadSites(store, SnapshotId, "src", "tgt", "Calls"));

        // A lower rank adds evidence. The shown sites stay the same.
        store.SaveEdges(SnapshotId,
        [
            MakeSiteEdge("src", "tgt", "Calls", Provenance.Possible, "src/A.cs", 0, 0, 0, 5)
        ]);

        Assert.Equal(
            [
                ("src/A.cs", 3, 0, 3, 5),
                ("src/A.cs", 7, 0, 7, 5)
            ],
            ReadSites(store, SnapshotId, "src", "tgt", "Calls"));

        // Equal rank adds one site and refreshes the first-site columns if earlier.
        store.SaveEdges(SnapshotId,
        [
            MakeSiteEdge("src", "tgt", "Calls", Provenance.CompilerProved, "src/A.cs", 5, 0, 5, 5)
        ]);

        Assert.Equal(
            [
                ("src/A.cs", 3, 0, 3, 5),
                ("src/A.cs", 5, 0, 5, 5),
                ("src/A.cs", 7, 0, 7, 5)
            ],
            ReadSites(store, SnapshotId, "src", "tgt", "Calls"));

        // D155.3: the edge columns hold the first site in source order, not the last one written.
        var afterEqualRank = Assert.Single(store.GetEdges(SnapshotId));
        Assert.Equal((3, 0, 3, 5),
            (afterEqualRank.SourceStartLine, afterEqualRank.SourceStartColumn, afterEqualRank.SourceEndLine, afterEqualRank.SourceEndColumn));

        // A higher rank changes the shown sites.
        store.SaveEdges(SnapshotId,
        [
            MakeSiteEdge("src2", "tgt2", "Calls", Provenance.NameCandidate, "src/A.cs", 1, 0, 1, 5)
        ]);
        store.SaveEdges(SnapshotId,
        [
            MakeSiteEdge("src2", "tgt2", "Calls", Provenance.CompilerProved, "src/A.cs", 4, 0, 4, 5)
        ]);
        Assert.Equal(
            [
                ("src/A.cs", 4, 0, 4, 5)
            ],
            ReadSites(store, SnapshotId, "src2", "tgt2", "Calls"));
        Assert.Equal(
            [
                (Provenance.CompilerProved, "src/A.cs", 3),
                (Provenance.CompilerProved, "src/A.cs", 5),
                (Provenance.CompilerProved, "src/A.cs", 7),
                (Provenance.NameCandidate, "src/A.cs", 1),
                (Provenance.Possible, "src/A.cs", 0)
            ],
            ReadEvidence("src", "tgt", "Calls"));
        Assert.Equal(
            [(Provenance.CompilerProved, "src/A.cs", 4), (Provenance.NameCandidate, "src/A.cs", 1)],
            ReadEvidence("src2", "tgt2", "Calls"));
    }

    [Fact]
    public void EdgeSites_FollowTheirEdge()
    {
        using var store = OpenStore();
        store.SaveEdges(SnapshotId,
        [
            MakeSiteEdge("src", "tgt", "Calls", Provenance.CompilerProved, "src/A.cs", 2, 0, 2, 5),
            MakeSiteEdge("src", "tgt", "Calls", Provenance.CompilerProved, "src/A.cs", 8, 0, 8, 5),
            MakeSiteEdge("keep", "tgt", "Calls", Provenance.CompilerProved, "b.cs", 1, 0, 1, 5)
        ]);

        PrepareDestination(store, "s2", ["src/A.cs"]);
        Assert.Equal(2, ReadSites(store, SnapshotId, "src", "tgt", "Calls").Count);
        Assert.Equal([("b.cs", 1, 0, 1, 5)], ReadSites(store, "s2", "keep", "tgt", "Calls"));
        Assert.Empty(ReadSites(store, "s2", "src", "tgt", "Calls"));

        store.DeleteSnapshotData(SnapshotId);
        Assert.Equal(1L, CountAllEdgeSites());
        Assert.Equal([("b.cs", 1, 0, 1, 5)], ReadSites(store, "s2", "keep", "tgt", "Calls"));
    }

    [Fact]
    public void RetireSites_KeepsTheEdgeOfAnUnchangedDocument_AndMovesThePrimary()
    {
        using var store = OpenStore();
        store.SaveEdges(SnapshotId,
        [
            MakeSiteEdge("src", "tgt", "Calls", Provenance.CompilerProved, "a.cs", 1, 0, 1, 5),
            MakeSiteEdge("src", "tgt", "Calls", Provenance.CompilerProved, "b.cs", 2, 3, 4, 6)
        ]);

        PrepareDestination(store, "s2", ["a.cs"]);

        var edge = Assert.Single(store.GetEdges("s2"));
        Assert.Equal("b.cs", edge.SourceDocumentPath);
        Assert.Equal((2, 3, 4, 6), (edge.SourceStartLine, edge.SourceStartColumn, edge.SourceEndLine, edge.SourceEndColumn));
        Assert.Equal([("b.cs", 2, 3, 4, 6)], ReadSites(store, "s2", "src", "tgt", "Calls"));
        Assert.Equal([("a.cs", 1, 0, 1, 5), ("b.cs", 2, 3, 4, 6)], ReadSites(store, SnapshotId, "src", "tgt", "Calls"));
    }

    [Fact]
    public void RetireSites_FallsBackToTheRemainingLowerProvenance()
    {
        using var store = OpenStore();
        EdgeRecord[] records =
        [
            MakeSiteEdge("src", "tgt", "Calls", Provenance.FrameworkDerived, "a.cs", 1, 0, 1, 5, "fw-1"),
            MakeSiteEdge("src", "tgt", "Calls", Provenance.Convention, "b.cs", 2, 0, 2, 5, "cv-1", true)
        ];
        store.SaveEdges(SnapshotId, records);

        AssertWinner(store, SnapshotId, Provenance.FrameworkDerived, "fw-1", false, "a.cs", 1);
        Assert.Equal([("a.cs", 1, 0, 1, 5)], ReadSites(store, SnapshotId, "src", "tgt", "Calls"));

        PrepareDestination(store, "s2", ["a.cs"]);

        AssertWinner(store, "s2", Provenance.Convention, "cv-1", true, "b.cs", 2);
        Assert.Equal([("b.cs", 2, 0, 2, 5)], ReadSites(store, "s2", "src", "tgt", "Calls"));
        AssertWinner(store, SnapshotId, Provenance.FrameworkDerived, "fw-1", false, "a.cs", 1);

        PrepareDestination(store, "s3", ["a.cs", "b.cs"]);

        Assert.Empty(store.GetEdges("s3"));
        Assert.Equal([("a.cs", 1, 0, 1, 5)], ReadSites(store, SnapshotId, "src", "tgt", "Calls"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SaveEdges_TheWinnerDoesNotDependOnTheWriteOrder(bool sameSite)
    {
        using var store = OpenStore();
        var firstPath = sameSite ? "a.cs" : "c.cs";
        var first = MakeSiteEdge("src", "tgt", "Calls", Provenance.CompilerProved, firstPath, 0, 0, 0, 5, "2.0");
        var second = MakeSiteEdge("src", "tgt", "Calls", Provenance.CompilerProved, "a.cs", 0, 0, 0, 5, "1.0", true);

        store.SaveEdges(SnapshotId, [first, second]);
        SaveSnapshot("s2");
        store.SaveEdges("s2", [first]);
        store.SaveEdges("s2", [second]);
        SaveSnapshot("s3");
        store.SaveEdges("s3", [second]);
        store.SaveEdges("s3", [first]);

        (string, int, int, int, int)[] sites = sameSite
            ? [("a.cs", 0, 0, 0, 5)]
            : [("a.cs", 0, 0, 0, 5), ("c.cs", 0, 0, 0, 5)];
        foreach (var id in new[] { SnapshotId, "s2", "s3" })
        {
            AssertWinner(store, id, Provenance.CompilerProved, "1.0", true, "a.cs", 0);
            Assert.Equal(sites, ReadSites(store, id, "src", "tgt", "Calls"));
        }
        return;

        void SaveSnapshot(string id) => store.SaveSnapshot(new SnapshotRow
        {
            SnapshotId = id,
            WorkspaceId = WorkspaceId,
            GitRoot = "gitroot",
            SolutionPath = "solution.sln",
            CreatedAtUtc = DateTime.UtcNow
        });
    }

    [Fact]
    public void NullPathWinner_KeepsItsRow_AndFallsBackToItsEvidence()
    {
        using var store = OpenStore();
        var unlocated = MakeSiteEdge("src", "tgt", "Calls", Provenance.CompilerProved, null, null, null, null, null, "u-1");
        var located = MakeSiteEdge("src", "tgt", "Calls", Provenance.Convention, "b.cs", 2, 0, 2, 5, "cv-1");
        store.SaveEdges(SnapshotId, [unlocated, located]);

        AssertWinner(store, SnapshotId, Provenance.CompilerProved, "u-1", false, null, null);
        Assert.Empty(ReadSites(store, SnapshotId, "src", "tgt", "Calls"));

        PrepareDestination(store, "s2", ["src/Test.cs"], "src/Test.cs");

        AssertWinner(store, "s2", Provenance.Convention, "cv-1", false, "b.cs", 2);
        Assert.Equal([("b.cs", 2, 0, 2, 5)], ReadSites(store, "s2", "src", "tgt", "Calls"));
        AssertWinner(store, SnapshotId, Provenance.CompilerProved, "u-1", false, null, null);

        PrepareDestination(store, "s3", ["b.cs"]);

        AssertWinner(store, "s3", Provenance.CompilerProved, "u-1", false, null, null);
        Assert.Empty(ReadSites(store, "s3", "src", "tgt", "Calls"));
    }

    [Fact]
    public void GetEdgeSites_UsesTheOrdinalSiteOrder()
    {
        using var store = OpenStore();
        const string supplementary = "src/\U0001F600.cs";
        const string privateUse = "src/\uE000.cs";
        store.SaveEdges(SnapshotId,
        [
            MakeSiteEdge("src", "tgt", "Calls", Provenance.CompilerProved, privateUse, 0, 0, 0, 1),
            MakeSiteEdge("src", "tgt", "Calls", Provenance.CompilerProved, supplementary, 0, 0, 0, 1)
        ]);

        // The first UTF-16 code unit D83D sorts before E000.
        Assert.Equal([(supplementary, 0, 0, 0, 1), (privateUse, 0, 0, 0, 1)],
            ReadSites(store, SnapshotId, "src", "tgt", "Calls"));
    }

    private static void AssertWinner(SqliteIndexStore store, string snapshotId, string provenance,
        string version, bool crossGenerated, string? path, int? line)
    {
        var edge = Assert.Single(store.GetEdges(snapshotId));
        Assert.Equal(provenance, edge.Provenance);
        Assert.Equal(version, edge.ExtractorVersion);
        Assert.Equal(crossGenerated, edge.IsCrossGenerated);
        Assert.Equal(path, edge.SourceDocumentPath);
        Assert.Equal(line, edge.SourceStartLine);
    }

    [Fact]
    public void RetireSites_DeletesOnlyEdgesThatLoseTheirLastSite()
    {
        using var store = OpenStore();
        store.SaveEdges(SnapshotId,
        [
            MakeSiteEdge("changed", "tgt", "Calls", Provenance.CompilerProved, "a.cs", 1, 0, 1, 5),
            MakeSiteEdge("unchanged", "tgt", "Calls", Provenance.CompilerProved, "b.cs", 2, 0, 2, 5)
        ]);

        PrepareDestination(store, "s2", ["a.cs"]);

        var edge = Assert.Single(store.GetEdges("s2"));
        Assert.Equal("unchanged", edge.SourceSymbolId);
        Assert.Equal("b.cs", edge.SourceDocumentPath);
        Assert.Equal(2, store.GetEdges(SnapshotId).Count);
    }

    [Fact]
    public void SaveEdges_AndRetireSites_UseOrdinalPathOrder()
    {
        using var store = OpenStore();
        const string supplementary = "\U00010000.cs";
        const string privateUse = "\uE000.cs";

        store.SaveEdges(SnapshotId,
            [MakeSiteEdge("src", "tgt", "Calls", Provenance.CompilerProved, privateUse, 1, 0, 1, 5)]);
        store.SaveEdges(SnapshotId,
            [MakeSiteEdge("src", "tgt", "Calls", Provenance.CompilerProved, supplementary, 1, 0, 1, 5)]);

        Assert.Equal(supplementary, Assert.Single(store.GetEdges(SnapshotId)).SourceDocumentPath);

        store.SaveEdges(SnapshotId,
            [MakeSiteEdge("src", "tgt", "Calls", Provenance.CompilerProved, "a.cs", 1, 0, 1, 5)]);

        PrepareDestination(store, "s2", ["a.cs"]);

        Assert.Equal(supplementary, Assert.Single(store.GetEdges("s2")).SourceDocumentPath);
        Assert.Equal("a.cs", Assert.Single(store.GetEdges(SnapshotId)).SourceDocumentPath);
    }

    [Fact]
    public void SaveEdges_NullLocation_HasNoSite()
    {
        using var store = OpenStore();

        store.SaveEdges(SnapshotId,
        [
            MakeSiteEdge("src", "tgt", "Calls", Provenance.CompilerProved, null, null, null, null, null)
        ]);

        var edge = Assert.Single(store.GetEdges(SnapshotId));
        Assert.Null(edge.SourceDocumentPath);
        Assert.Empty(ReadSites(store, SnapshotId, "src", "tgt", "Calls"));
    }

    [Fact]
    public void SaveEdges_LargeBulkBatchAcrossChunks_PreservesRanksAndSites()
    {
        using var store = OpenStore();
        const int count = 2100;

        var firstBatch = Enumerable.Range(0, count)
            .Select(i => MakeSiteEdge($"src{i}", "tgt", "Calls",
                i % 2 == 0 ? Provenance.NameCandidate : Provenance.CompilerProved,
                "src/A.cs", i, 0, i, 5))
            .ToList();

        Assert.Equal(count, store.SaveEdges(SnapshotId, firstBatch));

        var secondBatch = new List<EdgeRecord>
        {
            // A higher rank changes the shown sites of src0.
            MakeSiteEdge("src0", "tgt", "Calls", Provenance.CompilerProved, "src/B.cs", 99, 0, 99, 5),
            // An equal rank adds a shown site for src1.
            MakeSiteEdge("src1", "tgt", "Calls", Provenance.CompilerProved, "src/A.cs", 0, 0, 0, 5),
            // A lower rank adds evidence for src3.
            MakeSiteEdge("src3", "tgt", "Calls", Provenance.NameCandidate, "src/Z.cs", 1, 0, 1, 5),
            // Brand new edge
            MakeSiteEdge("srcNew", "tgt", "Calls", Provenance.CompilerProved, "src/C.cs", 4, 0, 4, 5)
        };

        store.SaveEdges(SnapshotId, secondBatch);

        var edgesBySource = store.GetEdges(SnapshotId).ToDictionary(e => e.SourceSymbolId);
        Assert.Equal(count + 1, edgesBySource.Count);

        Assert.Equal(Provenance.CompilerProved, edgesBySource["src0"].Provenance);
        Assert.Equal([("src/B.cs", 99, 0, 99, 5)], ReadSites(store, SnapshotId, "src0", "tgt", "Calls"));

        Assert.Equal(
            [("src/A.cs", 0, 0, 0, 5), ("src/A.cs", 1, 0, 1, 5)],
            ReadSites(store, SnapshotId, "src1", "tgt", "Calls"));
        Assert.Equal(0, edgesBySource["src1"].SourceStartLine);

        Assert.Equal(Provenance.CompilerProved, edgesBySource["src3"].Provenance);
        Assert.Equal([("src/A.cs", 3, 0, 3, 5)], ReadSites(store, SnapshotId, "src3", "tgt", "Calls"));
        Assert.Equal(
            [(Provenance.CompilerProved, "src/A.cs", 3), (Provenance.NameCandidate, "src/Z.cs", 1)],
            ReadEvidence("src3", "tgt", "Calls"));
        Assert.Equal(
            [(Provenance.CompilerProved, "src/B.cs", 99), (Provenance.NameCandidate, "src/A.cs", 0)],
            ReadEvidence("src0", "tgt", "Calls"));

        Assert.Equal([("src/C.cs", 4, 0, 4, 5)], ReadSites(store, SnapshotId, "srcNew", "tgt", "Calls"));
    }

    [Fact]
    public void SaveEdges_SplitEdgeLowerRank_UnionsPayloadsWithoutOverwritingProvenanceOrSites()
    {
        using var store = OpenStore();

        store.SaveEdges(SnapshotId, [
            MakeEdge("src", "tgt", "MayDispatchTo", Provenance.CompilerProved,
                typeArgs: """[["TA"]]""", receiverConstraints: """[["R1"]]""",
                sourceStartLine: 10, sourceEndLine: 10)
        ]);
        store.SaveEdges(SnapshotId, [
            MakeEdge("src", "tgt", "MayDispatchTo", Provenance.Possible,
                typeArgs: """[["TB"]]""", receiverConstraints: """[["R2"]]""",
                sourceStartLine: 1, sourceEndLine: 1)
        ]);

        var edge = Assert.Single(store.GetEdges(SnapshotId));
        Assert.Equal(Provenance.CompilerProved, edge.Provenance);
        Assert.Equal(10, edge.SourceStartLine);
        Assert.Equal([("src/Test.cs", 10, 1, 10, 10)], ReadSites(store, SnapshotId, "src", "tgt", "MayDispatchTo"));
        Assert.Equal(
            [(Provenance.CompilerProved, "src/Test.cs", 10), (Provenance.Possible, "src/Test.cs", 1)],
            ReadEvidence("src", "tgt", "MayDispatchTo"));
        Assert.Equal([["TA"], ["TB"]], EdgeMerge.DeserializeTypeArguments(edge.TypeArgumentsJson));
        Assert.Equal([["R1"], ["R2"]], EdgeMerge.DeserializeTypeArguments(edge.ReceiverTypeConstraintsJson));
    }

    [Fact]
    public void ProvenanceAll_IsTheSixEdgeLevels_InStrictlyDescendingRank()
    {
        string[] expected =
        [
            "compiler_proved",
            "framework_derived",
            "possible",
            "convention",
            "name_candidate",
            "runtime_unknown"
        ];

        Assert.Equal(expected, Provenance.All);

        for (var i = 1; i < Provenance.All.Count; i++)
        {
            var higher = EdgeMerge.ProvenanceRank(Provenance.All[i - 1]);
            var lower = EdgeMerge.ProvenanceRank(Provenance.All[i]);
            Assert.True(higher > lower, $"Expected rank({Provenance.All[i - 1]})={higher} > rank({Provenance.All[i]})={lower}");
        }

        Assert.True(
            EdgeMerge.ProvenanceRank("global_implementation_relation") < EdgeMerge.ProvenanceRank(Provenance.RuntimeUnknown),
            "Capsule grade global_implementation_relation must rank below runtime_unknown.");
    }

    [Fact]
    public void SaveEdges_ExistingKeys_MixedPayloadsAndUnlocatedEvidence_MergeAsHandListed()
    {
        using var store = OpenStore();

        store.SaveEdges(SnapshotId,
        [
            MakeEdge("s-ident", "tgt", "MayDispatchTo", Provenance.CompilerProved, """[["TA"]]""", """[["R1"]]""", 10, 10),
            MakeEdge("s-union", "tgt", "MayDispatchTo", Provenance.CompilerProved, """[["TA"]]""", """[["R1"]]""", 10, 10),
            MakeEdge("s-nulls", "tgt", "MayDispatchTo", Provenance.CompilerProved, """[["TA"]]""", """[["R1"]]""", 10, 10),
            MakeEdge("s-strong", "tgt", "Calls", Provenance.NameCandidate, sourceStartLine: 10, sourceEndLine: 10),
            MakeEdge("s-weak", "tgt", "Calls", Provenance.CompilerProved, sourceStartLine: 10, sourceEndLine: 10),
            MakeEdge("s-equal", "tgt", "Calls", Provenance.CompilerProved, sourceStartLine: 10, sourceEndLine: 10),
            MakeEdge("s-strong-ev", "tgt", "Calls", Provenance.NameCandidate, sourceStartLine: 10, sourceEndLine: 10)
        ]);

        using (var conn = new SqliteConnection($"Data Source={_dbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE payload_update_log (source_symbol_id TEXT NOT NULL);
                CREATE TRIGGER payload_update_counter
                AFTER UPDATE OF type_arguments_json, receiver_type_constraints_json ON edges
                BEGIN
                  INSERT INTO payload_update_log (source_symbol_id)
                  SELECT source_symbol_id FROM edges WHERE edge_id = NEW.edge_id;
                END;
                """;
            cmd.ExecuteNonQuery();
        }

        store.SaveEdges(SnapshotId,
        [
            MakeEdge("s-ident", "tgt", "MayDispatchTo", Provenance.CompilerProved, """[["TA"]]""", """[["R1"]]""", 20, 20),
            MakeEdge("s-union", "tgt", "MayDispatchTo", Provenance.Possible, """[["TB"]]""", """[["R2"]]""", 1, 1),
            MakeEdge("s-nulls", "tgt", "MayDispatchTo", Provenance.NameCandidate, null, null, 99, 99),
            MakeSiteEdge("s-strong", "tgt", "Calls", Provenance.CompilerProved, null, null, null, null, null, "2.0.0", true),
            MakeSiteEdge("s-weak", "tgt", "Calls", Provenance.NameCandidate, null, null, null, null, null, "2.0.0", true),
            MakeSiteEdge("s-equal", "tgt", "Calls", Provenance.CompilerProved, null, null, null, null, null, "2.0.0", true),
            MakeSiteEdge("s-strong-ev", "tgt", "Calls", Provenance.CompilerProved, null, null, null, null, null, "2.0.0", true),
            MakeSiteEdge("s-strong-ev", "tgt", "Calls", Provenance.Possible, "src/Test.cs", 5, 0, 5, 5, "1.5.0")
        ]);

        var bySource = store.GetEdges(SnapshotId).ToDictionary(edge => edge.SourceSymbolId);

        var ident = bySource["s-ident"];
        Assert.Equal("""[["TA"]]""", ident.TypeArgumentsJson);
        Assert.Equal("""[["R1"]]""", ident.ReceiverTypeConstraintsJson);
        Assert.Equal(Provenance.CompilerProved, ident.Provenance);
        Assert.Equal("src/Test.cs", ident.SourceDocumentPath);
        Assert.Equal(10, ident.SourceStartLine);
        Assert.Equal(
            [("src/Test.cs", 10, 1, 10, 10), ("src/Test.cs", 20, 1, 20, 10)],
            ReadSites(store, SnapshotId, "s-ident", "tgt", "MayDispatchTo"));

        var union = bySource["s-union"];
        Assert.Equal("""[["TA"],["TB"]]""", union.TypeArgumentsJson);
        Assert.Equal("""[["R1"],["R2"]]""", union.ReceiverTypeConstraintsJson);
        Assert.Equal(Provenance.CompilerProved, union.Provenance);
        Assert.Equal(10, union.SourceStartLine);
        Assert.Equal(
            [("src/Test.cs", 10, 1, 10, 10)],
            ReadSites(store, SnapshotId, "s-union", "tgt", "MayDispatchTo"));
        Assert.Equal(
            [(Provenance.CompilerProved, "src/Test.cs", 10), (Provenance.Possible, "src/Test.cs", 1)],
            ReadEvidence("s-union", "tgt", "MayDispatchTo"));

        var nulls = bySource["s-nulls"];
        Assert.Equal("""[["TA"]]""", nulls.TypeArgumentsJson);
        Assert.Equal("""[["R1"]]""", nulls.ReceiverTypeConstraintsJson);
        Assert.Equal(Provenance.CompilerProved, nulls.Provenance);
        Assert.Equal(10, nulls.SourceStartLine);
        Assert.Equal(
            [(Provenance.CompilerProved, "src/Test.cs", 10), (Provenance.NameCandidate, "src/Test.cs", 99)],
            ReadEvidence("s-nulls", "tgt", "MayDispatchTo"));

        var strong = bySource["s-strong"];
        Assert.Equal(Provenance.CompilerProved, strong.Provenance);
        Assert.Equal("2.0.0", strong.ExtractorVersion);
        Assert.True(strong.IsCrossGenerated);
        Assert.Null(strong.SourceDocumentPath);
        Assert.Null(strong.SourceStartLine);
        Assert.Empty(ReadSites(store, SnapshotId, "s-strong", "tgt", "Calls"));
        Assert.Equal(
            [(Provenance.NameCandidate, "src/Test.cs", 10)],
            ReadEvidence("s-strong", "tgt", "Calls"));

        var weak = bySource["s-weak"];
        Assert.Equal(Provenance.CompilerProved, weak.Provenance);
        Assert.Equal("1.0.0", weak.ExtractorVersion);
        Assert.False(weak.IsCrossGenerated);
        Assert.Equal("src/Test.cs", weak.SourceDocumentPath);
        Assert.Equal(10, weak.SourceStartLine);
        Assert.Equal(
            [("src/Test.cs", 10, 1, 10, 10)],
            ReadSites(store, SnapshotId, "s-weak", "tgt", "Calls"));

        var equal = bySource["s-equal"];
        Assert.Equal(Provenance.CompilerProved, equal.Provenance);
        Assert.Equal("1.0.0", equal.ExtractorVersion);
        Assert.False(equal.IsCrossGenerated);
        Assert.Equal(10, equal.SourceStartLine);

        var strongEv = bySource["s-strong-ev"];
        Assert.Equal(Provenance.CompilerProved, strongEv.Provenance);
        Assert.Equal("2.0.0", strongEv.ExtractorVersion);
        Assert.True(strongEv.IsCrossGenerated);
        Assert.Null(strongEv.SourceDocumentPath);
        Assert.Empty(ReadSites(store, SnapshotId, "s-strong-ev", "tgt", "Calls"));
        Assert.Equal(
            [(Provenance.NameCandidate, "src/Test.cs", 10), (Provenance.Possible, "src/Test.cs", 5)],
            ReadEvidence("s-strong-ev", "tgt", "Calls"));

        var updateCounts = new Dictionary<string, int>();
        using (var conn = new SqliteConnection($"Data Source={_dbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT source_symbol_id, COUNT(*) FROM payload_update_log GROUP BY source_symbol_id;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                updateCounts[reader.GetString(0)] = reader.GetInt32(1);
        }

        Assert.Equal(1, updateCounts.GetValueOrDefault("s-union"));
        Assert.Equal(0, updateCounts.GetValueOrDefault("s-ident"));
        Assert.Equal(0, updateCounts.GetValueOrDefault("s-nulls"));
        Assert.Equal(0, updateCounts.GetValueOrDefault("s-strong"));
        Assert.Equal(0, updateCounts.GetValueOrDefault("s-weak"));
        Assert.Equal(0, updateCounts.GetValueOrDefault("s-equal"));
        Assert.Equal(0, updateCounts.GetValueOrDefault("s-strong-ev"));
    }

    [Fact]
    public void SaveEdges_FailingPayloadUpdate_RollsBackEarlierMerges()
    {
        using var store = OpenStore();

        store.SaveEdges(SnapshotId,
        [
            MakeEdge("r1", "tgt", "MayDispatchTo", Provenance.CompilerProved, """[["TA"]]""", """[["R1"]]""", 10, 10),
            MakeEdge("r2", "tgt", "MayDispatchTo", Provenance.CompilerProved, """[["TA"]]""", """[["R1"]]""", 10, 10)
        ]);

        using (var conn = new SqliteConnection($"Data Source={_dbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TRIGGER fail_boom_payload_update
                BEFORE UPDATE OF type_arguments_json ON edges
                WHEN NEW.type_arguments_json LIKE '%BOOM%'
                BEGIN
                  SELECT RAISE(ABORT, 'boom-payload');
                END;
                """;
            cmd.ExecuteNonQuery();
        }

        Assert.Throws<SqliteException>(() => store.SaveEdges(SnapshotId,
        [
            MakeEdge("r1", "tgt", "MayDispatchTo", Provenance.Possible, """[["TB"]]""", """[["R2"]]""", 1, 1),
            MakeEdge("r2", "tgt", "MayDispatchTo", Provenance.Possible, """[["BOOM"]]""", """[["R9"]]""", 1, 1)
        ]));

        var bySource = store.GetEdges(SnapshotId).ToDictionary(edge => edge.SourceSymbolId);
        Assert.Equal(2, bySource.Count);
        foreach (var source in new[] { "r1", "r2" })
        {
            Assert.Equal("""[["TA"]]""", bySource[source].TypeArgumentsJson);
            Assert.Equal("""[["R1"]]""", bySource[source].ReceiverTypeConstraintsJson);
            Assert.Equal(Provenance.CompilerProved, bySource[source].Provenance);
            Assert.Equal(10, bySource[source].SourceStartLine);
            Assert.Equal(
                [("src/Test.cs", 10, 1, 10, 10)],
                ReadSites(store, SnapshotId, source, "tgt", "MayDispatchTo"));
        }
    }

    [Fact]
    public void SaveEdges_ManyExistingDuplicates_ReusesMergeCommands()
    {
        using var store = OpenStore();
        const int count = 1000;

        static List<EdgeRecord> Seeds(string prefix, int n) => Enumerable.Range(0, n)
            .Select(i => MakeEdge($"{prefix}{i}", "tgt", "Calls", Provenance.NameCandidate,
                typeArgs: """[["TA"]]""", sourceStartLine: 10, sourceEndLine: 10))
            .ToList();

        static List<EdgeRecord> Merges(string prefix, int n) => Enumerable.Range(0, n)
            .Select(i => new EdgeRecord
            {
                SourceSymbolId = $"{prefix}{i}",
                TargetSymbolId = "tgt",
                Kind = "Calls",
                Provenance = Provenance.CompilerProved,
                TypeArgumentsJson = """[["TB"]]""",
                ExtractorVersion = "2.0.0",
                IsCrossGenerated = true
            })
            .ToList();

        store.SaveEdges(SnapshotId, Seeds("warm-", 50));
        store.SaveEdges(SnapshotId, Merges("warm-", 50));
        store.SaveEdges(SnapshotId, Seeds("warm2-", 50));
        store.SaveEdges(SnapshotId, Merges("warm2-", 50));

        store.SaveEdges(SnapshotId, Seeds("alloc-", count));
        var merges = Merges("alloc-", count);
        var allocated = AllocationProbe.Measure(() => store.SaveEdges(SnapshotId, merges));

        Assert.True(allocated < 8_700_000, $"allocated bytes for 1000 existing merges: {allocated}");
        Assert.Equal(count, store.GetEdges(SnapshotId).Count(edge =>
            edge.SourceSymbolId.StartsWith("alloc-", StringComparison.Ordinal)
            && edge.TypeArgumentsJson == """[["TA"],["TB"]]"""
            && edge.Provenance == Provenance.CompilerProved
            && edge.SourceDocumentPath == null));
    }

    private sealed class StatementTrace : IDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly List<string> _statements = [];
        private readonly strdelegate_trace _callback;

        public StatementTrace(SqliteConnection connection)
        {
            _connection = connection;
            _callback = (_, statement) => _statements.Add(statement);
        }

        public List<string> Statements => _statements;

        public void Start() => raw.sqlite3_trace(_connection.Handle, _callback, new object());

        public void Dispose() => raw.sqlite3_trace(_connection.Handle, (strdelegate_trace)null!, new object());
    }

    private static int JsonPayloadCount(string statement)
    {
        const string marker = "json_each('";
        var start = statement.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
        var payload = new StringBuilder();
        for (var i = start; i < statement.Length; i++)
        {
            if (statement[i] != '\'')
            {
                payload.Append(statement[i]);
                continue;
            }

            if (i + 1 < statement.Length && statement[i + 1] == '\'')
            {
                payload.Append('\'');
                i++;
                continue;
            }

            break;
        }

        using var document = JsonDocument.Parse(payload.ToString());
        return document.RootElement.GetArrayLength();
    }

    private static EdgeOperationsStore OpenEdgeOps(string dbPath, out SqliteConnection connection)
    {
        connection = new SqliteConnection($"Data Source={dbPath}");
        connection.Open();
        return new EdgeOperationsStore(connection);
    }

    private static int CompareSqliteBinary(string left, string right) =>
        Encoding.UTF8.GetBytes(left).AsSpan().SequenceCompareTo(Encoding.UTF8.GetBytes(right));

    private static void SeedWinnerAndLoserEdges(SqliteIndexStore store, List<string> sources,
        string winnerProvenance, string loserProvenance)
    {
        var records = new List<EdgeRecord>();
        for (var i = 0; i < sources.Count; i++)
        {
            records.Add(MakeSiteEdge(sources[i], "tgt", "Calls", winnerProvenance, "src/A.cs", i, 0, i, 5));
            records.Add(MakeSiteEdge(sources[i], "tgt", "Calls", loserProvenance, "src/Z.cs", i, 0, i, 5));
        }

        store.SaveEdges(SnapshotId, records);
    }

    [Fact]
    public void GetEdgeSites_LargeReversedDuplicatedInput_ExecutesBoundedChunksOncePerDistinctTriple()
    {
        using var store = OpenStore();
        const int count = 4001;
        var sources = Enumerable.Range(0, count).Select(i => $"src{i:D4}").ToList();
        SeedWinnerAndLoserEdges(store, sources, Provenance.CompilerProved, Provenance.NameCandidate);

        var distinctTriples = sources.Select(source => (source, "tgt", "Calls")).ToList();
        var input = distinctTriples.AsEnumerable().Reverse().ToList();
        input.Add(distinctTriples[0]);
        input.Add(distinctTriples[1999]);
        input.Add(distinctTriples[2000]);

        var edgeOps = OpenEdgeOps(_dbPath, out var connection);
        using (connection)
        {
            using var trace = new StatementTrace(connection);
            trace.Start();
            var result = edgeOps.GetEdgeSites(SnapshotId, input);
            trace.Dispose();

            var executions = trace.Statements
                .Where(statement => statement.Contains("JOIN edge_sites es", StringComparison.Ordinal))
                .ToList();
            Assert.Equal(3, executions.Count);
            Assert.Equal([2000, 2000, 1], executions.Select(JsonPayloadCount).ToList());

            Assert.Equal(count, result.Count);
            for (var i = 0; i < count; i++)
            {
                var sites = result[(sources[i], "tgt", "Calls")]
                    .Select(site => (site.DocumentPath, site.StartLine, site.StartColumn, site.EndLine, site.EndColumn))
                    .ToList();
                Assert.Equal([("src/A.cs", i, 0, i, 5)], sites);
            }
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(1999)]
    [InlineData(2000)]
    [InlineData(2001)]
    [InlineData(4001)]
    public void GetEdgeSites_BoundaryCounts_ReturnsEveryWinningSiteInSqliteBinaryKeyOrder(int count)
    {
        using var store = OpenStore();
        var sources = Enumerable.Range(0, count).Select(i => $"src{i:D4}").ToList();
        if (count > 0)
        {
            var records = new List<EdgeRecord>();
            foreach (var source in sources)
            {
                records.Add(MakeSiteEdge(source, "tgt", "Calls", Provenance.CompilerProved, "src/B.cs", 20, 0, 20, 5));
                records.Add(MakeSiteEdge(source, "tgt", "Calls", Provenance.CompilerProved, "src/A.cs", 10, 0, 10, 5));
            }

            store.SaveEdges(SnapshotId, records);
        }

        var triples = sources.Select(source => (source, "tgt", "Calls")).ToList();
        var input = triples.AsEnumerable().Reverse().ToList();
        if (count > 0)
            input.Add(triples[0]);

        var result = store.GetEdgeSites(SnapshotId, input);

        var expectedKeys = triples
            .OrderBy(triple => triple.Item1, Comparer<string>.Create(CompareSqliteBinary))
            .ToList();
        Assert.Equal(expectedKeys, result.Keys.ToList());
        foreach (var key in expectedKeys)
        {
            var sites = result[key]
                .Select(site => (site.DocumentPath, site.StartLine, site.StartColumn, site.EndLine, site.EndColumn))
                .ToList();
            Assert.Equal([("src/A.cs", 10, 0, 10, 5), ("src/B.cs", 20, 0, 20, 5)], sites);
        }
    }

    [Fact]
    public void GetEdgeSites_UnicodeKeysAcrossChunks_KeepSqliteBinaryOrder()
    {
        using var store = OpenStore();
        var sources = new List<string>();
        sources.AddRange(Enumerable.Range(0, 1500).Select(i => $"a{i:D4}"));
        sources.AddRange(Enumerable.Range(0, 1000).Select(i => $"z{i:D4}"));
        sources.AddRange(Enumerable.Range(0, 1000).Select(i => $"\uE000p{i:D4}"));
        sources.AddRange(Enumerable.Range(0, 501).Select(i => $"\U00010000s{i:D4}"));
        Assert.Equal(4001, sources.Count);

        var records = sources
            .Select(source => MakeSiteEdge(source, "tgt", "Calls", Provenance.CompilerProved, "src/A.cs", 1, 0, 1, 5))
            .ToList();
        store.SaveEdges(SnapshotId, records);

        var triples = sources.Select(source => (source, "tgt", "Calls")).ToList();
        var result = store.GetEdgeSites(SnapshotId, triples.AsEnumerable().Reverse());

        var expectedKeys = triples
            .OrderBy(triple => triple.Item1, Comparer<string>.Create(CompareSqliteBinary))
            .ToList();
        Assert.Equal(expectedKeys, result.Keys.ToList());
        Assert.All(result.Values, sites => Assert.Single(sites));
    }

    [Fact]
    public void SaveEdges_ManyExistingEdges_ProjectsWinnersInBoundedChunks()
    {
        using var store = OpenStore();
        const int count = 4001;
        var sources = Enumerable.Range(0, count).Select(i => $"src{i:D4}").ToList();
        SeedWinnerAndLoserEdges(store, sources, Provenance.Possible, Provenance.NameCandidate);

        var merges = sources
            .Select((source, i) => MakeSiteEdge(source, "tgt", "Calls", Provenance.CompilerProved, "src/B.cs", 9000 + i, 0, 9000 + i, 5))
            .ToList();

        var edgeOps = OpenEdgeOps(_dbPath, out var connection);
        using (connection)
        {
            using var trace = new StatementTrace(connection);
            trace.Start();
            edgeOps.SaveEdges(SnapshotId, merges);
            trace.Dispose();

            var executions = trace.Statements
                .Where(statement => statement.Contains("FROM edge_sites AS winner", StringComparison.Ordinal))
                .ToList();
            Assert.Equal(3, executions.Count);
            Assert.Equal([2000, 2000, 1], executions.Select(JsonPayloadCount).ToList());
        }

        var edgesBySource = store.GetEdges(SnapshotId).ToDictionary(edge => edge.SourceSymbolId);
        Assert.Equal(count, edgesBySource.Count);
        for (var i = 0; i < count; i++)
        {
            var edge = edgesBySource[sources[i]];
            Assert.Equal(Provenance.CompilerProved, edge.Provenance);
            Assert.Equal("src/B.cs", edge.SourceDocumentPath);
            Assert.Equal(9000 + i, edge.SourceStartLine);
        }

        Assert.Equal(
            [
                (Provenance.CompilerProved, "src/B.cs", 9000),
                (Provenance.NameCandidate, "src/Z.cs", 0),
                (Provenance.Possible, "src/A.cs", 0)
            ],
            ReadEvidence(sources[0], "tgt", "Calls"));
    }

    [Fact]
    public void SaveEdges_ProjectionFailureInSecondChunk_RollsBackFirstChunk()
    {
        using var store = OpenStore();
        const int count = 2500;
        var sources = Enumerable.Range(0, count).Select(i => $"src{i:D4}").ToList();
        SeedWinnerAndLoserEdges(store, sources, Provenance.Possible, Provenance.NameCandidate);

        using (var conn = new SqliteConnection($"Data Source={_dbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TRIGGER fail_second_chunk_projection
                BEFORE UPDATE ON edges
                WHEN NEW.source_symbol_id = 'src2000'
                BEGIN
                  SELECT RAISE(ABORT, 'boom-second-chunk');
                END;
                """;
            cmd.ExecuteNonQuery();
        }

        var merges = sources
            .Select((source, i) => MakeSiteEdge(source, "tgt", "Calls", Provenance.FrameworkDerived, "src/B.cs", 9000 + i, 0, 9000 + i, 5))
            .ToList();

        Assert.Throws<SqliteException>(() => store.SaveEdges(SnapshotId, merges));

        var edgesBySource = store.GetEdges(SnapshotId).ToDictionary(edge => edge.SourceSymbolId);
        Assert.Equal(count, edgesBySource.Count);
        for (var i = 0; i < count; i++)
        {
            var edge = edgesBySource[sources[i]];
            Assert.Equal(Provenance.Possible, edge.Provenance);
            Assert.Equal("src/A.cs", edge.SourceDocumentPath);
            Assert.Equal(i, edge.SourceStartLine);
        }

        Assert.Equal([("src/A.cs", 0, 0, 0, 5)], ReadSites(store, SnapshotId, sources[0], "tgt", "Calls"));
    }
}
