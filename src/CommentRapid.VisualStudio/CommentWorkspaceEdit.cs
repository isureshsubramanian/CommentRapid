using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Operations;
using Microsoft.VisualStudio.TextManager.Interop;
using Microsoft.VisualStudio.Threading;
using Microsoft.Win32.SafeHandles;

namespace CommentRapid.VisualStudio;

internal enum WorkspaceEditOutcome { Applied, Unchanged, Unverified }

internal sealed class WorkspaceEditResult
{
    internal WorkspaceEditResult(WorkspaceEditOutcome outcome, string message)
    {
        Outcome = outcome;
        Message = message;
    }

    internal WorkspaceEditOutcome Outcome { get; }
    internal string Message { get; }
}

internal static class CommentWorkspaceEdit
{
    private static readonly WorkspaceEditResult Applied = new(WorkspaceEditOutcome.Applied, "Source edit applied.");
    private static readonly WorkspaceEditResult Changed = new(WorkspaceEditOutcome.Unchanged, "Source or project context changed after the preview.");
    private static readonly WorkspaceEditResult Rejected = new(WorkspaceEditOutcome.Unchanged, "Visual Studio could not apply the source edit.");
    private static readonly WorkspaceEditResult Unverified = new(WorkspaceEditOutcome.Unverified, "Source verification failed. Review the file and keep the recovery notes.");

    internal static SourceText? GetOpenSource(string path)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var open = CaptureOpenSource(path);
        return open is { } document ? SourceText.From(document.Snapshot.GetText(), document.Encoding) : null;
    }

    internal static async Task<SourceText?> GetOpenSourceAsync(string path, CancellationToken token)
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
        if (CaptureOpenSource(path) is not { } document)
            return null;

        await TaskScheduler.Default;
        token.ThrowIfCancellationRequested();
        return SourceText.From(document.Snapshot.GetText(), document.Encoding);
    }

    private static (ITextSnapshot Snapshot, Encoding Encoding)? CaptureOpenSource(string path)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        try
        {
            var services = ServiceProvider.GlobalProvider;
            if (services.GetService(typeof(SVsRunningDocumentTable)) is not IVsRunningDocumentTable4 runningDocuments ||
                services.GetService(typeof(SComponentModel)) is not IComponentModel components)
            {
                return null;
            }

            var document = GetOpenEditor(runningDocuments, components, path);
            return document is null ? null : (document.TextBuffer.CurrentSnapshot, document.Encoding);
        }
        catch (Exception error) when (IsEditError(error))
        {
            return null;
        }
    }

    internal static async Task<WorkspaceEditResult> ApplyOpenFileAsync(string path, SourceText before, SourceText after,
        string undoName, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!SameEncoding(before.Encoding, after.Encoding))
            return Changed;

        var runningDocuments = await AsyncServiceProvider.GlobalProvider.GetServiceAsync(typeof(SVsRunningDocumentTable))
            .ConfigureAwait(false) as IVsRunningDocumentTable4;
        var components = await AsyncServiceProvider.GlobalProvider.GetServiceAsync(typeof(SComponentModel))
            .ConfigureAwait(false) as IComponentModel;
        if (runningDocuments is null || components is null)
            return new(WorkspaceEditOutcome.Unchanged, "Visual Studio editor services are unavailable.");

        ITextDocument editorDocument;
        ITextSnapshot snapshot;
        string editorPath;
        IReadOnlyList<Microsoft.CodeAnalysis.Text.TextChange> changes;
        try
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
            if (GetOpenEditor(runningDocuments, components, path) is not { } document ||
                !SameEncoding(before.Encoding, document.Encoding))
            {
                return Changed;
            }

            editorDocument = document;
            snapshot = document.TextBuffer.CurrentSnapshot;
            editorPath = document.FilePath;

            await TaskScheduler.Default;
            token.ThrowIfCancellationRequested();
            if (!string.Equals(snapshot.GetText(), before.ToString(), StringComparison.Ordinal))
                return Changed;

            if (!CommentSourceChanges.CanUseDefaultProjectOptions(before, token))
                return new(WorkspaceEditOutcome.Unchanged, "A loaded C# project context is required for source with directives or syntax diagnostics.");

            CommentSourceChanges.VerifyCode(before, after, CSharpParseOptions.Default, token);
            changes = after.GetTextChanges(before);
            VerifyEditorFile(editorPath, before.Encoding!, after);
        }
        catch (Exception error) when (error is not OperationCanceledException && IsEditError(error))
        {
            return new(WorkspaceEditOutcome.Unchanged, "The source file, encoding, or C# syntax could not be verified.");
        }

        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
        return ApplyOpen(after, before, undoName, path, runningDocuments, components, editorDocument, snapshot,
            () => TryApplyBuffer(snapshot.TextBuffer, changes));
    }

    internal static async Task<bool> PersistOpenEditAsync(string path, SourceText expected, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (expected.Encoding is not { } encoding)
            return false;

        try
        {
            var runningDocuments = await AsyncServiceProvider.GlobalProvider.GetServiceAsync(typeof(SVsRunningDocumentTable))
                .ConfigureAwait(false) as IVsRunningDocumentTable4;
            var components = await AsyncServiceProvider.GlobalProvider.GetServiceAsync(typeof(SComponentModel))
                .ConfigureAwait(false) as IComponentModel;
            if (runningDocuments is null || components is null)
                return false;

            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
            ITextDocument? editorDocument = null;
            ITextSnapshot? snapshot = null;
            if (runningDocuments.IsMonikerValid(path))
            {
                editorDocument = GetOpenEditor(runningDocuments, components, path);
                if (editorDocument is null || !SameEncoding(editorDocument.Encoding, encoding))
                    return false;
                snapshot = editorDocument.TextBuffer.CurrentSnapshot;
            }

            await TaskScheduler.Default;
            if (snapshot is not null && !string.Equals(snapshot.GetText(), expected.ToString(), StringComparison.Ordinal))
                return false;
            var strictEncoding = Encoding.GetEncoding(encoding.CodePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            var expectedBytes = Encode(expected, strictEncoding, encoding.GetPreamble());
            bool alreadySaved = ReadDisk(path, expectedBytes, expectedBytes, token).Before;

            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
            if (editorDocument is null || snapshot is null)
                return alreadySaved && !runningDocuments.IsMonikerValid(path);
            if (!ReferenceEquals(GetOpenEditor(runningDocuments, components, path), editorDocument) ||
                editorDocument.TextBuffer.CurrentSnapshot != snapshot || !SameEncoding(editorDocument.Encoding, encoding))
            {
                return false;
            }
            if (alreadySaved)
                return true;

            var cookie = runningDocuments.GetDocumentCookie(path);
            if (runningDocuments.GetDocumentData(cookie) is not IVsPersistDocData data ||
                !ErrorHandler.Succeeded(data.SaveDocData(VSSAVEFLAGS.VSSAVE_SilentSave, out var newMoniker, out int canceled)) ||
                canceled != 0 || (!string.IsNullOrEmpty(newMoniker) && !string.Equals(newMoniker, path, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            if (!MatchesEditor(snapshot.TextBuffer, editorDocument, path, expected))
                return false;

            await TaskScheduler.Default;
            return ReadDisk(path, expectedBytes, expectedBytes, CancellationToken.None).Before;
        }
        catch (Exception error) when (IsEditError(error) && (error is not OperationCanceledException || !token.IsCancellationRequested))
        {
            return false;
        }
    }

    internal static async Task<WorkspaceEditResult> ApplyAsync(Workspace workspace, DocumentId documentId,
        SourceText before, SourceText after, string undoName, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!workspace.CanApplyChange(ApplyChangesKind.ChangeDocument) || !SameEncoding(before.Encoding, after.Encoding))
            return new(WorkspaceEditOutcome.Unchanged, "The workspace or source encoding does not support this edit.");

        var solution = workspace.CurrentSolution;
        if (solution.GetDocument(documentId) is not { FilePath: { } path, Project.ParseOptions: CSharpParseOptions options } original ||
            solution.GetDocumentIdsWithFilePath(path).Length != 1)
        {
            return Changed;
        }

        var runningDocuments = await AsyncServiceProvider.GlobalProvider.GetServiceAsync(typeof(SVsRunningDocumentTable))
            .ConfigureAwait(false) as IVsRunningDocumentTable4;
        var components = await AsyncServiceProvider.GlobalProvider.GetServiceAsync(typeof(SComponentModel))
            .ConfigureAwait(false) as IComponentModel;
        if (runningDocuments is null || components is null)
            return new(WorkspaceEditOutcome.Unchanged, "Visual Studio editor services are unavailable.");

        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
        ITextDocument? editorDocument = null;
        ITextSnapshot? snapshot = null;
        try
        {
            if (runningDocuments.IsMonikerValid(path))
            {
                editorDocument = GetOpenEditor(runningDocuments, components, path);
                if (editorDocument is null || !workspace.IsDocumentOpen(documentId) ||
                    !SameEncoding(before.Encoding, editorDocument.Encoding))
                {
                    return Changed;
                }
                snapshot = editorDocument.TextBuffer.CurrentSnapshot;
            }
            else if (workspace.IsDocumentOpen(documentId))
            {
                return Changed;
            }
        }
        catch (Exception error) when (IsEditError(error))
        {
            return Rejected;
        }

        SourceText currentText;
        SourceText replacement;
        IReadOnlyList<Microsoft.CodeAnalysis.Text.TextChange> changes;
        byte[]? beforeBytes = null;
        byte[]? afterBytes = null;
        try
        {
            await TaskScheduler.Default;
            currentText = await original.GetTextAsync(token).ConfigureAwait(false);
            if (!before.ContentEquals(currentText) || !SameEncoding(before.Encoding, currentText.Encoding) ||
                (snapshot is not null && !string.Equals(snapshot.GetText(), before.ToString(), StringComparison.Ordinal)))
            {
                return Changed;
            }

            changes = after.GetTextChanges(before);
            replacement = currentText.WithChanges(changes);
            CommentSourceChanges.VerifyCode(currentText, replacement, options, token);
            var encoding = Encoding.GetEncoding(before.Encoding!.CodePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            if (snapshot is null)
            {
                var preamble = before.Encoding!.GetPreamble();
                beforeBytes = Encode(before, encoding, preamble);
                afterBytes = Encode(replacement, encoding, preamble);
                if (!ReadDisk(path, beforeBytes, afterBytes, token).Before)
                    return Changed;
            }
            else
            {
                VerifyEditorFile(path, encoding, replacement);
            }
        }
        catch (Exception error) when (error is not OperationCanceledException && IsEditError(error))
        {
            return new(WorkspaceEditOutcome.Unchanged, "The source file, encoding, or C# syntax could not be verified.");
        }

        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
        var latest = GetLatestDocument(workspace, original, currentText);
        if (latest is null)
            return Changed;

        if (snapshot is not null && editorDocument is not null)
        {
            return ApplyOpen(replacement, before, undoName, path, runningDocuments, components, editorDocument, snapshot,
                () => workspace.IsDocumentOpen(documentId) && (TryApply(workspace, latest, replacement) ||
                    (snapshot.TextBuffer.CurrentSnapshot == snapshot && TryApplyBuffer(snapshot.TextBuffer, changes))));
        }

        if (!IsStillClosed(workspace, documentId, runningDocuments, path))
            return Changed;

        // Visual Studio saves the invisible editor for a closed document. Its API cannot make the
        // disk preflight and save atomic with respect to writes from another process.
        var accepted = TryApply(workspace, latest, replacement);
        return await VerifyClosedEditAsync(workspace, latest, path, runningDocuments, before, replacement,
            beforeBytes!, afterBytes!, accepted).ConfigureAwait(false);
    }

    private static ITextDocument? GetOpenEditor(IVsRunningDocumentTable4 runningDocuments, IComponentModel components, string path)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var cookie = runningDocuments.GetDocumentCookie(path);
        if (!runningDocuments.IsCookieValid(cookie) || runningDocuments.IsDocumentReadOnly(cookie) ||
            ((runningDocuments.GetDocumentFlags(cookie) & (uint)_VSRDTFLAGS4.RDT_PendingInitialization) != 0) ||
            runningDocuments.GetDocumentData(cookie) is not IVsTextBuffer adapter)
        {
            return null;
        }

        var adapters = components.GetService<IVsEditorAdaptersFactoryService>();
        var buffer = adapters?.GetDocumentBuffer(adapter);
        var documents = components.GetService<ITextDocumentFactoryService>();
        return buffer is not null && documents is not null && documents.TryGetTextDocument(buffer, out var document) &&
            string.Equals(document.FilePath, path, StringComparison.OrdinalIgnoreCase) ? document : null;
    }

    private static Document? GetLatestDocument(Workspace workspace, Document original, SourceText verifiedText)
    {
        var solution = workspace.CurrentSolution;
        return solution.Id == original.Project.Solution.Id && solution.GetDocument(original.Id) is { FilePath: { } path } latest &&
            string.Equals(path, original.FilePath, StringComparison.OrdinalIgnoreCase) && solution.GetDocumentIdsWithFilePath(path).Length == 1 &&
            Equals(original.Project.ParseOptions, latest.Project.ParseOptions) &&
            latest.TryGetText(out var current) && ReferenceEquals(current, verifiedText) ? latest : null;
    }

    private static WorkspaceEditResult ApplyOpen(SourceText replacement, SourceText before, string undoName, string path,
        IVsRunningDocumentTable4 runningDocuments, IComponentModel components, ITextDocument editorDocument,
        ITextSnapshot snapshot, Func<bool> apply)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var buffer = snapshot.TextBuffer;
        bool started = false;
        try
        {
            if (!ReferenceEquals(GetOpenEditor(runningDocuments, components, path), editorDocument) ||
                buffer.CurrentSnapshot != snapshot || !SameEncoding(before.Encoding, editorDocument.Encoding))
            {
                return Changed;
            }

            var manager = components.GetService<ITextBufferUndoManagerProvider>();
            var history = manager?.GetTextBufferUndoManager(buffer).TextBufferUndoHistory;
            if (history is null || history.CurrentTransaction is not null || history.State != TextUndoHistoryState.Idle)
                return new(WorkspaceEditOutcome.Unchanged, "The editor is unavailable for a single undo transaction.");

            using var transaction = history.CreateTransaction(undoName);
            started = true;
            var accepted = apply();
            if (accepted && transaction.UndoPrimitives.Count > 0 &&
                MatchesEditor(buffer, editorDocument, path, replacement))
            {
                transaction.Complete();
                return Applied;
            }

            transaction.Cancel();
            return MatchesEditor(buffer, editorDocument, path, before) ? Rejected : Unverified;
        }
        catch (Exception error) when (IsEditError(error))
        {
            return !started || MatchesEditor(buffer, editorDocument, path, before) ? Rejected : Unverified;
        }
    }

    private static bool MatchesEditor(ITextBuffer buffer, ITextDocument document, string path, SourceText text)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return string.Equals(document.FilePath, path, StringComparison.OrdinalIgnoreCase) &&
            SameEncoding(text.Encoding, document.Encoding) &&
            string.Equals(buffer.CurrentSnapshot.GetText(), text.ToString(), StringComparison.Ordinal);
    }

    private static async Task<WorkspaceEditResult> VerifyClosedEditAsync(Workspace workspace, Document document, string path,
        IVsRunningDocumentTable4 runningDocuments, SourceText before, SourceText replacement, byte[] beforeBytes, byte[] afterBytes,
        bool accepted)
    {
        try
        {
            await TaskScheduler.Default;
            var disk = ReadDisk(path, beforeBytes, afterBytes, CancellationToken.None);
            if (disk.Before)
                return Rejected;
            if (!disk.After)
                return Unverified;
            if (accepted)
                return Applied;

            // Revert only an exact match for this operation's output, with the expected encoding
            // and BOM. Unexpected bytes may belong to someone else's edit.
            var current = workspace.CurrentSolution.GetDocument(document.Id);
            if (current is null || !string.Equals(current.FilePath, path, StringComparison.OrdinalIgnoreCase))
                return Unverified;
            var text = await current.GetTextAsync(CancellationToken.None).ConfigureAwait(false);
            if (!replacement.ContentEquals(text) || !SameEncoding(replacement.Encoding, text.Encoding))
                return Unverified;

            var recheck = ReadDisk(path, beforeBytes, afterBytes, CancellationToken.None);
            if (!recheck.After || recheck.Identity != disk.Identity)
                return Unverified;

            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var latest = GetLatestDocument(workspace, current, text);
            if (latest is null || !IsStillClosed(workspace, latest.Id, runningDocuments, path))
                return Unverified;

            TryApply(workspace, latest, before);
            await TaskScheduler.Default;
            return ReadDisk(path, beforeBytes, afterBytes, CancellationToken.None).Before ? Rejected : Unverified;
        }
        catch (Exception error) when (IsEditError(error))
        {
            return Unverified;
        }
    }

    private static bool IsStillClosed(Workspace workspace, DocumentId documentId, IVsRunningDocumentTable4 runningDocuments, string path)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return !runningDocuments.IsMonikerValid(path) && !workspace.IsDocumentOpen(documentId);
    }

    private static bool TryApply(Workspace workspace, Document document, SourceText replacement)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        try
        {
            return workspace.TryApplyChanges(document.WithText(replacement).Project.Solution);
        }
        catch (Exception error) when (IsEditError(error))
        {
            return false;
        }
    }

    private static bool TryApplyBuffer(ITextBuffer buffer, IReadOnlyList<Microsoft.CodeAnalysis.Text.TextChange> changes)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (!buffer.CheckEditAccess())
            return false;

        using var edit = buffer.CreateEdit();
        foreach (var change in changes)
        {
            if (!edit.Replace(change.Span.Start, change.Span.Length, change.NewText ?? string.Empty))
            {
                edit.Cancel();
                return false;
            }
        }
        edit.Apply();
        return !edit.Canceled;
    }

    private static void VerifyEditorFile(string path, Encoding encoding, SourceText replacement)
    {
        // Check that an eventual editor save can represent the replacement text losslessly.
        var strictEncoding = Encoding.GetEncoding(encoding.CodePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        strictEncoding.GetByteCount(replacement.ToString());
        using var file = OpenRegularFile(path, FileShare.ReadWrite | FileShare.Delete, out _);
    }

    private static bool SameEncoding(Encoding? first, Encoding? second) => first is not null && second is not null &&
        first.CodePage == second.CodePage && first.GetPreamble().SequenceEqual(second.GetPreamble());

    private static byte[] Encode(SourceText text, Encoding encoding, byte[] preamble)
    {
        var content = text.ToString();
        var bytes = new byte[preamble.Length + encoding.GetByteCount(content)];
        Array.Copy(preamble, bytes, preamble.Length);
        encoding.GetBytes(content, 0, content.Length, bytes, preamble.Length);
        return bytes;
    }

    private static (bool Before, bool After, (uint Volume, ulong Index, ulong WriteTime) Identity) ReadDisk(string path,
        byte[] before, byte[] after, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var file = OpenRegularFile(path, FileShare.Read, out var identity);
        var buffer = new byte[64 * 1024];
        if (MatchesBytes(before))
            return (true, false, identity);
        return (false, MatchesBytes(after), identity);

        bool MatchesBytes(byte[] expected)
        {
            if (file.Length != expected.Length)
                return false;
            file.Position = 0;
            int offset = 0;
            while (offset < expected.Length)
            {
                token.ThrowIfCancellationRequested();
                int read = file.Read(buffer, 0, Math.Min(buffer.Length, expected.Length - offset));
                if (read == 0 || !buffer.AsSpan(0, read).SequenceEqual(expected.AsSpan(offset, read)))
                    return false;
                offset += read;
            }
            return true;
        }
    }

    private static FileStream OpenRegularFile(string path, FileShare share, out (uint Volume, ulong Index, ulong WriteTime) identity)
    {
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal) ||
            !string.Equals(path, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException("The source file path is not canonical.");
        }

        for (string? segment = path; segment is not null; segment = Path.GetDirectoryName(segment))
        {
            if ((File.GetAttributes(segment) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("The source path contains a reparse point.");
        }

        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, share);
        if (!GetFileInformationByHandle(stream.SafeFileHandle, out var info) || info.LinkCount != 1 ||
            (info.Attributes & (uint)(FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
        {
            stream.Dispose();
            throw new IOException("The source file has aliases or its identity could not be checked.");
        }

        identity = (info.Volume, ((ulong)info.IndexHigh << 32) | info.IndexLow,
            ((ulong)info.WriteTimeHigh << 32) | info.WriteTimeLow);
        return stream;
    }

    private static bool IsEditError(Exception error) => error is IOException or UnauthorizedAccessException or ArgumentException or
        InvalidOperationException or NotSupportedException or COMException or CompositionException or OperationCanceledException;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation information);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        internal uint Attributes;
        internal uint CreationTimeLow;
        internal uint CreationTimeHigh;
        internal uint AccessTimeLow;
        internal uint AccessTimeHigh;
        internal uint WriteTimeLow;
        internal uint WriteTimeHigh;
        internal uint Volume;
        internal uint SizeHigh;
        internal uint SizeLow;
        internal uint LinkCount;
        internal uint IndexHigh;
        internal uint IndexLow;
    }
}
