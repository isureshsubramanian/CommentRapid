using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Xml;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace CommentRapid.VisualStudio;

internal static class CommentSourceChanges
{
    internal static bool CanUseDefaultProjectOptions(SourceText source, CancellationToken token)
    {
        // Without the project settings, conditional compilation and feature-dependent syntax are ambiguous.
        var root = CSharpSyntaxTree.ParseText(source, CSharpParseOptions.Default, cancellationToken: token).GetRoot(token);
        return !root.ContainsDirectives && !root.ContainsDiagnostics;
    }

    internal static string Hash(SourceText source)
    {
        using var sha256 = SHA256.Create();
        var digest = sha256.ComputeHash(Encoding.UTF8.GetBytes(source.ToString()));
        return "sha256:" + BitConverter.ToString(digest).Replace("-", string.Empty).ToLowerInvariant();
    }

    internal static MovePlan PlanMove(SourceText source, CSharpParseOptions options,
        IReadOnlyList<CommentRegion> regions, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (regions.Count == 0)
            return new MovePlan(source, Array.Empty<NoteMove>());

        var available = CommentScanner.ScanCandidates(source, token, options).ToDictionary(comment => comment.Start);
        var ordered = regions.Select((region, index) => (Region: region, Index: index))
            .OrderBy(item => item.Region.Start).ToArray();
        var deletions = new TextChange[ordered.Length];
        var taken = new (int SpanStart, int Offset, string Segment)[ordered.Length];
        var removedLength = 0;
        var previousEnd = 0;
        for (var index = 0; index < ordered.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var (region, inputIndex) = ordered[index];
            if (!available.TryGetValue(region.Start, out var active) || active.Style != region.Style || active.IsTrailing != region.IsTrailing ||
                !string.Equals(active.Raw, region.Raw, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("A selected comment no longer matches active C# comment trivia.");
            }

            var firstLine = source.Lines.GetLineFromPosition(region.Start);
            var finalLine = source.Lines.GetLineFromPosition(region.Start + region.Length - 1);
            int start = region.IsTrailing ? region.Start : firstLine.Start;
            while (region.IsTrailing && start > firstLine.Start && SyntaxFacts.IsWhitespace(source[start - 1]))
                start--;
            var span = TextSpan.FromBounds(start, region.IsTrailing ? finalLine.End : finalLine.EndIncludingLineBreak);
            if (span.Start < previousEnd)
                throw new InvalidOperationException("Selected comment spans overlap.");

            deletions[index] = new TextChange(span, string.Empty);
            taken[inputIndex] = (span.Start, span.Start - removedLength, source.ToString(span));
            removedLength += span.Length;
            previousEnd = span.End;
        }

        var after = source.WithChanges(deletions);
        VerifyCode(source, after, options, token);
        var sourceHash = Hash(after);
        return new MovePlan(after, taken.Select(item => new NoteMove(item.Segment, item.Offset, item.SpanStart, sourceHash)).ToArray());
    }

    internal static SourceText PlanRestore(SourceText source, CSharpParseOptions options,
        IReadOnlyList<CommentNote> movedNotes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (movedNotes.Count == 0)
            return source;

        var batches = movedNotes.GroupBy(note => (note.Move ?? throw new InvalidOperationException(
            "The selected note has no move data.")).SourceHash, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, StringComparer.OrdinalIgnoreCase);
        var restored = source;
        var edits = new List<TextChange>();
        while (batches.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var hash = Hash(restored);
            if (!batches.TryGetValue(hash, out var batch))
                throw new InvalidOperationException("The source no longer matches a saved move. No comments can be safely restored for this file.");

            batches.Remove(hash);
            restored = RestoreBatch(restored, options, batch, edits, token);
        }

        var after = restored.WithChanges(edits.OrderBy(change => change.Span.Start));
        VerifyCode(source, after, options, token);
        return after;
    }

    private static SourceText RestoreBatch(SourceText source, CSharpParseOptions options,
        IEnumerable<CommentNote> notes, List<TextChange> edits, CancellationToken token)
    {
        var changes = new List<TextChange>();
        var newEdits = new List<TextChange>();
        var insertedLength = 0;
        foreach (var joint in notes.OrderBy(note => note.Move!.SourceStart).GroupBy(note => note.Move!.Offset))
        {
            var offset = joint.Key;
            if (offset < 0 || offset > source.Length ||
                (changes.Count > 0 && changes[changes.Count - 1].Span.Start >= offset))
            {
                throw new InvalidOperationException("A saved comment does not have a valid insertion position.");
            }

            var line = source.Lines.GetLineFromPosition(offset);
            var segments = new StringBuilder();
            foreach (var note in joint)
            {
                token.ThrowIfCancellationRequested();
                var move = note.Move!;
                if (move.Segment.Length == 0 || move.SourceStart != offset + insertedLength ||
                    (note.Placement == "trailing" ? offset != line.End : offset != line.Start))
                    throw new InvalidOperationException("A saved move is missing a preceding segment or contains overlapping positions.");

                if (note.CreatedUtc != note.UpdatedUtc)
                {
                    var replacement = Regenerate(note, move.Segment, options, source, token);
                    if (!string.Equals(replacement, move.Segment, StringComparison.Ordinal))
                        newEdits.Add(new TextChange(new TextSpan(move.SourceStart, move.Segment.Length), replacement));
                }

                segments.Append(move.Segment);
                insertedLength += move.Segment.Length;
            }

            changes.Add(new TextChange(new TextSpan(offset, 0), segments.ToString()));
        }

        // Reconstruct original segments first so edited note text cannot invalidate older batch hashes.
        // Map edits to their final offsets only after all original insertions are known.
        ShiftEdits(edits, changes);
        edits.AddRange(newEdits);
        return source.WithChanges(changes);
    }

    private static void ShiftEdits(List<TextChange> edits, List<TextChange> insertions)
    {
        if (edits.Count == 0)
            return;

        var insertedLengths = new int[insertions.Count + 1];
        for (var index = 0; index < insertions.Count; index++)
            insertedLengths[index + 1] = insertedLengths[index] + insertions[index].NewText!.Length;

        for (var index = 0; index < edits.Count; index++)
        {
            var edit = edits[index];
            var lower = 0;
            var upper = insertions.Count;
            while (lower < upper)
            {
                var middle = lower + (upper - lower) / 2;
                if (insertions[middle].Span.Start <= edit.Span.Start)
                    lower = middle + 1;
                else
                    upper = middle;
            }

            if (lower < insertions.Count && insertions[lower].Span.Start < edit.Span.End)
                throw new InvalidOperationException("A saved comment overlaps an edited comment from a later move.");

            edits[index] = new TextChange(new TextSpan(edit.Span.Start + insertedLengths[lower], edit.Span.Length), edit.NewText!);
        }
    }

    private static string Regenerate(CommentNote note, string segment, CSharpParseOptions options,
        SourceText destination, CancellationToken token)
    {
        var original = SourceText.From(segment);
        var regions = CommentScanner.ScanCandidates(original, token, options);
        if (regions.Count != 1 || regions[0].Style != note.Style ||
            !string.Equals(regions[0].Raw, note.Raw, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The saved segment does not match the edited comment's original style.");
        }

        var region = regions[0];
        if (string.Equals(region.Text, note.Text, StringComparison.Ordinal))
            return segment;

        var noteLines = SourceText.From(note.Text).Lines.Select(line => line.ToString()).ToArray();
        var lines = RenderComment(note, noteLines);
        var indentation = segment.Substring(0, region.Start);
        var trailing = segment.Substring(region.Start + region.Length);
        var fallback = LineBreak(original, 0) ?? LineBreak(destination, 0) ?? Environment.NewLine;
        var rebuilt = new StringBuilder();
        for (var index = 0; index < lines.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            if (index > 0)
                rebuilt.Append(LineBreak(original, index - 1) ?? fallback);
            rebuilt.Append(indentation).Append(lines[index]);
        }

        return rebuilt.Append(trailing).ToString();
    }

    private static string[] RenderComment(CommentNote note, string[] lines)
    {
        if (note.Style == CommentStyle.Line)
            return lines.Select(line => line.Length == 0 ? "//" : "// " + line).ToArray();

        if (note.Style == CommentStyle.Block)
        {
            var escaped = lines.Select(line => line.Replace("*/", "* /")).ToArray();
            if (escaped.Length == 1)
                return new[] { "/* " + escaped[0] + " */" };

            return new[] { "/* " + escaped[0] }.Concat(escaped.Skip(1).Select(line => " * " + line))
                .Concat(new[] { " */" }).ToArray();
        }

        try
        {
            XmlConvert.VerifyXmlChars(note.Text);
        }
        catch (XmlException)
        {
            throw new InvalidOperationException("The edited documentation comment contains characters that XML cannot represent.");
        }

        var xml = lines.Select(line => line.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")).ToArray();
        if (note.Raw.StartsWith("/**", StringComparison.Ordinal))
        {
            return new[] { "/** <summary>" }.Concat(xml.Select(line => " * " + line.Replace("*/", "*&#47;")))
                .Concat(new[] { " * </summary> */" }).ToArray();
        }

        return new[] { "/// <summary>" }.Concat(xml.Select(line => "/// " + line))
            .Concat(new[] { "/// </summary>" }).ToArray();
    }

    private static string? LineBreak(SourceText source, int lineNumber)
    {
        if (lineNumber >= source.Lines.Count)
            return null;

        var line = source.Lines[lineNumber];
        return line.End == line.EndIncludingLineBreak ? null
            : source.ToString(TextSpan.FromBounds(line.End, line.EndIncludingLineBreak));
    }

    internal static void VerifyCode(SourceText before, SourceText after, CSharpParseOptions options, CancellationToken token)
    {
        var original = CSharpSyntaxTree.ParseText(before, options, cancellationToken: token).GetRoot(token);
        var changed = CSharpSyntaxTree.ParseText(after, options, cancellationToken: token).GetRoot(token);
        if (!SyntaxFactory.AreEquivalent(original, changed) ||
            !CodeTokens(original, token).SequenceEqual(CodeTokens(changed, token)) ||
            !SignificantTrivia(original, token).SequenceEqual(SignificantTrivia(changed, token)))
        {
            throw new InvalidOperationException("The comment edit would change C# syntax or preprocessor content.");
        }
    }

    private static IEnumerable<(int Kind, string Text)> CodeTokens(SyntaxNode root, CancellationToken token)
    {
        foreach (var item in root.DescendantTokens())
        {
            token.ThrowIfCancellationRequested();
            yield return (item.RawKind, item.Text);
        }
    }

    private static IEnumerable<(int Kind, string Text)> SignificantTrivia(SyntaxNode root, CancellationToken token)
    {
        foreach (var trivia in root.DescendantTrivia())
        {
            token.ThrowIfCancellationRequested();
            if (trivia.Kind() is not (SyntaxKind.WhitespaceTrivia or SyntaxKind.EndOfLineTrivia or
                SyntaxKind.SingleLineCommentTrivia or SyntaxKind.MultiLineCommentTrivia or
                SyntaxKind.SingleLineDocumentationCommentTrivia or SyntaxKind.MultiLineDocumentationCommentTrivia))
            {
                yield return (trivia.RawKind, trivia.ToFullString());
            }
        }
    }

    internal sealed class MovePlan
    {
        internal MovePlan(SourceText after, IReadOnlyList<NoteMove> moves)
        {
            After = after;
            Moves = moves;
        }

        internal SourceText After { get; }
        internal IReadOnlyList<NoteMove> Moves { get; }
    }
}
