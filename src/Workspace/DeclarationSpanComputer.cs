using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Lurp.Workspace;

internal static class DeclarationSpanComputer
{
    public static (DeclarationSpan Full, DeclarationSpan Signature, DeclarationSpan Body, DeclarationSpan Name)
        ComputeSpans(SyntaxNode node, Utf8OffsetMap offsets)
    {
        var original = node;
        if (node is VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Variables.Count: 1, Parent: BaseFieldDeclarationSyntax field } })
            node = field;

        var fullCharSpan = TextSpan.FromBounds(FindFullStart(node), node.Span.End);
        var fullStart = offsets.ToByteOffset(fullCharSpan.Start);
        var fullEnd = offsets.ToByteOffset(fullCharSpan.End);
        var full = new DeclarationSpan(fullStart, fullEnd);

        var name = ComputeNameSpan(original, offsets, full);
        if (BodyRange(node) is { Length: > 0 } range && node.Span.Contains(range))
        {
            var previous = node.FindToken(range.Start).GetPreviousToken();
            if (previous.Span.End > node.SpanStart && previous.Span.End <= range.Start)
                return (full, new DeclarationSpan(fullStart, offsets.ToByteOffset(previous.Span.End)),
                    SpanFromCharSpan(offsets, range), name);
        }

        return (full, full, new DeclarationSpan(null, null), name);
    }

    private static int FindFullStart(SyntaxNode node)
    {
        var start = node.SpanStart;
        var trivia = node.GetLeadingTrivia();
        TextLineCollection? lines = null;
        for (var i = trivia.Count - 1; i >= 0; i--)
        {
            var item = trivia[i];
            if (item.IsKind(SyntaxKind.WhitespaceTrivia) || item.IsKind(SyntaxKind.EndOfLineTrivia))
                continue;
            if (item.Kind() is not (SyntaxKind.SingleLineCommentTrivia or SyntaxKind.MultiLineCommentTrivia
                or SyntaxKind.SingleLineDocumentationCommentTrivia or SyntaxKind.MultiLineDocumentationCommentTrivia))
                break;

            lines ??= node.SyntaxTree.GetText().Lines;
            // The last character of structured documentation trivia can be the line break.
            if (lines.GetLineFromPosition(start).LineNumber -
                lines.GetLineFromPosition(item.Span.End - 1).LineNumber > 1)
                break;
            // FullSpan, not Span: a documentation comment's leading `///` or `/**` is trivia
            // of the structured trivia node, so Span starts after the marker.
            start = item.FullSpan.Start;
        }

        return start;
    }

    private static DeclarationSpan ComputeNameSpan(SyntaxNode node, Utf8OffsetMap offsets, DeclarationSpan full)
    {
        var idToken = GetIdentifier(node);
        if (idToken != null)
            return SpanFromCharSpan(offsets, idToken.Value.Span);

        var tokens = node.ChildTokens().Where(t => t.IsKind(SyntaxKind.IdentifierToken) || t.IsKind(SyntaxKind.GlobalKeyword)).ToArray();
        if (tokens.Length == 0)
            return full;

        return SpanFromCharSpan(offsets, tokens[0].Span);

        static SyntaxToken? GetIdentifier(SyntaxNode n)
        {
            return n switch
            {
                BaseTypeDeclarationSyntax t => t.Identifier,
                MethodDeclarationSyntax m => m.Identifier,
                ConstructorDeclarationSyntax c => c.Identifier,
                DestructorDeclarationSyntax d => d.Identifier,
                OperatorDeclarationSyntax op => op.OperatorToken,
                ConversionOperatorDeclarationSyntax conversion => conversion.Type.GetFirstToken(),
                AccessorDeclarationSyntax accessor => accessor.Keyword,
                IndexerDeclarationSyntax indexer => indexer.ThisKeyword,
                PropertyDeclarationSyntax p => p.Identifier,
                EventDeclarationSyntax e => e.Identifier,
                VariableDeclaratorSyntax v => v.Identifier,
                EnumMemberDeclarationSyntax em => em.Identifier,
                ParameterListSyntax { Parent: TypeDeclarationSyntax type } => type.Identifier,
                _ => null
            };
        }
    }

    internal static TextSpan? BodyRange(SyntaxNode node)
    {
        if (node is not (BaseTypeDeclarationSyntax or NamespaceDeclarationSyntax) && node.ContainsDiagnostics &&
            node.DescendantTokens().Any(token => token.IsMissing))
            return null;

        return node switch
        {
            ConstructorDeclarationSyntax { Initializer: { } init } ctor =>
                Through(init, ctor.Body ?? (SyntaxNode?)ctor.ExpressionBody),
            BaseMethodDeclarationSyntax method => method.Body?.Span ?? method.ExpressionBody?.Span,
            AccessorDeclarationSyntax accessor => accessor.Body?.Span ?? accessor.ExpressionBody?.Span,
            PropertyDeclarationSyntax { AccessorList: { } list, Initializer: { } value } => Through(list, value),
            BasePropertyDeclarationSyntax { AccessorList: { } list } => list.Span,
            PropertyDeclarationSyntax property => property.ExpressionBody?.Span,
            IndexerDeclarationSyntax indexer => indexer.ExpressionBody?.Span,
            BaseFieldDeclarationSyntax field when field.Declaration.Variables.Count == 1 =>
                field.Declaration.Variables[0].Initializer?.Span,
            VariableDeclaratorSyntax variable => variable.Initializer?.Span,
            EnumMemberDeclarationSyntax member => member.EqualsValue?.Span,
            BaseTypeDeclarationSyntax type => Braces(type.OpenBraceToken, type.CloseBraceToken),
            NamespaceDeclarationSyntax ns => Braces(ns.OpenBraceToken, ns.CloseBraceToken),
            _ => null
        };

        static TextSpan? Through(SyntaxNode first, SyntaxNode? last) =>
            last == null ? null : TextSpan.FromBounds(first.SpanStart, last.Span.End);

        static TextSpan? Braces(SyntaxToken open, SyntaxToken close) =>
            open.Span.Length > 0 && close.Span.Length > 0 ? TextSpan.FromBounds(open.SpanStart, close.Span.End) : null;
    }

    private static DeclarationSpan SpanFromCharSpan(Utf8OffsetMap offsets, TextSpan charSpan)
    {
        return new DeclarationSpan(offsets.ToByteOffset(charSpan.Start), offsets.ToByteOffset(charSpan.End));
    }

    /// <summary>
    ///     Declaration spans are UTF-8 byte offsets. Indexing stores every document as UTF-8, so any other
    ///     encoding is a defect: it would give silently wrong offsets.
    /// </summary>
    public static void RequireUtf8(string encoding, string documentPath)
    {
        if (!string.Equals(encoding, "utf-8", StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"Document '{documentPath}' has stored encoding '{encoding}'. Declaration spans require 'utf-8'.");
    }
}
