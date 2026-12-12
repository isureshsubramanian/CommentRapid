using System.Text;
using CommentRapid.VisualStudio;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

internal static class CommentSourceChangeChecks
{
    private static readonly CSharpParseOptions Options = CSharpParseOptions.Default.WithPreprocessorSymbols("FEATURE");
    private static readonly CancellationToken Token = CancellationToken.None;

    internal static void Run()
    {
        RoundTrip("\n", new UTF8Encoding(true));
        RoundTrip("\r\n", new UnicodeEncoding(false, true));
        RoundTrip("\r", new UTF8Encoding(false));
        RestoreMultipleBatches();
        RestoreEditedDocumentation();
        RoundTripTrailing();
        RejectInvalidMoves();
    }

    private static void RoundTrip(string lineBreak, Encoding encoding)
    {
        var original = ("class Example\n{\n" +
            "\t// First line group with trailing space. \t\n" +
            "\t// Keep this Unicode line as written: café.\n" +
            "\t/* This adjacent block is also a note. */ \t\n" +
            "\t/// <summary>XML stays exact &amp; keeps its tags.</summary>\n" +
            "\tpublic void ExampleMethod() {}\n}\n// Comment at end of file without a final newline.")
            .ReplaceLineEndings(lineBreak);
        var source = SourceText.From(original, encoding);
        var selected = CommentScanner.ScanCandidates(source, Token, Options).Reverse().ToArray();
        Require(selected.Length == 4, "all supported standalone styles and EOF");

        var moved = CommentSourceChanges.PlanMove(source, Options, selected, Token);
        Require(moved.After.ToString() == "class Example\n{\n\tpublic void ExampleMethod() {}\n}\n".ReplaceLineEndings(lineBreak),
            "move removes the complete lines only");
        Require(moved.Moves[0].Segment.StartsWith("// Comment at end", StringComparison.Ordinal) &&
            moved.Moves[1].Offset == moved.Moves[2].Offset && moved.Moves[2].Offset == moved.Moves[3].Offset,
            "move metadata follows input order and records shared insertion positions");

        var notes = selected.Select((region, index) => CreateNote(region, moved.Moves[index])).ToArray();
        var restored = CommentSourceChanges.PlanRestore(moved.After, Options, notes, Token);
        Require(restored.ContentEquals(source) && ReferenceEquals(restored.Encoding, encoding) &&
            Bytes(restored).SequenceEqual(Bytes(source)), "exact reassembled bytes, first-line indentation and encoding preamble");
    }

    private static void RestoreMultipleBatches()
    {
        const string original = "class Example\n{\n    // First saved comment.\n    void First() {}\n" +
            "    /* Earlier freeform block text. */\n    void Second() {}\n}\n";
        var source = SourceText.From(original);
        var selected = CommentScanner.ScanCandidates(source, Token, Options);
        var first = CommentSourceChanges.PlanMove(source, Options, new[] { selected[0] }, Token);
        var remaining = CommentScanner.ScanCandidates(first.After, Token, Options).Single();
        var second = CommentSourceChanges.PlanMove(first.After, Options, new[] { remaining }, Token);
        var notes = new[]
        {
            CreateNote(selected[0], first.Moves[0]),
            CreateNote(remaining, second.Moves[0], "A terminator */ and a would-be C# statement.\nLaunch();")
        };

        var restored = CommentSourceChanges.PlanRestore(second.After, Options, notes, Token).ToString();
        Require(restored.Contains("    // First saved comment.\n    void First()", StringComparison.Ordinal) &&
            restored.Contains("    /* A terminator * / and a would-be C# statement.\n     * Launch();\n     */\n    void Second()", StringComparison.Ordinal),
            "reverse batches and map later edited comment positions through earlier insertions");
    }

    private static void RestoreEditedDocumentation()
    {
        const string original = "/// <summary>A precise <c>description</c>.</summary>\nclass Example {}";
        var source = SourceText.From(original);
        var region = CommentScanner.ScanCandidates(source, Token, Options).Single();
        var moved = CommentSourceChanges.PlanMove(source, Options, new[] { region }, Token);
        var formatOnly = CreateNote(region, moved.Moves[0], region.Text);
        Require(CommentSourceChanges.PlanRestore(moved.After, Options, new[] { formatOnly }, Token).ContentEquals(source),
            "format-only editing preserves the original XML markup");

        var edited = CreateNote(region, moved.Moves[0], "A < B && C > D.\nSecond line.");
        var restored = CommentSourceChanges.PlanRestore(moved.After, Options, new[] { edited }, Token).ToString();
        Require(restored == "/// <summary>\n/// A &lt; B &amp;&amp; C &gt; D.\n/// Second line.\n/// </summary>\nclass Example {}",
            "edited documentation is rebuilt as well-formed XML and keeps the original line break convention");
    }

    private static void RejectInvalidMoves()
    {
        const string original = "// Save this comment.\nclass Example {}";
        var source = SourceText.From(original);
        var region = CommentScanner.ScanCandidates(source, Token, Options).Single();
        var moved = CommentSourceChanges.PlanMove(source, Options, new[] { region }, Token);
        var note = CreateNote(region, moved.Moves[0]);
        Reject(() => CommentSourceChanges.PlanRestore(SourceText.From("class Changed {}"), Options, new[] { note }, Token),
            "stale post-move document");
        Reject(() => CommentSourceChanges.PlanMove(source, Options, new[] { region, region }, Token),
            "overlapping selected regions");

        var forgedCode = new NoteMove(moved.Moves[0].Segment + "class Unexpected {}\n", 0, 0, moved.Moves[0].SourceHash);
        var forgedDirective = new NoteMove(moved.Moves[0].Segment + "#if false\n#endif\n", 0, 0, moved.Moves[0].SourceHash);
        Reject(() => CommentSourceChanges.PlanRestore(moved.After, Options, new[] { CreateNote(region, forgedCode) }, Token),
            "record containing extra active C# tokens");
        Reject(() => CommentSourceChanges.PlanRestore(moved.After, Options, new[] { CreateNote(region, forgedDirective) }, Token),
            "record containing extra inactive preprocessor directives");

        const string conditional = "#if FEATURE\n// A comment only available with FEATURE.\n#endif";
        var conditionalSource = SourceText.From(conditional);
        var activeRegion = CommentScanner.ScanCandidates(conditionalSource, Token, Options).Single();
        Reject(() => CommentSourceChanges.PlanMove(conditionalSource, CSharpParseOptions.Default, new[] { activeRegion }, Token),
            "comment no longer in active code under current parse options");
    }

    private static void RoundTripTrailing()
    {
        const string original = "class Example\r\n{\r\n" +
            "    int First = 1; \t// A trailing note.  \r\n" +
            "    int Second = 1 /* This inline separator stays here. */ + 2; /* A trailing block\r\n" +
            "        with two lines. */ \r\n" +
            "} // End of file without a newline.";
        var source = SourceText.From(original, new UTF8Encoding(true));
        var regions = CommentScanner.ScanCandidates(source, Token, Options).ToArray();
        Require(regions.Length == 3 && regions.All(region => region.IsTrailing), "classifies trailing comments and excludes inline separators");
        var moved = CommentSourceChanges.PlanMove(source, Options, regions, Token);
        Require(moved.After.ToString() == "class Example\r\n{\r\n    int First = 1;\r\n" +
            "    int Second = 1 /* This inline separator stays here. */ + 2;\r\n}", "removes trailing comments and their whitespace");
        var notes = regions.Select((region, index) => CreateNote(region, moved.Moves[index])).ToArray();
        var restored = CommentSourceChanges.PlanRestore(moved.After, Options, notes, Token);
        Require(Bytes(restored).SequenceEqual(Bytes(source)), "trailing comments restore exact bytes including final newline style");
        notes[0] = CreateNote(regions[0], moved.Moves[0], "A revised note.\r\nA second comment line.");
        Require(CommentSourceChanges.PlanRestore(moved.After, Options, notes, Token).ToString()
            .Contains("int First = 1; \t// A revised note.\r\n \t// A second comment line.\r\n", StringComparison.Ordinal),
            "an edited trailing comment stays attached to the code");
    }

    private static CommentNote CreateNote(CommentRegion region, NoteMove move, string? edited = null)
    {
        var created = DateTimeOffset.UnixEpoch;
        return new CommentNote(Guid.NewGuid(), NoteFormat.Markdown, edited ?? region.Text, region.Style, region.IsTrailing ? "trailing" : "above",
            region.Raw, new NoteAnchor(null, 0, move.SourceHash), created, edited is null ? created : created.AddTicks(1), move);
    }

    private static IEnumerable<byte> Bytes(SourceText source) =>
        source.Encoding!.GetPreamble().Concat(source.Encoding.GetBytes(source.ToString()));

    private static void Reject(Action action, string check)
    {
        try
        {
            action();
        }
        catch (InvalidOperationException)
        {
            return;
        }

        throw new InvalidOperationException($"Comment source change check failed: {check} was accepted");
    }

    private static void Require(bool condition, string check)
    {
        if (!condition)
            throw new InvalidOperationException($"Comment source change check failed: {check}");
    }
}
