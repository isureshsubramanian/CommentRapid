using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace CommentRapid.VisualStudio;

internal enum CommentStyle
{
    Line,
    Block,
    XmlDoc
}

internal sealed class CommentRegion
{
    internal CommentRegion(
        int start, string raw, string text, CommentStyle style, bool isAboveDeclaration, bool looksLikeCommentedOutCode, bool isTrailing = false)
    {
        Start = start;
        Raw = raw;
        Text = text;
        Style = style;
        IsAboveDeclaration = isAboveDeclaration;
        LooksLikeCommentedOutCode = looksLikeCommentedOutCode;
        IsTrailing = isTrailing;
    }

    public int Start { get; }
    public int Length => Raw.Length;
    public string Raw { get; }
    public string Text { get; }
    public CommentStyle Style { get; }
    public bool IsAboveDeclaration { get; }
    public bool LooksLikeCommentedOutCode { get; }
    public bool IsTrailing { get; }
}

internal static class CommentScanner
{
    private const int MinimumLength = 20;

    public static IReadOnlyList<CommentRegion> Scan(
        string source, CancellationToken cancellationToken, CSharpParseOptions? options = null)
    {
        return Scan(SourceText.From(source), cancellationToken, options);
    }

    public static IReadOnlyList<CommentRegion> Scan(
        SourceText source, CancellationToken cancellationToken, CSharpParseOptions? options = null)
    {
        return ScanCandidates(source, cancellationToken, options)
            .Where(region => !region.IsTrailing && region.Text.Trim().Length >= MinimumLength).ToArray();
    }

    public static IReadOnlyList<CommentRegion> ScanCandidates(
        string source, CancellationToken cancellationToken, CSharpParseOptions? options = null)
    {
        return ScanCandidates(SourceText.From(source), cancellationToken, options);
    }

    public static IReadOnlyList<CommentRegion> ScanCandidates(
        SourceText source, CancellationToken cancellationToken, CSharpParseOptions? options = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var root = CSharpSyntaxTree.ParseText(source, options, cancellationToken: cancellationToken)
            .GetRoot(cancellationToken);
        var regions = new List<CommentRegion>();
        var lineComments = new List<string>();
        var groupStart = 0;
        var groupEnd = 0;
        var previousLine = -1;
        SyntaxToken groupOwner = default;

        foreach (var trivia in root.DescendantTrivia())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var kind = trivia.Kind();
            if (kind != SyntaxKind.SingleLineCommentTrivia && kind != SyntaxKind.MultiLineCommentTrivia &&
                kind != SyntaxKind.SingleLineDocumentationCommentTrivia &&
                kind != SyntaxKind.MultiLineDocumentationCommentTrivia)
            {
                continue;
            }

            // The full span includes the documentation exterior (///) and its final line break.
            var start = trivia.FullSpan.Start;
            var end = trivia.FullSpan.End;
            while (end > start && SyntaxFacts.IsNewLine(source[end - 1]))
                end--;

            var firstLine = source.Lines.GetLineFromPosition(start);
            var lastLine = source.Lines.GetLineFromPosition(end - 1);
            if (!IsWhitespace(source, end, lastLine.End))
                continue;

            if (!IsWhitespace(source, firstLine.Start, start))
            {
                FlushLineComments();
                // Inline block comments can separate tokens. Only handle comments attached to code
                // on their opening line with no code after the comment on its closing line.
                if (trivia.Token.Span.End > firstLine.Start && trivia.Token.Span.End <= start &&
                    IsWhitespace(source, trivia.Token.Span.End, start))
                {
                    var trailingRaw = source.ToString(TextSpan.FromBounds(start, end));
                    if (kind == SyntaxKind.SingleLineCommentTrivia)
                        AddRegion(start, trailingRaw, RemovePadding(trailingRaw.Substring(2)), CommentStyle.Line, lastLine.LineNumber, trivia.Token, true);
                    else if (kind == SyntaxKind.MultiLineCommentTrivia && trailingRaw.EndsWith("*/", StringComparison.Ordinal) && !trivia.ContainsDiagnostics)
                        AddRegion(start, trailingRaw, GetBlockText(trailingRaw), CommentStyle.Block, lastLine.LineNumber, trivia.Token, true);
                }
                continue;
            }

            if (firstLine.LineNumber != previousLine + 1 || kind != SyntaxKind.SingleLineCommentTrivia)
                FlushLineComments();

            var raw = source.ToString(TextSpan.FromBounds(start, end));
            switch (kind)
            {
                case SyntaxKind.SingleLineCommentTrivia:
                    if (lineComments.Count == 0)
                        groupStart = start;
                    lineComments.Add(RemovePadding(raw.Substring(2)));
                    groupEnd = end;
                    previousLine = firstLine.LineNumber;
                    groupOwner = trivia.Token;
                    break;
                case SyntaxKind.MultiLineCommentTrivia:
                    if (raw.EndsWith("*/", StringComparison.Ordinal) && !trivia.ContainsDiagnostics)
                        AddRegion(start, raw, GetBlockText(raw), CommentStyle.Block, lastLine.LineNumber, trivia.Token);
                    break;
                default:
                    if (trivia.GetStructure() is DocumentationCommentTriviaSyntax documentation)
                        AddRegion(start, raw, GetDocumentationText(documentation), CommentStyle.XmlDoc, lastLine.LineNumber, trivia.Token);
                    break;
            }
        }

        FlushLineComments();
        return regions;

        void FlushLineComments()
        {
            if (lineComments.Count == 0)
                return;

            var raw = source.ToString(TextSpan.FromBounds(groupStart, groupEnd));
            AddRegion(groupStart, raw, string.Join("\n", lineComments), CommentStyle.Line, previousLine, groupOwner);
            lineComments.Clear();
        }

        void AddRegion(int start, string raw, string text, CommentStyle style, int lastLine, SyntaxToken owner, bool isTrailing = false)
        {
            var aboveDeclaration = !isTrailing && IsAboveDeclaration(source, lastLine, owner);
            var commentedOutCode = style != CommentStyle.XmlDoc && LooksLikeCode(text, options, cancellationToken);
            regions.Add(new CommentRegion(start, raw, text, style, aboveDeclaration, commentedOutCode, isTrailing));
        }
    }

    private static bool IsAboveDeclaration(SourceText source, int lastCommentLine, SyntaxToken owner)
    {
        if (source.Lines.GetLineFromPosition(owner.SpanStart).LineNumber != lastCommentLine + 1)
            return false;

        // Use the token attached to the trivia, then check that it starts a declaration.
        // An attribute or modifier can own the trivia when it precedes the declaration keyword.
        return owner.Parent?.AncestorsAndSelf().Any(node => IsDeclaration(node) && node.GetFirstToken() == owner) == true;
    }

    private static bool IsDeclaration(SyntaxNode node) => node is
        BaseMethodDeclarationSyntax or BasePropertyDeclarationSyntax or BaseFieldDeclarationSyntax or
        BaseTypeDeclarationSyntax or DelegateDeclarationSyntax or EnumMemberDeclarationSyntax or LocalFunctionStatementSyntax;

    private static bool LooksLikeCode(string text, CSharpParseOptions? options, CancellationToken cancellationToken)
    {
        // Ordinary prose often contains C# words. Require a punctuation signal and a complete parse.
        const int maximumCandidateLength = 8192;
        if (text.Length > maximumCandidateLength || (text.IndexOf(';') < 0 && text.IndexOf('{') < 0))
            return false;

        var root = (CompilationUnitSyntax)CSharpSyntaxTree.ParseText(text, options, cancellationToken: cancellationToken)
            .GetRoot(cancellationToken);
        return !root.ContainsDiagnostics &&
            (root.Members.Count > 0 || root.Usings.Count > 0 || root.Externs.Count > 0) &&
            root.Members.All(member => member switch
            {
                GlobalStatementSyntax global => IsCodeStatement(global.Statement),
                FieldDeclarationSyntax field => IsCodeVariableDeclaration(field.Declaration) || field.Modifiers.Count > 0,
                _ => IsDeclaration(member) || member is BaseNamespaceDeclarationSyntax
            });
    }

    private static bool IsCodeStatement(StatementSyntax statement) => statement switch
    {
        LocalDeclarationStatementSyntax local => IsCodeVariableDeclaration(local.Declaration),
        ExpressionStatementSyntax expression => expression.Expression is
            InvocationExpressionSyntax or AssignmentExpressionSyntax or AwaitExpressionSyntax or
            ObjectCreationExpressionSyntax or ImplicitObjectCreationExpressionSyntax ||
            expression.Expression.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression or
                SyntaxKind.PostIncrementExpression or SyntaxKind.PostDecrementExpression,
        BlockSyntax block => block.Statements.Count > 0 && block.Statements.All(IsCodeStatement),
        _ => statement is ReturnStatementSyntax or IfStatementSyntax or ThrowStatementSyntax or SwitchStatementSyntax or
            ForStatementSyntax or CommonForEachStatementSyntax or WhileStatementSyntax or DoStatementSyntax or
            TryStatementSyntax or UsingStatementSyntax or LockStatementSyntax or YieldStatementSyntax or
            LocalFunctionStatementSyntax or CheckedStatementSyntax or BreakStatementSyntax or ContinueStatementSyntax
    };

    private static bool IsCodeVariableDeclaration(VariableDeclarationSyntax declaration)
    {
        // Custom-type declarations such as "Reference values;" can be valid prose.
        return declaration.Type is PredefinedTypeSyntax || declaration.Type.IsVar ||
            declaration.Variables.Any(variable => variable.Initializer is not null);
    }

    private static bool IsWhitespace(SourceText text, int start, int end)
    {
        for (var position = start; position < end; position++)
        {
            if (!SyntaxFacts.IsWhitespace(text[position]))
                return false;
        }

        return true;
    }

    private static string RemovePadding(string text) => text.Length > 0 && (text[0] == ' ' || text[0] == '\t')
        ? text.Substring(1)
        : text;

    private static string GetBlockText(string raw)
    {
        var text = raw.Substring(2, raw.Length - 4).Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = text.Split('\n');
        lines[0] = RemovePadding(lines[0]);
        for (var index = 1; index < lines.Length; index++)
        {
            var line = lines[index].TrimStart(' ', '\t');
            if (line.StartsWith("*", StringComparison.Ordinal) &&
                (line.Length == 1 || char.IsWhiteSpace(line[1])))
            {
                lines[index] = RemovePadding(line.Substring(1));
            }
        }

        return string.Join("\n", lines).Trim('\n', '\r');
    }

    private static string GetDocumentationText(DocumentationCommentTriviaSyntax documentation)
    {
        var runs = documentation.DescendantNodes().OfType<XmlTextSyntax>();
        var text = string.Concat(runs.SelectMany(run => run.TextTokens).Select(token => token.ValueText));
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        return string.Join("\n", lines.Select(RemovePadding)).Trim();
    }
}
