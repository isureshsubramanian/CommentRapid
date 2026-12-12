using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Outlining;
using Microsoft.VisualStudio.Text.Tagging;
using Microsoft.VisualStudio.Utilities;

namespace CommentRapid.VisualStudio;

[Export(typeof(IViewTaggerProvider))]
[ContentType("CSharp")]
[TextViewRole(PredefinedTextViewRoles.Document)]
[TagType(typeof(IOutliningRegionTag))]
[TagType(typeof(CommentGlyphTag))]
internal sealed class CommentTaggerProvider : IViewTaggerProvider
{
    [Import]
    internal IOutliningManagerService Outlining { get; set; } = null!;

    [Import]
    internal ITextDocumentFactoryService Documents { get; set; } = null!;

    public ITagger<T>? CreateTagger<T>(ITextView view, ITextBuffer buffer) where T : ITag
    {
        if (view is not IWpfTextView wpfView || buffer != view.TextBuffer)
            return null;

        return view.Properties.GetOrCreateSingletonProperty(() => new CommentTagger(wpfView, Outlining, Documents)) as ITagger<T>;
    }
}

internal sealed class CommentGlyphTag : IGlyphTag
{
    public CommentGlyphTag(CommentRegion region, ITrackingPoint point, ITextSnapshot snapshot)
    {
        Region = region;
        Point = point;
        Snapshot = snapshot;
    }

    public CommentGlyphTag(IReadOnlyList<SavedNoteGlyph> notes, ITrackingPoint point, ITextSnapshot snapshot)
    {
        Notes = notes;
        Point = point;
        Snapshot = snapshot;
    }

    public CommentRegion? Region { get; }
    public IReadOnlyList<SavedNoteGlyph> Notes { get; } = Array.Empty<SavedNoteGlyph>();
    public ITrackingPoint Point { get; }
    public ITextSnapshot Snapshot { get; }
}

internal sealed class SavedNoteGlyph
{
    public SavedNoteGlyph(string root, string folder, string document, CommentNote note, ITrackingPoint point)
    {
        Root = root;
        Folder = folder;
        Document = document;
        Note = note;
        Point = point;
    }

    public string Root { get; }
    public string Folder { get; }
    public string Document { get; }
    public CommentNote Note { get; }
    public ITrackingPoint Point { get; }
}

internal sealed class CommentTagger : ITagger<IOutliningRegionTag>, ITagger<CommentGlyphTag>
{
    private static readonly object RevealedCommentKey = new();
    private static event Action? NotesChanged;
    private readonly IWpfTextView view;
    private readonly ITextDocumentFactoryService documents;
    private readonly Dispatcher dispatcher;
    private readonly DispatcherTimer debounce;
    private readonly CancellationTokenSource lifetime = new();
    private CancellationTokenSource? parse;
    private IOutliningManager? outlining;
    private DispatcherOperation? collapse;
    private IReadOnlyList<Entry> entries = Array.Empty<Entry>();
    private IReadOnlyList<SavedNoteGlyph> saved = Array.Empty<SavedNoteGlyph>();
    private string? lastConfigurationError;
    private string? lastNoteWarning;

    public CommentTagger(IWpfTextView view, IOutliningManagerService outliningService, ITextDocumentFactoryService documents)
    {
        this.view = view;
        this.documents = documents;
        dispatcher = view.VisualElement.Dispatcher;
        debounce = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(180)
        };
        debounce.Tick += OnDebounce;
        view.TextBuffer.Changed += OnBufferChanged;
        view.GotAggregateFocus += OnViewFocused;
        view.Closed += OnClosed;
        NotesChanged += RestartScan;
        // Delay outlining lookup until the editor has finished composing its taggers.
#pragma warning disable VSTHRD001
        _ = dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (view.IsClosed)
                return;

            outlining = outliningService.GetOutliningManager(view);
            if (outlining is not null)
                outlining.RegionsChanged += OnRegionsChanged;
            RestartScan();
        }));
#pragma warning restore VSTHRD001
    }

    public event EventHandler<SnapshotSpanEventArgs>? TagsChanged;

    internal static void NotifyNotesChanged() => NotesChanged?.Invoke();

    internal static void KeepCommentExpanded(ITextView view, SnapshotPoint point) =>
        view.Properties[RevealedCommentKey] = point.Snapshot.CreateTrackingPoint(point.Position, PointTrackingMode.Positive);

    IEnumerable<ITagSpan<IOutliningRegionTag>> ITagger<IOutliningRegionTag>.GetTags(NormalizedSnapshotSpanCollection spans)
    {
        foreach (var entry in entries)
        {
            if (spans.Count == 0)
                yield break;

            var span = entry.Span.GetSpan(spans[0].Snapshot);
            if (span.Length > 0 && spans.IntersectsWith(span))
                yield return new TagSpan<IOutliningRegionTag>(span, entry.Outline);
        }
    }

    IEnumerable<ITagSpan<CommentGlyphTag>> ITagger<CommentGlyphTag>.GetTags(NormalizedSnapshotSpanCollection spans)
    {
        if (spans.Count == 0)
            yield break;

        var snapshot = spans[0].Snapshot;
        foreach (var entry in entries)
        {
            var point = entry.Glyph.Point.GetPoint(snapshot);
            if (point.Position == snapshot.Length || entry.Span.GetSpan(snapshot).Length == 0)
                continue;

            var span = new SnapshotSpan(point, 1);
            if (spans.IntersectsWith(span))
                yield return new TagSpan<CommentGlyphTag>(span, entry.Glyph);
        }

        foreach (var group in saved.GroupBy(note => note.Point.GetPoint(snapshot).GetContainingLine().LineNumber))
        {
            var point = snapshot.GetLineFromLineNumber(group.Key).Start;
            var span = new SnapshotSpan(point, point.Position == snapshot.Length ? 0 : 1);
            if (spans.IntersectsWith(span))
            {
                var notes = group.ToArray();
                yield return new TagSpan<CommentGlyphTag>(span, new CommentGlyphTag(notes, notes[0].Point, snapshot));
            }
        }
    }

    private void OnBufferChanged(object sender, TextContentChangedEventArgs e)
    {
        if (dispatcher.CheckAccess())
        {
            RestartScan();
            return;
        }

#pragma warning disable VSTHRD001 // Coalesce editor notifications on the WPF dispatcher.
        _ = dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(RestartScan));
#pragma warning restore VSTHRD001
    }

    private void RestartScan()
    {
        if (view.IsClosed)
            return;

        parse?.Cancel();
        debounce.Stop();
        debounce.Start();
    }

    private void OnViewFocused(object sender, EventArgs args) => RestartScan();

    private void OnDebounce(object sender, EventArgs args)
    {
        debounce.Stop();
        ScanOnTick();
    }

#pragma warning disable VSTHRD100 // Event work observes cancellation and logs failures locally.
    private async void ScanOnTick()
#pragma warning restore VSTHRD100
    {
        if (view.IsClosed)
            return;

        var snapshot = view.TextBuffer.CurrentSnapshot;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        parse = request;
        try
        {
            var defaults = await CommentRapidSettings.ReadAsync(AsyncServiceProvider.GlobalProvider);
            var context = await CommentDocumentContext.GetAsync(view, documents, request.Token);
            var result = await Task.Run(() => FindComments(snapshot, context, defaults, request.Token), request.Token);
            if (CanPublish(snapshot, request))
            {
                lastConfigurationError = null;
                Publish(snapshot, result.Regions, result.Notes, context, result.NotesFolder, result.NoteWarning);
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
        }
        catch (CommentConfigurationException error)
        {
            if (CanPublish(snapshot, request))
            {
                if (!string.Equals(lastConfigurationError, error.Message, StringComparison.Ordinal))
                    ActivityLog.LogWarning("CommentRapid", error.Message);
                lastConfigurationError = error.Message;
                Publish(snapshot, Array.Empty<CommentRegion>(), Array.Empty<(CommentNote, int?)>(), null, null, null);
            }
        }
        catch (Exception)
        {
            ActivityLog.LogError("CommentRapid", "The C# comment scan failed.");
        }
        finally
        {
            if (ReferenceEquals(parse, request))
                parse = null;
        }
    }

    private bool CanPublish(ITextSnapshot snapshot, CancellationTokenSource request) =>
        !request.IsCancellationRequested && !view.IsClosed && snapshot == view.TextBuffer.CurrentSnapshot;

    private static (IReadOnlyList<CommentRegion> Regions, IReadOnlyList<(CommentNote Note, int? Position)> Notes,
        string NotesFolder, string? NoteWarning) FindComments(ITextSnapshot snapshot, CommentDocumentContext context,
        CommentConfigurationDefaults defaults, CancellationToken token)
    {
        var config = CommentConfiguration.Load(context.SolutionDirectory, context.ProjectDirectory, token, defaults);
        var source = snapshot.GetText();
        var regions = config.IncludesDocument(context.RelativePath, context.ProjectName)
            ? CommentScanner.ScanCandidates(source, token, context.ParseOptions)
                .Where(region => config.Match(region, token) == CommentAction.Collapse).ToArray()
            : Array.Empty<CommentRegion>();
        var notes = Array.Empty<(CommentNote, int?)>();
        string? noteWarning = null;
        if (context.SolutionDirectory is { } root && context.RelativePath is { } document)
        {
            try
            {
                var stored = CommentNoteStore.Load(root, config.NotesFolder, document, token);
                if (stored.Count > 0)
                {
                    var anchors = new CommentNoteAnchors(source, context.ParseOptions, token);
                    notes = stored.Select(note => (note, anchors.Resolve(note.Anchor))).ToArray();
                }
            }
            catch (CommentNoteStoreException error)
            {
                noteWarning = error.Message;
            }
        }
        return (regions, notes, config.NotesFolder, noteWarning);
    }

    private void Publish(ITextSnapshot snapshot, IReadOnlyList<CommentRegion> regions,
        IReadOnlyList<(CommentNote Note, int? Position)> notes, CommentDocumentContext? context, string? notesFolder, string? warning)
    {
        var previous = new Dictionary<int, Entry>();
        foreach (var entry in entries)
        {
            var tracked = entry.Span.GetSpan(snapshot);
            if (tracked.Length > 0)
                previous[tracked.Start.Position] = entry;
        }

        var revealedLine = GetRevealedLine(snapshot);
        entries = regions.Select(region =>
        {
            var span = snapshot.CreateTrackingSpan(region.Start, region.Length, SpanTrackingMode.EdgeExclusive);
            var point = snapshot.CreateTrackingPoint(region.Start, PointTrackingMode.Positive);
            var pending = !previous.TryGetValue(region.Start, out var prior) || prior.PendingCollapse;
            if (revealedLine is { } line && line.IntersectsWith(new SnapshotSpan(snapshot, region.Start, region.Length)))
                pending = false;
            var outline = prior?.Glyph.Region?.Text == region.Text
                ? prior!.Outline
                : new OutliningRegionTag(pending, false, "… comment …", region.Text);
            return new Entry(span, new CommentGlyphTag(region, point, snapshot), outline, pending);
        }).ToArray();

        var previousNotes = saved.ToDictionary(note => note.Note.Id);
        var updatedNotes = new List<SavedNoteGlyph>();
        if (context?.SolutionDirectory is { } root && context.RelativePath is { } document && notesFolder is not null)
        {
            foreach (var (note, position) in notes)
            {
                var point = previousNotes.TryGetValue(note.Id, out var old) &&
                    string.Equals(old.Root, root, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(old.Folder, notesFolder, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(old.Document, document, StringComparison.OrdinalIgnoreCase)
                    ? old.Point
                    : position is { } resolved ? snapshot.CreateTrackingPoint(resolved, PointTrackingMode.Positive) : null;
                if (point is not null)
                    updatedNotes.Add(new SavedNoteGlyph(root, notesFolder, document, note, point));
            }

            int orphaned = notes.Count - updatedNotes.Count;
            if (orphaned > 0)
                warning = $"{document}: {orphaned} saved note(s) could not be anchored.";
        }
        saved = updatedNotes;
        if (warning is not null && !string.Equals(warning, lastNoteWarning, StringComparison.Ordinal))
            ActivityLog.LogWarning("CommentRapid", warning);
        lastNoteWarning = warning;

        TagsChanged?.Invoke(this, new SnapshotSpanEventArgs(new SnapshotSpan(snapshot, 0, snapshot.Length)));
        ScheduleCollapse();
    }

    private void OnRegionsChanged(object sender, RegionsChangedEventArgs args) => ScheduleCollapse();

    private void ScheduleCollapse()
    {
        if (outlining is null || view.IsClosed || collapse?.Status == DispatcherOperationStatus.Pending)
            return;

        // Queue after the editor's outlining update. Collapsing inside RegionsChanged can reenter it.
#pragma warning disable VSTHRD001
        collapse = dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(CollapseNewComments));
#pragma warning restore VSTHRD001
    }

    private void CollapseNewComments()
    {
        if (outlining is null || !outlining.Enabled || view.IsClosed)
            return;

        var snapshot = view.TextBuffer.CurrentSnapshot;
        if (entries.Count == 0 || entries[0].Glyph.Snapshot != snapshot)
            return;

        if (GetRevealedLine(snapshot) is { } revealed)
        {
            foreach (var entry in entries.Where(entry => entry.Span.GetSpan(snapshot).IntersectsWith(revealed)))
                entry.PendingCollapse = false;
        }

        var pending = entries.Where(entry => entry.PendingCollapse).ToDictionary(entry => entry.Outline);
        if (pending.Count == 0)
            return;

        foreach (var region in outlining.GetAllRegions(new SnapshotSpan(snapshot, 0, snapshot.Length)).ToArray())
        {
            if (region.Tag is not OutliningRegionTag tag || !pending.TryGetValue(tag, out var entry))
                continue;

            if (region.IsCollapsed || outlining.TryCollapse(region) is not null)
                entry.PendingCollapse = false;
        }
    }

    private SnapshotSpan? GetRevealedLine(ITextSnapshot snapshot) =>
        view.Properties.TryGetProperty(RevealedCommentKey, out ITrackingPoint point) && point.TextBuffer == snapshot.TextBuffer
            ? point.GetPoint(snapshot).GetContainingLine().Extent : null;

    private void OnClosed(object sender, EventArgs args)
    {
        debounce.Stop();
        debounce.Tick -= OnDebounce;
        lifetime.Cancel();
        lifetime.Dispose();
        collapse?.Abort();
        view.TextBuffer.Changed -= OnBufferChanged;
        view.GotAggregateFocus -= OnViewFocused;
        view.Closed -= OnClosed;
        NotesChanged -= RestartScan;
        if (outlining is not null)
            outlining.RegionsChanged -= OnRegionsChanged;
    }

    private sealed class Entry
    {
        public Entry(ITrackingSpan span, CommentGlyphTag glyph, OutliningRegionTag outline, bool pendingCollapse)
        {
            Span = span;
            Glyph = glyph;
            PendingCollapse = pendingCollapse;
            Outline = outline;
        }

        public ITrackingSpan Span { get; }
        public CommentGlyphTag Glyph { get; }
        public OutliningRegionTag Outline { get; }
        public bool PendingCollapse { get; set; }
    }
}
