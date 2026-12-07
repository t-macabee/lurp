using Microsoft.Data.Sqlite;

namespace Lurp.Storage;

internal sealed class DeclarationWriteStore(SqliteConnection connection)
{
    private readonly SqliteConnection _connection = connection ?? throw new ArgumentNullException(nameof(connection));

    /// <summary>
    ///     Writes the declarations in one transaction. Each statement has its own command,
    ///     created once for the batch, so SQLite prepares each statement once and not once per row.
    /// </summary>
    internal void SaveDeclarations(string snapshotId, IEnumerable<SymbolDeclaration> declarations)
    {
        using var transaction = _connection.BeginTransaction();
        try
        {
            using var writer = new DeclarationBatchWriter(_connection, transaction, snapshotId);
            foreach (var decl in declarations) writer.Write(decl);

            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    private sealed class DeclarationBatchWriter : IDisposable
    {
        private readonly SqliteCommand _symbol;
        private readonly SqliteParameter _symbolId;
        private readonly SqliteParameter _symbolDocCommentId;
        private readonly SqliteParameter _symbolAssemblyIdentity;
        private readonly SqliteParameter _symbolKind;

        private readonly SqliteCommand _snapshotSymbol;
        private readonly SqliteParameter _snapshotSymbolId;
        private readonly SqliteParameter _snapshotSymbolFqn;
        private readonly SqliteParameter _snapshotSymbolBareFqn;
        private readonly SqliteParameter _snapshotSymbolMetadataJson;

        private readonly SqliteCommand _targetFramework;
        private readonly SqliteParameter _targetFrameworkSymbolId;
        private readonly SqliteParameter _targetFrameworkTfm;

        private readonly SqliteCommand _declaration;
        private readonly SqliteParameter _declarationSymbolId;
        private readonly SqliteParameter _declarationDocumentVersionId;
        private readonly SqliteParameter _declarationFullStart;
        private readonly SqliteParameter _declarationFullEnd;
        private readonly SqliteParameter _declarationSignatureStart;
        private readonly SqliteParameter _declarationSignatureEnd;
        private readonly SqliteParameter _declarationBodyStart;
        private readonly SqliteParameter _declarationBodyEnd;
        private readonly SqliteParameter _declarationNameStart;
        private readonly SqliteParameter _declarationNameEnd;
        private readonly SqliteParameter _declarationIsPartial;
        private readonly SqliteParameter _declarationIsGenerated;
        private readonly SqliteParameter _declarationGeneratorIdentity;

        private readonly SqliteCommand _link;
        private readonly SqliteParameter _linkSymbolId;
        private readonly SqliteParameter _linkDocumentVersionId;
        private readonly SqliteParameter _linkFullStart;
        private readonly SqliteParameter _linkFullEnd;

        internal DeclarationBatchWriter(SqliteConnection connection, SqliteTransaction transaction, string snapshotId)
        {
            _symbol = Create(connection, transaction, """
                INSERT INTO symbols (symbol_id, doc_comment_id, assembly_identity, kind)
                VALUES (@symbolId, @docCommentId, @assemblyIdentity, @kind)
                ON CONFLICT(symbol_id) DO UPDATE SET
                    doc_comment_id = excluded.doc_comment_id,
                    assembly_identity = excluded.assembly_identity,
                    kind = excluded.kind;
                """);
            _symbolId = _symbol.Parameters.Add("@symbolId", SqliteType.Text);
            _symbolDocCommentId = _symbol.Parameters.Add("@docCommentId", SqliteType.Text);
            _symbolAssemblyIdentity = _symbol.Parameters.Add("@assemblyIdentity", SqliteType.Text);
            _symbolKind = _symbol.Parameters.Add("@kind", SqliteType.Text);

            _snapshotSymbol = Create(connection, transaction, """
                INSERT INTO snapshot_symbols (snapshot_id, symbol_id, fqn, bare_fqn, metadata_json)
                VALUES (@snapshotId, @symbolId, @fqn, @bareFqn, @metadataJson)
                ON CONFLICT(snapshot_id, symbol_id) DO UPDATE SET
                    fqn = excluded.fqn,
                    bare_fqn = excluded.bare_fqn,
                    metadata_json = excluded.metadata_json;
                """);
            _snapshotSymbol.Parameters.AddWithValue("@snapshotId", snapshotId);
            _snapshotSymbolId = _snapshotSymbol.Parameters.Add("@symbolId", SqliteType.Text);
            _snapshotSymbolFqn = _snapshotSymbol.Parameters.Add("@fqn", SqliteType.Text);
            _snapshotSymbolBareFqn = _snapshotSymbol.Parameters.Add("@bareFqn", SqliteType.Text);
            _snapshotSymbolMetadataJson = _snapshotSymbol.Parameters.Add("@metadataJson", SqliteType.Text);

            _targetFramework = Create(connection, transaction, """
                INSERT OR IGNORE INTO symbol_target_frameworks (snapshot_id, symbol_id, tfm)
                VALUES (@snapshotId, @symbolId, @tfm);
                """);
            _targetFramework.Parameters.AddWithValue("@snapshotId", snapshotId);
            _targetFrameworkSymbolId = _targetFramework.Parameters.Add("@symbolId", SqliteType.Text);
            _targetFrameworkTfm = _targetFramework.Parameters.Add("@tfm", SqliteType.Text);

            _declaration = Create(connection, transaction, """
                INSERT INTO declarations (symbol_id, document_version_id,full_start, full_end,signature_start, signature_end,body_start, body_end,name_start, name_end,is_partial,is_generated,generator_identity) VALUES (@symbolId, @documentVersionId,@fullStart, @fullEnd,@signatureStart, @signatureEnd,@bodyStart, @bodyEnd,@nameStart, @nameEnd,@isPartial,@isGenerated,@generatorIdentity)
                ON CONFLICT(symbol_id, document_version_id, COALESCE(full_start, -1), COALESCE(full_end, -1))
                DO UPDATE SET
                    signature_start   = excluded.signature_start,
                    signature_end     = excluded.signature_end,
                    body_start        = excluded.body_start,
                    body_end          = excluded.body_end,
                    name_start        = excluded.name_start,
                    name_end          = excluded.name_end,
                    is_partial        = excluded.is_partial,
                    is_generated      = excluded.is_generated,
                    generator_identity = excluded.generator_identity;
                """);
            _declarationSymbolId = _declaration.Parameters.Add("@symbolId", SqliteType.Text);
            _declarationDocumentVersionId = _declaration.Parameters.Add("@documentVersionId", SqliteType.Text);
            _declarationFullStart = _declaration.Parameters.Add("@fullStart", SqliteType.Integer);
            _declarationFullEnd = _declaration.Parameters.Add("@fullEnd", SqliteType.Integer);
            _declarationSignatureStart = _declaration.Parameters.Add("@signatureStart", SqliteType.Integer);
            _declarationSignatureEnd = _declaration.Parameters.Add("@signatureEnd", SqliteType.Integer);
            _declarationBodyStart = _declaration.Parameters.Add("@bodyStart", SqliteType.Integer);
            _declarationBodyEnd = _declaration.Parameters.Add("@bodyEnd", SqliteType.Integer);
            _declarationNameStart = _declaration.Parameters.Add("@nameStart", SqliteType.Integer);
            _declarationNameEnd = _declaration.Parameters.Add("@nameEnd", SqliteType.Integer);
            _declarationIsPartial = _declaration.Parameters.Add("@isPartial", SqliteType.Integer);
            _declarationIsGenerated = _declaration.Parameters.Add("@isGenerated", SqliteType.Integer);
            _declarationGeneratorIdentity = _declaration.Parameters.Add("@generatorIdentity", SqliteType.Text);

            _link = Create(connection, transaction, """
                INSERT OR IGNORE INTO snapshot_declarations (snapshot_id, declaration_id)
                SELECT @snapshotId, declaration_id
                FROM declarations
                WHERE symbol_id = @symbolId AND document_version_id = @documentVersionId
                  AND COALESCE(full_start, -1) = COALESCE(@fullStart, -1)
                  AND COALESCE(full_end, -1) = COALESCE(@fullEnd, -1);
                """);
            _link.Parameters.AddWithValue("@snapshotId", snapshotId);
            _linkSymbolId = _link.Parameters.Add("@symbolId", SqliteType.Text);
            _linkDocumentVersionId = _link.Parameters.Add("@documentVersionId", SqliteType.Text);
            _linkFullStart = _link.Parameters.Add("@fullStart", SqliteType.Integer);
            _linkFullEnd = _link.Parameters.Add("@fullEnd", SqliteType.Integer);
        }

        internal void Write(SymbolDeclaration decl)
        {
            var symbolId = decl.SymbolId.Value;

            _symbolId.Value = symbolId;
            _symbolDocCommentId.Value = decl.SymbolId.DocCommentId;
            _symbolAssemblyIdentity.Value = decl.SymbolId.AssemblyIdentity;
            _symbolKind.Value = decl.Kind.ToString();
            _symbol.ExecuteNonQuery();

            var fqn = decl.SymbolId.FullyQualifiedName;
            var bareFqn = fqn is null ? null : FqnForms.RemoveTypeParameterLists(fqn);
            _snapshotSymbolId.Value = symbolId;
            _snapshotSymbolFqn.Value = OrNull(fqn);
            _snapshotSymbolBareFqn.Value = OrNull(bareFqn);
            _snapshotSymbolMetadataJson.Value = OrNull(decl.MetadataJson);
            _snapshotSymbol.ExecuteNonQuery();

            _targetFrameworkSymbolId.Value = symbolId;
            _targetFrameworkTfm.Value = decl.TargetFramework;
            _targetFramework.ExecuteNonQuery();

            _declarationSymbolId.Value = symbolId;
            _declarationDocumentVersionId.Value = decl.DocumentVersionId;
            _declarationFullStart.Value = OrNull(decl.FullSpan.Start);
            _declarationFullEnd.Value = OrNull(decl.FullSpan.End);
            _declarationSignatureStart.Value = OrNull(decl.SignatureSpan.Start);
            _declarationSignatureEnd.Value = OrNull(decl.SignatureSpan.End);
            _declarationBodyStart.Value = OrNull(decl.BodySpan.Start);
            _declarationBodyEnd.Value = OrNull(decl.BodySpan.End);
            _declarationNameStart.Value = OrNull(decl.NameSpan.Start);
            _declarationNameEnd.Value = OrNull(decl.NameSpan.End);
            _declarationIsPartial.Value = decl.IsPartial ? 1 : 0;
            _declarationIsGenerated.Value = decl.IsGenerated ? 1 : 0;
            _declarationGeneratorIdentity.Value = OrNull(decl.GeneratorIdentity);
            _declaration.ExecuteNonQuery();

            _linkSymbolId.Value = symbolId;
            _linkDocumentVersionId.Value = decl.DocumentVersionId;
            _linkFullStart.Value = OrNull(decl.FullSpan.Start);
            _linkFullEnd.Value = OrNull(decl.FullSpan.End);
            _link.ExecuteNonQuery();
        }

        public void Dispose()
        {
            _symbol.Dispose();
            _snapshotSymbol.Dispose();
            _targetFramework.Dispose();
            _declaration.Dispose();
            _link.Dispose();
        }

        private static SqliteCommand Create(SqliteConnection connection, SqliteTransaction transaction, string sql)
        {
            var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            return command;
        }

        private static object OrNull(object? value) => value ?? DBNull.Value;
    }
}
