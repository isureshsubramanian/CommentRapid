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

internal enum ScanScope { Solution, Project, File }

internal sealed class CommentScanMatch
{
    public CommentScanMatch(string path, string relativePath, int line, CommentAction action)
    {
        Path = path;
        RelativePath = relativePath;
        Line = line;
        Action = action;
    }

    public string Path { get; }
    public string RelativePath { get; }
    public int Line { get; }
    private CommentAction Action { get; }

    public override string ToString() => $"{RelativePath}({Line + 1}) · {Action}";
}

internal sealed class ScanProjectFile
{
    public ScanProjectFile(string path, string? projectPath, string? projectName, SourceText? editorSource = null)
    {
        Path = path;
        ProjectPath = projectPath;
        ProjectName = projectName;
        EditorSource = editorSource;
    }

    public string Path { get; }
    public string? ProjectPath { get; }
    public string? ProjectName { get; }
    public SourceText? EditorSource { get; }
}

internal sealed class CommentScanPlan
{
    private readonly string root;
    private readonly List<ScanFile> copyFiles = new();
    private readonly List<PlannedMove> moveFiles = new();
    private const int MaxVisibleRows = 5_000;

    private CommentScanPlan(string root) => this.root = root;

    public List<object> Rows { get; } = new();
    public Dictionary<CommentExclusion, int> Exclusions { get; } = new();
    public int CollapseCount { get; private set; }
    public int CopyCount { get; private set; }
    public int MoveCount { get; private set; }
    public int ReadyToMove => moveFiles.Sum(file => file.Regions.Count);
    public IReadOnlyList<string> MoveTargets => moveFiles.Select(file => file.Relative).ToArray();
    public int SkippedFiles { get; private set; }
    public int FailedFiles { get; private set; }
    public int HiddenRows { get; private set; }
    public int DiscoveredFiles { get; private set; }
    public bool UsedProjectFiles { get; private set; }
    public GitGuardReport? MoveGitStatus { get; private set; }

    internal static Document[] FindWorkspaceFiles(Solution? solution, ScanScope scope, string? activeFile)
    {
        if (solution is null)
            return Array.Empty<Document>();

        var projects = solution.Projects.Where(project => project.Language == LanguageNames.CSharp);
        if (scope != ScanScope.Solution)
        {
            var active = activeFile is null ? null : solution.GetDocumentIdsWithFilePath(activeFile)
                .Select(solution.GetDocument).Where(document => document?.Project.Language == LanguageNames.CSharp).ToArray();
            if (active is not { Length: 1 } || active[0] is not { } activeDocument)
                return Array.Empty<Document>();

            projects = new[] { activeDocument.Project };
        }

        return projects.SelectMany(project => project.Documents)
            .Where(document => document.FilePath is not null &&
                string.Equals(Path.GetExtension(document.FilePath), ".cs", StringComparison.OrdinalIgnoreCase) &&
                (scope != ScanScope.File || string.Equals(activeFile, document.FilePath, StringComparison.OrdinalIgnoreCase)))
            .GroupBy(document => document.FilePath!, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First()).OrderBy(document => document.FilePath, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static async Task<CommentScanPlan> CreateAsync(Solution? solution, string root, IReadOnlyList<Document> workspaceFiles,
        IReadOnlyList<ScanProjectFile> projectFiles, ISet<string> unsaved, CommentConfigurationDefaults defaults,
        IProgress<(string Phase, int Completed, int Total)> progress, CancellationToken token)
    {
        root = Path.GetFullPath(root);
        var plan = new CommentScanPlan(root);
        var files = workspaceFiles.Select(document => new ScanTarget(document.FilePath!, document.Project.FilePath, document.Project.Name,
                document, solution!.GetDocumentIdsWithFilePath(document.FilePath!).Length != 1))
            .Concat(projectFiles.GroupBy(file => file.Path, StringComparer.OrdinalIgnoreCase).Select(group =>
            {
                var file = group.First();
                return new ScanTarget(file.Path, file.ProjectPath, file.ProjectName, null,
                    group.Select(item => item.ProjectPath).Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any() ||
                    (solution is not null && solution.GetDocumentIdsWithFilePath(file.Path).Length > 1), file.EditorSource);
            })).ToArray();
        plan.DiscoveredFiles = files.Length;
        plan.UsedProjectFiles = projectFiles.Count != 0;

        progress.Report(("Parsing comments", 0, files.Length));
        for (int index = 0; index < files.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var file = files[index];
            var relative = GetRelativePath(root, file.Path);
            if (relative is null || file.IsLinked || (file.Document is null && file.EditorSource is null && unsaved.Contains(file.Path)))
            {
                plan.SkippedFiles++;
                if (relative is not null)
                    plan.AddRow(relative + (file.IsLinked ? " · linked file skipped" : " · save changes before scanning"));
            }
            else
            {
                try
                {
                    var config = LoadConfiguration(root, file.ProjectPath, defaults, token);
                    if (config.IncludesDocument(relative, file.ProjectName))
                    {
                        var source = file.Document is { } document
                            ? await document.GetTextAsync(token).ConfigureAwait(false) : file.EditorSource ?? ReadSavedSource(file.Path, token);
                        plan.ScanSource(file, source, relative, config, token);
                    }
                    else
                        plan.SkippedFiles++;
                }
                catch (Exception error) when (error is CommentConfigurationException or IOException or UnauthorizedAccessException)
                {
                    plan.FailedFiles++;
                    plan.AddRow(relative + " · " + (error is CommentConfigurationException ? error.Message : "Could not read source."));
                }
            }
            progress.Report(("Parsing comments", index + 1, files.Length));
        }

        if (plan.moveFiles.Count > 0)
        {
            progress.Report(("Checking Git status for move matches", 0, plan.moveFiles.Count));
            plan.MoveGitStatus = await CommentGitGuard.InspectAsync(root, plan.MoveTargets, token).ConfigureAwait(false);
            foreach (var path in plan.MoveGitStatus.DirtyPaths)
                plan.AddRow(path + " · Git reports local changes");
            foreach (var path in plan.MoveGitStatus.UncheckedPaths)
                plan.AddRow(path + " · Git status unavailable");
        }

        return plan;
    }

    public async Task<CopyResult> CopyAsync(Workspace? workspace, ISet<string> unsaved, CommentConfigurationDefaults defaults,
        IProgress<(string Phase, int Completed, int Total)> progress, CancellationToken token)
    {
        var result = new CopyResult();
        progress.Report(("Writing notes", 0, copyFiles.Count));
        for (int index = 0; index < copyFiles.Count && !token.IsCancellationRequested; index++)
        {
            var planned = copyFiles[index];
            try
            {
                var currentSolution = workspace?.CurrentSolution;
                var current = planned.Target.Document is { } original ? currentSolution?.GetDocument(original.Id) : null;
                var editorSource = planned.Target.EditorSource is null ? null
                    : await CommentWorkspaceEdit.GetOpenSourceAsync(planned.Target.Path, token).ConfigureAwait(false);
                bool sourceUnchanged = planned.Target.Document is { } originalDocument
                    ? current?.FilePath is { } currentPath && currentSolution!.Id == originalDocument.Project.Solution.Id &&
                      string.Equals(GetRelativePath(root, currentPath), planned.Relative, StringComparison.OrdinalIgnoreCase) &&
                      currentSolution.GetDocumentIdsWithFilePath(currentPath).Length == 1 &&
                      Equals(current.Project.ParseOptions, originalDocument.Project.ParseOptions) &&
                      (await current.GetTextAsync(token).ConfigureAwait(false)).ContentEquals(planned.Source)
                    : (currentSolution is null || currentSolution.GetDocumentIdsWithFilePath(planned.Target.Path).Length <= 1) &&
                      (editorSource is not null ? editorSource.ContentEquals(planned.Source)
                          : !unsaved.Contains(planned.Target.Path) && ReadSavedSource(planned.Target.Path, token).ContentEquals(planned.Source));
                if (!sourceUnchanged)
                {
                    result.Skipped += planned.Copies.Count;
                    result.Rows.Add(planned.Relative + " · source changed after the preview");
                }
                else
                {
                    var config = LoadConfiguration(root, current?.Project.FilePath ?? planned.Target.ProjectPath, defaults, token);
                    if (!string.Equals(config.NotesFolder, planned.NotesFolder, StringComparison.OrdinalIgnoreCase) ||
                        !config.IncludesDocument(planned.Relative, current?.Project.Name ?? planned.Target.ProjectName) ||
                        planned.Copies.Any(copy => config.Match(copy.Region, token) != CommentAction.Copy))
                    {
                        result.Skipped += planned.Copies.Count;
                        result.Rows.Add(planned.Relative + " · configuration changed after the preview");
                    }
                    else
                    {
                        token.ThrowIfCancellationRequested();
                        // Once a file starts, complete its atomic write before honoring cancellation.
                        int count = CommentNoteStore.AddCopies(root, planned.NotesFolder, planned.Relative,
                            planned.Copies.Select(copy => copy.Note).ToArray(), CancellationToken.None);
                        result.Created += count;
                        result.Skipped += planned.Copies.Count - count;
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception error) when (error is CommentConfigurationException or CommentNoteStoreException or IOException or UnauthorizedAccessException)
            {
                result.Failed += planned.Copies.Count;
                result.Rows.Add(planned.Relative + " · " +
                    (error is CommentConfigurationException or CommentNoteStoreException ? error.Message : "Could not write notes."));
            }
            progress.Report(("Writing notes", index + 1, copyFiles.Count));
        }
        result.Cancelled = token.IsCancellationRequested;
        return result;
    }

    public async Task<MoveResult> MoveAsync(Workspace? workspace, CommentConfigurationDefaults defaults,
        IProgress<(string Phase, int Completed, int Total)> progress, CancellationToken token)
    {
        var result = new MoveResult();
        progress.Report(("Moving comments", 0, moveFiles.Count));
        for (int index = 0; index < moveFiles.Count && !token.IsCancellationRequested; index++)
        {
            var planned = moveFiles[index];
            int count = planned.Regions.Count;
            IReadOnlyList<CommentNote> staged = Array.Empty<CommentNote>();
            bool sourceAttempted = false;
            try
            {
                var solution = workspace?.CurrentSolution;
                var original = planned.Target.Document;
                var document = original is null ? null : solution?.GetDocument(original.Id);
                if (!IsOrdinarySourcePath(root, planned.Relative) ||
                    (original is not null && (document?.FilePath is not { } path || solution!.Id != original.Project.Solution.Id ||
                     !string.Equals(GetRelativePath(root, path), planned.Relative, StringComparison.OrdinalIgnoreCase) ||
                     solution.GetDocumentIdsWithFilePath(path).Length != 1 ||
                     !Equals(document.Project.ParseOptions, original.Project.ParseOptions))))
                {
                    result.Skipped += count;
                    result.Rows.Add(planned.Relative + " · source or project changed after the preview");
                    continue;
                }

                var options = document?.Project.ParseOptions as CSharpParseOptions ?? CSharpParseOptions.Default;
                var before = document is not null ? await document.GetTextAsync(token).ConfigureAwait(false)
                    : await CommentWorkspaceEdit.GetOpenSourceAsync(planned.Target.Path, token).ConfigureAwait(false);
                var config = LoadConfiguration(root, document?.Project.FilePath ?? planned.Target.ProjectPath, defaults, token);
                if (before is null || !before.ContentEquals(planned.Source) || !Equals(before.Encoding, planned.Source.Encoding) ||
                    !string.Equals(config.NotesFolder, planned.NotesFolder, StringComparison.OrdinalIgnoreCase) ||
                    !config.IncludesDocument(planned.Relative, document?.Project.Name ?? planned.Target.ProjectName) ||
                    planned.Regions.Any(region => config.Match(region, token) != CommentAction.Move))
                {
                    result.Skipped += count;
                    result.Rows.Add(planned.Relative + " · source or configuration changed after the preview");
                    continue;
                }

                var edit = CommentSourceChanges.PlanMove(before, options, planned.Regions, token);
                var anchors = new CommentNoteAnchors(before.ToString(), options, token);
                var now = DateTimeOffset.UtcNow;
                var notes = planned.Regions.Select((region, offset) => new CommentNote(Guid.NewGuid(), NoteFormat.Markdown,
                    region.Text, region.Style, region.IsTrailing ? "trailing" : "above", region.Raw, anchors.Create(region), now, now, edit.Moves[offset])).ToArray();
                token.ThrowIfCancellationRequested();
                staged = CommentNoteStore.StageMoves(root, planned.NotesFolder, planned.Relative, notes, CancellationToken.None);
                sourceAttempted = true;
                const string undoName = "CommentRapid: Move comments to notes";
                var changed = document is not null
                    ? await CommentWorkspaceEdit.ApplyAsync(workspace!, document.Id, before, edit.After, undoName, CancellationToken.None).ConfigureAwait(false)
                    : await CommentWorkspaceEdit.ApplyOpenFileAsync(planned.Target.Path, before, edit.After, undoName, CancellationToken.None).ConfigureAwait(false);
                if (changed.Outcome == WorkspaceEditOutcome.Applied)
                {
                    result.Moved += count;
                    result.Created += staged.Count;
                }
                else
                {
                    result.Failed += count;
                    result.Rows.Add(planned.Relative + " · " + changed.Message);
                    if (changed.Outcome == WorkspaceEditOutcome.Unchanged)
                        RollbackNotes(planned, staged, result);
                    else
                        result.Rows.Add(planned.Relative + " · saved notes retained for recovery");
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested && !sourceAttempted)
            {
                break;
            }
            catch (Exception error) when (error is CommentConfigurationException or CommentNoteStoreException or IOException or
                UnauthorizedAccessException or InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                result.Failed += count;
                var detail = error is CommentConfigurationException or CommentNoteStoreException ? error.Message : "Could not complete the source edit.";
                result.Rows.Add(planned.Relative + " · " + detail);
                if (!sourceAttempted)
                    RollbackNotes(planned, staged, result);
                else
                    result.Rows.Add(planned.Relative + " · saved notes retained for recovery");
            }
            finally
            {
                progress.Report(("Moving comments", index + 1, moveFiles.Count));
            }
        }
        result.Cancelled = token.IsCancellationRequested;
        return result;
    }

    private void RollbackNotes(PlannedMove planned, IReadOnlyList<CommentNote> staged, MoveResult result)
    {
        if (staged.Count == 0)
            return;
        try
        {
            CommentNoteStore.RollbackMoves(root, planned.NotesFolder, planned.Relative, staged, CancellationToken.None);
        }
        catch (CommentNoteStoreException error)
        {
            result.Rows.Add(planned.Relative + " · " + error.Message + " Saved notes retained for recovery.");
        }
    }

    private void ScanSource(ScanTarget file, SourceText source, string relative, CommentConfiguration config, CancellationToken token)
    {
        var options = file.Document?.Project.ParseOptions as CSharpParseOptions;
        var matches = new List<(CommentRegion Region, CommentAction? Action, CommentExclusion Exclusion)>();
        foreach (var region in CommentScanner.ScanCandidates(source, token, options))
        {
            var action = config.Match(region, token, out var exclusion);
            matches.Add((region, action, exclusion));
        }

        var copies = new List<(CommentRegion Region, CommentNote Note)>();
        var moves = new List<CommentRegion>();
        CommentNoteAnchors? anchors = null;
        foreach (var match in matches)
        {
            token.ThrowIfCancellationRequested();
            if (match.Action is not { } action)
            {
                Exclusions.TryGetValue(match.Exclusion, out var previous);
                Exclusions[match.Exclusion] = previous + 1;
                continue;
            }

            switch (action)
            {
                case CommentAction.Copy:
                    CopyCount++;
                    anchors ??= new CommentNoteAnchors(source.ToString(), options, token);
                    var now = DateTimeOffset.UtcNow;
                    var note = new CommentNote(Guid.NewGuid(), NoteFormat.Markdown, match.Region.Text, match.Region.Style,
                        match.Region.IsTrailing ? "trailing" : "above", match.Region.Raw, anchors.Create(match.Region), now, now);
                    copies.Add((match.Region, note));
                    break;
                case CommentAction.Move:
                    MoveCount++;
                    moves.Add(match.Region);
                    break;
                default:
                    CollapseCount++;
                    break;
            }

            int line = source.Lines.GetLineFromPosition(match.Region.Start).LineNumber;
            AddRow(new CommentScanMatch(file.Path, relative, line, action));
        }

        if (copies.Count > 0)
            copyFiles.Add(new ScanFile(file, source, relative, config.NotesFolder, copies));
        if (moves.Count > 0)
        {
            if (IsOrdinarySourcePath(root, relative) && ((file.Document is not null && options is not null) ||
                (file.EditorSource is not null && CommentSourceChanges.CanUseDefaultProjectOptions(source, token))))
            {
                try
                {
                    CommentSourceChanges.PlanMove(source, options ?? CSharpParseOptions.Default, moves, token);
                    moveFiles.Add(new PlannedMove(file, source, relative, config.NotesFolder, moves));
                }
                catch (InvalidOperationException)
                {
                    AddRow(relative + " · C# syntax verification prevented a move");
                }
            }
            else
            {
                AddRow(relative + " · source editing requires a loaded C# workspace or an open file without preprocessor directives");
            }
        }
    }

    private static SourceText ReadSavedSource(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return SourceText.From(stream);
    }

    internal static CommentConfiguration LoadConfiguration(string root, string? projectPath,
        CommentConfigurationDefaults defaults, CancellationToken token)
    {
        var directory = string.IsNullOrEmpty(projectPath) ? null : Path.GetDirectoryName(projectPath);
        if (directory is not null && !string.Equals(root.TrimEnd(Path.DirectorySeparatorChar), directory.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase) &&
            GetRelativePath(root, directory) is null)
        {
            directory = null;
        }
        return CommentConfiguration.Load(root, directory, token, defaults);
    }

    internal static string? GetRelativePath(string root, string path)
    {
        var prefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var fullPath = Path.GetFullPath(path);
        return fullPath.Length > prefix.Length && fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? fullPath.Substring(prefix.Length).Replace(Path.DirectorySeparatorChar, '/') : null;
    }

    internal static bool IsOrdinarySourcePath(string root, string relative)
    {
        try
        {
            var path = Path.GetFullPath(Path.Combine(root, relative));
            if (GetRelativePath(root, path) is null || !File.Exists(path))
                return false;

            for (string? part = path; part is not null; part = Path.GetDirectoryName(part))
            {
                if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0)
                    return false;
            }
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private void AddRow(object row)
    {
        if (Rows.Count < MaxVisibleRows)
            Rows.Add(row);
        else
            HiddenRows++;
    }

    internal sealed class CopyResult
    {
        public int Created { get; set; }
        public int Skipped { get; set; }
        public int Failed { get; set; }
        public bool Cancelled { get; set; }
        public List<string> Rows { get; } = new();
    }

    internal sealed class MoveResult
    {
        public int Moved { get; set; }
        public int Created { get; set; }
        public int Skipped { get; set; }
        public int Failed { get; set; }
        public bool Cancelled { get; set; }
        public List<string> Rows { get; } = new();
    }

    private sealed class PlannedMove
    {
        public PlannedMove(ScanTarget target, SourceText source, string relative, string notesFolder, IReadOnlyList<CommentRegion> regions)
        {
            Target = target;
            Source = source;
            Relative = relative;
            NotesFolder = notesFolder;
            Regions = regions;
        }

        public ScanTarget Target { get; }
        public SourceText Source { get; }
        public string Relative { get; }
        public string NotesFolder { get; }
        public IReadOnlyList<CommentRegion> Regions { get; }
    }

    private sealed class ScanFile
    {
        public ScanFile(ScanTarget target, SourceText source, string relative, string notesFolder,
            IReadOnlyList<(CommentRegion Region, CommentNote Note)> copies)
        {
            Target = target;
            Source = source;
            Relative = relative;
            NotesFolder = notesFolder;
            Copies = copies;
        }

        public ScanTarget Target { get; }
        public SourceText Source { get; }
        public string Relative { get; }
        public string NotesFolder { get; }
        public IReadOnlyList<(CommentRegion Region, CommentNote Note)> Copies { get; }
    }

    private sealed class ScanTarget
    {
        public ScanTarget(string path, string? projectPath, string? projectName, Document? document, bool isLinked, SourceText? editorSource = null)
        {
            Path = path;
            ProjectPath = projectPath;
            ProjectName = projectName;
            Document = document;
            IsLinked = isLinked;
            EditorSource = editorSource;
        }

        public string Path { get; }
        public string? ProjectPath { get; }
        public string? ProjectName { get; }
        public Document? Document { get; }
        public bool IsLinked { get; }
        public SourceText? EditorSource { get; }
    }
}
