using CommentRapid.VisualStudio;
using Microsoft.CodeAnalysis.CSharp;

internal static class AnchorChecks
{
    internal static void Run()
    {
        const string source = """
            namespace Ledger;
            class Reconciler
            {
                // Keep the details attached to the numeric overload.
                public void Reconcile(int id) { Apply(id); }
                public void Reconcile(string id) { Apply(id); }
            }
            """;

        var token = CancellationToken.None;
        var region = CommentScanner.ScanCandidates(source, token).Single();
        var anchor = new CommentNoteAnchors(source, null, token).Create(region);
        Require(anchor.Symbol == "Ledger.Reconciler.Reconcile(int)" && anchor.LineHint == 4 &&
            anchor.ContextHash.StartsWith("sha256:", StringComparison.Ordinal) && anchor.ContextHash.Length == 71,
            "qualified overload identity and context format");

        const string shifted = """
            namespace Ledger;
            class Reconciler
            {
                public void Reconcile(string id) { Apply(id); }


                public void Reconcile( int id ) { Apply( id ); }
            }
            """;
        var target = shifted.IndexOf("public void Reconcile( int", StringComparison.Ordinal);
        Require(new CommentNoteAnchors(shifted, null, token).Resolve(anchor) == target,
            "resolution after comment removal, member move, and whitespace edits");
        var renamed = shifted.Replace("Reconcile( int", "Changed( int", StringComparison.Ordinal);
        Require(new CommentNoteAnchors(renamed, null, token).Resolve(anchor) is null,
            "stale symbol cannot bind to another overload or old line");

        var repeatedCode = Enumerable.Repeat("        Ping();\n", 5);
        var repeated = "class Repeater {\nvoid Repeat() {\n" + string.Concat(repeatedCode) +
            "        // Remember why this step repeats.\n" + string.Concat(repeatedCode) + "}\n}";
        var repeatedAnchors = new CommentNoteAnchors(repeated, null, token);
        var ambiguous = repeatedAnchors.Create(CommentScanner.ScanCandidates(repeated, token).Single());
        Require(repeatedAnchors.Resolve(ambiguous) is null, "identical statement contexts remain ambiguous");

        const string topLevel = "// Comment for a top-level statement.\nConsole.WriteLine(42);";
        var topLevelAnchors = new CommentNoteAnchors(topLevel, null, token);
        var statement = topLevelAnchors.Create(CommentScanner.ScanCandidates(topLevel, token).Single());
        Require(statement.Symbol is null && topLevelAnchors.Resolve(statement) == topLevel.IndexOf("Console", StringComparison.Ordinal),
            "top-level statements have a stable context without a declaring symbol");

        const string commentOnly = "// The last standalone comment in this file.";
        var endOfFile = new CommentNoteAnchors(commentOnly, null, token)
            .Create(CommentScanner.ScanCandidates(commentOnly, token).Single());
        Require(new CommentNoteAnchors(string.Empty, null, token).Resolve(endOfFile) == 0,
            "comment-only files resolve to the logical end of the empty document after removal");

        const string conditional = "#if FEATURE\n// The optional declaration.\nvoid Feature() {}\n#endif";
        var options = CSharpParseOptions.Default.WithPreprocessorSymbols("FEATURE");
        var active = new CommentNoteAnchors(conditional, options, token);
        var feature = active.Create(CommentScanner.ScanCandidates(conditional, token, options).Single());
        Require(active.Resolve(feature).HasValue && new CommentNoteAnchors(conditional, null, token).Resolve(feature) is null,
            "anchors follow active syntax under project preprocessor settings");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException($"Note anchor check failed: {message}");
    }
}
