using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using Microsoft.CodeAnalysis;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Outlining;

namespace CommentRapid.VisualStudio;

internal sealed class CommentScanDialog : DialogWindow
{
    private readonly Workspace? workspace;
    private readonly EnvDTE.DTE? automation;
    private readonly IComponentModel? components;
    private readonly string root;
    private readonly string? activeFile;
    private readonly CancellationToken lifetime;
    private readonly bool restoreMode;
    private readonly ComboBox scope = new() { MinWidth = 155, SelectedIndex = 0, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button scan = MakeButton("Scan");
    private readonly Button apply = MakeButton("Copy notes");
    private readonly Button move = MakeButton("Move to notes");
    private readonly Button open = MakeButton("Open source");
    private readonly Button close = MakeButton("Close");
    private readonly TextBlock summary = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
    private readonly ListBox rows = new();
    private readonly ProgressBar progress = new() { Height = 5, Margin = new Thickness(0, 0, 0, 10), Visibility = Visibility.Collapsed };
    private CancellationTokenSource? operation;
    private CommentScanPlan? preview;
    private CommentRestorePlan? restorePreview;

    public CommentScanDialog(Workspace? workspace, EnvDTE.DTE? automation, IComponentModel? components,
        string root, string? activeFile, CancellationToken lifetime, bool restoreMode = false)
    {
        this.workspace = workspace;
        this.automation = automation;
        this.components = components;
        this.root = root;
        this.activeFile = activeFile;
        this.lifetime = lifetime;
        this.restoreMode = restoreMode;

        Title = restoreMode ? "CommentRapid — Restore notes to source" : "CommentRapid — Scan for comments";
        Width = 680;
        Height = 460;
        MinWidth = 460;
        MinHeight = 320;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        UseLayoutRounding = true;

        scope.Items.Add("Solution");
        scope.Items.Add("Current project");
        scope.Items.Add("Current file");
        scope.SelectedIndex = 0;
        scope.SetResourceReference(StyleProperty, VsResourceKeys.ComboBoxStyleKey);
        AutomationProperties.SetName(scope, "Scan scope");
        AutomationProperties.SetName(rows, "Scan results");
        AutomationProperties.SetLiveSetting(summary, AutomationLiveSetting.Polite);
        summary.Text = restoreMode ? "Choose a scope and scan to review moved notes." : "Choose a scope and scan to review the matching comments.";
        if (restoreMode)
        {
            apply.Content = "Restore notes";
            move.Visibility = Visibility.Collapsed;
        }
        apply.IsEnabled = false;
        apply.ToolTip = restoreMode ? "Scan for moved notes first." : "Scan for copy matches first.";
        move.IsEnabled = false;
        ToolTipService.SetShowOnDisabled(apply, true);
        open.IsEnabled = false;

        var header = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12) };
        var scopeLabel = new Label { Content = "Scope", Target = scope, Padding = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        scopeLabel.SetResourceReference(Control.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
        header.Children.Add(scopeLabel);
        header.Children.Add(scope);
        scan.Margin = new Thickness(8, 0, 0, 0);
        header.Children.Add(scan);

        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        open.Margin = new Thickness(0, 0, 8, 0);
        footer.Children.Add(open);
        footer.Children.Add(apply);
        move.Margin = new Thickness(8, 0, 0, 0);
        footer.Children.Add(move);
        close.Margin = new Thickness(8, 0, 0, 0);
        footer.Children.Add(close);

        var status = new StackPanel();
        status.Children.Add(summary);
        status.Children.Add(progress);
        var page = new DockPanel { Margin = new Thickness(16) };
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(status, Dock.Top);
        DockPanel.SetDock(footer, Dock.Bottom);
        page.Children.Add(header);
        page.Children.Add(status);
        page.Children.Add(footer);
        page.Children.Add(rows);
        page.SetResourceReference(Panel.BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        page.SetResourceReference(TextElement.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
        page.SetResourceReference(TextElement.FontFamilyProperty, VsFonts.EnvironmentFontFamilyKey);
        page.SetResourceReference(TextElement.FontSizeProperty, VsFonts.EnvironmentFontSizeKey);
        rows.SetResourceReference(Control.BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        rows.SetResourceReference(Control.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
        rows.SetResourceReference(Control.BorderBrushProperty, EnvironmentColors.ToolWindowBorderBrushKey);
        SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        Content = page;

        scope.SelectionChanged += (_, _) =>
        {
            preview = null;
            restorePreview = null;
            apply.IsEnabled = move.IsEnabled = false;
            rows.ItemsSource = null;
        };
        close.Click += (_, _) => { if (operation is null) Close(); else operation.Cancel(); };
        scan.Click += OnScan;
        apply.Click += OnApply;
        move.Click += OnMove;
        rows.SelectionChanged += (_, _) => open.IsEnabled = operation is null && rows.SelectedItem is CommentScanMatch;
        open.Click += (_, _) =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            OpenSource(rows.SelectedItem as CommentScanMatch);
        };
        rows.MouseDoubleClick += (_, args) =>
        {
            if (args.ChangedButton == MouseButton.Left && args.OriginalSource is DependencyObject source &&
                ItemsControl.ContainerFromElement(rows, source) is ListBoxItem { Content: CommentScanMatch match })
            {
                args.Handled = true;
                OpenSource(match);
            }
        };
        rows.PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.Enter && rows.SelectedItem is CommentScanMatch match)
            {
                args.Handled = true;
                OpenSource(match);
            }
        };
    }

    private void OpenSource(CommentScanMatch? match)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (match is null || operation is not null)
            return;

        try
        {
            var services = ServiceProvider.GlobalProvider;
            VsShellUtilities.OpenDocument(services, match.Path, VSConstants.LOGVIEWID.Code_guid, out _, out _, out _, out var view);
            if (view is null)
            {
                summary.Text = "Visual Studio opened the file without a code editor view.";
                return;
            }

            var editor = components?.GetService<IVsEditorAdaptersFactoryService>()?.GetWpfTextView(view);
            if (editor is not null)
            {
                var snapshot = editor.TextSnapshot;
                if (match.Line >= snapshot.LineCount)
                {
                    summary.Text = "The source line no longer exists. Scan again to refresh the results.";
                    return;
                }

                var line = snapshot.GetLineFromLineNumber(match.Line);
                CommentTagger.KeepCommentExpanded(editor, line.Start);
                components!.GetService<IOutliningManagerService>()?.GetOutliningManager(editor)?.ExpandAll(line.Extent, _ => true);
            }

            ErrorHandler.ThrowOnFailure(view.SetCaretPos(match.Line, 0));
            view.CenterLines(match.Line, 1);
            Close();
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or InvalidOperationException or System.IO.IOException)
        {
            summary.Text = $"Could not open {match.RelativePath} at line {match.Line + 1}. Scan again if the file moved or changed.";
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (operation is not null)
        {
            operation.Cancel();
            e.Cancel = true;
        }
        base.OnClosing(e);
    }

#pragma warning disable VSTHRD100 // Routed handlers use RunAsync, which reports each operation outcome.
    private async void OnScan(object sender, RoutedEventArgs args)
    {
        preview = null;
        restorePreview = null;
        rows.ItemsSource = null;
        var selected = (ScanScope)scope.SelectedIndex;
        await RunAsync("Discovering C# files", async (report, token) =>
        {
            var defaults = await CommentRapidSettings.ReadAsync(AsyncServiceProvider.GlobalProvider);
            var solution = workspace?.CurrentSolution;
            var workspaceFiles = await Task.Run(() => CommentScanPlan.FindWorkspaceFiles(solution, selected, activeFile), token);
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
            var projectFiles = workspaceFiles.Length == 0
                ? await VisualStudioScanDiscovery.GetProjectFilesAsync(automation, selected, activeFile, token)
                : Array.Empty<ScanProjectFile>();
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
            projectFiles = VisualStudioScanDiscovery.CaptureOpenSources(projectFiles, automation);
            if (restoreMode)
            {
                var restored = await Task.Run(() => CommentRestorePlan.CreateAsync(solution, root, workspaceFiles,
                    defaults, report, token, projectFiles), token);
                restorePreview = restored;
                rows.ItemsSource = restored.Rows;
                summary.Text = restored.RestorableCount == 0 ? "No moved notes can be restored in this scope."
                    : $"{restored.RestorableCount} note(s) can be restored in {restored.Targets.Count} file(s).";
                return;
            }
            var unsaved = VisualStudioScanDiscovery.GetUnsavedPaths(projectFiles.Count == 0 ? null : automation);
            var result = await Task.Run(() => CommentScanPlan.CreateAsync(solution, root, workspaceFiles, projectFiles,
                unsaved, defaults, report, token), token);
            preview = result;
            rows.ItemsSource = result.Rows;
            if (result.DiscoveredFiles == 0)
            {
                summary.Text = selected == ScanScope.Solution
                    ? "No C# files were found in the loaded solution. Wait for the project to load, or open a C# file and scan Current file."
                    : "No C# files were found in this scope. Open a .cs file from a loaded project and scan again.";
                return;
            }
            var text = $"Matches: {result.CollapseCount} collapse, {result.CopyCount} copy, {result.MoveCount} move. " +
                $"Files: {result.DiscoveredFiles} found, {result.SkippedFiles} skipped, {result.FailedFiles} failed.";
            if (result.UsedProjectFiles)
                text += "\nScanned project files using default C# parse options. Source changes require an open file with unambiguous syntax.";
            if (result.Exclusions.Count > 0)
                text += "\nExcluded by " + string.Join(", ", result.Exclusions.OrderBy(item => item.Key).Select(item => $"{ExclusionLabel(item.Key)} ({item.Value})")) + ".";
            if (result.MoveCount != result.ReadyToMove)
                text += $"\n{result.MoveCount - result.ReadyToMove} move match(es) could not be prepared. See the affected files below.";
            if (result.MoveGitStatus is { RequiresConfirmation: true } git)
                text += $"\nGit status for move targets: {git.DirtyPaths.Count} with local changes, {git.UncheckedPaths.Count} unchecked.";
            if (result.HiddenRows > 0)
                text += $"\n{result.HiddenRows:N0} additional rows are included in the totals.";
            summary.Text = text;
        });
    }

    private async void OnApply(object sender, RoutedEventArgs args)
    {
        if (restoreMode)
        {
            await RestoreAsync();
            return;
        }
        if (preview is not { CopyCount: > 0 } planned)
            return;

        preview = null;
        await RunAsync("Writing notes", async (report, token) =>
        {
            var defaults = await CommentRapidSettings.ReadAsync(AsyncServiceProvider.GlobalProvider);
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
            var unsaved = VisualStudioScanDiscovery.GetUnsavedPaths(planned.UsedProjectFiles ? automation : null);
            var result = await Task.Run(() => planned.CopyAsync(workspace, unsaved, defaults, report, token));
            rows.ItemsSource = result.Rows;
            var heading = result.Cancelled ? "Copy canceled." : "Copy finished.";
            summary.Text = $"{heading} {result.Created} created, {result.Skipped} skipped, {result.Failed} failed.";
            if (result.Created > 0)
                CommentTagger.NotifyNotesChanged();
        });
    }

    private async void OnMove(object sender, RoutedEventArgs args)
    {
        if (preview is not { ReadyToMove: > 0 } planned)
            return;

        await RunAsync("Checking files before moving", async (report, token) =>
        {
            var defaults = await CommentRapidSettings.ReadAsync(AsyncServiceProvider.GlobalProvider);
            if (!await ConfirmSourceChangesAsync("Move comments to notes", planned.ReadyToMove, planned.MoveTargets, token))
                return;

            preview = null;
            var result = await Task.Run(() => planned.MoveAsync(workspace, defaults, report, token));
            rows.ItemsSource = result.Rows;
            string heading = result.Cancelled ? "Move canceled." : "Move finished.";
            summary.Text = $"{heading} {result.Moved} moved, {result.Created} notes created, {result.Skipped} skipped, {result.Failed} failed.";
            CommentTagger.NotifyNotesChanged();
        });
    }
#pragma warning restore VSTHRD100

    private async Task RestoreAsync()
    {
        if (restorePreview is not { RestorableCount: > 0 } planned)
            return;

        await RunAsync("Checking files before restoring", async (report, token) =>
        {
            var defaults = await CommentRapidSettings.ReadAsync(AsyncServiceProvider.GlobalProvider);
            if (!await ConfirmSourceChangesAsync("Restore notes to source", planned.RestorableCount, planned.Targets, token))
                return;

            restorePreview = null;
            var result = await Task.Run(() => planned.ApplyAsync(workspace, defaults, report, token));
            rows.ItemsSource = result.Rows;
            string heading = result.Cancelled ? "Restore canceled." : "Restore finished.";
            summary.Text = $"{heading} {result.Restored} restored, {result.Skipped} skipped, {result.Failed} failed.";
            CommentTagger.NotifyNotesChanged();
        });
    }

    private async Task<bool> ConfirmSourceChangesAsync(string action, int count, IReadOnlyList<string> targets, CancellationToken token)
    {
        var git = await CommentGitGuard.InspectAsync(root, targets, token);
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
        var unsaved = VisualStudioScanDiscovery.GetUnsavedPaths(automation);
        var normalized = System.IO.Path.GetFullPath(root);
        int openChanges = unsaved.Count(path => CommentScanPlan.GetRelativePath(normalized, path) is { } relative &&
            targets.Contains(relative, StringComparer.OrdinalIgnoreCase));
        var message = $"{action} for {count} comment(s) in {targets.Count} file(s)? This changes C# source files.";
        if (restoreMode)
            message += " Restored files are saved before their recovery notes are removed.";
        if (git.RequiresConfirmation)
        {
            message += $"\n\nGit reports {git.DirtyPaths.Count} file(s) with local changes and {git.UncheckedPaths.Count} unchecked.";
            if (git.UnavailableReason is { } reason)
                message += " " + reason;
            var affected = git.DirtyPaths.Concat(git.UncheckedPaths).Take(8).ToArray();
            if (affected.Length > 0)
                message += "\n" + string.Join("\n", affected);
        }
        if (openChanges != 0)
            message += $"\n\n{openChanges} open file(s) have unsaved changes." +
                (restoreMode ? " Restoring will save those changes too." : string.Empty);

        bool approved = MessageBox.Show(this, message, "CommentRapid", MessageBoxButton.YesNo,
            git.RequiresConfirmation || openChanges != 0 ? MessageBoxImage.Warning : MessageBoxImage.Question,
            MessageBoxResult.No) == MessageBoxResult.Yes;
        if (!approved)
            summary.Text = "Source changes canceled. The preview is still available.";
        return approved;
    }

    private async Task RunAsync(string starting, Func<IProgress<(string Phase, int Completed, int Total)>, CancellationToken, Task> work)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        operation = request;
        scan.IsEnabled = apply.IsEnabled = move.IsEnabled = scope.IsEnabled = false;
        open.IsEnabled = false;
        close.Content = "Cancel";
        progress.Visibility = Visibility.Visible;
        progress.IsIndeterminate = true;
        summary.Text = starting + "…";
        var report = new Progress<(string Phase, int Completed, int Total)>(update =>
        {
            if (operation != request || request.IsCancellationRequested)
                return;

            progress.IsIndeterminate = false;
            progress.Maximum = Math.Max(1, update.Total);
            progress.Value = update.Completed;
            summary.Text = $"{update.Phase} ({update.Completed:N0} / {update.Total:N0})";
        });
        try
        {
            await work(report, request.Token);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            summary.Text = "Scan canceled.";
        }
        catch (InvalidOperationException)
        {
            summary.Text = "The selected scope is unavailable. Open a C# document in the solution or choose Solution.";
        }
        catch (Exception)
        {
            summary.Text = "The operation could not finish. Scan again to see the current state.";
        }
        finally
        {
            operation = null;
            progress.Visibility = Visibility.Collapsed;
            scan.IsEnabled = scope.IsEnabled = true;
            apply.IsEnabled = restoreMode ? restorePreview is { RestorableCount: > 0 } : preview is { CopyCount: > 0 };
            move.IsEnabled = !restoreMode && preview is { ReadyToMove: > 0 };
            apply.ToolTip = restoreMode ? "Restore moved notes to their source files." : preview is { CopyCount: 0 }
                ? "Set a comment action to Copy to notes, then scan again."
                : "Copy matching comments into saved notes.";
            open.IsEnabled = rows.SelectedItem is CommentScanMatch;
            close.Content = "Close";
        }
    }

    private static Button MakeButton(string label)
    {
        var button = new Button { Content = label, MinWidth = 76, Padding = new Thickness(8, 4, 8, 4) };
        button.SetResourceReference(StyleProperty, VsResourceKeys.ButtonStyleKey);
        return button;
    }

    private static string ExclusionLabel(CommentExclusion exclusion) => exclusion switch
    {
        CommentExclusion.Style => "style",
        CommentExclusion.Placement => "placement",
        CommentExclusion.CommentedOutCode => "commented-out code",
        CommentExclusion.Length => "minimum length",
        CommentExclusion.IncludePattern => "include pattern",
        _ => "exclude pattern"
    };
}
