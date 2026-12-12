using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace CommentRapid.VisualStudio;

internal sealed class CommentNoteAnchors
{
    private const int TokensBefore = 4;
    private const int TokensAfter = 8;
    private const int MaximumSymbolLength = 4096;

    private readonly SourceText source;
    private readonly List<SyntaxToken> tokens = new();
    private readonly List<(int TokenIndex, int Line)> candidates = new();
    private readonly NoteAnchor?[] fingerprints;
    private readonly Dictionary<SyntaxNode, string> symbols = new();
    private readonly CancellationToken cancellationToken;
    private Dictionary<(string? Symbol, string ContextHash), int?>? positions;

    internal CommentNoteAnchors(string source, CSharpParseOptions? options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        this.cancellationToken = cancellationToken;
        this.source = SourceText.From(source);
        var root = CSharpSyntaxTree.ParseText(this.source, options, cancellationToken: cancellationToken)
            .GetRoot(cancellationToken);

        var previousLine = -1;
        foreach (var token in root.DescendantTokens())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (token.IsMissing)
                continue;

            var line = this.source.Lines.GetLineFromPosition(token.SpanStart).LineNumber;
            // A standalone comment can only precede the first code token on a line, or EOF.
            if (line != previousLine || token.IsKind(SyntaxKind.EndOfFileToken))
                candidates.Add((tokens.Count, line));
            tokens.Add(token);
            previousLine = line;
        }

        fingerprints = new NoteAnchor?[candidates.Count];
    }

    internal NoteAnchor Create(CommentRegion region)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (region.Start < 0 || region.Length > source.Length - region.Start ||
            !string.Equals(source.ToString(new TextSpan(region.Start, region.Length)), region.Raw, StringComparison.Ordinal))
        {
            throw new ArgumentException("The comment does not match the anchor document.", nameof(region));
        }

        var minimumPosition = region.Start + region.Length;
        var lower = 0;
        var upper = candidates.Count - 1;
        while (lower < upper)
        {
            var middle = lower + (upper - lower) / 2;
            if (tokens[candidates[middle].TokenIndex].SpanStart < minimumPosition)
                lower = middle + 1;
            else
                upper = middle;
        }

        using var sha256 = SHA256.Create();
        return GetFingerprint(lower, sha256);
    }

    internal int? Resolve(NoteAnchor anchor)
    {
        cancellationToken.ThrowIfCancellationRequested();
        positions ??= IndexPositions();
        return positions.TryGetValue((anchor.Symbol, anchor.ContextHash), out var position) ? position : null;
    }

    private Dictionary<(string? Symbol, string ContextHash), int?> IndexPositions()
    {
        var result = new Dictionary<(string?, string), int?>();
        using var sha256 = SHA256.Create();
        for (var index = 0; index < candidates.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var anchor = GetFingerprint(index, sha256);
            var key = (anchor.Symbol, anchor.ContextHash);
            // Identical contexts remain ambiguous even when the stored line hint is nearby.
            result[key] = result.ContainsKey(key) ? (int?)null : tokens[candidates[index].TokenIndex].SpanStart;
        }

        return result;
    }

    private NoteAnchor GetFingerprint(int index, SHA256 sha256)
    {
        if (fingerprints[index] is { } existing)
            return existing;

        var (tokenIndex, line) = candidates[index];
        var scope = tokens[tokenIndex].Parent?.AncestorsAndSelf().FirstOrDefault(IsNamedScope);
        var symbol = scope is null ? null : GetSymbol(scope, sha256);
        var context = new StringBuilder();
        for (var cursor = Math.Max(0, tokenIndex - TokensBefore);
             cursor < tokens.Count && cursor <= tokenIndex + TokensAfter;
             cursor++)
        {
            var token = tokens[cursor];
            if (scope is not null && !scope.Span.Contains(token.Span))
                continue;

            if (cursor == tokenIndex)
                context.Append('@');

            // Length-prefix token text to preserve boundaries regardless of punctuation in literals.
            var text = token.Text;
            context.Append(token.RawKind).Append(':').Append(text.Length).Append(':').Append(text);
        }

        return fingerprints[index] = new NoteAnchor(symbol, line, Hash(context.ToString(), sha256));
    }

    private string GetSymbol(SyntaxNode scope, SHA256 sha256)
    {
        if (symbols.TryGetValue(scope, out var symbol))
            return symbol;

        var parts = new Stack<string>();
        foreach (var declaringNode in scope.AncestorsAndSelf().Where(IsNamedScope))
            parts.Push(GetName(declaringNode));

        symbol = string.Join(".", parts);
        if (symbol.Length > MaximumSymbolLength)
            symbol = Hash(symbol, sha256);

        symbols.Add(scope, symbol);
        return symbol;
    }

    private static bool IsNamedScope(SyntaxNode node) => node is
        BaseNamespaceDeclarationSyntax or BaseTypeDeclarationSyntax or DelegateDeclarationSyntax or
        BaseMethodDeclarationSyntax or BasePropertyDeclarationSyntax or BaseFieldDeclarationSyntax or
        EnumMemberDeclarationSyntax or LocalFunctionStatementSyntax;

    private static string GetName(SyntaxNode declaration) => declaration switch
    {
        BaseNamespaceDeclarationSyntax ns => TokenText(ns.Name),
        TypeDeclarationSyntax type => WithArity(type.Identifier.ValueText, type.TypeParameterList),
        EnumDeclarationSyntax enumeration => enumeration.Identifier.ValueText,
        DelegateDeclarationSyntax type => WithArity(type.Identifier.ValueText, type.TypeParameterList),
        MethodDeclarationSyntax method => InterfacePrefix(method.ExplicitInterfaceSpecifier) +
            WithArity(method.Identifier.ValueText, method.TypeParameterList) + Parameters(method.ParameterList),
        LocalFunctionStatementSyntax local => WithArity(local.Identifier.ValueText, local.TypeParameterList) +
            Parameters(local.ParameterList),
        ConstructorDeclarationSyntax constructor => (constructor.Modifiers.Any(SyntaxKind.StaticKeyword) ? "static " : "") +
            constructor.Identifier.ValueText + Parameters(constructor.ParameterList),
        DestructorDeclarationSyntax destructor => "~" + destructor.Identifier.ValueText + Parameters(destructor.ParameterList),
        OperatorDeclarationSyntax operation => InterfacePrefix(operation.ExplicitInterfaceSpecifier) +
            "operator" + operation.OperatorToken.Text + Parameters(operation.ParameterList),
        ConversionOperatorDeclarationSyntax conversion => InterfacePrefix(conversion.ExplicitInterfaceSpecifier) +
            conversion.ImplicitOrExplicitKeyword.Text + "operator" + TokenText(conversion.Type) + Parameters(conversion.ParameterList),
        PropertyDeclarationSyntax property => InterfacePrefix(property.ExplicitInterfaceSpecifier) + property.Identifier.ValueText,
        EventDeclarationSyntax eventDeclaration => InterfacePrefix(eventDeclaration.ExplicitInterfaceSpecifier) +
            eventDeclaration.Identifier.ValueText,
        IndexerDeclarationSyntax indexer => InterfacePrefix(indexer.ExplicitInterfaceSpecifier) + "this" + Parameters(indexer.ParameterList),
        BaseFieldDeclarationSyntax field => string.Join(",", field.Declaration.Variables.Select(variable => variable.Identifier.ValueText)),
        EnumMemberDeclarationSyntax member => member.Identifier.ValueText,
        _ => throw new ArgumentException("A declaration is required.", nameof(declaration))
    };

    private static string WithArity(string name, TypeParameterListSyntax? parameters) =>
        parameters is null ? name : name + "`" + parameters.Parameters.Count;

    private static string InterfacePrefix(ExplicitInterfaceSpecifierSyntax? specifier) =>
        specifier is null ? string.Empty : TokenText(specifier.Name) + ".";

    private static string Parameters(BaseParameterListSyntax list) => "(" +
        string.Join(",", list.Parameters.Select(parameter =>
            string.Concat(parameter.Modifiers.Select(modifier => modifier.Text + " ")) + TokenText(parameter.Type))) + ")";

    private static string TokenText(SyntaxNode? node) => node is null ? string.Empty
        : string.Concat(node.DescendantTokens().Select(token => token.Text));

    private static string Hash(string value, SHA256 sha256) =>
        "sha256:" + BitConverter.ToString(sha256.ComputeHash(Encoding.UTF8.GetBytes(value))).Replace("-", "").ToLowerInvariant();
}
