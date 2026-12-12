using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CommentRapid.VisualStudio;

internal enum NoteFormat
{
    Markdown,
    PlainText
}

internal sealed class NoteAnchor
{
    public NoteAnchor(string? symbol, int lineHint, string contextHash)
    {
        Symbol = symbol;
        LineHint = lineHint;
        ContextHash = contextHash;
    }

    public string? Symbol { get; }
    // Line hints are zero-based in both the editor and the stored document.
    public int LineHint { get; }
    public string ContextHash { get; }
}

internal sealed class NoteMove
{
    public NoteMove(string segment, int offset, int sourceStart, string sourceHash)
    {
        Segment = segment;
        Offset = offset;
        SourceStart = sourceStart;
        SourceHash = sourceHash;
    }

    public string Segment { get; }
    public int Offset { get; }
    public int SourceStart { get; }
    public string SourceHash { get; }
}

internal sealed class CommentNote
{
    public CommentNote(Guid id, NoteFormat format, string text, CommentStyle style, string placement,
        string raw, NoteAnchor anchor, DateTimeOffset createdUtc, DateTimeOffset updatedUtc, NoteMove? move = null)
    {
        Id = id;
        Format = format;
        Text = text;
        Style = style;
        Placement = placement;
        Raw = raw;
        Anchor = anchor;
        CreatedUtc = createdUtc;
        UpdatedUtc = updatedUtc;
        Move = move;
    }

    public Guid Id { get; }
    public NoteFormat Format { get; }
    public string Text { get; }
    public CommentStyle Style { get; }
    public string Placement { get; }
    public string Raw { get; }
    public NoteAnchor Anchor { get; }
    public DateTimeOffset CreatedUtc { get; }
    public DateTimeOffset UpdatedUtc { get; }
    public NoteMove? Move { get; }
}

internal class CommentNoteStoreException : Exception
{
    public CommentNoteStoreException(string message) : base(message) { }
}

internal sealed class CommentNoteConflictException : CommentNoteStoreException
{
    public CommentNoteConflictException(string message) : base(message) { }
}

internal static class CommentNoteStore
{
    private const int MaximumFileBytes = 8 * 1024 * 1024;
    private const int MaximumNotes = 10_000;
    private const int MaximumTextLength = 65_536;
    private const int MaximumRawLength = 262_144;
    private const int MaximumSymbolLength = 4_096;
    private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
    private static readonly string[] UtcTimestampFormats = { "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", "yyyy-MM-dd'T'HH:mm:ssK" };

    public static IReadOnlyList<CommentNote> Load(string solutionRoot, string notesFolder, string document, CancellationToken token)
    {
        var path = new NotePath(solutionRoot, notesFolder, document);
        return Parse(path, ReadBytes(path, token), token).AsReadOnly();
    }

    public static int AddCopies(string solutionRoot, string notesFolder, string document,
        IReadOnlyList<CommentNote> candidates, CancellationToken token)
    {
        var path = new NotePath(solutionRoot, notesFolder, document);
        if (candidates.Count > MaximumNotes)
            throw path.Error("The incoming batch exceeds the note count limit.");

        return Mutate(path, token, notes =>
        {
            var copies = notes.Where(note => note.Move is null).ToArray();
            var exact = copies.ToLookup(ExactKey);
            var claimed = new HashSet<Guid>();
            var seen = new HashSet<((CommentStyle, string, string, string?, string), int)>();
            var pending = new List<CommentNote>();
            foreach (var candidate in candidates)
            {
                token.ThrowIfCancellationRequested();
                Validate(path, candidate);
                if (candidate.Move is not null)
                    throw path.Error("A copied note cannot contain move data.");

                var key = ExactKey(candidate);
                if (!seen.Add(key))
                    continue;

                var match = exact[key].FirstOrDefault();
                if (match is not null)
                    claimed.Add(match.Id);
                else
                    pending.Add(candidate);
            }

            // The context hash survives line shifts. Require a unique pairing of old and new anchors
            // before using it without the line hint so repeated identical comments stay distinct.
            var remaining = copies.Where(note => !claimed.Contains(note.Id)).ToLookup(ContextKey);
            var incoming = pending.ToLookup(ContextKey);
            var ids = new HashSet<Guid>(notes.Select(note => note.Id));
            int added = 0;
            foreach (var candidate in pending)
            {
                token.ThrowIfCancellationRequested();
                var key = ContextKey(candidate);
                if (remaining[key].Count() == 1 && incoming[key].Count() == 1)
                    continue;

                if (!ids.Add(candidate.Id))
                    throw path.Error("Incoming note IDs must be unique.");

                notes.Add(candidate);
                added++;
            }

            return (added, added != 0);
        });
    }

    public static IReadOnlyList<CommentNote> StageMoves(string solutionRoot, string notesFolder, string document,
        IReadOnlyList<CommentNote> candidates, CancellationToken token)
    {
        var path = new NotePath(solutionRoot, notesFolder, document);
        if (candidates.Count > MaximumNotes)
            throw path.Error("The incoming batch exceeds the note count limit.");

        return Mutate<IReadOnlyList<CommentNote>>(path, token, notes =>
        {
            var moved = new Dictionary<(CommentStyle, string, int, int, string), CommentNote?>();
            foreach (var note in notes)
            {
                token.ThrowIfCancellationRequested();
                if (note.Move is not null)
                {
                    var key = MoveIdentity(note);
                    moved[key] = moved.ContainsKey(key) ? null : note;
                }
            }

            var ids = new HashSet<Guid>(notes.Select(note => note.Id));
            var staged = new List<CommentNote>();
            foreach (var candidate in candidates)
            {
                token.ThrowIfCancellationRequested();
                Validate(path, candidate);
                if (candidate.Move is not { } move)
                    throw path.Error("A moved note requires move data.");

                var identity = MoveIdentity(candidate);
                if (moved.TryGetValue(identity, out var existing))
                {
                    if (existing?.Move?.Segment != move.Segment)
                        throw path.Conflict();

                    continue;
                }

                if (!ids.Add(candidate.Id))
                    throw path.Error("Incoming note IDs must be unique.");

                moved.Add(identity, candidate);
                notes.Add(candidate);
                staged.Add(candidate);
            }

            return (staged.AsReadOnly(), staged.Count != 0);
        });
    }

    public static void RollbackMoves(string solutionRoot, string notesFolder, string document,
        IReadOnlyList<CommentNote> staged, CancellationToken token) =>
        RemoveMoves(solutionRoot, notesFolder, document, staged, restoring: false, token);

    public static void DeleteRestored(string solutionRoot, string notesFolder, string document,
        IReadOnlyList<CommentNote> expected, CancellationToken token) =>
        RemoveMoves(solutionRoot, notesFolder, document, expected, restoring: true, token);

    private static void RemoveMoves(string solutionRoot, string notesFolder, string document,
        IReadOnlyList<CommentNote> expected, bool restoring, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (expected.Count == 0)
            return;

        var path = new NotePath(solutionRoot, notesFolder, document);
        Mutate(path, token, notes =>
        {
            var currentNotes = notes.ToDictionary(note => note.Id);
            var remove = new HashSet<Guid>();
            foreach (var note in expected)
            {
                token.ThrowIfCancellationRequested();
                if (note.Move is null || !remove.Add(note.Id))
                    throw path.Error("Expected a batch of distinct moved notes.");

                if (currentNotes.TryGetValue(note.Id, out var current))
                {
                    if (!HasSameVersion(current, note))
                        throw path.Conflict();
                }
                else if (restoring)
                {
                    throw path.Conflict();
                }
            }

            // A restore was planned against the whole moved set. A concurrent copy is unrelated,
            // while a concurrent move changes which source and sidecar state must be committed.
            if (restoring && notes.Count(note => note.Move is not null) != remove.Count)
                throw path.Conflict();

            // An empty JSON document preserves a preexisting sidecar's identity. The staged notes
            // do not carry provenance that would prove whether the sidecar was created by the move.
            int removed = notes.RemoveAll(note => remove.Contains(note.Id));
            return (removed, removed != 0);
        });
    }

    public static CommentNote Update(string solutionRoot, string notesFolder, string document, CommentNote expected,
        string text, NoteFormat format, CancellationToken token)
    {
        var path = new NotePath(solutionRoot, notesFolder, document);
        return Mutate(path, token, notes =>
        {
            int index = FindExpected(path, notes, expected);
            var current = notes[index];
            if (current.Text == text && current.Format == format)
                return (current, false);

            var now = DateTimeOffset.UtcNow;
            if (now <= current.UpdatedUtc)
                now = current.UpdatedUtc == DateTimeOffset.MaxValue ? current.UpdatedUtc : current.UpdatedUtc.AddTicks(1);
            var updated = new CommentNote(current.Id, format, text, current.Style, current.Placement, current.Raw,
                current.Anchor, current.CreatedUtc, now, current.Move);
            Validate(path, updated);
            notes[index] = updated;
            return (updated, true);
        });
    }

    public static void Delete(string solutionRoot, string notesFolder, string document, CommentNote expected, CancellationToken token)
    {
        var path = new NotePath(solutionRoot, notesFolder, document);
        Mutate(path, token, notes =>
        {
            notes.RemoveAt(FindExpected(path, notes, expected));
            return (true, true);
        });
    }

    private static T Mutate<T>(NotePath path, CancellationToken token, Func<List<CommentNote>, (T Result, bool Changed)> edit)
    {
        token.ThrowIfCancellationRequested();
        var mutexPath = Path.DirectorySeparatorChar == '\\' ? path.Absolute.ToUpperInvariant() : path.Absolute;
        using var sha = SHA256.Create();
        var mutexName = "CommentRapid-" + BitConverter.ToString(sha.ComputeHash(Utf8.GetBytes(mutexPath))).Replace("-", string.Empty);
        using var mutex = new Mutex(false, mutexName);
        bool ownsMutex = false;
        try
        {
            while (!ownsMutex)
            {
                token.ThrowIfCancellationRequested();
                try { ownsMutex = mutex.WaitOne(100); }
                catch (AbandonedMutexException) { ownsMutex = true; }
            }

            var original = ReadBytes(path, token);
            var notes = Parse(path, original, token);
            var (result, changed) = edit(notes);
            if (changed)
                Write(path, notes, original, token);

            return result;
        }
        finally
        {
            if (ownsMutex)
                mutex.ReleaseMutex();
        }
    }

    private static int FindExpected(NotePath path, List<CommentNote> notes, CommentNote expected)
    {
        var index = notes.FindIndex(note => note.Id == expected.Id);
        if (index >= 0 && HasSameVersion(notes[index], expected))
            return index;

        throw path.Conflict();
    }

    internal static bool HasSameVersion(CommentNote current, CommentNote expected) =>
        current.Id == expected.Id && current.Format == expected.Format && current.Text == expected.Text &&
        current.Style == expected.Style && current.Placement == expected.Placement && current.Raw == expected.Raw &&
        current.CreatedUtc == expected.CreatedUtc && current.UpdatedUtc == expected.UpdatedUtc &&
        current.Anchor.Symbol == expected.Anchor.Symbol && current.Anchor.LineHint == expected.Anchor.LineHint &&
        current.Anchor.ContextHash == expected.Anchor.ContextHash && MoveKey(current.Move) == MoveKey(expected.Move);

    private static (CommentStyle, string, string, string?, string) ContextKey(CommentNote note) =>
        (note.Style, note.Placement, note.Raw, note.Anchor.Symbol, note.Anchor.ContextHash.ToUpperInvariant());

    private static ((CommentStyle, string, string, string?, string), int) ExactKey(CommentNote note) =>
        (ContextKey(note), note.Anchor.LineHint);

    private static (string Segment, int Offset, int SourceStart, string SourceHash)? MoveKey(NoteMove? move) =>
        move is null ? null : (move.Segment, move.Offset, move.SourceStart, move.SourceHash);

    private static (CommentStyle, string, int, int, string) MoveIdentity(CommentNote note)
    {
        var move = note.Move!;
        return (note.Style, note.Raw, move.Offset, move.SourceStart, move.SourceHash.ToUpperInvariant());
    }

    private static byte[]? ReadBytes(NotePath path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            if (!path.Check(createDirectories: false, token))
                return null;

            using var stream = new FileStream(path.Absolute, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > MaximumFileBytes)
                throw path.Error("The notes file exceeds the 8 MiB limit.");

            var bytes = new byte[(int)stream.Length];
            int offset = 0;
            while (offset < bytes.Length)
            {
                token.ThrowIfCancellationRequested();
                int count = stream.Read(bytes, offset, Math.Min(bytes.Length - offset, 64 * 1024));
                if (count == 0)
                    throw path.Conflict();

                offset += count;
            }

            if (stream.ReadByte() != -1)
                throw path.Conflict();

            return bytes;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw path.Error("The notes file could not be read.");
        }
    }

    private static List<CommentNote> Parse(NotePath path, byte[]? bytes, CancellationToken token)
    {
        var notes = new List<CommentNote>();
        if (bytes is null)
            return notes;

        try
        {
            using var stream = new MemoryStream(bytes);
            using var text = new StreamReader(stream, Utf8);
            using var reader = new JsonTextReader(text) { MaxDepth = 16, DateParseHandling = DateParseHandling.None };
            var root = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
            if (reader.Read())
                throw path.Error("Expected a single JSON object.", root);

            RequireProperties(path, root, "schemaVersion", "document", "notes");
            if (root["schemaVersion"] is not JValue { Type: JTokenType.Integer } version || version.ToString(Formatting.None) != "1")
                throw path.Error("schemaVersion must be 1.", root["schemaVersion"] ?? root);

            if (root["document"] is not JValue { Type: JTokenType.String } document || (string?)document != path.Document)
                throw path.Error("document must match the source path relative to the solution.", root["document"] ?? root);

            if (root["notes"] is not JArray items || items.Count > MaximumNotes)
                throw path.Error($"notes must be an array of at most {MaximumNotes:N0} items.", root["notes"] ?? root);

            var ids = new HashSet<Guid>();
            foreach (var item in items)
            {
                token.ThrowIfCancellationRequested();
                var note = ParseNote(path, item);
                if (!ids.Add(note.Id))
                    throw path.Error("Note IDs must be unique.", item);

                notes.Add(note);
            }

            return notes;
        }
        catch (JsonReaderException error)
        {
            throw path.Error($"Invalid JSON at line {error.LineNumber}, column {error.LinePosition}.");
        }
        catch (DecoderFallbackException)
        {
            throw path.Error("The notes file uses invalid text encoding.");
        }
    }

    private static CommentNote ParseNote(NotePath path, JToken item)
    {
        if (item is not JObject entry)
            throw path.Error("A note must be an object.", item);

        RequireProperties(path, entry, "id", "format", "text", "origin", "anchor", "createdUtc", "updatedUtc");
        if (!Guid.TryParseExact(ReadString(path, entry, "id", 36), "D", out Guid id) || id == Guid.Empty)
            throw path.Error("id must be a nonempty GUID.", entry["id"]);

        var format = ReadString(path, entry, "format", 9) switch
        {
            "markdown" => NoteFormat.Markdown,
            "plainText" => NoteFormat.PlainText,
            _ => throw path.Error("format must be 'markdown' or 'plainText'.", entry["format"])
        };

        if (entry["origin"] is not JObject origin)
            throw path.Error("origin must be an object.", entry["origin"] ?? entry);

        RequireProperties(path, origin, "style", "placement", "raw", "move");
        var style = ReadString(path, origin, "style", 6) switch
        {
            "line" => CommentStyle.Line,
            "block" => CommentStyle.Block,
            "xmlDoc" => CommentStyle.XmlDoc,
            _ => throw path.Error("origin.style must be 'line', 'block', or 'xmlDoc'.", origin["style"])
        };
        string placement = ReadString(path, origin, "placement", 16);
        if (!IsPlacement(placement))
            throw path.Error("origin.placement must be 'above', 'trailing', or 'inline'.", origin["placement"]);

        if (entry["anchor"] is not JObject anchor)
            throw path.Error("anchor must be an object.", entry["anchor"] ?? entry);

        RequireProperties(path, anchor, "symbol", "lineHint", "contextHash");
        string? symbol = anchor["symbol"]?.Type is JTokenType.Null or null
            ? null : ReadString(path, anchor, "symbol", MaximumSymbolLength);
        if (anchor["lineHint"] is not JValue { Type: JTokenType.Integer } line ||
            !int.TryParse(line.ToString(Formatting.None), NumberStyles.None, CultureInfo.InvariantCulture, out int lineHint))
        {
            throw path.Error("anchor.lineHint must be a nonnegative integer.", anchor["lineHint"] ?? anchor);
        }

        string hash = ReadString(path, anchor, "contextHash", 71);
        if (!IsContextHash(hash))
            throw path.Error("anchor.contextHash must be a SHA-256 digest.", anchor["contextHash"]);

        var created = ReadTimestamp(path, entry, "createdUtc");
        var updated = ReadTimestamp(path, entry, "updatedUtc");
        if (updated < created)
            throw path.Error("updatedUtc must be at or after createdUtc.", entry["updatedUtc"]);

        NoteMove? move = null;
        if (origin["move"] is { } moveToken)
        {
            if (moveToken is not JObject moveObject)
                throw path.Error("origin.move must be an object.", moveToken);
            RequireProperties(path, moveObject, "segment", "offset", "sourceStart", "sourceHash");
            string sourceHash = ReadString(path, moveObject, "sourceHash", 71);
            if (!IsContextHash(sourceHash))
                throw path.Error("origin.move.sourceHash must be a SHA-256 digest.", moveObject["sourceHash"]);
            move = new NoteMove(ReadString(path, moveObject, "segment", MaximumRawLength),
                ReadPosition(path, moveObject, "offset"), ReadPosition(path, moveObject, "sourceStart"), sourceHash);
        }

        return new CommentNote(id, format, ReadString(path, entry, "text", MaximumTextLength, allowEmpty: true),
            style, placement, ReadString(path, origin, "raw", MaximumRawLength), new NoteAnchor(symbol, lineHint, hash), created, updated, move);
    }

    private static int ReadPosition(NotePath path, JObject value, string field)
    {
        if (value[field] is JValue { Type: JTokenType.Integer } position &&
            int.TryParse(position.ToString(Formatting.None), NumberStyles.None, CultureInfo.InvariantCulture, out int result))
        {
            return result;
        }
        throw path.Error($"origin.move.{field} must be a nonnegative integer.", value[field] ?? value);
    }

    private static void RequireProperties(NotePath path, JObject value, params string[] allowed)
    {
        foreach (var property in value.Properties())
        {
            if (!allowed.Contains(property.Name, StringComparer.Ordinal))
                throw path.Error("Unknown property in the notes file.", property);
        }
    }

    private static string ReadString(NotePath path, JObject value, string field, int max, bool allowEmpty = false)
    {
        var token = value[field];
        if (token?.Type == JTokenType.String && (string?)token is string text && text.Length <= max &&
            (allowEmpty || !string.IsNullOrWhiteSpace(text)))
        {
            return text;
        }

        throw path.Error($"{field} must be a valid string of at most {max:N0} characters.", token ?? value);
    }

    private static DateTimeOffset ReadTimestamp(NotePath path, JObject value, string field)
    {
        string text = ReadString(path, value, field, 33);
        if ((text.EndsWith("Z", StringComparison.Ordinal) || text.EndsWith("+00:00", StringComparison.Ordinal)) &&
            DateTimeOffset.TryParseExact(text, UtcTimestampFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var timestamp) &&
            timestamp.Offset == TimeSpan.Zero)
        {
            return timestamp;
        }

        throw path.Error($"{field} must be an ISO 8601 UTC timestamp.", value[field]);
    }

    private static bool IsPlacement(string value) => value is "above" or "trailing" or "inline";

    private static bool IsContextHash(string value)
    {
        if (value.Length != 71 || !value.StartsWith("sha256:", StringComparison.Ordinal))
            return false;

        for (int index = 7; index < value.Length; index++)
        {
            if (!Uri.IsHexDigit(value[index]))
                return false;
        }

        return true;
    }

    private static void Validate(NotePath path, CommentNote note)
    {
        if (note.Id == Guid.Empty || note.Format is not (NoteFormat.Markdown or NoteFormat.PlainText) ||
            note.Style is not (CommentStyle.Line or CommentStyle.Block or CommentStyle.XmlDoc) || !IsPlacement(note.Placement) ||
            note.Text.Length > MaximumTextLength || note.Raw.Length > MaximumRawLength || string.IsNullOrWhiteSpace(note.Raw) ||
            note.Anchor.LineHint < 0 || !IsContextHash(note.Anchor.ContextHash) ||
            (note.Anchor.Symbol is string symbol && (string.IsNullOrWhiteSpace(symbol) || symbol.Length > MaximumSymbolLength)) ||
            note.CreatedUtc.Offset != TimeSpan.Zero || note.UpdatedUtc.Offset != TimeSpan.Zero || note.UpdatedUtc < note.CreatedUtc ||
            (note.Move is { } move && (move.Offset < 0 || move.SourceStart < 0 || move.Segment.Length > MaximumRawLength ||
                string.IsNullOrWhiteSpace(move.Segment) || !IsContextHash(move.SourceHash))))
        {
            throw path.Error("The note contains invalid fields or exceeds the size limit.");
        }
    }

    private static JObject SerializeNote(CommentNote note)
    {
        var origin = new JObject
        {
            ["style"] = note.Style switch { CommentStyle.Line => "line", CommentStyle.Block => "block", _ => "xmlDoc" },
            ["placement"] = note.Placement,
            ["raw"] = note.Raw
        };
        if (note.Move is { } move)
            origin["move"] = new JObject
            {
                ["segment"] = move.Segment,
                ["offset"] = move.Offset,
                ["sourceStart"] = move.SourceStart,
                ["sourceHash"] = move.SourceHash
            };
        return new JObject
        {
            ["id"] = note.Id.ToString("D"),
            ["format"] = note.Format == NoteFormat.Markdown ? "markdown" : "plainText",
            ["text"] = note.Text,
            ["origin"] = origin,
            ["anchor"] = new JObject
            {
                ["symbol"] = note.Anchor.Symbol is string symbol ? new JValue(symbol) : JValue.CreateNull(),
                ["lineHint"] = note.Anchor.LineHint,
                ["contextHash"] = note.Anchor.ContextHash
            },
            ["createdUtc"] = note.CreatedUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            ["updatedUtc"] = note.UpdatedUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)
        };
    }

    private static void Write(NotePath path, List<CommentNote> notes, byte[]? original, CancellationToken token)
    {
        if (notes.Count > MaximumNotes ||
            notes.Sum(note => (long)note.Text.Length + note.Raw.Length + (note.Anchor.Symbol?.Length ?? 0) + (note.Move?.Segment.Length ?? 0)) > MaximumFileBytes)
            throw path.Error("The notes exceed the file size or count limit.");

        var entries = new JArray();
        foreach (var note in notes)
        {
            token.ThrowIfCancellationRequested();
            entries.Add(SerializeNote(note));
        }

        var json = new JObject { ["schemaVersion"] = 1, ["document"] = path.Document, ["notes"] = entries };
        byte[] encoded;
        try
        {
            using var text = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
            using (var writer = new JsonTextWriter(text) { Formatting = Formatting.Indented, CloseOutput = false })
                json.WriteTo(writer);
            text.WriteLine();
            var serialized = text.ToString();
            if (Utf8.GetByteCount(serialized) > MaximumFileBytes)
                throw path.Error("The notes file would exceed the 8 MiB limit.");

            encoded = Utf8.GetBytes(serialized);
        }
        catch (EncoderFallbackException)
        {
            throw path.Error("The note contains invalid Unicode text.");
        }

        string temporary = Path.Combine(Path.GetDirectoryName(path.Absolute)!, ".commentrapid-" + Guid.NewGuid().ToString("N") + ".tmp");
        bool created = false;
        try
        {
            path.Check(createDirectories: true, token);
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                stream.Write(encoded, 0, encoded.Length);
                stream.Flush(flushToDisk: true);
            }

            var current = ReadBytes(path, token);
            if (original is null ? current is not null : current is null || !original.SequenceEqual(current))
                throw path.Conflict();

            bool exists = path.Check(createDirectories: false, token);
            if (exists != (original is not null))
                throw path.Conflict();

            token.ThrowIfCancellationRequested();
            if (exists)
                File.Replace(temporary, path.Absolute, null);
            else
                File.Move(temporary, path.Absolute);

            created = false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw path.Error("The notes file could not be committed.");
        }
        finally
        {
            if (created)
            {
                try
                {
                    path.Check(createDirectories: false, CancellationToken.None);
                    File.Delete(temporary);
                }
                catch (Exception error) when (error is CommentNoteStoreException or IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private sealed class NotePath
    {
        private readonly string root;
        private readonly string[] components;
        private readonly string relative;

        public NotePath(string solutionRoot, string notesFolder, string document)
        {
            try
            {
                root = Path.GetFullPath(solutionRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                Document = NormalizeRelative(document);
                relative = NormalizeRelative(notesFolder) + "/" + Document + ".json";
                components = relative.Split('/');
                Absolute = Path.GetFullPath(Path.Combine(root, string.Join(Path.DirectorySeparatorChar.ToString(), components)));
                var comparison = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (!Absolute.StartsWith(root, comparison))
                    throw new ArgumentException();
            }
            catch (Exception error) when (error is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException)
            {
                throw new CommentNoteStoreException("The notes path must resolve inside the solution and use valid relative path components.");
            }
        }

        public string Absolute { get; }
        public string Document { get; }

        public bool Check(bool createDirectories, CancellationToken token)
        {
            if (!Directory.Exists(root))
            {
                if (createDirectories)
                    throw Error("The solution directory is unavailable.");

                return false;
            }

            string path = root;
            for (int index = 0; index < components.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                path = Path.Combine(path, components[index]);
                bool isDirectory = index < components.Length - 1;
                var attributes = GetAttributes(path);
                if (attributes is null && isDirectory && createDirectories)
                {
                    Directory.CreateDirectory(path);
                    attributes = GetAttributes(path);
                }

                if (attributes is null)
                    return false;

                if ((attributes.Value & FileAttributes.ReparsePoint) != 0 ||
                    ((attributes.Value & FileAttributes.Directory) != 0) != isDirectory)
                {
                    throw Error("The notes path must use ordinary directories and files inside the solution.");
                }
            }

            return true;
        }

        public CommentNoteStoreException Error(string message, JToken? location = null)
        {
            string line = location is IJsonLineInfo info && info.HasLineInfo()
                ? $" (line {info.LineNumber}, column {info.LinePosition})" : string.Empty;
            return new CommentNoteStoreException(relative + line + ". " + message);
        }

        public CommentNoteConflictException Conflict() => new CommentNoteConflictException(relative + ". The notes changed. Reopen the note and try again.");

        private static FileAttributes? GetAttributes(string path)
        {
            try { return File.GetAttributes(path); }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        private static string NormalizeRelative(string value)
        {
            var normalized = value.Replace('\\', '/');
            foreach (var part in normalized.Split('/'))
            {
                if (string.IsNullOrWhiteSpace(part) || part.EndsWith(".", StringComparison.Ordinal) ||
                    part.EndsWith(" ", StringComparison.Ordinal) || part.Any(IsInvalidPathCharacter) || IsDeviceName(part))
                {
                    throw new ArgumentException();
                }
            }

            return normalized;
        }

        private static bool IsInvalidPathCharacter(char character) =>
            char.IsControl(character) || "<>:\"|?*".IndexOf(character) >= 0;

        private static bool IsDeviceName(string component)
        {
            var name = component.Split('.')[0].TrimEnd().ToUpperInvariant();
            return name is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
                (name.Length == 4 && (name.StartsWith("COM", StringComparison.Ordinal) || name.StartsWith("LPT", StringComparison.Ordinal)) &&
                    "123456789¹²³".IndexOf(name[3]) >= 0);
        }
    }
}
