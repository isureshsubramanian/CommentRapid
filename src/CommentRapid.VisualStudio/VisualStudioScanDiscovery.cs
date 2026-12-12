using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using EnvDTE;
using Microsoft.VisualStudio.Shell;

namespace CommentRapid.VisualStudio;

internal static class VisualStudioScanDiscovery
{
    public static ISet<string> GetUnsavedPaths(DTE? automation)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (automation is null)
            return files;

        foreach (Document document in automation.Documents)
        {
            var path = document.FullName;
            if (IsCSharpFile(path) && !document.Saved)
                files.Add(path);
        }
        return files;
    }

    public static IReadOnlyList<ScanProjectFile> CaptureOpenSources(IReadOnlyList<ScanProjectFile> files, DTE? automation)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (automation is null || files.Count == 0)
            return files;

        var open = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Document document in automation.Documents)
            open.Add(document.FullName);

        return files.Select(file => open.Contains(file.Path)
            ? new ScanProjectFile(file.Path, file.ProjectPath, file.ProjectName, CommentWorkspaceEdit.GetOpenSource(file.Path))
            : file).ToArray();
    }

    public static async Task<IReadOnlyList<ScanProjectFile>> GetProjectFilesAsync(DTE? automation, ScanScope scope,
        string? activePath, CancellationToken token)
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
        var files = new List<ScanProjectFile>();
        var projects = new Queue<Project>();
        var items = new Queue<(ProjectItem Item, string? Path, string Name)>();
        if (scope == ScanScope.File)
        {
            if (IsCSharpFile(activePath))
            {
                var project = automation?.ActiveDocument?.ProjectItem?.ContainingProject;
                files.Add(new ScanProjectFile(activePath!, project?.FullName, project?.Name));
            }
            return files;
        }

        if (automation is null)
            return files;

        if (scope == ScanScope.Project)
        {
            var project = automation.ActiveDocument?.ProjectItem?.ContainingProject;
            if (project is not null)
                projects.Enqueue(project);
        }
        else
        {
            foreach (Project project in automation.Solution.Projects)
                projects.Enqueue(project);
        }

        var visited = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        int processed = 0;
        while (projects.Count != 0 || items.Count != 0)
        {
            token.ThrowIfCancellationRequested();
            if (++processed % 64 == 0)
            {
                // COM project items belong to the UI thread. Yield between batches so the scan can be canceled.
                await Dispatcher.Yield(DispatcherPriority.Background);
            }
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);

            try
            {
                if (projects.Count > 0)
                {
                    var project = projects.Dequeue();
                    bool isSolutionFolder = string.Equals(project.Kind, EnvDTE80.ProjectKinds.vsProjectKindSolutionFolder, StringComparison.OrdinalIgnoreCase);
                    AddItems(project.ProjectItems, isSolutionFolder ? null : project.FullName, project.Name);
                    continue;
                }

                var (item, projectPath, name) = items.Dequeue();
                if (projectPath is null && item.SubProject is { } subProject)
                {
                    projects.Enqueue(subProject);
                    continue;
                }
                int fileCount = item.FileCount;
                var projectKey = projectPath ?? name;
                if (!visited.TryGetValue(projectKey, out var seen))
                    visited.Add(projectKey, seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                for (int index = 1; index <= fileCount; index++)
                {
                    var path = item.FileNames[(short)index];
                    if (IsCSharpFile(path) && seen.Add(path))
                        files.Add(new ScanProjectFile(path, projectPath, name));
                }
                AddItems(item.ProjectItems, projectPath, name);
            }
            catch (Exception error) when (error is COMException or NotSupportedException)
            {
                // Some unloaded entries supply no automation items. Continue with the loaded projects.
            }
        }
        return files;

        void AddItems(ProjectItems? children, string? projectPath, string name)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (children is null)
                return;
            foreach (ProjectItem child in children)
                items.Enqueue((child, projectPath, name));
        }
    }

    private static bool IsCSharpFile(string? path) => path is not null && Path.IsPathRooted(path) &&
        string.Equals(Path.GetExtension(path), ".cs", StringComparison.OrdinalIgnoreCase);
}
