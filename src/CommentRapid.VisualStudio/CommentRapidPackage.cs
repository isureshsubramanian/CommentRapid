using System;
using System.ComponentModel.Design;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using EnvDTE;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace CommentRapid.VisualStudio;

[Guid("a64fd640-d692-4cb1-be78-cfcd78111714")]
[PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
[ProvideMenuResource("Menus.ctmenu", 2)]
[ProvideSettingsManifest(PackageRelativeManifestFile = @"UnifiedSettings\registration.json")]
public sealed class CommentRapidPackage : AsyncPackage
{
    private static readonly CommandID ScanCommand = new(new Guid("5325fd98-c2c7-4f07-a71d-ad46333ccad4"), 0x0100);
    private static readonly CommandID RestoreCommand = new(ScanCommand.Guid, 0x0101);

    protected override async Task InitializeAsync(CancellationToken cancellationToken, IProgress<ServiceProgressData> progress)
    {
        var commands = await GetServiceAsync(typeof(IMenuCommandService));
        await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
        if (commands is IMenuCommandService menu)
        {
            menu.AddCommand(new MenuCommand(OnScan, ScanCommand));
            menu.AddCommand(new MenuCommand(OnScan, RestoreCommand));
        }
    }

#pragma warning disable VSTHRD100 // Menu command reports failures on the UI thread.
    private async void OnScan(object sender, EventArgs args)
#pragma warning restore VSTHRD100
    {
        try
        {
            var components = await GetServiceAsync(typeof(SComponentModel)) as IComponentModel;
            var solutionService = await GetServiceAsync(typeof(SVsSolution));
            var automation = await GetServiceAsync(typeof(DTE));
            await JoinableTaskFactory.SwitchToMainThreadAsync(DisposalToken);
            var workspace = components is null ? null : CommentDocumentContext.GetWorkspace(components);
            if (solutionService is not IVsSolution shellSolution ||
                ErrorHandler.Failed(shellSolution.GetSolutionInfo(out var directory, out var path, out _)) ||
                string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(directory) || !Path.IsPathRooted(directory))
            {
                ShowMessage("Open a saved solution with a loaded C# project before scanning.");
                return;
            }

            var dte = automation as DTE;
            var activeDocument = dte?.ActiveDocument?.FullName;
            bool restore = sender is MenuCommand command && command.CommandID.ID == RestoreCommand.ID;
            new CommentScanDialog(workspace, dte, components, directory, activeDocument, DisposalToken, restore).ShowModal();
        }
        catch (OperationCanceledException) when (DisposalToken.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            ShowMessage("CommentRapid could not open the scan. Check that the solution is loaded and try again.");
        }
    }

    private void ShowMessage(string message)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        VsShellUtilities.ShowMessageBox(this, message, "CommentRapid", OLEMSGICON.OLEMSGICON_INFO,
            OLEMSGBUTTON.OLEMSGBUTTON_OK, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
    }
}
