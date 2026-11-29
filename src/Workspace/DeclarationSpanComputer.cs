using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using System.Text;

namespace Lurp.Workspace;

internal static class DeclarationSpanComputer
{
    public static (DeclarationSpan Full, DeclarationSpan Signature, DeclarationSpan Body, DeclarationSpan Name)
        ComputeSpans(SyntaxNode node, string sourceText, Encoding encoding)
    {
        var fullCharSpan = TextSpan.FromBounds(FindFullStart(node), node.Span.End);
        var fullStart = CharOffsetToByteOffset(sourceText, fullCharSpan.Start, encoding);
        var fullEnd = CharOffsetToByteOffset(sourceText, fullCharSpan.End, encoding);
        var full = new DeclarationSpan(fullStart, fullEnd);

        var name = ComputeNameSpan(node, sourceText, encoding, full);
        var (body, signatureCharEnd) = ComputeBodyAndSignatureEnd(node, sourceText, encoding, fullCharSpan);
        var signature = new DeclarationSpan(fullStart, CharOffsetToByteOffset(sourceText, signatureCharEnd, encoding));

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

    private static DeclarationSpan ComputeNameSpan(SyntaxNode node, string sourceText, Encoding encoding, DeclarationSpan full)
    {
        var idToken = GetIdentifier(node);
        if (idToken != null)
        {
            var idStart = CharOffsetToByteOffset(sourceText, idToken.Value.SpanStart, encoding);
            var idEnd = CharOffsetToByteOffset(sourceText, idToken.Value.Span.End, encoding);
            return new DeclarationSpan(idStart, idEnd);
        }

        var tokens = node.ChildTokens().Where(t => t.IsKind(SyntaxKind.IdentifierToken) || t.IsKind(SyntaxKind.GlobalKeyword)).ToArray();
        if (tokens.Length == 0)
            return full;

        var firstId = tokens[0];
        return new DeclarationSpan(CharOffsetToByteOffset(sourceText, firstId.SpanStart, encoding),
            CharOffsetToByteOffset(sourceText, firstId.Span.End, encoding));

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

    private static (DeclarationSpan Body, int SignatureCharEnd) ComputeBodyAndSignatureEnd(SyntaxNode node, string sourceText, Encoding encoding, TextSpan fullCharSpan)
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

        return (SpanFromCharSpan(sourceText, sourceBody.Span, encoding), signatureEnd);

        static bool IsPresent(SyntaxToken token) => !token.IsMissing && !token.IsKind(SyntaxKind.None);
    }

    private static DeclarationSpan SpanFromCharSpan(string sourceText, TextSpan charSpan, Encoding encoding)
    {
        return new DeclarationSpan(CharOffsetToByteOffset(sourceText, charSpan.Start, encoding),
            CharOffsetToByteOffset(sourceText, charSpan.End, encoding));
    }

    public static int CharOffsetToByteOffset(string text, int charOffset, Encoding encoding)
    {
        if (charOffset <= 0)
            return 0;
        if (charOffset >= text.Length)
            return encoding.GetByteCount(text);

        return encoding.GetByteCount(text.AsSpan(0, charOffset));
    }

    public static Encoding GetEncoding(string encodingName)
    {
        return encodingName?.ToLowerInvariant() switch
        {
            "utf-16-le" => Encoding.Unicode,
            "utf-16-be" => Encoding.BigEndianUnicode,
            _ => Encoding.UTF8
        };
    }
}
