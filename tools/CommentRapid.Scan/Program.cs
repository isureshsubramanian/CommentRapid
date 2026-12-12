using System.Diagnostics;
using CommentRapid.VisualStudio;
using Microsoft.CodeAnalysis.CSharp;

if (args.Length > 1 || (args.Length == 1 && !Directory.Exists(args[0])))
{
    Console.Error.WriteLine("Usage: CommentRapid.Scan [source-directory]");
    return 2;
}

try
{
    VerifyScanner();
    VerifyClassifications();
    ConfigurationChecks.Run();
    AnchorChecks.Run();
    NoteStoreChecks.Run();
    CommentSourceChangeChecks.Run();
    GitGuardChecks.Run();
}
catch (InvalidOperationException exception)
{
    Console.Error.WriteLine(exception.Message);
    return 1;
}
Console.WriteLine("Comment extraction, configuration, anchoring, note store, source change, and Git checks passed.");
if (args.Length == 0)
    return 0;

var readTimer = Stopwatch.StartNew();
var sources = EnumerateSources(args[0]).Select(File.ReadAllText).ToArray();
readTimer.Stop();
var scanTimer = Stopwatch.StartNew();
var regions = sources.Sum(source => CommentScanner.Scan(source, CancellationToken.None).Count);
scanTimer.Stop();

Console.WriteLine($"{sources.Length:N0} C# files, {sources.Sum(source => (long)source.Length):N0} characters, {regions:N0} comment regions");
Console.WriteLine($"Read {readTimer.Elapsed.TotalMilliseconds:N0} ms, parse and extract {scanTimer.Elapsed.TotalMilliseconds:N0} ms");
return 0;

static IEnumerable<string> EnumerateSources(string directory)
{
    var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "bin", "obj", ".git", ".vs" };
    var pending = new Stack<string>();
    pending.Push(directory);
    while (pending.TryPop(out var current))
    {
        foreach (var path in Directory.EnumerateFiles(current, "*.cs"))
            yield return path;

        foreach (var folder in new DirectoryInfo(current).EnumerateDirectories())
        {
            if (!excluded.Contains(folder.Name) && (folder.Attributes & FileAttributes.ReparsePoint) == 0)
                pending.Push(folder.FullName);
        }
    }
}

static void VerifyScanner()
{
    const string fixture = """
        class Example
        {
            string sample = "// This delimiter is inside a string";
            string block = @"/* This delimiter is inside a verbatim string */";

            // This comment spans two lines with Unicode ñ.
            // Continue with **Markdown** on the next line.
            void First() { } // This trailing comment remains visible.

            /// <summary>
            /// This description includes <c>formatted text</c> &amp; symbols.
            /// </summary>
            void Second() { }

            /* This block comment is long enough */
            void Third() { /* This inline block comment remains visible. */ }

            // This comment is independent of the next group.

            // This comment is separated by a blank line.
            // short

        #if FEATURE
            // This comment is visible only with this symbol.
        #endif
            // short
        }
        """;

    foreach (var lineEnding in new[] { "\n", "\r\n" })
    {
        var source = fixture.ReplaceLineEndings(lineEnding);
        var regions = CommentScanner.Scan(source, CancellationToken.None);
        Require(regions.Count == 5, "grouping, short comments, disabled code, strings and inline trivia");
        Require(regions[0].Text.Contains("Unicode ñ.\nContinue", StringComparison.Ordinal), "grouped line text");
        Require(regions[0].Style == CommentStyle.Line, "ordinary line comment classification");
        var documentation = source.Substring(regions[1].Start, regions[1].Length);
        Require(documentation.StartsWith("/// <summary>", StringComparison.Ordinal) &&
            documentation.EndsWith("/// </summary>", StringComparison.Ordinal),
            "documentation span stops before the final line ending");
        Require(regions[1].Text == "This description includes formatted text & symbols." && regions[1].Style == CommentStyle.XmlDoc,
            "documentation text and classification");
        Require(regions[2].Text.Trim() == "This block comment is long enough" && regions[2].Style == CommentStyle.Block,
            "block text and classification");

        var options = CSharpParseOptions.Default.WithPreprocessorSymbols("FEATURE");
        Require(CommentScanner.Scan(source, CancellationToken.None, options).Count == 6, "project parse options");
    }

    using var canceled = new CancellationTokenSource();
    canceled.Cancel();
    try
    {
        CommentScanner.Scan(string.Empty, canceled.Token);
    }
    catch (OperationCanceledException)
    {
        return;
    }

    throw new InvalidOperationException("Canceled scan ran to completion.");
}

static void VerifyClassifications()
{
    const string fixture = """
        // Tiny
        class Example
        {
            // There is a blank line before this declaration.

            public int Number;

            /** <summary>A field holding numbers.</summary> */
            public int Other;

            // This group precedes an attributed method.
            // Preserve **markdown** and indentation in the raw text.
            [System.Obsolete]
            void Method()
            {
                // var value = 3;
                // WriteLine(value);
                Number++;

                // Reference values;
                Other++;

                /* if (Number == 3) { return; } */
                Other++; // This trailing comment can match the anywhere placement rule.
            }
        }
        """;

    foreach (var lineEnding in new[] { "\n", "\r\n" })
    {
        var source = fixture.ReplaceLineEndings(lineEnding);
        var candidates = CommentScanner.ScanCandidates(source, CancellationToken.None);
        Require(candidates.Count == 8, "candidate enumeration including short and trailing comments");
        Require(candidates[0].Text == "Tiny" && candidates[0].IsAboveDeclaration, "short comment directly above a type");
        Require(!candidates[1].IsAboveDeclaration, "blank line before declaration");
        Require(candidates[2].Style == CommentStyle.XmlDoc && candidates[2].IsAboveDeclaration &&
            candidates[2].Raw == "/** <summary>A field holding numbers.</summary> */" &&
            candidates[2].Text == "A field holding numbers.", "block documentation syntax, placement and raw markup");
        Require(candidates[3].Style == CommentStyle.Line && candidates[3].IsAboveDeclaration &&
            candidates[3].Raw.Contains(lineEnding + "    // Preserve **markdown**", StringComparison.Ordinal),
            "declaration attributes and exact grouped raw text");
        Require(candidates[4].LooksLikeCommentedOutCode && !candidates[4].IsAboveDeclaration,
            "complete grouped code statements above a statement");
        Require(!candidates[5].LooksLikeCommentedOutCode && !candidates[5].IsAboveDeclaration,
            "prose resembling a variable declaration");
        Require(candidates[6].Style == CommentStyle.Block && candidates[6].LooksLikeCommentedOutCode,
            "block comment with disabled code");
        Require(candidates[7].Style == CommentStyle.Line && candidates[7].IsTrailing && !candidates[7].IsAboveDeclaration,
            "trailing comment classification");
    }
}

static void Require(bool condition, string name)
{
    if (!condition)
        throw new InvalidOperationException($"Comment extraction check failed: {name}");
}
