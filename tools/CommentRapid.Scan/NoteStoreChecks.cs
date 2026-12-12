namespace CommentRapid.VisualStudio;

internal static class NoteStoreChecks
{
    public static void Run()
    {
        var root = Path.Combine(Path.GetTempPath(), "CommentRapid.NoteStore." + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            const string folder = "artifacts/notes";
            const string document = "src/Sample.cs";
            const string raw = "// Preserve the original — including CRLF.\r\n    // Second line.";
            string hash = "sha256:" + new string('a', 64);
            var token = CancellationToken.None;
            var timestamp = new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero);

            CommentNote CopyAt(int line, string contextHash = "") => new CommentNote(Guid.NewGuid(), NoteFormat.Markdown,
                "**Note** with Unicode: π", CommentStyle.Line, "above", raw,
                new NoteAnchor("Example.Method()", line, contextHash.Length == 0 ? hash : contextHash), timestamp, timestamp);

            Require(CommentNoteStore.Load(root, folder, document, token).Count == 0, "missing file is empty");
            Require(!Directory.Exists(Path.Combine(root, "artifacts")), "read leaves a new notes folder absent");
            Require(CommentNoteStore.AddCopies(root, folder, document, new[] { CopyAt(3) }, token) == 1, "first copy");
            var saved = CommentNoteStore.Load(root, folder, document, token).Single();
            Require(saved.Raw == raw && saved.Text == "**Note** with Unicode: π" && saved.Anchor.LineHint == 3 &&
                saved.Anchor.ContextHash == hash && saved.CreatedUtc == timestamp, "JSON round trip");
            Require(CommentNoteStore.AddCopies(root, folder, document, new[] { CopyAt(3) }, token) == 0, "retry deduplicates");
            Require(CommentNoteStore.AddCopies(root, folder, document, new[] { CopyAt(9) }, token) == 0, "a unique shifted anchor deduplicates");
            Require(CommentNoteStore.AddCopies(root, folder, document, new[] { CopyAt(3), CopyAt(9) }, token) == 1,
                "same text at two locations remains distinct when the existing location still matches");

            var updated = CommentNoteStore.Update(root, folder, document, saved, "Plain text", NoteFormat.PlainText, token);
            Require(updated.Text == "Plain text" && updated.Raw == raw && updated.Format == NoteFormat.PlainText && updated.Id == saved.Id,
                "edit preserves origin and identity");
            Expect<CommentNoteConflictException>(() => CommentNoteStore.Delete(root, folder, document, saved, token));
            CommentNoteStore.Delete(root, folder, document, updated, token);
            Require(CommentNoteStore.Load(root, folder, document, token).Single().Anchor.LineHint == 9, "delete only affects the expected note");
            Expect<CommentNoteStoreException>(() => CommentNoteStore.Load(root, "../outside", document, token));
            Expect<CommentNoteStoreException>(() => CommentNoteStore.Load(root, folder, "src/../outside.cs", token));

            var firstBatch = CopyAt(15, "sha256:" + new string('b', 64));
            var secondBatch = CopyAt(20, "sha256:" + new string('c', 64));
            var parallel = new[]
            {
                Task.Run(() => CommentNoteStore.AddCopies(root, folder, document, new[] { firstBatch }, token)),
                Task.Run(() => CommentNoteStore.AddCopies(root, folder, document, new[] { secondBatch }, token))
            };
            Task.WaitAll(parallel);
            var afterParallel = CommentNoteStore.Load(root, folder, document, token);
            Require(parallel.All(result => result.Result == 1) && afterParallel.Count == 3 &&
                afterParallel.Any(note => note.Id == firstBatch.Id) && afterParallel.Any(note => note.Id == secondBatch.Id),
                "concurrent writes retain both batches");

            var candidate = CopyAt(30, "sha256:" + new string('d', 64));
            Expect<CommentNoteStoreException>(() => CommentNoteStore.AddCopies(root, folder, document,
                new[] { candidate, CopyAt(31, "invalid") }, token));
            Require(CommentNoteStore.Load(root, folder, document, token).Count == 3, "invalid batch has no partial write");

            var noteFile = Path.Combine(root, "artifacts", "notes", "src", "Sample.cs.json");
            const string malformed = "{\"schemaVersion\":1,\"document\":\"src/Sample.cs\",\"notes\":false}";
            File.WriteAllText(noteFile, malformed);
            Expect<CommentNoteStoreException>(() => CommentNoteStore.AddCopies(root, folder, document, new[] { CopyAt(11) }, token));
            Require(File.ReadAllText(noteFile) == malformed, "malformed JSON is preserved");

            VerifyMoveTransactions(root, folder);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void VerifyMoveTransactions(string root, string folder)
    {
        const string document = "src/MoveSample.cs";
        const string raw = "// The comment selected for move.";
        string hash = "sha256:" + new string('a', 64);
        const string segment = "    " + raw + "\r\n";
        var token = CancellationToken.None;
        var timestamp = new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero);

        CommentNote Create(int line, NoteMove? move = null) => new CommentNote(Guid.NewGuid(), NoteFormat.Markdown,
            "The comment selected for move.", CommentStyle.Line, "above", raw,
            new NoteAnchor("Example.Method()", line, hash), timestamp, timestamp, move);

        var copy = Create(3);
        var originalMove = new NoteMove(segment, 32, 32, hash);
        var first = Create(3, originalMove);
        Require(CommentNoteStore.AddCopies(root, folder, document, new[] { copy }, token) == 1, "copy saved first");
        Require(CommentNoteStore.StageMoves(root, folder, document, new[] { first }, token).Single().Id == first.Id,
            "a copy does not deduplicate a move from the same comment");
        var loadedFirst = CommentNoteStore.Load(root, folder, document, token).Single(note => note.Id == first.Id);
        Require(CommentNoteStore.HasSameVersion(loadedFirst, first) && loadedFirst.Move?.Segment == segment,
            "move restoration metadata round trips exactly");
        var updated = CommentNoteStore.Update(root, folder, document, first, "An edit made after staging.", NoteFormat.PlainText, token);
        Require(CommentNoteStore.StageMoves(root, folder, document, new[] { Create(3, originalMove) }, token).Count == 0,
            "existing moved note remains reusable after an edit");
        Expect<CommentNoteConflictException>(() => CommentNoteStore.StageMoves(root, folder, document,
            new[] { Create(3, new NoteMove(" " + segment, 32, 32, hash)) }, token));

        var second = Create(7, new NoteMove(segment, 50, 55, hash));
        var staged = CommentNoteStore.StageMoves(root, folder, document, new[] { Create(3, originalMove), second }, token);
        Require(staged.Single().Id == second.Id, "stage reports only newly inserted notes");
        Expect<CommentNoteConflictException>(() => CommentNoteStore.RollbackMoves(root, folder, document, new[] { first, second }, token));
        Require(CommentNoteStore.Load(root, folder, document, token).Count == 3, "rollback conflict has no partial delete");
        Expect<CommentNoteConflictException>(() => CommentNoteStore.DeleteRestored(root, folder, document, new[] { updated }, token));
        Expect<CommentNoteConflictException>(() => CommentNoteStore.DeleteRestored(root, folder, document, new[] { first, second }, token));
        Require(CommentNoteStore.Load(root, folder, document, token).Count == 3, "restore conflict preserves moved notes and copies");

        CommentNoteStore.RollbackMoves(root, folder, document, staged, token);
        CommentNoteStore.RollbackMoves(root, folder, document, staged, token);
        var afterRollback = CommentNoteStore.Load(root, folder, document, token);
        Require(afterRollback.Count == 2 && afterRollback.Any(note => CommentNoteStore.HasSameVersion(note, updated)),
            "rollback preserves existing notes and can be retried");
        CommentNoteStore.DeleteRestored(root, folder, document, new[] { updated }, token);
        Require(CommentNoteStore.Load(root, folder, document, token).Single().Id == copy.Id, "restore cleanup preserves copied notes");

        const string moveOnlyDocument = "src/MoveOnly.cs";
        var moveOnly = CommentNoteStore.StageMoves(root, folder, moveOnlyDocument, new[] { first }, token);
        CommentNoteStore.RollbackMoves(root, folder, moveOnlyDocument, moveOnly, token);
        Require(CommentNoteStore.Load(root, folder, moveOnlyDocument, token).Count == 0, "rolling back the first move leaves no notes");
        CommentNoteStore.StageMoves(root, folder, moveOnlyDocument, new[] { first }, token);
        Require(CommentNoteStore.AddCopies(root, folder, moveOnlyDocument, new[] { copy }, token) == 1,
            "a moved note does not deduplicate a copy from the same comment");
    }

    private static void Require(bool condition, string scenario)
    {
        if (!condition)
            throw new InvalidOperationException("Notes store check failed: " + scenario);
    }

    private static void Expect<TException>(Action action) where TException : Exception
    {
        try { action(); }
        catch (TException) { return; }

        throw new InvalidOperationException("Notes store check expected " + typeof(TException).Name + ".");
    }
}
