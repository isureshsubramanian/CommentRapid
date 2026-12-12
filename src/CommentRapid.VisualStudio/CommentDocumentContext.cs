using System;
using System.ComponentModel.Composition;
using System.ComponentModel.Composition.Primitives;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;

namespace CommentRapid.VisualStudio;

internal sealed class CommentDocumentContext
{
    private const string WorkspaceContract = "Microsoft.VisualStudio.LanguageServices.VisualStudioWorkspace";
    private static readonly CommentDocumentContext Empty = new(null, null, null, null, null);

    private CommentDocumentContext(
        string? solutionDirectory,
        string? projectDirectory,
        string? relativePath,
        string? projectName,
        CSharpParseOptions? parseOptions)
    {
        SolutionDirectory = solutionDirectory;
        ProjectDirectory = projectDirectory;
        RelativePath = relativePath;
        ProjectName = projectName;
        ParseOptions = parseOptions;
    }

    internal string? SolutionDirectory { get; }
    internal string? ProjectDirectory { get; }
    internal string? RelativePath { get; }
    internal string? ProjectName { get; }
    internal CSharpParseOptions? ParseOptions { get; }

    internal static async Task<CommentDocumentContext> GetAsync(
        IWpfTextView view,
        ITextDocumentFactoryService documents,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var componentModel = await AsyncServiceProvider.GlobalProvider.GetServiceAsync(typeof(SComponentModel))
            .ConfigureAwait(false) as IComponentModel;

        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
        if (view.IsClosed || !documents.TryGetTextDocument(view.TextDataModel.DocumentBuffer, out var editorDocument))
            return Empty;

        var filePath = editorDocument.FilePath;
        var workspace = componentModel is null ? null : GetWorkspace(componentModel);
        var solution = workspace?.CurrentSolution;
        string? shellSolutionDirectory = null;
        if (string.IsNullOrWhiteSpace(solution?.FilePath) &&
            await AsyncServiceProvider.GlobalProvider.GetServiceAsync(typeof(SVsSolution)).ConfigureAwait(false) is IVsSolution shellSolution)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
            if (view.IsClosed || !string.Equals(editorDocument.FilePath, filePath, StringComparison.OrdinalIgnoreCase))
                return Empty;

            solution = workspace?.CurrentSolution;
            if (ErrorHandler.Succeeded(shellSolution.GetSolutionInfo(out var directory, out var shellPath, out _)) &&
                !string.IsNullOrWhiteSpace(shellPath))
            {
                shellSolutionDirectory = directory;
            }
        }

        return await Task.Run(() => Resolve(workspace, solution, shellSolutionDirectory, filePath, token), token).ConfigureAwait(false);
    }

    internal static Workspace? GetWorkspace(IComponentModel componentModel)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        // Bind to the host's MEF contract without referencing the Visual Studio-versioned
        // Microsoft.VisualStudio.LanguageServices assembly.
        var import = new ContractBasedImportDefinition(
            WorkspaceContract, WorkspaceContract, null, ImportCardinality.ZeroOrOne,
            isRecomposable: false, isPrerequisite: true, requiredCreationPolicy: CreationPolicy.Any);
        Workspace? named = null;
        try
        {
            named = componentModel.DefaultExportProvider.GetExports(import).SingleOrDefault()?.Value as Workspace;
        }
        catch (ImportCardinalityMismatchException)
        {
        }

        if (named?.CurrentSolution.ProjectIds.Count > 0)
            return named;

        // Use the host's loaded type for typed composition without binding to a specific LanguageServices build.
        var hostType = AppDomain.CurrentDomain.GetAssemblies()
            .FirstOrDefault(assembly => assembly.GetName().Name == "Microsoft.VisualStudio.LanguageServices")
            ?.GetType(WorkspaceContract);
        if (hostType is null)
            return named;

        try
        {
            return componentModel.DefaultExportProvider.GetExports(hostType, null, WorkspaceContract)
                .Select(export => export.Value).OfType<Workspace>()
                .FirstOrDefault(workspace => workspace.CurrentSolution.ProjectIds.Count != 0) ?? named;
        }
        catch (ImportCardinalityMismatchException)
        {
            return named;
        }
    }

    private static CommentDocumentContext Resolve(
        Workspace? workspace,
        Solution? solution,
        string? shellSolutionDirectory,
        string filePath,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var normalizedFile = NormalizePath(filePath);
        if (normalizedFile is null)
            return Empty;

        var solutionPath = NormalizePath(solution?.FilePath);
        var solutionDirectory = solutionPath is null ? NormalizePath(shellSolutionDirectory) : Path.GetDirectoryName(solutionPath);
        var project = workspace is null || solution is null
            ? null
            : GetProject(workspace, solution, normalizedFile, token);
        var parseOptions = project?.ParseOptions as CSharpParseOptions;
        if (solutionDirectory is null || GetRelativePath(normalizedFile, solutionDirectory) is not { } relativePath)
            return new CommentDocumentContext(null, null, null, project?.Name, parseOptions);

        var projectFile = NormalizePath(project?.FilePath);
        var projectDirectory = projectFile is null ? null : Path.GetDirectoryName(projectFile);
        if (projectDirectory is not null &&
            !string.Equals(projectDirectory.TrimEnd(Path.DirectorySeparatorChar), solutionDirectory.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase) &&
            GetRelativePath(projectDirectory, solutionDirectory) is null)
        {
            projectDirectory = null;
        }

        return new CommentDocumentContext(solutionDirectory, projectDirectory, relativePath, project?.Name, parseOptions);
    }

    private static Project? GetProject(Workspace workspace, Solution solution, string path, CancellationToken token)
    {
        var ids = solution.GetDocumentIdsWithFilePath(path);
        if (ids.Length == 1)
            return solution.GetDocument(ids[0])?.Project;

        DocumentId? activeId = null;
        foreach (var id in ids)
        {
            token.ThrowIfCancellationRequested();
            // Read the already-loaded editor text when linked documents need disambiguation.
            if (!workspace.IsDocumentOpen(id) || solution.GetDocument(id) is not { } document ||
                !document.TryGetText(out var text))
            {
                continue;
            }

            var contextId = workspace.GetDocumentIdInCurrentContext(text.Container);
            if (contextId is null || !ids.Contains(contextId))
                continue;
            if (activeId is not null && activeId != contextId)
                return null;
            activeId = contextId;
        }

        return activeId is null ? null : solution.GetDocument(activeId)?.Project;
    }

    private static string? GetRelativePath(string path, string directory)
    {
        var prefix = directory.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return path.Length > prefix.Length && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? path.Substring(prefix.Length).Replace(Path.DirectorySeparatorChar, '/')
            : null;
    }

    private static string? NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        try
        {
            // Use normal file paths so GetFullPath resolves relative segments before checking containment.
            var filePath = path!.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
            if (filePath.StartsWith(@"\\?\", StringComparison.Ordinal) ||
                filePath.StartsWith(@"\\.\", StringComparison.Ordinal) ||
                Path.GetPathRoot(filePath) is not { Length: > 2 })
            {
                return null;
            }

            return Path.GetFullPath(filePath);
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException)
        {
            return null;
        }
    }
}
