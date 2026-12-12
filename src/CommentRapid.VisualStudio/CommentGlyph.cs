using System;
using System.ComponentModel.Composition;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Formatting;
using Microsoft.VisualStudio.Text.Tagging;
using Microsoft.VisualStudio.Utilities;

namespace CommentRapid.VisualStudio;

[Export(typeof(IGlyphFactoryProvider))]
[Name("CommentRapid glyph")]
[Order]
[ContentType("CSharp")]
[TagType(typeof(CommentGlyphTag))]
internal sealed class CommentGlyphFactory : IGlyphFactoryProvider, IGlyphFactory
{
    public IGlyphFactory GetGlyphFactory(IWpfTextView view, IWpfTextViewMargin margin) => this;

    public UIElement? GenerateGlyph(IWpfTextViewLine line, IGlyphTag tag)
    {
        if (tag is not CommentGlyphTag comment)
            return null;

        var symbol = new CrispImage
        {
            Moniker = KnownMonikers.Comment,
            Width = 16,
            Height = 16,
            IsHitTestVisible = false
        };
        symbol.SetResourceReference(ImageThemingUtilities.ImageBackgroundColorProperty, EnvironmentColors.ToolWindowBackgroundColorKey);

        var glyph = new Border
        {
            Width = 16,
            Height = 16,
            Background = Brushes.Transparent,
            Tag = comment,
            ToolTip = comment.Notes.Count == 0 ? "View comment" : "View saved notes",
            Child = symbol
        };
        AutomationProperties.SetName(glyph, (string)glyph.ToolTip);
        return glyph;
    }
}

[Export(typeof(IGlyphMouseProcessorProvider))]
[Name("CommentRapid glyph click")]
[Order]
[ContentType("CSharp")]
internal sealed class CommentGlyphMouseProvider : IGlyphMouseProcessorProvider
{
    public IMouseProcessor GetAssociatedMouseProcessor(IWpfTextViewHost host, IWpfTextViewMargin margin) =>
        new GlyphMouseProcessor(host.TextView, margin);

    private sealed class GlyphMouseProcessor : MouseProcessorBase
    {
        private readonly IWpfTextView view;
        private readonly IWpfTextViewMargin margin;
        public GlyphMouseProcessor(IWpfTextView view, IWpfTextViewMargin margin)
        {
            this.view = view;
            this.margin = margin;
        }

        public override void PreprocessMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            var visual = margin.VisualElement;
            var hit = visual.InputHitTest(e.GetPosition(visual)) as DependencyObject;
            while (hit is Visual && hit != visual)
            {
                if (hit is FrameworkElement { Tag: CommentGlyphTag glyph })
                {
                    e.Handled = true;
                    Show(glyph);
                    return;
                }

                hit = VisualTreeHelper.GetParent(hit);
            }
        }

        private void Show(CommentGlyphTag glyph)
        {
            if (glyph.Notes.Count > 0)
            {
                ShowSavedNotes(glyph);
                return;
            }

            if (glyph.Region is not { } region)
                return;

            CommentPopup.Show(view.VisualElement, region.Text);
        }

        private void ShowSavedNotes(CommentGlyphTag glyph)
        {
            if (glyph.Notes.Count == 1)
            {
                OpenNote(glyph.Notes[0]);
                return;
            }

            var menu = new ContextMenu { PlacementTarget = view.VisualElement };
            menu.SetResourceReference(Control.BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
            menu.SetResourceReference(Control.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
            SavedNoteGlyph? selected = null;
            foreach (var note in glyph.Notes)
            {
                var firstLine = note.Note.Text.Split(new[] { '\r', '\n' }, 2)[0].Trim();
                var item = new MenuItem { Header = firstLine.Length <= 64 ? firstLine : firstLine.Substring(0, 64) + "…" };
                item.Click += (_, _) => selected = note;
                menu.Items.Add(item);
            }
            menu.Closed += (_, _) =>
            {
                if (selected is not null && !view.IsClosed)
                    OpenNote(selected);
            };
            menu.IsOpen = true;
        }

        private void OpenNote(SavedNoteGlyph glyph)
        {
            CommentPopup.ShowSaved(view.VisualElement, glyph.Note, async (expected, text, format, token) =>
            {
                var updated = await Task.Run(() => CommentNoteStore.Update(glyph.Root, glyph.Folder, glyph.Document,
                    expected, text, format, token), token);
                CommentTagger.NotifyNotesChanged();
                return updated;
            }, async (expected, token) =>
            {
                await Task.Run(() => CommentNoteStore.Delete(glyph.Root, glyph.Folder, glyph.Document, expected, token), token);
                CommentTagger.NotifyNotesChanged();
            });
        }
    }
}
