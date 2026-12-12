using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace CommentRapid.VisualStudio;

internal sealed class CommentRestorePlan
{
    private readonly SolutionId? solutionId;
    private readonly string root;
    private readonly List<RestoreFile> files = new();
    private readonly List<string> rows = new();

    private CommentRestorePlan(SolutionId? solutionId, string root)
    {
        this.solutionId = solutionId;
        this.root = root;
    }

    public IReadOnlyList<string> Rows => rows;
    public int RestorableCount => files.Sum(file => file.Notes.Count);
    public IReadOnlyList<string> Targets => files.Select(file => file.Relative).ToArray();

    internal static async Task<CommentRestorePlan> CreateAsync(Solution? solution, string root,
        IReadOnlyList<Document> documents, CommentConfigurationDefaults defaults,
        IProgress<(string Phase, int Completed, int Total)> progress, CancellationToken token,
        IReadOnlyList<ScanProjectFile>? openProjectFiles = null)
    {
        root = Path.GetFullPath(root);
        var plan = new CommentRestorePlan(solution?.Id, root);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var openFiles = openProjectFiles?.Where(file => file.EditorSource is not null)
            .GroupBy(file => file.Path, StringComparer.OrdinalIgnoreCase).ToArray();
        var total = documents.Count + (openFiles?.Length ?? 0);
        var completed = 0;
        progress.Report(("Checking moved notes", completed, total));
        for (var index = 0; index < documents.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var document = solution?.GetDocument(documents[index].Id);
            if (document?.FilePath is { } path && CommentScanPlan.GetRelativePath(root, path) is { } relative && seen.Add(relative))
            {
                if (!CommentScanPlan.IsOrdinarySourcePath(root, relative))
                    plan.rows.Add(relative + " · source path is unavailable or uses a reparse point");
                else if (solution!.GetDocumentIdsWithFilePath(path).Length != 1)
                    plan.rows.Add(relative + " · linked file skipped");
                else
                    await plan.InspectFileAsync(relative, document, null, defaults, token).ConfigureAwait(false);
            }

            progress.Report(("Checking moved notes", ++completed, total));
        }

        if (openFiles is not null)
        {
            foreach (var group in openFiles)
            {
                token.ThrowIfCancellationRequested();
                var file = group.First();
                if (CommentScanPlan.GetRelativePath(root, file.Path) is { } relative && seen.Add(relative) &&
                    !(solution?.GetDocumentIdsWithFilePath(file.Path).Length > 0))
                {
                    if (!CommentScanPlan.IsOrdinarySourcePath(root, relative))
                        plan.rows.Add(relative + " · source path is unavailable or uses a reparse point");
                    else if (group.Select(entry => entry.ProjectPath).Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any())
                        plan.rows.Add(relative + " · linked file skipped");
                    else
                        await plan.InspectFileAsync(relative, null, file, defaults, token).ConfigureAwait(false);
                }

                progress.Report(("Checking moved notes", ++completed, total));
            }
        }

        return plan;
    }

    private async Task InspectFileAsync(string relative, Document? document, ScanProjectFile? openFile,
        CommentConfigurationDefaults defaults, CancellationToken token)
    {
        var count = 0;
        try
        {
            // Scan rules may change after a move. Restore only needs the configured sidecar location.
            var projectPath = document is null ? openFile!.ProjectPath : document.Project.FilePath;
            var config = CommentScanPlan.LoadConfiguration(root, projectPath, defaults, token);
            var notes = LoadMoved(config.NotesFolder, relative, token);
            count = notes.Length;
            if (count == 0)
                return;

            var options = document is null ? CSharpParseOptions.Default : document.Project.ParseOptions as CSharpParseOptions;
            if (options is null || (openFile?.EditorSource is { } openSource &&
                !CommentSourceChanges.CanUseDefaultProjectOptions(openSource, token)))
            {
                rows.Add($"{relative} · {count} moved notes require a loaded C# document");
                return;
            }

            var before = document is null ? openFile!.EditorSource! : await document.GetTextAsync(token).ConfigureAwait(false);
            var after = CommentSourceChanges.PlanRestore(before, options, notes, token);
            files.Add(new RestoreFile(document, document?.FilePath ?? openFile!.Path, projectPath, relative,
                config.NotesFolder, before, after, notes));
            rows.Add($"{relative} · {count} moved notes can be restored");
        }
        catch (Exception error) when (IsReadFailure(error) || error is InvalidOperationException)
        {
            var message = error is InvalidOperationException
                ? $"{count} moved notes could not be matched safely to source"
                : ReadFailureMessage(error);
            rows.Add(relative + " · " + message);
        }
    }

    internal async Task<RestoreResult> ApplyAsync(Workspace? workspace, CommentConfigurationDefaults defaults,
        IProgress<(string Phase, int Completed, int Total)> progress, CancellationToken token)
    {
        var result = new RestoreResult();
        progress.Report(("Restoring comments", 0, files.Count));
        for (var index = 0; index < files.Count && !token.IsCancellationRequested; index++)
        {
            var file = files[index];
            try
            {
                var next = await RevalidateAsync(workspace, file, defaults, token).ConfigureAwait(false);
                if (next is not null)
                {
                    result.Skipped += file.Notes.Count;
                    result.Rows.Add(file.Relative + " · " + next);
                }
                else
                {
                    token.ThrowIfCancellationRequested();
                    // Finish the source and sidecar changes for this file before observing another cancel.
                    var failure = await RestoreFileAsync(workspace, file).ConfigureAwait(false);
                    if (failure is null)
                    {
                        result.Restored += file.Notes.Count;
                        result.Rows.Add($"{file.Relative} · {file.Notes.Count} notes restored");
                    }
                    else
                    {
                        result.Failed += file.Notes.Count;
                        result.Rows.Add(file.Relative + " · " + failure);
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception error) when (IsReadFailure(error))
            {
                result.Failed += file.Notes.Count;
                result.Rows.Add(file.Relative + " · " + ReadFailureMessage(error));
            }

            progress.Report(("Restoring comments", index + 1, files.Count));
        }

        result.Cancelled = token.IsCancellationRequested;
        return result;
    }

    private async Task<string?> RevalidateAsync(Workspace? workspace, RestoreFile file, CommentConfigurationDefaults defaults,
        CancellationToken token)
    {
        var solution = workspace?.CurrentSolution;
        if (!CommentScanPlan.IsOrdinarySourcePath(root, file.Relative))
            return "source path became unavailable or uses a reparse point";

        if (file.Document is { } previewDocument)
        {
            var current = solution?.GetDocument(previewDocument.Id);
            if (solution?.Id != solutionId || current?.FilePath is not { } path ||
                !string.Equals(CommentScanPlan.GetRelativePath(root, path), file.Relative, StringComparison.OrdinalIgnoreCase) ||
                solution!.GetDocumentIdsWithFilePath(path).Length != 1 ||
                !string.Equals(current.Project.FilePath, file.ProjectPath, StringComparison.OrdinalIgnoreCase) ||
                !Equals(current.Project.ParseOptions, previewDocument.Project.ParseOptions))
            {
                return "document or project changed after the preview";
            }
        }
        else if (solution?.GetDocumentIdsWithFilePath(file.Path).Length > 0)
        {
            return "a C# project document became available; preview the restore again";
        }

        var actual = await ReadCurrentSourceAsync(workspace, file, token).ConfigureAwait(false);
        if (!SourceMatches(actual, file.Before))
            return "source changed after the preview";

        var config = CommentScanPlan.LoadConfiguration(root, file.ProjectPath, defaults, token);
        if (!string.Equals(config.NotesFolder, file.NotesFolder, StringComparison.OrdinalIgnoreCase))
            return "notes folder changed after the preview";

        var currentNotes = LoadMoved(file.NotesFolder, file.Relative, token).ToDictionary(note => note.Id);
        return currentNotes.Count != file.Notes.Count || file.Notes.Any(note =>
            !currentNotes.TryGetValue(note.Id, out var found) || !CommentNoteStore.HasSameVersion(found, note))
            ? "moved notes changed after the preview"
            : null;
    }

    private async Task<string?> RestoreFileAsync(Workspace? workspace, RestoreFile file)
    {
        var sourceEdit = await ApplySourceAsync(workspace, file, file.Before, file.After, "Restore CommentRapid notes")
            .ConfigureAwait(false);
        if (sourceEdit.Outcome != WorkspaceEditOutcome.Applied)
            return sourceEdit.Message;

        try
        {
            if (!await CommentWorkspaceEdit.PersistOpenEditAsync(file.Path, file.After, CancellationToken.None).ConfigureAwait(false))
                return "could not verify the restored source was saved; saved notes retained";

            var current = await ReadCurrentSourceAsync(workspace, file, CancellationToken.None).ConfigureAwait(false);
            if (!SourceMatches(current, file.After))
            {
                return "source changed during restore; saved notes retained";
            }

            CommentNoteStore.DeleteRestored(root, file.NotesFolder, file.Relative, file.Notes, CancellationToken.None);
            return null;
        }
        catch (Exception error) when (IsReadFailure(error))
        {
            // The deletion may have conflicted with another restore. Revert source only while
            // every original note still has recoverable data in the sidecar.
            if (!NotesStillAvailable(file))
                return "source restored, but note cleanup could not be verified; source comments retained";

            var rollback = await ApplySourceAsync(workspace, file, file.After, file.Before, "Roll back CommentRapid restore")
                .ConfigureAwait(false);
            var savedRollback = rollback.Outcome == WorkspaceEditOutcome.Applied &&
                await CommentWorkspaceEdit.PersistOpenEditAsync(file.Path, file.Before, CancellationToken.None).ConfigureAwait(false);
            return savedRollback
                ? "note cleanup failed; source restore was rolled back"
                : "note cleanup failed and source rollback could not be verified; saved notes retained";
        }
    }

    private static async Task<SourceText?> ReadCurrentSourceAsync(Workspace? workspace, RestoreFile file, CancellationToken token)
    {
        if (file.Document is { } document)
        {
            var current = workspace?.CurrentSolution.GetDocument(document.Id);
            return current is null ? null : await current.GetTextAsync(token).ConfigureAwait(false);
        }

        return await CommentWorkspaceEdit.GetOpenSourceAsync(file.Path, token).ConfigureAwait(false);
    }

    private static bool SourceMatches(SourceText? actual, SourceText expected) =>
        actual is not null && actual.ContentEquals(expected) && Equals(actual.Encoding, expected.Encoding);

    private static Task<WorkspaceEditResult> ApplySourceAsync(Workspace? workspace, RestoreFile file, SourceText before,
        SourceText after, string undoName) => file.Document is { } document
        ? CommentWorkspaceEdit.ApplyAsync(workspace!, document.Id, before, after, undoName, CancellationToken.None)
        : CommentWorkspaceEdit.ApplyOpenFileAsync(file.Path, before, after, undoName, CancellationToken.None);

    private CommentNote[] LoadMoved(string folder, string relative, CancellationToken token) =>
        CommentNoteStore.Load(root, folder, relative, token).Where(note => note.Move is not null).ToArray();

    private bool NotesStillAvailable(RestoreFile file)
    {
        try
        {
            var retained = LoadMoved(file.NotesFolder, file.Relative, CancellationToken.None)
                .ToDictionary(note => note.Id);
            return file.Notes.All(note => retained.TryGetValue(note.Id, out var found) &&
                found.Move is { } actual && note.Move is { } expected &&
                actual.Offset == expected.Offset && actual.SourceStart == expected.SourceStart &&
                string.Equals(actual.SourceHash, expected.SourceHash, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(actual.Segment, expected.Segment, StringComparison.Ordinal));
        }
        catch (Exception error) when (IsReadFailure(error))
        {
            return false;
        }
    }

    private static bool IsReadFailure(Exception error) => error is
        CommentConfigurationException or CommentNoteStoreException or IOException or UnauthorizedAccessException;

    private static string ReadFailureMessage(Exception error) => error switch
    {
        CommentConfigurationException => "could not load comment configuration",
        CommentNoteStoreException => "could not load or verify saved notes",
        _ => "could not read the source or its saved notes"
    };

    private sealed class RestoreFile
    {
        internal RestoreFile(Document? document, string path, string? projectPath, string relative, string notesFolder, SourceText before,
            SourceText after, IReadOnlyList<CommentNote> notes)
        {
            Document = document;
            Path = path;
            ProjectPath = projectPath;
            Relative = relative;
            NotesFolder = notesFolder;
            Before = before;
            After = after;
            Notes = notes;
        }

        internal Document? Document { get; }
        internal string Path { get; }
        internal string? ProjectPath { get; }
        internal string Relative { get; }
        internal string NotesFolder { get; }
        internal SourceText Before { get; }
        internal SourceText After { get; }
        internal IReadOnlyList<CommentNote> Notes { get; }
    }

    internal sealed class RestoreResult
    {
        public int Restored { get; internal set; }
        public int Skipped { get; internal set; }
        public int Failed { get; internal set; }
        public bool Cancelled { get; internal set; }
        public List<string> Rows { get; } = new();
    }
}
