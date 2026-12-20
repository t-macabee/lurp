using Lurp.Storage;
using Lurp.Workspace;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Lurp.Tests;

/// <summary>
///     Direct SemanticDiffer tests: ComputeDiff change-kind emission, ComputeSymbolDiff
///     signature round-trips, MatchTransitions rename pairing, and DiffEdges payload
///     classification. All pure store + declaration construction — no MSBuild, no Roslyn.
///     Restores live coverage deleted in f1254fc (tests/MigrationRunnerTests.B3SemanticChanges.cs).
/// </summary>
public sealed class SemanticDifferTests : IDisposable
{
    [Theory]
    [InlineData("C() : base(1) {}", "C() : base(2) {}", ChangeType.BodyOnlyChanged)]
    [InlineData("C() {}", "C( ) {}", null)]
    [InlineData("get => 1;", "get => 2;", ChangeType.BodyOnlyChanged)]
    [InlineData("=> 1", "=> 2", ChangeType.BodyOnlyChanged)]
    [InlineData("add { A(); }", "add { B(); }", ChangeType.BodyOnlyChanged)]
    [InlineData("C() {", "C() {}", ChangeType.ComparisonUnavailable)]
    public void MemberSpanTests_LegacyMethods(string before, string after, string? expected)
    {
        using var store = OpenStore();
        foreach (var (id, text) in new[] { ("old", before), ("new", after) })
        {
            CreateSnapshotWithDocument(store, id, text);
            store.SaveDeclarations(id, [MakeDecl("M:C.M", "asm", IndexedSymbolKind.Method, "doc-" + id + ":hash1",
                0, text.Length, 0, text.Length, null, null, 0, 1)]);
            Assert.Null(store.GetSymbolSource("M:C.M|asm", id, ViewKind.Body));
        }

        var (changes, skipped) = MakeDiffer(store).ComputeDiff("old", "new");
        Assert.Equal(expected == ChangeType.ComparisonUnavailable ? 1 : 0, skipped);
        Assert.Equal(expected == null ? [] : new[] { expected }, changes.Select(change => change.ChangeType));
    }

    [Fact]
    public void TupleReturningBodylessMethodCompares()
    {
        using var store = OpenStore();
        foreach (var (id, text) in new[] { ("old", "(int a, int b) GetPair();"), ("new", "(int a, int b)  GetPair();") })
        {
            CreateSnapshotWithDocument(store, id, text);
            store.SaveDeclarations(id, [MakeDecl("M:C.GetPair", "asm", IndexedSymbolKind.Method, "doc-" + id + ":hash1",
                0, text.Length, 0, text.Length, null, null, 0, 1)]);
            Assert.Null(store.GetSymbolSource("M:C.GetPair|asm", id, ViewKind.Body));
        }

        var (changes, skipped) = MakeDiffer(store).ComputeDiff("old", "new");
        Assert.Equal(0, skipped);
        Assert.DoesNotContain(changes, change => change.ChangeType == ChangeType.ComparisonUnavailable);
    }

    [Fact]
    public void PrimaryConstructorParametersStillCompare()
    {
        using var store = OpenStore();
        foreach (var (id, text) in new[] { ("old", "(int a)"), ("new", "(int  a)") })
        {
            CreateSnapshotWithDocument(store, id, text);
            store.SaveDeclarations(id, [MakeDecl("M:C.#ctor(System.Int32)", "asm", IndexedSymbolKind.Method, "doc-" + id + ":hash1",
                0, text.Length, 0, text.Length, null, null, 0, 1)]);
            Assert.Null(store.GetSymbolSource("M:C.#ctor(System.Int32)|asm", id, ViewKind.Body));
        }

        var (changes, skipped) = MakeDiffer(store).ComputeDiff("old", "new");
        Assert.Equal(0, skipped);
        Assert.Empty(changes);
    }

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"lurp-semantic-differ-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        TestDatabase.Delete(_dbPath);
    }

    private SqliteIndexStore OpenStore()
    {
        var store = new SqliteIndexStore(_dbPath);
        store.Open();
        store.RunMigrations();
        return store;
    }

    private static byte[] StringToBytes(string text)
    {
        return Encoding.UTF8.GetBytes(text);
    }

    private static SemanticDiffer MakeDiffer(SqliteIndexStore store, IDeclarationStore? declarations = null)
    {
        return new SemanticDiffer(store, declarations ?? store, store);
    }

    private static void CreateSnapshotWithDocument(SqliteIndexStore store, string snapshotId,
        string? customSource = null, string filePath = "src/Foo.cs")
    {
        var sourceBytes = customSource != null
            ? StringToBytes(customSource)
            : StringToBytes(
                "using System;\n" +
                "namespace TestNs {\n" +
                "    public class Foo {\n" +
                "        public void Bar() { Console.WriteLine(); }\n" +
                "    }\n" +
                "}\n");

        var lineStarts = customSource != null ? "[0]" : "[0,14,33,56,107,113]";

        var manifest = new SnapshotRow
        {
            SnapshotId = snapshotId,
            WorkspaceId = "workspace:///root/proj",
            GitRoot = "/root",
            SolutionPath = "/root/proj",
            SdkVersion = "10.0.301",
            CompilerVersion = "4.12.0.0",
            CreatedAtUtc = DateTime.UtcNow,
            Documents =
            [
                new(sourceBytes)
                {
                    DocumentId = "doc-" + snapshotId, FilePath = filePath, ContentHash = "hash1", Encoding = "utf-8",
                    LineStarts = lineStarts
                }
            ]
        };
        store.SaveSnapshot(manifest);
    }

    private static SymbolDeclaration MakeDecl(
        string docCommentId,
        string assembly,
        IndexedSymbolKind kind,
        string docVersionId,
        int? fullS, int? fullE,
        int? sigS, int? sigE,
        int? bodyS, int? bodyE,
        int? nameS, int? nameE,
        bool isPartial = false,
        string? fqn = null,
        string? metadataJson = null,
        string? symbolId = null)
    {
        return new SymbolDeclaration
        {
            SymbolId = symbolId != null
                ? new SymbolId(SymbolId.Parse(symbolId).DocCommentId, SymbolId.Parse(symbolId).AssemblyIdentity, fqn)
                : new SymbolId(docCommentId, assembly, fqn),
            Kind = kind,
            DocumentVersionId = docVersionId,
            FullSpan = new DeclarationSpan(fullS, fullE),
            SignatureSpan = new DeclarationSpan(sigS, sigE),
            BodySpan = new DeclarationSpan(bodyS, bodyE),
            NameSpan = new DeclarationSpan(nameS, nameE),
            IsPartial = isPartial,
            MetadataJson = metadataJson
        };
    }

    // ── ComputeDiff change kinds ─────────────────────────────────────────────

    [Fact]
    public void InterfacesChanged_WhenInterfaceSetChanges()
    {
        using var store = OpenStore();

        const string fromSnapshotId = "snap-interfaces-from";
        const string toSnapshotId = "snap-interfaces-to";
        CreateSnapshotWithDocument(store, fromSnapshotId);
        CreateSnapshotWithDocument(store, toSnapshotId);

        const string symbolId = "T:Ns.Foo|asm1";

        store.SaveDeclarations(fromSnapshotId, [
            MakeDecl(
                symbolId: symbolId,
                docCommentId: "T:Ns.Foo",
                assembly: "asm1",
                kind: IndexedSymbolKind.Type,
                docVersionId: "doc-snap-interfaces-from:hash1",
                fullS: 0, fullE: 10,
                sigS: 0, sigE: 5,
                bodyS: 6, bodyE: 10,
                nameS: 0, nameE: 5,
                metadataJson: """{"interfaces": ["T:Ns.IFoo|asm1"]}""")
        ]);

        store.SaveDeclarations(toSnapshotId, [
            MakeDecl(
                symbolId: symbolId,
                docCommentId: "T:Ns.Foo",
                assembly: "asm1",
                kind: IndexedSymbolKind.Type,
                docVersionId: "doc-snap-interfaces-to:hash1",
                fullS: 0, fullE: 10,
                sigS: 0, sigE: 5,
                bodyS: 6, bodyE: 10,
                nameS: 0, nameE: 5,
                metadataJson: """{"interfaces": ["T:Ns.IFoo|asm1", "T:Ns.IBar|asm1"]}""")
        ]);

        var differ = MakeDiffer(store);
        var (changes, _) = differ.ComputeDiff(fromSnapshotId, toSnapshotId);

        // A single change: the interface set is the only differing field.
        var change = Assert.Single(changes);
        Assert.Equal(ChangeType.InterfacesChanged, change.ChangeType);
        Assert.Equal(symbolId, change.SymbolId);
    }

    [Fact]
    public void RecordChanged_WhenIsRecordFlips()
    {
        using var store = OpenStore();

        const string fromSnapshotId = "snap-record-from";
        const string toSnapshotId = "snap-record-to";
        CreateSnapshotWithDocument(store, fromSnapshotId);
        CreateSnapshotWithDocument(store, toSnapshotId);

        const string symbolId = "T:Ns.Foo|asm1";

        store.SaveDeclarations(fromSnapshotId, [
            MakeDecl(
                symbolId: symbolId,
                docCommentId: "T:Ns.Foo",
                assembly: "asm1",
                kind: IndexedSymbolKind.Type,
                docVersionId: "doc-snap-record-from:hash1",
                fullS: 0, fullE: 10,
                sigS: 0, sigE: 5,
                bodyS: 6, bodyE: 10,
                nameS: 0, nameE: 5,
                metadataJson: """{"is_record": false}""")
        ]);

        store.SaveDeclarations(toSnapshotId, [
            MakeDecl(
                symbolId: symbolId,
                docCommentId: "T:Ns.Foo",
                assembly: "asm1",
                kind: IndexedSymbolKind.Type,
                docVersionId: "doc-snap-record-to:hash1",
                fullS: 0, fullE: 10,
                sigS: 0, sigE: 5,
                bodyS: 6, bodyE: 10,
                nameS: 0, nameE: 5,
                metadataJson: """{"is_record": true}""")
        ]);

        var differ = MakeDiffer(store);
        var (changes, _) = differ.ComputeDiff(fromSnapshotId, toSnapshotId);

        // A single change: isRecord is the only differing field.
        var change = Assert.Single(changes);
        Assert.Equal(ChangeType.RecordChanged, change.ChangeType);
        Assert.Equal(symbolId, change.SymbolId);
    }

    [Fact]
    public void MetadataChanged_WhenTypeKindChanges()
    {
        using var store = OpenStore();

        const string fromSnapshotId = "snap-typekind-from";
        const string toSnapshotId = "snap-typekind-to";
        CreateSnapshotWithDocument(store, fromSnapshotId);
        CreateSnapshotWithDocument(store, toSnapshotId);

        const string symbolId = "T:Ns.Foo|asm1";

        store.SaveDeclarations(fromSnapshotId, [
            MakeDecl(
                symbolId: symbolId,
                docCommentId: "T:Ns.Foo",
                assembly: "asm1",
                kind: IndexedSymbolKind.Type,
                docVersionId: "doc-snap-typekind-from:hash1",
                fullS: 0, fullE: 10,
                sigS: 0, sigE: 5,
                bodyS: 6, bodyE: 10,
                nameS: 0, nameE: 5,
                metadataJson: """{"type_kind": "Class"}""")
        ]);

        store.SaveDeclarations(toSnapshotId, [
            MakeDecl(
                symbolId: symbolId,
                docCommentId: "T:Ns.Foo",
                assembly: "asm1",
                kind: IndexedSymbolKind.Type,
                docVersionId: "doc-snap-typekind-to:hash1",
                fullS: 0, fullE: 10,
                sigS: 0, sigE: 5,
                bodyS: 6, bodyE: 10,
                nameS: 0, nameE: 5,
                metadataJson: """{"type_kind": "Struct"}""")
        ]);

        var differ = MakeDiffer(store);
        var (changes, _) = differ.ComputeDiff(fromSnapshotId, toSnapshotId);

        // A single change: typeKind is the only differing field.
        var change = Assert.Single(changes);
        Assert.Equal(ChangeType.MetadataChanged, change.ChangeType);
        Assert.Equal(symbolId, change.SymbolId);
    }

    // ── ComputeSymbolDiff signature round-trips (S1/S2/S5/S6) ───────────────

    [Fact]
    public void S1_NullableAnnotationChanged()
    {
        using var store = OpenStore();

        const string fromSnapshotId = "snap-s1-001";
        const string toSnapshotId = "snap-s1-002";
        CreateSnapshotWithDocument(store, fromSnapshotId);
        CreateSnapshotWithDocument(store, toSnapshotId);

        const string symbolId = "M:Ns.Foo.Bar|asm1";

        // Parameter is non-nullable string
        var fromDecl = MakeDecl(
            symbolId: symbolId,
            docCommentId: "M:Ns.Foo.Bar",
            assembly: "asm1",
            kind: IndexedSymbolKind.Method,
            docVersionId: "doc-snap-s1-001:hash1",
            fullS: 0, fullE: 10,
            sigS: 0, sigE: 5,
            bodyS: 6, bodyE: 10,
            nameS: 0, nameE: 5,
            metadataJson: """{"signature": "string Bar(string input)", "return_type": "string"}""");

        // Same method but parameter is now nullable
        var toDecl = MakeDecl(
            symbolId: symbolId,
            docCommentId: "M:Ns.Foo.Bar",
            assembly: "asm1",
            kind: IndexedSymbolKind.Method,
            docVersionId: "doc-snap-s1-002:hash1",
            fullS: 0, fullE: 10,
            sigS: 0, sigE: 5,
            bodyS: 6, bodyE: 10,
            nameS: 0, nameE: 5,
            metadataJson: """{"signature": "string Bar(string? input)", "return_type": "string"}""");

        store.SaveDeclarations(fromSnapshotId, [fromDecl]);
        store.SaveDeclarations(toSnapshotId, [toDecl]);

        var differ = MakeDiffer(store);
        var (changes, _) = differ.ComputeDiff(fromSnapshotId, toSnapshotId);

        var signatureChanged = changes.FirstOrDefault(c => c.ChangeType == ChangeType.SignatureChanged);
        Assert.NotNull(signatureChanged);
        Assert.Equal(symbolId, signatureChanged.SymbolId);
        using var s1Detail = JsonDocument.Parse(signatureChanged.DetailJson!);
        Assert.Equal("string Bar(string input)", s1Detail.RootElement.GetProperty("before").GetString());
        Assert.Equal("string Bar(string? input)", s1Detail.RootElement.GetProperty("after").GetString());
    }

    [Fact]
    public void S2_RefParameterModifierChanged()
    {
        using var store = OpenStore();

        const string fromSnapshotId = "snap-s2-001";
        const string toSnapshotId = "snap-s2-002";
        CreateSnapshotWithDocument(store, fromSnapshotId);
        CreateSnapshotWithDocument(store, toSnapshotId);

        const string symbolId = "M:Ns.Foo.Baz|asm1";

        // Parameter passed by value
        var fromDecl = MakeDecl(
            symbolId: symbolId,
            docCommentId: "M:Ns.Foo.Baz",
            assembly: "asm1",
            kind: IndexedSymbolKind.Method,
            docVersionId: "doc-snap-s2-001:hash1",
            fullS: 0, fullE: 10,
            sigS: 0, sigE: 5,
            bodyS: 6, bodyE: 10,
            nameS: 0, nameE: 5,
            metadataJson: """{"signature": "void Baz(int value)"}""");

        // Same method but parameter is now ref
        var toDecl = MakeDecl(
            symbolId: symbolId,
            docCommentId: "M:Ns.Foo.Baz",
            assembly: "asm1",
            kind: IndexedSymbolKind.Method,
            docVersionId: "doc-snap-s2-002:hash1",
            fullS: 0, fullE: 10,
            sigS: 0, sigE: 5,
            bodyS: 6, bodyE: 10,
            nameS: 0, nameE: 5,
            metadataJson: """{"signature": "void Baz(ref int value)"}""");

        store.SaveDeclarations(fromSnapshotId, [fromDecl]);
        store.SaveDeclarations(toSnapshotId, [toDecl]);

        var differ = MakeDiffer(store);
        var (changes, _) = differ.ComputeDiff(fromSnapshotId, toSnapshotId);

        var signatureChanged = changes.FirstOrDefault(c => c.ChangeType == ChangeType.SignatureChanged);
        Assert.NotNull(signatureChanged);
        Assert.Equal(symbolId, signatureChanged.SymbolId);
        using var s2Detail = JsonDocument.Parse(signatureChanged.DetailJson!);
        Assert.Equal("void Baz(int value)", s2Detail.RootElement.GetProperty("before").GetString());
        Assert.Equal("void Baz(ref int value)", s2Detail.RootElement.GetProperty("after").GetString());
    }

    [Fact]
    public void S5_OperatorOverloadSignatureChanged()
    {
        using var store = OpenStore();

        const string fromSnapshotId = "snap-s5-001";
        const string toSnapshotId = "snap-s5-002";
        CreateSnapshotWithDocument(store, fromSnapshotId);
        CreateSnapshotWithDocument(store, toSnapshotId);

        const string symbolId = "M:Ns.Money.op_Addition|asm1";

        // operator +(Money, Money)
        var fromDecl = MakeDecl(
            symbolId: symbolId,
            docCommentId: "M:Ns.Money.op_Addition",
            assembly: "asm1",
            kind: IndexedSymbolKind.Method,
            docVersionId: "doc-snap-s5-001:hash1",
            fullS: 0, fullE: 10,
            sigS: 0, sigE: 5,
            bodyS: 6, bodyE: 10,
            nameS: 0, nameE: 5,
            metadataJson: """{"signature": "Money operator +(Money a, Money b)"}""");

        // Return type changed to decimal
        var toDecl = MakeDecl(
            symbolId: symbolId,
            docCommentId: "M:Ns.Money.op_Addition",
            assembly: "asm1",
            kind: IndexedSymbolKind.Method,
            docVersionId: "doc-snap-s5-002:hash1",
            fullS: 0, fullE: 10,
            sigS: 0, sigE: 5,
            bodyS: 6, bodyE: 10,
            nameS: 0, nameE: 5,
            metadataJson: """{"signature": "decimal operator +(Money a, Money b)"}""");

        store.SaveDeclarations(fromSnapshotId, [fromDecl]);
        store.SaveDeclarations(toSnapshotId, [toDecl]);

        var differ = MakeDiffer(store);
        var (changes, _) = differ.ComputeDiff(fromSnapshotId, toSnapshotId);

        var signatureChanged = changes.FirstOrDefault(c => c.ChangeType == ChangeType.SignatureChanged);
        Assert.NotNull(signatureChanged);
        Assert.Equal(symbolId, signatureChanged.SymbolId);
        using var s5Detail = JsonDocument.Parse(signatureChanged.DetailJson!);
        Assert.Equal("Money operator +(Money a, Money b)", s5Detail.RootElement.GetProperty("before").GetString());
        Assert.Equal("decimal operator +(Money a, Money b)", s5Detail.RootElement.GetProperty("after").GetString());
    }

    [Fact]
    public void S6_ConversionOperatorSignatureChanged()
    {
        using var store = OpenStore();

        const string fromSnapshotId = "snap-s6-001";
        const string toSnapshotId = "snap-s6-002";
        CreateSnapshotWithDocument(store, fromSnapshotId);
        CreateSnapshotWithDocument(store, toSnapshotId);

        const string symbolId = "M:Ns.Fraction.op_Explicit~System.Int32|asm1";

        // implicit operator
        var fromDecl = MakeDecl(
            symbolId: symbolId,
            docCommentId: "M:Ns.Fraction.op_Explicit~System.Int32",
            assembly: "asm1",
            kind: IndexedSymbolKind.Method,
            docVersionId: "doc-snap-s6-001:hash1",
            fullS: 0, fullE: 10,
            sigS: 0, sigE: 5,
            bodyS: 6, bodyE: 10,
            nameS: 0, nameE: 5,
            metadataJson: """{"signature": "implicit operator int(Fraction f)"}""");

        // changed to explicit
        var toDecl = MakeDecl(
            symbolId: symbolId,
            docCommentId: "M:Ns.Fraction.op_Explicit~System.Int32",
            assembly: "asm1",
            kind: IndexedSymbolKind.Method,
            docVersionId: "doc-snap-s6-002:hash1",
            fullS: 0, fullE: 10,
            sigS: 0, sigE: 5,
            bodyS: 6, bodyE: 10,
            nameS: 0, nameE: 5,
            metadataJson: """{"signature": "explicit operator int(Fraction f)"}""");

        store.SaveDeclarations(fromSnapshotId, [fromDecl]);
        store.SaveDeclarations(toSnapshotId, [toDecl]);

        var differ = MakeDiffer(store);
        var (changes, _) = differ.ComputeDiff(fromSnapshotId, toSnapshotId);

        var signatureChanged = changes.FirstOrDefault(c => c.ChangeType == ChangeType.SignatureChanged);
        Assert.NotNull(signatureChanged);
        Assert.Equal(symbolId, signatureChanged.SymbolId);
        using var s6Detail = JsonDocument.Parse(signatureChanged.DetailJson!);
        Assert.Equal("implicit operator int(Fraction f)", s6Detail.RootElement.GetProperty("before").GetString());
        Assert.Equal("explicit operator int(Fraction f)", s6Detail.RootElement.GetProperty("after").GetString());
    }

    // ── MatchTransitions ────────────────────────────────────────────────────

    [Fact]
    public void MatchTransitions_SymbolRemovedAndAddedPair_ReportsSymbolRenamed()
    {
        // Source design: both sources have the same return type, parameter list,
        // and body — only the method name differs ("OldName" vs "NewName").
        // BuildContinuityKey normalizes the name out of the signature hash by
        // replacing [nameStart, nameEnd) with a placeholder before hashing, so
        // the two declarations produce identical continuity keys. SymbolTransitionMatcher
        // pairs them; FqnParts.ClassifyRenameMove sees different simple names and returns Rename.
        //
        // Span layout for "public void OldName() { }" (25 bytes, ASCII):
        //   [0,  21) = signature  "public void OldName()"
        //   [12, 19) = name       "OldName" / "NewName"  (7 bytes each)
        //   [21, 25) = body       " { }"
        //   [0,  25) = full span
        const string oldNameSource = "public void OldName() { }";
        const string newNameSource = "public void NewName() { }";

        using var store = OpenStore();

        const string fromSnapshotId = "snap-rename-from";
        const string toSnapshotId = "snap-rename-to";
        CreateSnapshotWithDocument(store, fromSnapshotId, oldNameSource);
        CreateSnapshotWithDocument(store, toSnapshotId, newNameSource);

        store.SaveDeclarations(fromSnapshotId, [
            MakeDecl(
                symbolId: "M:Ns.OldName|asm1",
                docCommentId: "M:Ns.OldName",
                assembly: "asm1",
                kind: IndexedSymbolKind.Method,
                docVersionId: "doc-snap-rename-from:hash1",
                fullS: 0, fullE: 25,
                sigS: 0, sigE: 21,
                bodyS: 21, bodyE: 25,
                nameS: 12, nameE: 19,
                fqn: "Ns.OldName")
        ]);

        store.SaveDeclarations(toSnapshotId, [
            MakeDecl(
                symbolId: "M:Ns.NewName|asm1",
                docCommentId: "M:Ns.NewName",
                assembly: "asm1",
                kind: IndexedSymbolKind.Method,
                docVersionId: "doc-snap-rename-to:hash1",
                fullS: 0, fullE: 25,
                sigS: 0, sigE: 21,
                bodyS: 21, bodyE: 25,
                nameS: 12, nameE: 19,
                fqn: "Ns.NewName")
        ]);

        var differ = MakeDiffer(store);
        var (changes, _) = differ.ComputeDiff(fromSnapshotId, toSnapshotId);

        // The raw removed/added pair is consumed by MatchTransitions and
        // re-emitted as a single SymbolRenamed change.
        Assert.DoesNotContain(changes, c => c.ChangeType == ChangeType.SymbolRemoved);
        Assert.DoesNotContain(changes, c => c.ChangeType == ChangeType.SymbolAdded);

        var renamed = Assert.Single(changes);
        Assert.Equal(ChangeType.SymbolRenamed, renamed.ChangeType);
        Assert.Equal("M:Ns.NewName|asm1", renamed.SymbolId);
        using var renameDetail = JsonDocument.Parse(renamed.DetailJson!);
        Assert.Equal("M:Ns.OldName|asm1", renameDetail.RootElement.GetProperty("previous_symbol_id").GetString());
        Assert.Equal("M:Ns.NewName|asm1", renameDetail.RootElement.GetProperty("current_symbol_id").GetString());
        Assert.Equal("Rename", renameDetail.RootElement.GetProperty("transition_kind").GetString());
    }

    // ── DiffEdges payload classification ────────────────────────────────────

    [Fact]
    public void SemanticDiffer_EdgeAddedAndRemoved()
    {
        using var store = OpenStore();

        const string fromSnapshotId = "snap-b3-009";
        const string toSnapshotId = "snap-b3-010";
        CreateSnapshotWithDocument(store, fromSnapshotId);
        CreateSnapshotWithDocument(store, toSnapshotId);

        var fromEdges = new List<EdgeRecord>
        {
            new()
            {
                SourceSymbolId = "M:Ns.Foo|asm1",
                TargetSymbolId = "M:Ns.Bar|asm1",
                Kind = "Calls",
                Provenance = "compiler_proved"
            }
        };
        var toEdges = new List<EdgeRecord>
        {
            new()
            {
                SourceSymbolId = "M:Ns.Bar|asm1",
                TargetSymbolId = "M:Ns.Baz|asm1",
                Kind = "Calls",
                Provenance = "compiler_proved"
            }
        };

        store.SaveEdges(fromSnapshotId, fromEdges);
        store.SaveEdges(toSnapshotId, toEdges);

        var differ = MakeDiffer(store);
        var (changes, _) = differ.ComputeDiff(fromSnapshotId, toSnapshotId);

        var edgeAdded = Assert.Single(changes, c => c.ChangeType == ChangeType.EdgeAdded);
        Assert.Equal("M:Ns.Bar|asm1", edgeAdded.SymbolId);
        AssertEdgeDetail(edgeAdded.DetailJson!, "M:Ns.Bar|asm1", "M:Ns.Baz|asm1", "Calls");

        var edgeRemoved = Assert.Single(changes, c => c.ChangeType == ChangeType.EdgeRemoved);
        Assert.Equal("M:Ns.Foo|asm1", edgeRemoved.SymbolId);
        AssertEdgeDetail(edgeRemoved.DetailJson!, "M:Ns.Foo|asm1", "M:Ns.Bar|asm1", "Calls");
    }

    private static void AssertEdgeDetail(string detailJson, string expectedSource, string expectedTarget, string expectedKind)
    {
        using var detail = JsonDocument.Parse(detailJson);
        var properties = detail.RootElement.EnumerateObject()
            .Select(p => p.Name)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();
        Assert.Equal(["kind", "source", "target"], properties);
        Assert.Equal(expectedSource, detail.RootElement.GetProperty("source").GetString());
        Assert.Equal(expectedTarget, detail.RootElement.GetProperty("target").GetString());
        Assert.Equal(expectedKind, detail.RootElement.GetProperty("kind").GetString());
    }

    [Fact]
    public void AttributeChanged_FirstAttributeAdded_AndLastAttributeRemoved_AreReported()
    {
        using var store = OpenStore();

        const string snap1 = "snap-attr-1";
        const string snap2 = "snap-attr-2";
        const string snap3 = "snap-attr-3";
        CreateSnapshotWithDocument(store, snap1);
        CreateSnapshotWithDocument(store, snap2);
        CreateSnapshotWithDocument(store, snap3);

        const string symbolId = "M:Ns.Api.Target|asm1";
        const string obsoleteAttr = """global::System.ObsoleteAttribute("x")""";
        const string plainMetadata = """{"accessibility":"Public","signature":"public void Target()"}""";
        const string attributedMetadata = """{"accessibility":"Public","signature":"public void Target()","attributes":["global::System.ObsoleteAttribute(\"x\")"]}""";

        store.SaveDeclarations(snap1, [
            MakeDecl(
                symbolId: symbolId,
                docCommentId: "M:Ns.Api.Target",
                assembly: "asm1",
                kind: IndexedSymbolKind.Method,
                docVersionId: "doc-snap-attr-1:hash1",
                fullS: 0, fullE: 10,
                sigS: 0, sigE: 5,
                bodyS: 6, bodyE: 10,
                nameS: 0, nameE: 5,
                metadataJson: plainMetadata)
        ]);

        store.SaveDeclarations(snap2, [
            MakeDecl(
                symbolId: symbolId,
                docCommentId: "M:Ns.Api.Target",
                assembly: "asm1",
                kind: IndexedSymbolKind.Method,
                docVersionId: "doc-snap-attr-2:hash1",
                fullS: 0, fullE: 10,
                sigS: 0, sigE: 5,
                bodyS: 6, bodyE: 10,
                nameS: 0, nameE: 5,
                metadataJson: attributedMetadata)
        ]);

        store.SaveDeclarations(snap3, [
            MakeDecl(
                symbolId: symbolId,
                docCommentId: "M:Ns.Api.Target",
                assembly: "asm1",
                kind: IndexedSymbolKind.Method,
                docVersionId: "doc-snap-attr-3:hash1",
                fullS: 0, fullE: 10,
                sigS: 0, sigE: 5,
                bodyS: 6, bodyE: 10,
                nameS: 0, nameE: 5,
                metadataJson: plainMetadata)
        ]);

        var differ = MakeDiffer(store);

        var (addedChanges, _) = differ.ComputeDiff(snap1, snap2);
        var addedAttr = Assert.Single(addedChanges, c => c.ChangeType == ChangeType.AttributeChanged);
        Assert.Equal(symbolId, addedAttr.SymbolId);
        using (var detail = JsonDocument.Parse(addedAttr.DetailJson!))
        {
            Assert.Empty(detail.RootElement.GetProperty("before").EnumerateArray().Select(e => e.GetString()));
            Assert.Equal([obsoleteAttr], detail.RootElement.GetProperty("after").EnumerateArray().Select(e => e.GetString()));
        }

        var (removedChanges, _) = differ.ComputeDiff(snap2, snap3);
        var removedAttr = Assert.Single(removedChanges, c => c.ChangeType == ChangeType.AttributeChanged);
        Assert.Equal(symbolId, removedAttr.SymbolId);
        using (var detail = JsonDocument.Parse(removedAttr.DetailJson!))
        {
            Assert.Equal([obsoleteAttr], detail.RootElement.GetProperty("before").EnumerateArray().Select(e => e.GetString()));
            Assert.Empty(detail.RootElement.GetProperty("after").EnumerateArray().Select(e => e.GetString()));
        }

        var (neitherChanges, _) = differ.ComputeDiff(snap1, snap3);
        Assert.DoesNotContain(neitherChanges, c => c.ChangeType == ChangeType.AttributeChanged);
    }

    // ── SymbolRelocated change type ───────────────────────────────────────────

    [Fact]
    public void SymbolRelocated_WhenDeclarationMovesToNewFile()
    {
        using var store = OpenStore();

        const string fromSnapshotId = "snap-relocate-from";
        const string toSnapshotId = "snap-relocate-to";
        CreateSnapshotWithDocument(store, fromSnapshotId, filePath: "src/Foo.cs");
        CreateSnapshotWithDocument(store, toSnapshotId, filePath: "src/Foo2.cs");

        const string symbolId = "T:Ns.Foo|asm1";

        store.SaveDeclarations(fromSnapshotId, [
            MakeDecl(
                symbolId: symbolId,
                docCommentId: "T:Ns.Foo",
                assembly: "asm1",
                kind: IndexedSymbolKind.Type,
                docVersionId: "doc-snap-relocate-from:hash1",
                fullS: 0, fullE: 10,
                sigS: 0, sigE: 5,
                bodyS: 6, bodyE: 10,
                nameS: 0, nameE: 5,
                metadataJson: """{"is_record": false}""")
        ]);

        store.SaveDeclarations(toSnapshotId, [
            MakeDecl(
                symbolId: symbolId,
                docCommentId: "T:Ns.Foo",
                assembly: "asm1",
                kind: IndexedSymbolKind.Type,
                docVersionId: "doc-snap-relocate-to:hash1",
                fullS: 0, fullE: 10,
                sigS: 0, sigE: 5,
                bodyS: 6, bodyE: 10,
                nameS: 0, nameE: 5,
                metadataJson: """{"is_record": false}""")
        ]);

        var differ = MakeDiffer(store);
        var (changes, _) = differ.ComputeDiff(fromSnapshotId, toSnapshotId);

        var relocated = changes.FirstOrDefault(c => c.ChangeType == ChangeType.SymbolRelocated);
        Assert.NotNull(relocated);
        Assert.Equal(symbolId, relocated.SymbolId);

        using var detail = JsonDocument.Parse(relocated.DetailJson!);
        var before = detail.RootElement.GetProperty("before").EnumerateArray().Select(p => p.GetString()).ToList();
        var after = detail.RootElement.GetProperty("after").EnumerateArray().Select(p => p.GetString()).ToList();

        Assert.Single(before);
        Assert.Single(after);
        Assert.Equal("src/Foo.cs", before[0]);
        Assert.Equal("src/Foo2.cs", after[0]);

        Assert.DoesNotContain(changes, c => c.ChangeType == ChangeType.SymbolMoved);
        Assert.DoesNotContain(changes, c => c.ChangeType == ChangeType.SymbolRenamed);
        Assert.DoesNotContain(changes, c => c.ChangeType == ChangeType.SymbolAdded);
        Assert.DoesNotContain(changes, c => c.ChangeType == ChangeType.SymbolRemoved);
    }

    [Fact]
    public void SymbolRelocated_NotEmitted_WhenSymbolAbsentFromOneSnapshot()
    {
        using var store = OpenStore();

        const string fromSnapshotId = "snap-absent-from";
        const string toSnapshotId = "snap-absent-to";
        CreateSnapshotWithDocument(store, fromSnapshotId);
        CreateSnapshotWithDocument(store, toSnapshotId);

        const string symbolId = "T:Ns.Foo|asm1";

        store.SaveDeclarations(fromSnapshotId, [
            MakeDecl(
                symbolId: symbolId,
                docCommentId: "T:Ns.Foo",
                assembly: "asm1",
                kind: IndexedSymbolKind.Type,
                docVersionId: "doc-snap-absent-from:hash1",
                fullS: 0, fullE: 10,
                sigS: 0, sigE: 5,
                bodyS: 6, bodyE: 10,
                nameS: 0, nameE: 5,
                metadataJson: """{"is_record": false}""")
        ]);

        var differ = MakeDiffer(store);
        var (changes, _) = differ.ComputeDiff(fromSnapshotId, toSnapshotId);

        Assert.DoesNotContain(changes, c => c.ChangeType == ChangeType.SymbolRelocated);
        var removed = changes.FirstOrDefault(c => c.ChangeType == ChangeType.SymbolRemoved);
        Assert.NotNull(removed);
        Assert.Equal(symbolId, removed.SymbolId);
    }

    [Fact]
    public void SymbolRelocated_PartialType_GainingSecondFile()
    {
        using var store = OpenStore();

        const string fromSnapshotId = "snap-partial-from";
        const string toSnapshotId = "snap-partial-to";
        CreateSnapshotWithDocument(store, fromSnapshotId, filePath: "src/Partial.cs");

        // The to snapshot needs BOTH files: src/Partial.cs (unchanged) and src/Partial2.cs (new).
        // Build the to snapshot manually with two documents so GetDeclarationLocations sees both.
        var partialSource = StringToBytes(
            "using System;\n" +
            "namespace TestNs {\n" +
            "    public class Foo {\n" +
            "        public void Bar() { Console.WriteLine(); }\n" +
            "    }\n" +
            "}\n");
        const string partialLineStarts = "[0,14,33,56,107,113]";
        var toManifest = new SnapshotRow
        {
            SnapshotId = toSnapshotId,
            WorkspaceId = "workspace:///root/proj",
            GitRoot = "/root",
            SolutionPath = "/root/proj",
            SdkVersion = "10.0.301",
            CompilerVersion = "4.12.0.0",
            CreatedAtUtc = DateTime.UtcNow,
            Documents =
            [
                new(partialSource)
                {
                    DocumentId = "doc-to-partial", FilePath = "src/Partial.cs", ContentHash = "hash1",
                    Encoding = "utf-8", LineStarts = partialLineStarts
                },
                new(partialSource)
                {
                    DocumentId = "doc-to-partial2", FilePath = "src/Partial2.cs", ContentHash = "hash1",
                    Encoding = "utf-8", LineStarts = partialLineStarts
                }
            ]
        };
        store.SaveSnapshot(toManifest);

        const string symbolId = "T:Ns.Partial|asm1";

        store.SaveDeclarations(fromSnapshotId, [
            MakeDecl(
                symbolId: symbolId,
                docCommentId: "T:Ns.Partial",
                assembly: "asm1",
                kind: IndexedSymbolKind.Type,
                docVersionId: "doc-snap-partial-from:hash1",
                fullS: 0, fullE: 10,
                sigS: 0, sigE: 5,
                bodyS: 6, bodyE: 10,
                nameS: 0, nameE: 5,
                metadataJson: """{"isPartial": true}""",
                isPartial: true)
        ]);

        store.SaveDeclarations(toSnapshotId, [
            MakeDecl(
                symbolId: symbolId,
                docCommentId: "T:Ns.Partial",
                assembly: "asm1",
                kind: IndexedSymbolKind.Type,
                docVersionId: "doc-to-partial:hash1",
                fullS: 0, fullE: 10,
                sigS: 0, sigE: 5,
                bodyS: 6, bodyE: 10,
                nameS: 0, nameE: 5,
                metadataJson: """{"isPartial": true}""",
                isPartial: true),
            MakeDecl(
                symbolId: symbolId,
                docCommentId: "T:Ns.Partial",
                assembly: "asm1",
                kind: IndexedSymbolKind.Type,
                docVersionId: "doc-to-partial2:hash1",
                fullS: 20, fullE: 30,
                sigS: 20, sigE: 25,
                bodyS: 26, bodyE: 30,
                nameS: 20, nameE: 25,
                metadataJson: """{"isPartial": true}""",
                isPartial: true)
        ]);

        var differ = MakeDiffer(store);
        var (changes, _) = differ.ComputeDiff(fromSnapshotId, toSnapshotId);

        var relocated = changes.FirstOrDefault(c => c.ChangeType == ChangeType.SymbolRelocated);
        Assert.NotNull(relocated);
        Assert.Equal(symbolId, relocated.SymbolId);

        using var detail = JsonDocument.Parse(relocated.DetailJson!);
        var before = detail.RootElement.GetProperty("before").EnumerateArray().Select(p => p.GetString()).ToList();
        var after = detail.RootElement.GetProperty("after").EnumerateArray().Select(p => p.GetString()).ToList();

        Assert.Single(before);
        Assert.Equal(2, after.Count);
        Assert.Equal("src/Partial.cs", before[0]);
        Assert.Contains("src/Partial.cs", after);
        Assert.Contains("src/Partial2.cs", after);
    }

    [Fact]
    public void SymbolRelocated_NamespaceChange_NoFileChange()
    {
        using var store = OpenStore();

        const string fromSnapshotId = "snap-ns-from";
        const string toSnapshotId = "snap-ns-to";
        CreateSnapshotWithDocument(store, fromSnapshotId);
        CreateSnapshotWithDocument(store, toSnapshotId);

        const string symbolId = "T:Ns.Foo|asm1";

        store.SaveDeclarations(fromSnapshotId, [
            MakeDecl(
                symbolId: symbolId,
                docCommentId: "T:Ns.Foo",
                assembly: "asm1",
                kind: IndexedSymbolKind.Type,
                docVersionId: "doc-snap-ns-from:hash1",
                fullS: 0, fullE: 10,
                sigS: 0, sigE: 5,
                bodyS: 6, bodyE: 10,
                nameS: 0, nameE: 5,
                metadataJson: """{"is_record": false}""",
                fqn: "Ns.Foo")
        ]);

        store.SaveDeclarations(toSnapshotId, [
            MakeDecl(
                symbolId: symbolId,
                docCommentId: "T:Ns.Foo",
                assembly: "asm1",
                kind: IndexedSymbolKind.Type,
                docVersionId: "doc-snap-ns-to:hash1",
                fullS: 0, fullE: 10,
                sigS: 0, sigE: 5,
                bodyS: 6, bodyE: 10,
                nameS: 0, nameE: 5,
                metadataJson: """{"is_record": false}""",
                fqn: "NewNs.Foo")
        ]);

        var differ = MakeDiffer(store);
        var (changes, _) = differ.ComputeDiff(fromSnapshotId, toSnapshotId);

        var relocated = changes.FirstOrDefault(c => c.ChangeType == ChangeType.SymbolRelocated);
        Assert.Null(relocated);

        var moved = changes.FirstOrDefault(c => c.ChangeType == ChangeType.SymbolMoved);
        Assert.NotNull(moved);
        Assert.Equal(symbolId, moved.SymbolId);
    }

    [Theory]
    [InlineData("possible", null, false, null, ChangeType.EdgeEvidenceChanged)]
    [InlineData("compiler_proved", "[\"Customer\"]", false, null, ChangeType.EdgeEvidenceChanged)]
    [InlineData("compiler_proved", null, true, null, ChangeType.EdgeEvidenceChanged)]
    [InlineData("compiler_proved", null, false, "[[\"T:Ns.IReceiver|asm1\"]]", ChangeType.EdgeEvidenceChanged)]
    [InlineData("compiler_proved", null, false, null, ChangeType.EdgeLocationChanged)]
    public void SemanticDiffer_SameRelationChangedPayload_ReportsSpecificChange(
        string toProvenance,
        string? toTypeArgumentsJson,
        bool toIsCrossGenerated,
        string? toReceiverTypeConstraintsJson,
        string expectedChangeType)
    {
        using var store = OpenStore();

        const string fromSnapshotId = "snap-edge-payload-from";
        const string toSnapshotId = "snap-edge-payload-to";
        CreateSnapshotWithDocument(store, fromSnapshotId);
        CreateSnapshotWithDocument(store, toSnapshotId);
        var fromEdge = new EdgeRecord
        {
            SourceSymbolId = "M:Ns.Foo|asm1",
            TargetSymbolId = "M:Ns.Bar|asm1",
            Kind = "Calls",
            Provenance = "compiler_proved",
            SourceDocumentPath = "src/Foo.cs",
            SourceStartLine = 10,
            SourceStartColumn = 4,
            SourceEndLine = 10,
            SourceEndColumn = 9
        };
        var locationOnly = expectedChangeType == ChangeType.EdgeLocationChanged;
        var toEdge = new EdgeRecord
        {
            SourceSymbolId = fromEdge.SourceSymbolId,
            TargetSymbolId = fromEdge.TargetSymbolId,
            Kind = fromEdge.Kind,
            Provenance = toProvenance,
            TypeArgumentsJson = toTypeArgumentsJson,
            ReceiverTypeConstraintsJson = toReceiverTypeConstraintsJson,
            IsCrossGenerated = toIsCrossGenerated,
            SourceDocumentPath = locationOnly ? "src/MovedFoo.cs" : fromEdge.SourceDocumentPath,
            SourceStartLine = locationOnly ? 12 : fromEdge.SourceStartLine,
            SourceStartColumn = fromEdge.SourceStartColumn,
            SourceEndLine = locationOnly ? 12 : fromEdge.SourceEndLine,
            SourceEndColumn = fromEdge.SourceEndColumn
        };

        store.SaveEdges(fromSnapshotId, [fromEdge]);
        store.SaveEdges(toSnapshotId, [toEdge]);

        var differ = MakeDiffer(store);
        var (changes, _) = differ.ComputeDiff(fromSnapshotId, toSnapshotId);

        var change = Assert.Single(changes, c => c.ChangeType == expectedChangeType);
        Assert.Equal(fromEdge.SourceSymbolId, change.SymbolId);
        Assert.DoesNotContain(changes, c => c.ChangeType is ChangeType.EdgeAdded or ChangeType.EdgeRemoved);
        Assert.Contains("\"before\"", change.DetailJson!);
        Assert.Contains("\"after\"", change.DetailJson!);
    }

    [Theory]
    [InlineData("""["A","B"]""", """[["A","B"]]""", null, null, false)]
    [InlineData("""[["A","B"]]""", """[["B","A"]]""", null, null, true)]
    [InlineData("""[["A","A"]]""", """[["A"]]""", null, null, true)]
    [InlineData("""[["A"],["B"]]""", """[["A"]]""", null, null, true)]
    [InlineData(null, null, """[["R","R"]]""", """[["R"]]""", false)]
    public void SemanticDiffer_ComparesCanonicalPayloadsSemantically(
        string? fromTypeArguments, string? toTypeArguments,
        string? fromConstraints, string? toConstraints, bool expectEvidenceChange)
    {
        using var store = OpenStore();
        const string fromSnapshotId = "snap-canonical-from";
        const string toSnapshotId = "snap-canonical-to";
        CreateSnapshotWithDocument(store, fromSnapshotId);
        CreateSnapshotWithDocument(store, toSnapshotId);
        EdgeRecord Edge(string snapshot) => new()
        {
            SourceSymbolId = "M:Ns.Foo|asm1",
            TargetSymbolId = "M:Ns.Bar|asm1",
            Kind = "Calls",
            Provenance = "compiler_proved",
            SourceDocumentPath = "src/Foo.cs",
            SourceStartLine = 10,
            SourceStartColumn = 4,
            SourceEndLine = 10,
            SourceEndColumn = 9
        };
        store.SaveEdges(fromSnapshotId, [Edge(fromSnapshotId)]);
        store.SaveEdges(toSnapshotId, [Edge(toSnapshotId)]);
        var connection = WriteObserver.GetStoreConnection(store);
        foreach (var (snapshot, typeArguments, constraints) in new[]
                 {
                     (fromSnapshotId, fromTypeArguments, fromConstraints),
                     (toSnapshotId, toTypeArguments, toConstraints)
                 })
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE edges SET type_arguments_json = @typeArguments, receiver_type_constraints_json = @constraints
                WHERE snapshot_id = @snapshot;
                """;
            command.Parameters.AddWithValue("@typeArguments", (object?)typeArguments ?? DBNull.Value);
            command.Parameters.AddWithValue("@constraints", (object?)constraints ?? DBNull.Value);
            command.Parameters.AddWithValue("@snapshot", snapshot);
            command.ExecuteNonQuery();
        }
        var (changes, _) = MakeDiffer(store).ComputeDiff(fromSnapshotId, toSnapshotId);
        Assert.Equal(expectEvidenceChange, changes.Any(change => change.ChangeType == ChangeType.EdgeEvidenceChanged));
    }

    // ── Shared-declaration fast path ─────────────────────────────────────────

    private const string FastPathFromSnapshotId = "snap-fastpath-from";
    private const string FastPathToSnapshotId = "snap-fastpath-to";

    private const string SharedDocumentSource =
        "public class Shared\n" +
        "{\n" +
        "    public void Keep() { }\n" +
        "    public void Meta() { }\n" +
        "}\n";

    private const string ChangedDocumentV1Source =
        "public void BodyOnly() { return; }\n" +
        "public void SigEdit(int x) { }\n" +
        "public void Moved() { }\n" +
        "public void Removed() { }\n";

    private const string ChangedDocumentV2Source =
        "public void BodyOnly() { return 1; }\n" +
        "public void SigEdit(ref int x) { }\n" +
        "public void Added(int x) { }\n";

    private const string MovedDocumentSource = "public void Moved() { }\n";

    private static void SaveFastPathSnapshots(SqliteIndexStore store)
    {
        SaveSnapshotWithDocuments(store, FastPathFromSnapshotId,
            ("doc-shared", "src/Shared.cs", "h1", SharedDocumentSource, "[0,20,22,49,76]"),
            ("doc-changed", "src/Changed.cs", "h1", ChangedDocumentV1Source, "[0,35,66,90]"));

        SaveSnapshotWithDocuments(store, FastPathToSnapshotId,
            ("doc-shared", "src/Shared.cs", "h1", SharedDocumentSource, "[0,20,22,49,76]"),
            ("doc-changed", "src/Changed.cs", "h2", ChangedDocumentV2Source, "[0,37,72]"),
            ("doc-moved", "src/MovedTo.cs", "h1", MovedDocumentSource, "[0]"));
    }

    private static void SaveSnapshotWithDocuments(SqliteIndexStore store, string snapshotId,
        params (string DocumentId, string FilePath, string ContentHash, string Content, string LineStarts)[] documents)
    {
        var manifest = new SnapshotRow
        {
            SnapshotId = snapshotId,
            WorkspaceId = "workspace:///root/proj",
            GitRoot = "/root",
            SolutionPath = "/root/proj",
            SdkVersion = "10.0.301",
            CompilerVersion = "4.12.0.0",
            CreatedAtUtc = DateTime.UtcNow,
            Documents = [.. documents.Select(d => new DocumentVersion(StringToBytes(d.Content))
            {
                DocumentId = d.DocumentId,
                FilePath = d.FilePath,
                ContentHash = d.ContentHash,
                Encoding = "utf-8",
                LineStarts = d.LineStarts
            })]
        };
        store.SaveSnapshot(manifest);
    }

    private static void SaveFastPathDeclarations(SqliteIndexStore store)
    {
        store.SaveDeclarations(FastPathFromSnapshotId, [
            MakeDecl(docCommentId: "M:Ns.Shared.Keep", assembly: "asm1", kind: IndexedSymbolKind.Method,
                docVersionId: "doc-shared:h1", fullS: 22, fullE: 48, sigS: 22, sigE: 44, bodyS: 45, bodyE: 48,
                nameS: 38, nameE: 42, symbolId: "M:Ns.Shared.Keep|asm1",
                metadataJson: """{"accessibility": "public"}"""),
            MakeDecl(docCommentId: "M:Ns.Shared.Meta", assembly: "asm1", kind: IndexedSymbolKind.Method,
                docVersionId: "doc-shared:h1", fullS: 49, fullE: 75, sigS: 49, sigE: 71, bodyS: 72, bodyE: 75,
                nameS: 65, nameE: 69, symbolId: "M:Ns.Shared.Meta|asm1",
                metadataJson: """{"accessibility": "public"}"""),
            MakeDecl(docCommentId: "T:Ns.Partial", assembly: "asm1", kind: IndexedSymbolKind.Type,
                docVersionId: "doc-shared:h1", fullS: 22, fullE: 48, sigS: 22, sigE: 44, bodyS: 45, bodyE: 48,
                nameS: 38, nameE: 42, isPartial: true, symbolId: "T:Ns.Partial|asm1",
                metadataJson: """{"isPartial": true}"""),
            MakeDecl(docCommentId: "M:Ns.BodyOnly", assembly: "asm1", kind: IndexedSymbolKind.Method,
                docVersionId: "doc-changed:h1", fullS: 0, fullE: 34, sigS: 0, sigE: 22, bodyS: 23, bodyE: 34,
                nameS: 12, nameE: 20, symbolId: "M:Ns.BodyOnly|asm1",
                metadataJson: """{"signature": "void BodyOnly()"}"""),
            MakeDecl(docCommentId: "M:Ns.SigEdit", assembly: "asm1", kind: IndexedSymbolKind.Method,
                docVersionId: "doc-changed:h1", fullS: 35, fullE: 65, sigS: 35, sigE: 61, bodyS: 62, bodyE: 65,
                nameS: 47, nameE: 54, symbolId: "M:Ns.SigEdit|asm1",
                metadataJson: """{"signature": "void SigEdit(int x)"}"""),
            MakeDecl(docCommentId: "M:Ns.Moved", assembly: "asm1", kind: IndexedSymbolKind.Method,
                docVersionId: "doc-changed:h1", fullS: 66, fullE: 89, sigS: 66, sigE: 85, bodyS: 86, bodyE: 89,
                nameS: 78, nameE: 83, symbolId: "M:Ns.Moved|asm1",
                metadataJson: """{"signature": "void Moved()"}"""),
            MakeDecl(docCommentId: "M:Ns.Removed", assembly: "asm1", kind: IndexedSymbolKind.Method,
                docVersionId: "doc-changed:h1", fullS: 90, fullE: 115, sigS: 90, sigE: 111, bodyS: 112, bodyE: 115,
                nameS: 102, nameE: 109, symbolId: "M:Ns.Removed|asm1",
                metadataJson: """{"signature": "void Removed()"}"""),
            MakeDecl(docCommentId: "T:Ns.Partial", assembly: "asm1", kind: IndexedSymbolKind.Type,
                docVersionId: "doc-changed:h1", fullS: 0, fullE: 34, sigS: 0, sigE: 22, bodyS: 23, bodyE: 34,
                nameS: 12, nameE: 20, isPartial: true, symbolId: "T:Ns.Partial|asm1",
                metadataJson: """{"isPartial": true}""")
        ]);

        store.SaveDeclarations(FastPathToSnapshotId, [
            MakeDecl(docCommentId: "M:Ns.Shared.Keep", assembly: "asm1", kind: IndexedSymbolKind.Method,
                docVersionId: "doc-shared:h1", fullS: 22, fullE: 48, sigS: 22, sigE: 44, bodyS: 45, bodyE: 48,
                nameS: 38, nameE: 42, symbolId: "M:Ns.Shared.Keep|asm1",
                metadataJson: """{"accessibility": "public"}"""),
            MakeDecl(docCommentId: "M:Ns.Shared.Meta", assembly: "asm1", kind: IndexedSymbolKind.Method,
                docVersionId: "doc-shared:h1", fullS: 49, fullE: 75, sigS: 49, sigE: 71, bodyS: 72, bodyE: 75,
                nameS: 65, nameE: 69, symbolId: "M:Ns.Shared.Meta|asm1",
                metadataJson: """{"accessibility": "private"}"""),
            MakeDecl(docCommentId: "T:Ns.Partial", assembly: "asm1", kind: IndexedSymbolKind.Type,
                docVersionId: "doc-shared:h1", fullS: 22, fullE: 48, sigS: 22, sigE: 44, bodyS: 45, bodyE: 48,
                nameS: 38, nameE: 42, isPartial: true, symbolId: "T:Ns.Partial|asm1",
                metadataJson: """{"isPartial": true}"""),
            MakeDecl(docCommentId: "M:Ns.BodyOnly", assembly: "asm1", kind: IndexedSymbolKind.Method,
                docVersionId: "doc-changed:h2", fullS: 0, fullE: 36, sigS: 0, sigE: 22, bodyS: 23, bodyE: 36,
                nameS: 12, nameE: 20, symbolId: "M:Ns.BodyOnly|asm1",
                metadataJson: """{"signature": "void BodyOnly()"}"""),
            MakeDecl(docCommentId: "M:Ns.SigEdit", assembly: "asm1", kind: IndexedSymbolKind.Method,
                docVersionId: "doc-changed:h2", fullS: 37, fullE: 71, sigS: 37, sigE: 67, bodyS: 68, bodyE: 71,
                nameS: 49, nameE: 56, symbolId: "M:Ns.SigEdit|asm1",
                metadataJson: """{"signature": "void SigEdit(ref int x)"}"""),
            MakeDecl(docCommentId: "M:Ns.Added", assembly: "asm1", kind: IndexedSymbolKind.Method,
                docVersionId: "doc-changed:h2", fullS: 72, fullE: 100, sigS: 72, sigE: 96, bodyS: 97, bodyE: 100,
                nameS: 84, nameE: 89, symbolId: "M:Ns.Added|asm1",
                metadataJson: """{"signature": "void Added(int x)"}"""),
            MakeDecl(docCommentId: "T:Ns.Partial", assembly: "asm1", kind: IndexedSymbolKind.Type,
                docVersionId: "doc-changed:h2", fullS: 0, fullE: 36, sigS: 0, sigE: 22, bodyS: 23, bodyE: 36,
                nameS: 12, nameE: 20, isPartial: true, symbolId: "T:Ns.Partial|asm1",
                metadataJson: """{"isPartial": true}"""),
            MakeDecl(docCommentId: "M:Ns.Moved", assembly: "asm1", kind: IndexedSymbolKind.Method,
                docVersionId: "doc-moved:h1", fullS: 0, fullE: 23, sigS: 0, sigE: 19, bodyS: 20, bodyE: 23,
                nameS: 12, nameE: 17, symbolId: "M:Ns.Moved|asm1",
                metadataJson: """{"signature": "void Moved()"}""")
        ]);
    }

    [Fact]
    public void FastPath_ParityWithSlowPath_AcrossSharedAndChangedDocuments()
    {
        using var store = OpenStore();
        SaveFastPathSnapshots(store);
        SaveFastPathDeclarations(store);

        var slowDiffer = MakeDiffer(store, new CountingDeclarationStore(store, fastPathEnabled: false));
        var fastDiffer = MakeDiffer(store, new CountingDeclarationStore(store, fastPathEnabled: true));

        var (slowChanges, slowSkipped) = slowDiffer.ComputeDiff(FastPathFromSnapshotId, FastPathToSnapshotId);
        var (fastChanges, fastSkipped) = fastDiffer.ComputeDiff(FastPathFromSnapshotId, FastPathToSnapshotId);

        Assert.Equal(slowSkipped, fastSkipped);
        Assert.Equal(slowChanges.Count, fastChanges.Count);
        for (var i = 0; i < slowChanges.Count; i++)
        {
            Assert.Equal(slowChanges[i].ChangeType, fastChanges[i].ChangeType);
            Assert.Equal(slowChanges[i].SymbolId, fastChanges[i].SymbolId);
            Assert.Equal(slowChanges[i].DetailJson, fastChanges[i].DetailJson);
        }

        // The fixture covers each required scenario on both paths.
        Assert.Contains(fastChanges, c => c.ChangeType == ChangeType.SymbolAdded && c.SymbolId == "M:Ns.Added|asm1");
        Assert.Contains(fastChanges, c => c.ChangeType == ChangeType.SymbolRemoved && c.SymbolId == "M:Ns.Removed|asm1");
        Assert.Contains(fastChanges, c => c.ChangeType == ChangeType.BodyOnlyChanged && c.SymbolId == "M:Ns.BodyOnly|asm1");
        Assert.Contains(fastChanges, c => c.ChangeType == ChangeType.SignatureChanged && c.SymbolId == "M:Ns.SigEdit|asm1");
        Assert.Contains(fastChanges, c => c.ChangeType == ChangeType.SymbolRelocated && c.SymbolId == "M:Ns.Moved|asm1");
        Assert.Contains(fastChanges, c => c.ChangeType == ChangeType.BodyOnlyChanged && c.SymbolId == "T:Ns.Partial|asm1");
        Assert.Contains(fastChanges, c => c.ChangeType == ChangeType.AccessibilityChanged && c.SymbolId == "M:Ns.Shared.Meta|asm1");
        Assert.DoesNotContain(fastChanges, c => c.SymbolId == "M:Ns.Shared.Keep|asm1");
    }

    [Fact]
    public void FastPath_SkipsSourceAndLocationReads_WhenDeclarationDocumentsAreShared()
    {
        using var store = OpenStore();
        SaveFastPathSnapshots(store);
        SaveFastPathDeclarations(store);

        var countingStore = new CountingDeclarationStore(store, fastPathEnabled: true);
        var differ = MakeDiffer(store, countingStore);

        _ = differ.ComputeDiff(FastPathFromSnapshotId, FastPathToSnapshotId);

        // Keep and Meta live in the unchanged document, so their declaration
        // document-version sets are equal and neither blob read may happen.
        Assert.Equal(0, countingStore.SymbolSourceCalls("M:Ns.Shared.Keep|asm1"));
        Assert.Equal(0, countingStore.DeclarationLocationCalls("M:Ns.Shared.Keep|asm1"));
        Assert.Equal(0, countingStore.SymbolSourceCalls("M:Ns.Shared.Meta|asm1"));
        Assert.Equal(0, countingStore.DeclarationLocationCalls("M:Ns.Shared.Meta|asm1"));

        // Counter sanity: a symbol in the changed document still takes the slow path.
        Assert.True(countingStore.SymbolSourceCalls("M:Ns.BodyOnly|asm1") > 0);
        Assert.True(countingStore.DeclarationLocationCalls("M:Ns.BodyOnly|asm1") > 0);
    }

    /// <summary>
    ///     A changed signature ends the source comparison, so neither body is read. SigEdit's
    ///     signature spans hold "public void SigEdit(int x)" and "public void SigEdit(ref int x)":
    ///     unequal. BodyOnly's signature spans both hold "public void BodyOnly()" and its bodies
    ///     differ ("{ return; }" and "{ return 1; }"), so both bodies are read and compared.
    /// </summary>
    [Fact]
    public void CompareSource_ReadsNoBody_WhenTheSignatureChanged()
    {
        using var store = OpenStore();
        SaveFastPathSnapshots(store);
        SaveFastPathDeclarations(store);

        var countingStore = new CountingDeclarationStore(store, fastPathEnabled: true);
        var differ = MakeDiffer(store, countingStore);

        var (changes, skipped) = differ.ComputeDiff(FastPathFromSnapshotId, FastPathToSnapshotId);

        Assert.Equal(0, countingStore.BodyReads("M:Ns.SigEdit|asm1"));
        var sigEdit = Assert.Single(changes, c => c.SymbolId == "M:Ns.SigEdit|asm1");
        Assert.Equal(ChangeType.SignatureChanged, sigEdit.ChangeType);
        using (var detail = JsonDocument.Parse(sigEdit.DetailJson!))
        {
            Assert.Equal("void SigEdit(int x)", detail.RootElement.GetProperty("before").GetString());
            Assert.Equal("void SigEdit(ref int x)", detail.RootElement.GetProperty("after").GetString());
        }

        Assert.Equal(2, countingStore.BodyReads("M:Ns.BodyOnly|asm1"));
        var bodyOnly = Assert.Single(changes, c => c.SymbolId == "M:Ns.BodyOnly|asm1");
        Assert.Equal(ChangeType.BodyOnlyChanged, bodyOnly.ChangeType);
        Assert.Equal(0, skipped);
    }

    [Fact]
    public void FullDiff_PreloadsSymbolInfo_WithoutPerSymbolCalls()
    {
        using var store = OpenStore();
        SaveFastPathSnapshots(store);
        SaveFastPathDeclarations(store);

        var countingStore = new CountingDeclarationStore(store, fastPathEnabled: true);
        var differ = MakeDiffer(store, countingStore);

        _ = differ.ComputeDiff(FastPathFromSnapshotId, FastPathToSnapshotId);

        Assert.Equal(2, countingStore.SymbolDiffInfoPreloads);
        Assert.Equal(0, countingStore.SymbolInfoCalls);
    }

    [Fact]
    public void ScopedDiff_BelowSymbolInfoThreshold_ReadsPerSymbol_AndMatchesFullDiff()
    {
        using var store = OpenStore();
        SaveFastPathSnapshots(store);
        SaveFastPathDeclarations(store);

        var countingStore = new CountingDeclarationStore(store, fastPathEnabled: true);
        var scopedDiffer = MakeDiffer(store, countingStore);

        // One common symbol: 1 × 13 = 13 < 7 + 7 = 14, so the per-symbol path runs.
        var (scopedChanges, _) = scopedDiffer.ComputeDiff(FastPathFromSnapshotId, FastPathToSnapshotId,
            new HashSet<string> { "M:Ns.SigEdit|asm1" });

        Assert.Equal(0, countingStore.SymbolDiffInfoPreloads);
        Assert.Equal(2, countingStore.SymbolInfoCalls);

        var fullDiffer = MakeDiffer(store);
        var (fullChanges, _) = fullDiffer.ComputeDiff(FastPathFromSnapshotId, FastPathToSnapshotId);

        var scopedSigEdit = scopedChanges.Where(c => c.SymbolId == "M:Ns.SigEdit|asm1").ToList();
        var fullSigEdit = fullChanges.Where(c => c.SymbolId == "M:Ns.SigEdit|asm1").ToList();
        Assert.Equal(fullSigEdit.Count, scopedSigEdit.Count);
        for (var i = 0; i < scopedSigEdit.Count; i++)
        {
            Assert.Equal(fullSigEdit[i].ChangeType, scopedSigEdit[i].ChangeType);
            Assert.Equal(fullSigEdit[i].DetailJson, scopedSigEdit[i].DetailJson);
        }

        Assert.Contains(scopedChanges, c => c.ChangeType == ChangeType.SignatureChanged);
    }

    [Fact]
    public void ScopedDiff_BelowScopedReadThreshold_ReadsScopedDocumentVersionMaps()
    {
        using var store = OpenStore();
        SaveFastPathSnapshots(store);
        SaveFastPathDeclarations(store);

        var countingStore = new CountingDeclarationStore(store, fastPathEnabled: true);
        var differ = MakeDiffer(store, countingStore);

        // One changed symbol: 1 × 8 = 8 < 7 + 7 = 14, so both maps are read scoped.
        var (changes, _) = differ.ComputeDiff(FastPathFromSnapshotId, FastPathToSnapshotId,
            new HashSet<string> { "M:Ns.SigEdit|asm1" });

        Assert.Equal(2, countingStore.DocumentVersionMapScopedLoads);
        Assert.Equal(0, countingStore.DocumentVersionMapFullLoads);
        Assert.Contains(changes, c => c.ChangeType == ChangeType.SignatureChanged && c.SymbolId == "M:Ns.SigEdit|asm1");
    }

    [Fact]
    public void ScopedDiff_AtScopedReadThreshold_LoadsFullMaps_AndMatchesBelowThreshold()
    {
        using var store = OpenStore();
        SaveFastPathSnapshots(store);
        SaveFastPathDeclarations(store);

        var countingStore = new CountingDeclarationStore(store, fastPathEnabled: true);
        var differ = MakeDiffer(store, countingStore);

        // Two changed symbols: 2 × 8 = 16 >= 7 + 7 = 14, so both maps are read in full.
        var symbols = new HashSet<string> { "M:Ns.SigEdit|asm1", "M:Ns.BodyOnly|asm1" };
        var (fullMapChanges, _) = differ.ComputeDiff(FastPathFromSnapshotId, FastPathToSnapshotId, symbols);

        Assert.Equal(2, countingStore.DocumentVersionMapFullLoads);
        Assert.Equal(0, countingStore.DocumentVersionMapScopedLoads);

        // Each symbol on its own is below the threshold, so it reads a scoped map; the
        // scoped read must not change the emitted changes.
        foreach (var symbolId in symbols)
        {
            var (scopedChanges, _) = differ.ComputeDiff(FastPathFromSnapshotId, FastPathToSnapshotId,
                new HashSet<string> { symbolId });
            var expected = fullMapChanges.Where(c => c.SymbolId == symbolId).ToList();
            var actual = scopedChanges.Where(c => c.SymbolId == symbolId).ToList();
            Assert.Equal(expected.Count, actual.Count);
            for (var i = 0; i < expected.Count; i++)
            {
                Assert.Equal(expected[i].ChangeType, actual[i].ChangeType);
                Assert.Equal(expected[i].DetailJson, actual[i].DetailJson);
            }
        }
    }

    [Fact]
    public void ScopedDiff_ReadsOnlyEdgesTouchingChangedSymbols()
    {
        using var store = OpenStore();
        SaveFastPathSnapshots(store);
        SaveFastPathDeclarations(store);

        store.SaveEdges(FastPathFromSnapshotId, [
            new EdgeRecord { SourceSymbolId = "M:Ns.SigEdit|asm1", TargetSymbolId = "M:Ns.Shared.Keep|asm1", Kind = "Calls", Provenance = "compiler_proved" },
            new EdgeRecord { SourceSymbolId = "M:Ns.BodyOnly|asm1", TargetSymbolId = "M:Ns.Shared.Keep|asm1", Kind = "Calls", Provenance = "compiler_proved" }
        ]);
        store.SaveEdges(FastPathToSnapshotId, [
            new EdgeRecord { SourceSymbolId = "M:Ns.SigEdit|asm1", TargetSymbolId = "M:Ns.Shared.Meta|asm1", Kind = "Calls", Provenance = "compiler_proved" },
            new EdgeRecord { SourceSymbolId = "M:Ns.BodyOnly|asm1", TargetSymbolId = "M:Ns.Shared.Meta|asm1", Kind = "Calls", Provenance = "compiler_proved" }
        ]);

        var differ = MakeDiffer(store);
        var (scopedChanges, _) = differ.ComputeDiff(FastPathFromSnapshotId, FastPathToSnapshotId,
            new HashSet<string> { "M:Ns.SigEdit|asm1" });

        var scopedEdgeChanges = scopedChanges
            .Where(c => c.ChangeType is ChangeType.EdgeAdded or ChangeType.EdgeRemoved)
            .ToList();

        var removed = Assert.Single(scopedEdgeChanges, c => c.ChangeType == ChangeType.EdgeRemoved);
        Assert.Equal("M:Ns.SigEdit|asm1", removed.SymbolId);
        Assert.Contains("\"target\":\"M:Ns.Shared.Keep|asm1\"", removed.DetailJson!);

        var added = Assert.Single(scopedEdgeChanges, c => c.ChangeType == ChangeType.EdgeAdded);
        Assert.Equal("M:Ns.SigEdit|asm1", added.SymbolId);
        Assert.Contains("\"target\":\"M:Ns.Shared.Meta|asm1\"", added.DetailJson!);

        Assert.DoesNotContain(scopedEdgeChanges, c => c.SymbolId == "M:Ns.BodyOnly|asm1");

        var fullDiffer = MakeDiffer(store);
        var (fullChanges, _) = fullDiffer.ComputeDiff(FastPathFromSnapshotId, FastPathToSnapshotId);
        var fullEdgeChanges = fullChanges
            .Where(c => c.ChangeType is ChangeType.EdgeAdded or ChangeType.EdgeRemoved)
            .Where(c => c.DetailJson!.Contains("M:Ns.SigEdit|asm1", StringComparison.Ordinal))
            .ToList();

        Assert.Equal(fullEdgeChanges.Count, scopedEdgeChanges.Count);
        for (var i = 0; i < fullEdgeChanges.Count; i++)
        {
            Assert.Equal(fullEdgeChanges[i].ChangeType, scopedEdgeChanges[i].ChangeType);
            Assert.Equal(fullEdgeChanges[i].SymbolId, scopedEdgeChanges[i].SymbolId);
            Assert.Equal(fullEdgeChanges[i].DetailJson, scopedEdgeChanges[i].DetailJson);
        }
    }

    [Fact]
    public void ComputeDiff_HandListedAcrossIntermediateSnapshot_ExactOrderIdsAndSkipped()
    {
        using var store = OpenStore();
        const string a = "snap-hand-a";
        const string b = "snap-hand-b";
        const string c = "snap-hand-c";
        CreateSnapshotWithDocument(store, a);
        CreateSnapshotWithDocument(store, b);
        CreateSnapshotWithDocument(store, c);

        SymbolDeclaration Decl(string snapshotId, string symbolId, string metadataJson, int? sigS = 0, int? sigE = 5) =>
            MakeDecl(docCommentId: SymbolId.Parse(symbolId).DocCommentId, assembly: "asm1", kind: IndexedSymbolKind.Method,
                docVersionId: "doc-" + snapshotId + ":hash1", fullS: 0, fullE: 10, sigS: sigS, sigE: sigE,
                bodyS: 6, bodyE: 10, nameS: 0, nameE: 5, metadataJson: metadataJson, symbolId: symbolId);

        store.SaveDeclarations(a, [
            Decl(a, "M:Ns.Unchanged|asm1", """{"signature":"void Unchanged()"}"""),
            Decl(a, "M:Ns.Edited|asm1", """{"signature":"void Edited(int x)"}"""),
            Decl(a, "M:Ns.Removed|asm1", """{"signature":"void Removed()"}"""),
            Decl(a, "M:Ns.Uncomparable|asm1", """{"signature":"void Uncomparable()"}""")
        ]);
        store.SaveDeclarations(c, [
            Decl(c, "M:Ns.Unchanged|asm1", """{"signature":"void Unchanged()"}"""),
            Decl(c, "M:Ns.Edited|asm1", """{"signature":"void Edited(long x)"}"""),
            Decl(c, "M:Ns.Added|asm1", """{"signature":"void Added()"}"""),
            Decl(c, "M:Ns.Uncomparable|asm1", """{"signature":"void Uncomparable()"}""", sigS: null, sigE: null)
        ]);

        var differ = MakeDiffer(store);
        var (changes, skipped) = differ.ComputeDiff(a, c);

        Assert.Equal(1, skipped);
        Assert.Equal(
            [(ChangeType.SymbolAdded, "M:Ns.Added|asm1"),
             (ChangeType.SignatureChanged, "M:Ns.Edited|asm1"),
             (ChangeType.SymbolRemoved, "M:Ns.Removed|asm1"),
             (ChangeType.ComparisonUnavailable, "M:Ns.Uncomparable|asm1")],
            changes.Select(change => (change.ChangeType, change.SymbolId)).ToList());

        const string editedDetail = """{"before":"void Edited(int x)","after":"void Edited(long x)"}""";
        var edited = Assert.Single(changes, change => change.SymbolId == "M:Ns.Edited|asm1");
        Assert.Equal(editedDetail, edited.DetailJson);
        var payload = JsonSerializer.Serialize(new object?[] { a, c, ChangeType.SignatureChanged, "M:Ns.Edited|asm1", editedDetail, 0 });
        var expectedId = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
        Assert.Equal(expectedId, edited.ChangeId);
    }

    [Theory]
    [InlineData("documentVersions")]
    [InlineData("symbolInfo")]
    [InlineData("source")]
    public void ComputeDiff_CancelledDuringLoadingOrComparing_ThrowsAndCleanRetryMatchesBaseline(string cancelOn)
    {
        using var store = OpenStore();
        SaveFastPathSnapshots(store);
        SaveFastPathDeclarations(store);

        var baselineDiffer = MakeDiffer(store);
        var (baseline, baselineSkipped) = baselineDiffer.ComputeDiff(FastPathFromSnapshotId, FastPathToSnapshotId);
        Assert.NotEmpty(baseline);

        using var cts = new CancellationTokenSource();
        var cancelling = new CancellingDeclarationStore(store, cts, cancelOn);
        var differ = new SemanticDiffer(store, cancelling, store);

        Assert.ThrowsAny<OperationCanceledException>(() =>
            differ.ComputeDiff(FastPathFromSnapshotId, FastPathToSnapshotId, cancellationToken: cts.Token));

        var (retry, retrySkipped) = new SemanticDiffer(store, store, store)
            .ComputeDiff(FastPathFromSnapshotId, FastPathToSnapshotId);
        Assert.Equal(baselineSkipped, retrySkipped);
        Assert.Equal(
            baseline.Select(change => (change.ChangeId, change.ChangeType, change.SymbolId, change.DetailJson)).ToList(),
            retry.Select(change => (change.ChangeId, change.ChangeType, change.SymbolId, change.DetailJson)).ToList());
    }

    [Fact]
    public void ComputeDiff_PreCancelledToken_ThrowsOnBothOverloads()
    {
        using var store = OpenStore();
        SaveFastPathSnapshots(store);
        SaveFastPathDeclarations(store);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var differ = MakeDiffer(store);

        Assert.ThrowsAny<OperationCanceledException>(() =>
            differ.ComputeDiff(FastPathFromSnapshotId, FastPathToSnapshotId, cancellationToken: cts.Token));
        Assert.ThrowsAny<OperationCanceledException>(() =>
            differ.ComputeDiff(FastPathFromSnapshotId, FastPathToSnapshotId,
                new HashSet<string> { "M:Ns.SigEdit|asm1" }, cancellationToken: cts.Token));
    }

    private sealed class CancellingDeclarationStore(IDeclarationStore inner, CancellationTokenSource cts, string cancelOn) : IDeclarationStore
    {
        private void MaybeCancel(string phase)
        {
            if (phase == cancelOn)
                cts.Cancel();
        }

        public Dictionary<string, List<string>> GetDocumentVersionIdsBySymbol(string snapshotId, CancellationToken cancellationToken = default)
        {
            var result = inner.GetDocumentVersionIdsBySymbol(snapshotId, cancellationToken);
            MaybeCancel("documentVersions");
            return result;
        }

        public Dictionary<string, List<string>> GetDocumentVersionIdsBySymbol(string snapshotId, IEnumerable<string> symbolIds, CancellationToken cancellationToken = default)
        {
            var result = inner.GetDocumentVersionIdsBySymbol(snapshotId, symbolIds, cancellationToken);
            MaybeCancel("documentVersions");
            return result;
        }

        public Dictionary<string, SymbolDiffInfo> GetSymbolDiffInfoBySymbol(string snapshotId, CancellationToken cancellationToken = default)
        {
            var result = inner.GetSymbolDiffInfoBySymbol(snapshotId, cancellationToken);
            MaybeCancel("symbolInfo");
            return result;
        }

        public string? GetSymbolSource(string symbolId, string snapshotId, ViewKind viewKind, bool includeGenerated = false)
        {
            var result = inner.GetSymbolSource(symbolId, snapshotId, viewKind, includeGenerated);
            MaybeCancel("source");
            return result;
        }

        public void SaveDeclarations(string snapshotId, IEnumerable<SymbolDeclaration> declarations) =>
            inner.SaveDeclarations(snapshotId, declarations);

        public IndexedSymbolInfo? GetSymbolInfo(string symbolId, string snapshotId) =>
            inner.GetSymbolInfo(symbolId, snapshotId);

        public Dictionary<string, IndexedSymbolInfo> GetSymbolInfos(string snapshotId, IEnumerable<string> symbolIds,
            CancellationToken cancellationToken = default) =>
            inner.GetSymbolInfos(snapshotId, symbolIds, cancellationToken);

        public Dictionary<string, List<(string SymbolId, string AccessorKind)>> GetAccessorsBySymbol(string snapshotId,
            IEnumerable<string> associatedSymbolIds, CancellationToken cancellationToken = default) =>
            inner.GetAccessorsBySymbol(snapshotId, associatedSymbolIds, cancellationToken);

        public Dictionary<string, List<DeclarationPart>> GetDeclarationParts(string snapshotId, IEnumerable<string> symbolIds,
            bool includeGenerated, ViewKind view = ViewKind.Declaration, bool includeContent = false, CancellationToken cancellationToken = default) =>
            inner.GetDeclarationParts(snapshotId, symbolIds, includeGenerated, view, includeContent, cancellationToken);

        public Dictionary<string, DeclarationDocument> GetDeclarationDocuments(string snapshotId,
            IEnumerable<string> documentVersionIds, CancellationToken cancellationToken = default) =>
            inner.GetDeclarationDocuments(snapshotId, documentVersionIds, cancellationToken);

        public Dictionary<string, SnapshotDocumentInfo> LookupSnapshotDocuments(string snapshotId, IEnumerable<string> documentPaths) =>
            inner.LookupSnapshotDocuments(snapshotId, documentPaths);

        public IReadOnlySet<string> GetGeneratedOnlySourceSymbolIds(string snapshotId, IEnumerable<string> symbolIds) =>
            inner.GetGeneratedOnlySourceSymbolIds(snapshotId, symbolIds);

        public string? GetContainingTypeSource(string symbolId, string snapshotId, bool includeGenerated) =>
            inner.GetContainingTypeSource(symbolId, snapshotId, includeGenerated);

        public string? GetSurroundingLines(string symbolId, string snapshotId, int contextLines, bool includeGenerated) =>
            inner.GetSurroundingLines(symbolId, snapshotId, contextLines, includeGenerated);

        public List<DeclarationLocation> GetDeclarationLocations(string symbolId, string snapshotId, bool includeGenerated = false) =>
            inner.GetDeclarationLocations(symbolId, snapshotId, includeGenerated);

        public List<string> GetSymbolIdsByDocumentVersionIds(string snapshotId, IEnumerable<string> documentVersionIds) =>
            inner.GetSymbolIdsByDocumentVersionIds(snapshotId, documentVersionIds);

        public NavigationTarget? NavigateToLocation(string relativePath, int line, string snapshotId, bool includeGenerated = false) =>
            inner.NavigateToLocation(relativePath, line, snapshotId, includeGenerated);
    }

    private sealed class CountingDeclarationStore(IDeclarationStore inner, bool fastPathEnabled) : IDeclarationStore
    {
        private readonly Dictionary<string, int> _declarationLocationCalls = [];
        private readonly Dictionary<string, int> _symbolSourceCalls = [];
        private readonly Dictionary<string, int> _bodyReads = [];

        public int SymbolSourceCalls(string symbolId) => _symbolSourceCalls.GetValueOrDefault(symbolId);
        public int BodyReads(string symbolId) => _bodyReads.GetValueOrDefault(symbolId);
        public int DeclarationLocationCalls(string symbolId) => _declarationLocationCalls.GetValueOrDefault(symbolId);
        public int SymbolInfoCalls { get; private set; }
        public int SymbolDiffInfoPreloads { get; private set; }
        public int DocumentVersionMapFullLoads { get; private set; }
        public int DocumentVersionMapScopedLoads { get; private set; }

        public Dictionary<string, List<string>> GetDocumentVersionIdsBySymbol(string snapshotId, CancellationToken cancellationToken = default)
        {
            DocumentVersionMapFullLoads++;
            return fastPathEnabled
                ? inner.GetDocumentVersionIdsBySymbol(snapshotId, cancellationToken)
                : new Dictionary<string, List<string>>(StringComparer.Ordinal);
        }

        public Dictionary<string, List<string>> GetDocumentVersionIdsBySymbol(string snapshotId, IEnumerable<string> symbolIds, CancellationToken cancellationToken = default)
        {
            DocumentVersionMapScopedLoads++;
            return fastPathEnabled
                ? inner.GetDocumentVersionIdsBySymbol(snapshotId, symbolIds, cancellationToken)
                : new Dictionary<string, List<string>>(StringComparer.Ordinal);
        }

        public Dictionary<string, SymbolDiffInfo> GetSymbolDiffInfoBySymbol(string snapshotId, CancellationToken cancellationToken = default)
        {
            SymbolDiffInfoPreloads++;
            return inner.GetSymbolDiffInfoBySymbol(snapshotId, cancellationToken);
        }

        public void SaveDeclarations(string snapshotId, IEnumerable<SymbolDeclaration> declarations) =>
            inner.SaveDeclarations(snapshotId, declarations);

        public IndexedSymbolInfo? GetSymbolInfo(string symbolId, string snapshotId)
        {
            SymbolInfoCalls++;
            return inner.GetSymbolInfo(symbolId, snapshotId);
        }

        public Dictionary<string, IndexedSymbolInfo> GetSymbolInfos(string snapshotId, IEnumerable<string> symbolIds,
            CancellationToken cancellationToken = default) =>
            inner.GetSymbolInfos(snapshotId, symbolIds, cancellationToken);

        public Dictionary<string, List<(string SymbolId, string AccessorKind)>> GetAccessorsBySymbol(string snapshotId,
            IEnumerable<string> associatedSymbolIds, CancellationToken cancellationToken = default) =>
            inner.GetAccessorsBySymbol(snapshotId, associatedSymbolIds, cancellationToken);

        public Dictionary<string, List<DeclarationPart>> GetDeclarationParts(string snapshotId, IEnumerable<string> symbolIds,
            bool includeGenerated, ViewKind view = ViewKind.Declaration, bool includeContent = false, CancellationToken cancellationToken = default) =>
            inner.GetDeclarationParts(snapshotId, symbolIds, includeGenerated, view, includeContent, cancellationToken);

        public Dictionary<string, DeclarationDocument> GetDeclarationDocuments(string snapshotId,
            IEnumerable<string> documentVersionIds, CancellationToken cancellationToken = default) =>
            inner.GetDeclarationDocuments(snapshotId, documentVersionIds, cancellationToken);

        public Dictionary<string, SnapshotDocumentInfo> LookupSnapshotDocuments(string snapshotId, IEnumerable<string> documentPaths) =>
            inner.LookupSnapshotDocuments(snapshotId, documentPaths);

        public string? GetSymbolSource(string symbolId, string snapshotId, ViewKind viewKind, bool includeGenerated = false)
        {
            _symbolSourceCalls[symbolId] = _symbolSourceCalls.GetValueOrDefault(symbolId) + 1;
            if (viewKind == ViewKind.Body)
                _bodyReads[symbolId] = _bodyReads.GetValueOrDefault(symbolId) + 1;
            return inner.GetSymbolSource(symbolId, snapshotId, viewKind, includeGenerated);
        }

        public IReadOnlySet<string> GetGeneratedOnlySourceSymbolIds(string snapshotId, IEnumerable<string> symbolIds) =>
            inner.GetGeneratedOnlySourceSymbolIds(snapshotId, symbolIds);

        public string? GetContainingTypeSource(string symbolId, string snapshotId, bool includeGenerated) =>
            inner.GetContainingTypeSource(symbolId, snapshotId, includeGenerated);

        public string? GetSurroundingLines(string symbolId, string snapshotId, int contextLines, bool includeGenerated) =>
            inner.GetSurroundingLines(symbolId, snapshotId, contextLines, includeGenerated);

        public List<DeclarationLocation> GetDeclarationLocations(string symbolId, string snapshotId, bool includeGenerated = false)
        {
            _declarationLocationCalls[symbolId] = _declarationLocationCalls.GetValueOrDefault(symbolId) + 1;
            return inner.GetDeclarationLocations(symbolId, snapshotId, includeGenerated);
        }

        public List<string> GetSymbolIdsByDocumentVersionIds(string snapshotId, IEnumerable<string> documentVersionIds) =>
            inner.GetSymbolIdsByDocumentVersionIds(snapshotId, documentVersionIds);

        public NavigationTarget? NavigateToLocation(string relativePath, int line, string snapshotId, bool includeGenerated = false) =>
            inner.NavigateToLocation(relativePath, line, snapshotId, includeGenerated);
    }
}