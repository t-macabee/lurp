using System.Globalization;
using System.Text.Json;
using Lurp.Handlers;
using Lurp.Mcp;
using Lurp.Mcp.Tools;
using Lurp.Storage;
using ModelContextProtocol;

namespace Lurp.Tests.Mcp;

public sealed class McpAnnotationsTests : IntegrationTestBase
{
    private async Task<string> IndexInitialAsync()
    {
        return await IndexFullAsync("AnnoProj", new Dictionary<string, string>
        {
            ["Models.cs"] = """
                namespace AnnoProj {
                    public class Foo {
                        public void Bar() {}
                    }
                }
                """
        });
    }

    private async Task<string> IndexSecondAsync()
    {
        WriteFile("AnnoProj", "Models.cs", """
            namespace AnnoProj {
                public class Foo {
                    public void Bar() {}
                    public void Baz() {}
                }
            }
            """);
        return await RunIncrementalIndexAsync();
    }

    private McpSessionContext CreateSession() => McpSessionContext.Create([$"--solution={SolutionPath}", $"--output-dir={Path.GetDirectoryName(DbPath)!}"]);

    [Fact]
    public async Task GetAnnotations_ReadIsolation_PerSnapshot()
    {
        var snap1 = await IndexInitialAsync();
        string stableId;
        using (var store = OpenStore(DbPath))
        {
            stableId = store.GetSymbolIdsInSnapshot(snap1).First(id => {
                var info = store.GetSymbolInfo(id, snap1);
                return info != null && info.FullyQualifiedName != null && info.FullyQualifiedName.Contains("AnnoProj.Foo") && info.Kind == IndexedSymbolKind.Type;
            });
            store.SaveAnnotations(snap1, new[] { new AnnotationRecord(stableId, "note", "value1") });
        }
        var snap2 = await IndexSecondAsync();
        await using var session = CreateSession();
        var tool = new AnnotationsTool(session);

        using (var store = OpenStore(DbPath))
        {
            Assert.Single(store.GetAnnotations(snap1, stableId));
            Assert.Single(store.GetAnnotations(snap2, stableId));
            Assert.Equal("value1", store.GetAnnotations(snap2, stableId)[0].Value);
        }

        var json = McpToolText.Of(tool.LurpGetAnnotations(symbol: stableId));
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(snap2, doc.RootElement.GetProperty("snapshot_id").GetString());
        Assert.Equal(1, doc.RootElement.GetProperty("annotations").GetArrayLength());

        using (var store = OpenStore(DbPath))
            store.SaveAnnotations(snap2, new[] { new AnnotationRecord(stableId, "note", "value2") });
        using (var store = OpenStore(DbPath))
        {
            Assert.Single(store.GetAnnotations(snap1, stableId));
            Assert.Equal(2, store.GetAnnotations(snap2, stableId).Count);
        }
        await using var session2 = CreateSession();
        var tool2 = new AnnotationsTool(session2);
        var json2 = McpToolText.Of(tool2.LurpGetAnnotations(symbol: stableId));
        using var doc2 = JsonDocument.Parse(json2);
        Assert.Equal(2, doc2.RootElement.GetProperty("annotations").GetArrayLength());
    }

    [Fact]
    public async Task GetAnnotations_ThreeForms_AndSnapshotMismatch()
    {
        var snap = await IndexInitialAsync();
        string stableId, stableFqn, stableDocId;
        using (var store = OpenStore(DbPath))
        {
            stableId = store.GetSymbolIdsInSnapshot(snap).First(id => {
                var info = store.GetSymbolInfo(id, snap);
                return info != null && info.FullyQualifiedName != null && info.FullyQualifiedName.Contains("AnnoProj.Foo") && info.Kind == IndexedSymbolKind.Type;
            });
            var info = store.GetSymbolInfo(stableId, snap)!;
            stableFqn = info.FullyQualifiedName!;
            stableDocId = stableId.Split('|')[0];
            store.SaveAnnotations(snap, new[] { new AnnotationRecord(stableId, "note", "v") });
        }
        await using var session = CreateSession();
        var tool = new AnnotationsTool(session);
        var jsonPipe = McpToolText.Of(tool.LurpGetAnnotations(symbol: stableId));
        var jsonDoc = McpToolText.Of(tool.LurpGetAnnotations(symbol: stableDocId));
        var jsonFqn = McpToolText.Of(tool.LurpGetAnnotations(symbol: stableFqn));
        using var dPipe = JsonDocument.Parse(jsonPipe);
        using var dDoc = JsonDocument.Parse(jsonDoc);
        using var dFqn = JsonDocument.Parse(jsonFqn);
        Assert.Equal(dPipe.RootElement.GetProperty("annotations").GetArrayLength(), dDoc.RootElement.GetProperty("annotations").GetArrayLength());
        Assert.Equal(dPipe.RootElement.GetProperty("annotations").GetArrayLength(), dFqn.RootElement.GetProperty("annotations").GetArrayLength());

        var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpGetAnnotations(symbol: stableId, snapshot_id: "mismatch")));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
    }

    // ── Gap 2: document / kind / pagination ───────────────────────────

    [Fact]
    public async Task Annotations_DocumentFilter_ReturnsOnlyMatchingPath()
    {
        await IndexInitialAsync();
        string stableId;
        string docPath = "src/AnnoProj/Models.cs";
        // Create a second document to have another path
        WriteFile("AnnoProj", "Other.cs", "namespace AnnoProj { public class Other { public void M() {} } }");
        var snap2 = await RunFullIndexNoDeleteAsync(DbPath);
        using (var store = OpenStore(DbPath))
        {
            stableId = HandlerBootstrap.ResolveSymbolArg(store, "AnnoProj.Foo", snap2);
            var otherId = HandlerBootstrap.ResolveSymbolArg(store, "AnnoProj.Other", snap2);
            // Save annotations on Foo (in Models.cs) and Other (in Other.cs)
            store.SaveAnnotations(snap2, new[] {
                new AnnotationRecord(stableId, "note", "v1", "src/AnnoProj/Models.cs"),
                new AnnotationRecord(otherId, "note", "v2", "src/AnnoProj/Other.cs"),
                new AnnotationRecord(otherId, "note", "v3", null)
            });
        }
        await using var session = CreateSession();
        var tool = new AnnotationsTool(session);
        var json = McpToolText.Of(tool.LurpGetAnnotations(document: docPath));
        using var doc = JsonDocument.Parse(json);
        var arr = doc.RootElement.GetProperty("annotations");
        Assert.Equal(1, arr.GetArrayLength());
        Assert.Equal("src/AnnoProj/Models.cs", arr[0].GetProperty("document_path").GetString());
        Assert.Equal("v1", arr[0].GetProperty("value").GetString());
    }

    [Fact]
    public async Task Annotations_DocumentFilter_EmptyButValid_ReturnsEmptyNotError()
    {
        await IndexInitialAsync();
        WriteFile("AnnoProj", "Empty.cs", "namespace AnnoProj { public class Empty { } }");
        await RunFullIndexNoDeleteAsync(DbPath);
        await using var session = CreateSession();
        var tool = new AnnotationsTool(session);
        var json = McpToolText.Of(tool.LurpGetAnnotations(document: "src/AnnoProj/Empty.cs"));
        using var doc = JsonDocument.Parse(json);
        var arr = doc.RootElement.GetProperty("annotations");
        Assert.Equal(0, arr.GetArrayLength());
        Assert.Equal(0, doc.RootElement.GetProperty("page").GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task Annotations_DocumentNotInSnapshot_ThrowsInvalidParams()
    {
        await IndexInitialAsync();
        await using var session = CreateSession();
        var tool = new AnnotationsTool(session);
        var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpGetAnnotations(document: "NotExist/Fake.cs")));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
        Assert.Contains("not found", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Annotations_DocumentFilter_BackslashAndOtherSnapshotPath()
    {
        var snap1 = await IndexInitialAsync();
        string stableId;
        using (var store = OpenStore(DbPath))
        {
            stableId = HandlerBootstrap.ResolveSymbolArg(store, "AnnoProj.Foo", snap1);
            store.SaveAnnotations(snap1, new[] { new AnnotationRecord(stableId, "note", "v1", "src/AnnoProj/Models.cs") });
        }
        WriteFile("AnnoProj", "Second.cs", "namespace AnnoProj { public class Second { } }");
        var snap2 = await RunFullIndexNoDeleteAsync(DbPath);
        Assert.NotEqual(snap1, snap2);
        using (var store = OpenStore(DbPath))
        {
            var snap1Docs = store.GetDocumentVersionIdsByPath(snap1).Keys.ToList();
            var snap2Docs = store.GetDocumentVersionIdsByPath(snap2).Keys.ToList();
            Assert.Contains("src/AnnoProj/Models.cs", snap1Docs);
            Assert.DoesNotContain("src/AnnoProj/Second.cs", snap1Docs);
            Assert.Contains("src/AnnoProj/Models.cs", snap2Docs);
            Assert.Contains("src/AnnoProj/Second.cs", snap2Docs);
            store.SetPinnedSnapshot(snap1);
        }
        await using var session = CreateSession();
        var tool = new AnnotationsTool(session);

        var json = McpToolText.Of(tool.LurpGetAnnotations(document: "src/AnnoProj/Models.cs"));
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(snap1, doc.RootElement.GetProperty("snapshot_id").GetString());
        Assert.Equal(1, doc.RootElement.GetProperty("page").GetProperty("total").GetInt32());
        Assert.Equal("v1", doc.RootElement.GetProperty("annotations")[0].GetProperty("value").GetString());

        var jsonBackslash = McpToolText.Of(tool.LurpGetAnnotations(document: @"src\AnnoProj\Models.cs"));
        using var docBackslash = JsonDocument.Parse(jsonBackslash);
        Assert.Equal(snap1, docBackslash.RootElement.GetProperty("snapshot_id").GetString());
        Assert.Equal("src/AnnoProj/Models.cs", docBackslash.RootElement.GetProperty("document").GetString());
        Assert.Equal(1, docBackslash.RootElement.GetProperty("page").GetProperty("total").GetInt32());
        Assert.Equal("v1", docBackslash.RootElement.GetProperty("annotations")[0].GetProperty("value").GetString());

        var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpGetAnnotations(document: "src/AnnoProj/Second.cs")));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
        Assert.Contains("src/AnnoProj/Second.cs", ex.Message, StringComparison.Ordinal);
        Assert.Contains(snap1, ex.Message, StringComparison.Ordinal);

        var exBackslash = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpGetAnnotations(document: @"src\AnnoProj\Second.cs")));
        Assert.Equal(McpErrorCode.InvalidParams, exBackslash.ErrorCode);
        Assert.Contains("src/AnnoProj/Second.cs", exBackslash.Message, StringComparison.Ordinal);
        Assert.Contains(snap1, exBackslash.Message, StringComparison.Ordinal);

        var jsonAll = McpToolText.Of(tool.LurpGetAnnotations());
        using var docAll = JsonDocument.Parse(jsonAll);
        Assert.Equal(snap1, docAll.RootElement.GetProperty("snapshot_id").GetString());
        Assert.Equal(1, docAll.RootElement.GetProperty("page").GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task Annotations_DocumentFilter_LargeSnapshot_BuildsNoDocumentMap()
    {
        var snap = await IndexInitialAsync();
        const int bulkCount = 4000;
        using (var connection = OpenDbConnection())
        using (var transaction = connection.BeginTransaction())
        {
            using var docCmd = connection.CreateCommand();
            docCmd.Transaction = transaction;
            docCmd.CommandText = "INSERT INTO documents (document_id, relative_path) VALUES (@did, @path);";
            var docId = docCmd.Parameters.AddWithValue("@did", "");
            var docPath = docCmd.Parameters.AddWithValue("@path", "");

            using var verCmd = connection.CreateCommand();
            verCmd.Transaction = transaction;
            verCmd.CommandText = """
                INSERT INTO document_versions (document_version_id, document_id, content_hash, content, encoding, byte_count, line_starts, is_generated, origin)
                VALUES (@vid, @did, @hash, @content, 'utf-8', @bc, NULL, 1, 'generator');
                """;
            var verId = verCmd.Parameters.AddWithValue("@vid", "");
            var verDocId = verCmd.Parameters.AddWithValue("@did", "");
            var hash = verCmd.Parameters.AddWithValue("@hash", "");
            verCmd.Parameters.AddWithValue("@content", Array.Empty<byte>());
            verCmd.Parameters.AddWithValue("@bc", 0);

            using var linkCmd = connection.CreateCommand();
            linkCmd.Transaction = transaction;
            linkCmd.CommandText = "INSERT INTO snapshot_documents (snapshot_id, document_version_id) VALUES (@sid, @vid);";
            linkCmd.Parameters.AddWithValue("@sid", snap);
            var linkVer = linkCmd.Parameters.AddWithValue("@vid", "");

            for (var i = 0; i < bulkCount; i++)
            {
                var suffix = i.ToString("D5", CultureInfo.InvariantCulture);
                docId.Value = $"bulk-doc-{suffix}";
                docPath.Value = $"src/AnnoProj/Bulk{suffix}.cs";
                docCmd.ExecuteNonQuery();
                verId.Value = $"bulk-ver-{suffix}";
                verDocId.Value = docId.Value;
                hash.Value = $"bulkhash{suffix}";
                verCmd.ExecuteNonQuery();
                linkVer.Value = verId.Value;
                linkCmd.ExecuteNonQuery();
            }
            transaction.Commit();
        }

        using (var store = OpenStore(DbPath))
        {
            var docs = store.GetDocumentVersionIdsByPath(snap);
            Assert.True(docs.Count > bulkCount, $"snapshot documents: {docs.Count}");
            Assert.Contains("src/AnnoProj/Models.cs", docs.Keys);
            Assert.Contains("src/AnnoProj/Bulk00000.cs", docs.Keys);
            Assert.Contains("src/AnnoProj/Bulk03999.cs", docs.Keys);
        }

        await using var session = CreateSession();
        var tool = new AnnotationsTool(session);

        var warmupFiltered = McpToolText.Of(tool.LurpGetAnnotations(document: "src/AnnoProj/Models.cs"));
        using var warmupDoc = JsonDocument.Parse(warmupFiltered);
        Assert.Equal(0, warmupDoc.RootElement.GetProperty("page").GetProperty("total").GetInt32());

        var warmupBulk = McpToolText.Of(tool.LurpGetAnnotations(document: "src/AnnoProj/Bulk03999.cs"));
        using var warmupBulkDoc = JsonDocument.Parse(warmupBulk);
        Assert.Equal(0, warmupBulkDoc.RootElement.GetProperty("page").GetProperty("total").GetInt32());

        _ = tool.LurpGetAnnotations();

        var filteredAllocated = AllocationProbe.Measure(() => McpToolText.Of(tool.LurpGetAnnotations(document: "src/AnnoProj/Models.cs")));
        Assert.True(filteredAllocated < 300_000, $"allocated bytes for a filtered annotations call over {bulkCount} extra documents: {filteredAllocated}");

        var unfilteredAllocated = AllocationProbe.Measure(() => McpToolText.Of(tool.LurpGetAnnotations()));
        Assert.True(unfilteredAllocated < 300_000, $"allocated bytes for an unfiltered annotations call over {bulkCount} extra documents: {unfilteredAllocated}");
    }

    [Fact]
    public async Task Annotations_SymbolAndDocument_MutuallyExclusive_ThrowsInvalidParams()
    {
        var snap = await IndexInitialAsync();
        string stableId;
        using (var store = OpenStore(DbPath))
        {
            stableId = store.GetSymbolIdsInSnapshot(snap).First();
        }
        await using var session = CreateSession();
        var tool = new AnnotationsTool(session);
        var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpGetAnnotations(symbol: stableId, document: "AnnoProj/Models.cs")));
        Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
        Assert.Contains("mutually exclusive", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Annotations_KindFilter_NarrowsToKindOnly()
    {
        var snap = await IndexInitialAsync();
        string stableId;
        using (var store = OpenStore(DbPath))
        {
            stableId = store.GetSymbolIdsInSnapshot(snap).First();
            store.SaveAnnotations(snap, new[] {
                new AnnotationRecord(stableId, "note", "n1"),
                new AnnotationRecord(stableId, "todo", "t1"),
                new AnnotationRecord(stableId, "note", "n2")
            });
        }
        await using var session = CreateSession();
        var tool = new AnnotationsTool(session);
        var json = McpToolText.Of(tool.LurpGetAnnotations(kind: "note"));
        using var doc = JsonDocument.Parse(json);
        var arr = doc.RootElement.GetProperty("annotations");
        Assert.Equal(2, arr.GetArrayLength());
        foreach (var el in arr.EnumerateArray())
            Assert.Equal("note", el.GetProperty("kind").GetString());
        // Without the kind filter the todo comes back as well.
        var jsonAll = McpToolText.Of(tool.LurpGetAnnotations());
        using var docAll = JsonDocument.Parse(jsonAll);
        Assert.Equal(3, docAll.RootElement.GetProperty("page").GetProperty("total").GetInt32());
        Assert.Equal(3, docAll.RootElement.GetProperty("annotations").GetArrayLength());
    }

    [Fact]
    public async Task Annotations_WholeSnapshot_ReturnsAllRespectingLimit()
    {
        var snap = await IndexInitialAsync();
        string stableId;
        using (var store = OpenStore(DbPath))
        {
            stableId = store.GetSymbolIdsInSnapshot(snap).First();
            var recs = Enumerable.Range(0, 5).Select(i => new AnnotationRecord(stableId, "note", $"v{i}")).ToArray();
            store.SaveAnnotations(snap, recs);
        }
        await using var session = CreateSession();
        var tool = new AnnotationsTool(session);
        var json = McpToolText.Of(tool.LurpGetAnnotations(limit: 10));
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(5, doc.RootElement.GetProperty("annotations").GetArrayLength());
        Assert.Equal(5, doc.RootElement.GetProperty("page").GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task Annotations_Pagination_WalkEqualsWhole()
    {
        var snap = await IndexInitialAsync();
        string stableId;
        using (var store = OpenStore(DbPath))
        {
            stableId = store.GetSymbolIdsInSnapshot(snap).First();
            var recs = Enumerable.Range(0, 5).Select(i => new AnnotationRecord(stableId, "note", $"v{i}")).ToArray();
            store.SaveAnnotations(snap, recs);
        }
        await using var session = CreateSession();
        var tool = new AnnotationsTool(session);

        var fullJson = McpToolText.Of(tool.LurpGetAnnotations(limit: 10));
        using var fullDoc = JsonDocument.Parse(fullJson);
        var fullValues = fullDoc.RootElement.GetProperty("annotations").EnumerateArray().Select(e => e.GetProperty("value").GetString()!).ToList();
        var total = fullDoc.RootElement.GetProperty("page").GetProperty("total").GetInt32();

        var collected = new List<string>();
        string? cursor = null;
        int pages = 0;
        do
        {
            var json = McpToolText.Of(tool.LurpGetAnnotations(limit: 2, cursor: cursor));
            using var doc = JsonDocument.Parse(json);
            foreach (var el in doc.RootElement.GetProperty("annotations").EnumerateArray())
                collected.Add(el.GetProperty("value").GetString()!);
            cursor = doc.RootElement.GetProperty("page").GetProperty("next_cursor").GetString();
            Assert.Equal(total, doc.RootElement.GetProperty("page").GetProperty("total").GetInt32());
            pages++;
            if (pages > 10) break;
        } while (!string.IsNullOrEmpty(cursor));

        Assert.Equal(fullValues, collected);
        Assert.Equal(collected.Count, collected.Distinct().Count());
    }

    [Fact]
    public async Task Annotations_CursorFingerprintMismatch_ThrowsInvalidParams()
    {
        var snap = await IndexInitialAsync();
        string stableId;
        using (var store = OpenStore(DbPath))
        {
            stableId = store.GetSymbolIdsInSnapshot(snap).First();
            var recs = Enumerable.Range(0, 4).Select(i => new AnnotationRecord(stableId, "note", $"v{i}")).ToArray();
            store.SaveAnnotations(snap, recs);
            // Also add a todo kind to have alternative fingerprint
            store.SaveAnnotations(snap, new[] { new AnnotationRecord(stableId, "todo", "t1") });
        }
        await using var session = CreateSession();
        var tool = new AnnotationsTool(session);
        var json = McpToolText.Of(tool.LurpGetAnnotations(limit: 1, kind: "note"));
        using var doc = JsonDocument.Parse(json);
        var cursor = doc.RootElement.GetProperty("page").GetProperty("next_cursor").GetString();
        if (!string.IsNullOrEmpty(cursor))
        {
            var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpGetAnnotations(limit: 1, kind: "todo", cursor: cursor)));
            Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
            Assert.Contains("Cursor does not match", ex.Message);
        }
        else
        {
            // If no cursor (not enough data), test symbol mismatch instead
            var json2 = McpToolText.Of(tool.LurpGetAnnotations(symbol: stableId, limit: 1));
            using var doc2 = JsonDocument.Parse(json2);
            var cursor2 = doc2.RootElement.GetProperty("page").GetProperty("next_cursor").GetString();
            if (!string.IsNullOrEmpty(cursor2))
            {
                var ex = Assert.Throws<McpProtocolException>(() => McpToolText.Of(tool.LurpGetAnnotations(limit: 1, cursor: cursor2)));
                Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
            }
        }
    }

    [Fact]
    public async Task Annotations_NullDocumentPath_IncludedForDeclaredDocumentOnly()
    {
        var snap = await IndexFullAsync("AnnoProj", new Dictionary<string, string>
        {
            ["Models.cs"] = """
                namespace AnnoProj {
                    public class Foo {
                        public void Bar() {}
                    }
                }
                """,
            ["Other.cs"] = """
                namespace AnnoProj {
                    public class Baz { }
                }
                """
        });

        string fooId;
        string bazId;
        using (var store = OpenStore(DbPath))
        {
            fooId = HandlerBootstrap.ResolveSymbolArg(store, "AnnoProj.Foo", snap);
            bazId = HandlerBootstrap.ResolveSymbolArg(store, "AnnoProj.Baz", snap);
            store.SaveUserAnnotation(snap, fooId, "note", "in-models");
            store.SaveUserAnnotation(snap, bazId, "note", "in-other");
        }

        await using var session = CreateSession();
        var tool = new AnnotationsTool(session);

        // Document filter sees NULL-path annotations for symbols declared in Models.cs and excludes Other.cs
        var jsonDoc = McpToolText.Of(tool.LurpGetAnnotations(document: "src/AnnoProj/Models.cs"));
        using var docDoc = JsonDocument.Parse(jsonDoc);
        var docValues = docDoc.RootElement.GetProperty("annotations").EnumerateArray()
            .Select(e => e.GetProperty("value").GetString())
            .ToList();
        Assert.Equal(["in-models"], docValues);

        // Whole snapshot sees both
        var jsonAll = McpToolText.Of(tool.LurpGetAnnotations());
        using var docAll = JsonDocument.Parse(jsonAll);
        var allValues = docAll.RootElement.GetProperty("annotations").EnumerateArray()
            .Select(e => e.GetProperty("value").GetString())
            .ToList();
        Assert.Contains("in-models", allValues);
        Assert.Contains("in-other", allValues);

        // Symbol filter sees the symbol's NULL-path annotation
        var jsonSym = McpToolText.Of(tool.LurpGetAnnotations(symbol: fooId));
        using var docSym = JsonDocument.Parse(jsonSym);
        Assert.Contains(docSym.RootElement.GetProperty("annotations").EnumerateArray(), e => e.GetProperty("value").GetString() == "in-models");
    }

    [Fact]
    public void Annotate_Gated_ReadOnly()
    {
        var tools = typeof(McpServeHandler).Assembly.GetTypes()
            .Where(t => t.GetCustomAttributes(typeof(ModelContextProtocol.Server.McpServerToolTypeAttribute), false).Length > 0)
            .SelectMany(t => t.GetMethods())
            .Where(m => m.GetCustomAttributes(typeof(ModelContextProtocol.Server.McpServerToolAttribute), false).Length > 0)
            .Select(m => ((ModelContextProtocol.Server.McpServerToolAttribute)m.GetCustomAttributes(typeof(ModelContextProtocol.Server.McpServerToolAttribute), false)[0]).Name)
            .ToList();
        Assert.Contains("lurp_get_annotations", tools);
        Assert.DoesNotContain("lurp_annotate", tools);
    }
}
