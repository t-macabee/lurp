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
        var fullCharSpan = TextSpan.FromBounds(FindFullStart(node), node.Span.End);
        var fullStart = offsets.ToByteOffset(fullCharSpan.Start);
        var fullEnd = offsets.ToByteOffset(fullCharSpan.End);
        var full = new DeclarationSpan(fullStart, fullEnd);

        var name = ComputeNameSpan(node, offsets, full);
        var (body, signatureCharEnd) = ComputeBodyAndSignatureEnd(node, offsets, fullCharSpan);
        var signature = new DeclarationSpan(fullStart, offsets.ToByteOffset(signatureCharEnd));

        return (full, signature, body, name);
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
                PropertyDeclarationSyntax p => p.Identifier,
                EventDeclarationSyntax e => e.Identifier,
                VariableDeclaratorSyntax v => v.Identifier,
                EnumMemberDeclarationSyntax em => em.Identifier,
                ParameterListSyntax { Parent: TypeDeclarationSyntax type } => type.Identifier,
                _ => null
            };
        }
    }

    private static (DeclarationSpan Body, int SignatureCharEnd) ComputeBodyAndSignatureEnd(SyntaxNode node, Utf8OffsetMap offsets, TextSpan fullCharSpan)
    {
        (TextSpan Span, SyntaxToken StartToken)? body = node switch
        {
            MethodDeclarationSyntax { Body: { } block } => (block.Span, block.OpenBraceToken),
            MethodDeclarationSyntax { ExpressionBody: { } expression } => (expression.Span, expression.ArrowToken),
            PropertyDeclarationSyntax { AccessorList: null, ExpressionBody: { } expression } => (expression.Span, expression.ArrowToken),
            BaseTypeDeclarationSyntax type when IsPresent(type.OpenBraceToken) =>
                (TextSpan.FromBounds(type.OpenBraceToken.SpanStart, type.CloseBraceToken.Span.End), type.OpenBraceToken),
            NamespaceDeclarationSyntax ns when IsPresent(ns.OpenBraceToken) =>
                (TextSpan.FromBounds(ns.OpenBraceToken.SpanStart, ns.CloseBraceToken.Span.End), ns.OpenBraceToken),
            _ => null
        };

        if (body is not { } sourceBody)
            return (new DeclarationSpan(null, null), fullCharSpan.End);

        var lastSignatureToken = sourceBody.StartToken.GetPreviousToken();
        var signatureEnd = lastSignatureToken.Span.End;
        if (signatureEnd <= node.SpanStart)
            signatureEnd = fullCharSpan.End;

        return (SpanFromCharSpan(offsets, sourceBody.Span), signatureEnd);

        static bool IsPresent(SyntaxToken token) => !token.IsMissing && !token.IsKind(SyntaxKind.None);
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
