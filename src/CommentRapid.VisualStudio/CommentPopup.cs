using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using WpfList = System.Windows.Documents.List;

namespace CommentRapid.VisualStudio;

internal static class CommentPopup
{
    private const int MaxDisplayCharacters = 12_000;
    private const int MaxDisplayLines = 240;
    private static readonly FontFamily Monospace = new FontFamily("Consolas");
    private static readonly Regex InlineMarkup = new Regex(
        @"`(?<code>[^`]+)`|\*\*(?<bold>[^*]+)\*\*|\*(?<italic>[^*]+)\*",
        RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(50));

    internal static void Show(FrameworkElement target, string text)
    {
        CreatePopup(target, text).IsOpen = true;
    }

    internal static void ShowSaved(FrameworkElement target, CommentNote note,
        Func<CommentNote, string, NoteFormat, CancellationToken, Task<CommentNote>> update,
        Func<CommentNote, CancellationToken, Task> delete)
    {
        Popup popup = CreateAnchoredPopup(target);
        FlowDocumentScrollViewer preview = CreatePreviewViewer("Note preview");
        TextBox editor = CreateTextBox("Note text");
        editor.AcceptsReturn = true;
        editor.MinHeight = 96;

        var body = new Grid { MaxHeight = 300 };
        body.Children.Add(preview);
        body.Children.Add(editor);

        var edit = CreateButton("Edit");
        var requestDelete = CreateButton("Delete");
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        actions.Children.Add(edit);
        requestDelete.Margin = new Thickness(6, 0, 0, 0);
        actions.Children.Add(requestDelete);

        var formatSelector = new ComboBox { MinWidth = 100, VerticalContentAlignment = VerticalAlignment.Center };
        formatSelector.SetResourceReference(FrameworkElement.StyleProperty, VsResourceKeys.ComboBoxStyleKey);
        formatSelector.Items.Add("Markdown");
        formatSelector.Items.Add("Plain text");
        AutomationProperties.SetName(formatSelector, "Note format");
        var togglePreview = CreateButton("Preview");
        var save = CreateButton("Update");
        var discard = CreateButton("Discard");
        var editorActions = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        editorActions.Children.Add(formatSelector);
        foreach (Button button in new[] { togglePreview, save, discard })
        {
            button.Margin = new Thickness(6, 0, 0, 0);
            editorActions.Children.Add(button);
        }

        var deleteNote = CreateButton("Delete note");
        var keepNote = CreateButton("Cancel");
        keepNote.Margin = new Thickness(6, 0, 0, 0);
        var confirmationButtons = new StackPanel { Orientation = Orientation.Horizontal };
        confirmationButtons.Children.Add(deleteNote);
        confirmationButtons.Children.Add(keepNote);
        var confirmation = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        confirmation.Children.Add(new TextBlock
        {
            Text = note.Move is null ? "Delete this saved note?" : "Delete this moved note? Its comment was removed from the source file.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 6)
        });
        confirmation.Children.Add(confirmationButtons);

        var truncation = new TextBlock
        {
            Text = "Showing the beginning of this note.",
            Margin = new Thickness(0, 6, 0, 0)
        };
        TextBlock status = CreateStatus();
        var cancelOperation = CreateButton("Cancel operation");
        cancelOperation.HorizontalAlignment = HorizontalAlignment.Left;
        cancelOperation.Margin = new Thickness(0, 6, 0, 0);

        var content = new StackPanel { Margin = new Thickness(12, 10, 12, 12) };
        content.Children.Add(body);
        content.Children.Add(truncation);
        content.Children.Add(editorActions);
        content.Children.Add(confirmation);
        content.Children.Add(status);
        content.Children.Add(cancelOperation);

        NotePopupMode mode = NotePopupMode.View;
        CancellationTokenSource? activeOperation = null;
        bool conflict = false;
        NoteFormat DraftFormat() => formatSelector.SelectedIndex == 1 ? NoteFormat.PlainText : NoteFormat.Markdown;

        edit.Click += (_, _) =>
        {
            editor.Text = note.Text;
            formatSelector.SelectedIndex = note.Format == NoteFormat.PlainText ? 1 : 0;
            mode = NotePopupMode.Edit;
            ShowStatus(null);
            Refresh();
            editor.Focus();
        };
        togglePreview.Click += (_, _) =>
        {
            mode = mode == NotePopupMode.Preview ? NotePopupMode.Edit : NotePopupMode.Preview;
            Refresh();
            if (mode == NotePopupMode.Edit)
                editor.Focus();
        };
        discard.Click += (_, _) => ReturnToView();
        requestDelete.Click += (_, _) =>
        {
            mode = NotePopupMode.ConfirmDelete;
            ShowStatus(null);
            Refresh();
            keepNote.Focus();
        };
        keepNote.Click += (_, _) => ReturnToView();
        formatSelector.SelectionChanged += (_, _) => Refresh();
        editor.TextChanged += (_, _) => RefreshSaveButton();
        save.Click += OnSave;
        deleteNote.Click += OnDelete;
        cancelOperation.Click += (_, _) =>
        {
            cancelOperation.IsEnabled = false;
            ShowStatus("Canceling operation…");
            activeOperation?.Cancel();
        };
        popup.Closed += (_, _) => activeOperation?.Cancel();

        ConfigureChrome(popup, target, "Saved note", actions, content, edit);
        Refresh();
        popup.IsOpen = true;

        void Refresh()
        {
            bool editing = mode == NotePopupMode.Edit || mode == NotePopupMode.Preview;
            bool busy = activeOperation != null;
            bool viewing = mode == NotePopupMode.View;
            popup.StaysOpen = !viewing && mode != NotePopupMode.Deleted;
            edit.Visibility = requestDelete.Visibility = VisibleWhen(viewing);
            edit.IsEnabled = requestDelete.IsEnabled = !conflict;
            editorActions.Visibility = VisibleWhen(editing);
            editorActions.IsEnabled = !busy;
            confirmation.Visibility = VisibleWhen(mode == NotePopupMode.ConfirmDelete);
            confirmation.IsEnabled = !busy;
            deleteNote.IsEnabled = !conflict;
            cancelOperation.Visibility = VisibleWhen(busy);
            editor.Visibility = VisibleWhen(mode == NotePopupMode.Edit);
            editor.IsReadOnly = busy;
            togglePreview.Content = mode == NotePopupMode.Preview ? "Edit" : "Preview";
            RefreshSaveButton();

            bool showPreview = mode != NotePopupMode.Edit && mode != NotePopupMode.Deleted;
            preview.Visibility = VisibleWhen(showPreview);
            truncation.Visibility = Visibility.Collapsed;
            if (showPreview)
            {
                string displayText = LimitDisplayText(editing ? editor.Text : note.Text, out bool truncated);
                NoteFormat format = editing ? DraftFormat() : note.Format;
                preview.Document = CreatePreview(displayText, format == NoteFormat.Markdown);
                truncation.Visibility = VisibleWhen(truncated);
            }
        }

        void RefreshSaveButton() => save.IsEnabled = !conflict &&
            (!string.Equals(editor.Text, note.Text, StringComparison.Ordinal) || DraftFormat() != note.Format);

        void ShowStatus(string? message)
        {
            status.Text = message ?? string.Empty;
            status.Visibility = VisibleWhen(message != null);
        }

        void ReturnToView()
        {
            mode = NotePopupMode.View;
            if (!conflict)
                ShowStatus(null);
            Refresh();
            edit.Focus();
        }

#pragma warning disable VSTHRD100 // Routed handlers await operations that report failures in the popup.
        async void OnSave(object sender, RoutedEventArgs args)
        {
            string newText = editor.Text;
            NoteFormat newFormat = DraftFormat();
            await RunOperationAsync("Updating note…", async token =>
            {
                note = await update(note, newText, newFormat, token);
                mode = NotePopupMode.View;
                return "Note updated.";
            });
            if (popup.IsOpen && mode == NotePopupMode.View)
                edit.Focus();
        }

        async void OnDelete(object sender, RoutedEventArgs args)
        {
            await RunOperationAsync("Deleting note…", async token =>
            {
                await delete(note, token);
                mode = NotePopupMode.Deleted;
                return "Note deleted.";
            });
        }
#pragma warning restore VSTHRD100

        async Task RunOperationAsync(string pendingMessage, Func<CancellationToken, Task<string>> operation)
        {
            if (activeOperation != null || conflict)
                return;

            using var cancellation = new CancellationTokenSource();
            activeOperation = cancellation;
            cancelOperation.IsEnabled = true;
            ShowStatus(pendingMessage);
            Refresh();
            try
            {
                ShowStatus(await operation(cancellation.Token));
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                ShowStatus("Operation canceled.");
            }
            catch (CommentNoteConflictException)
            {
                conflict = true;
                ShowStatus("This note changed or was removed. Reopen it to see the current version.");
            }
            catch (CommentNoteStoreException error)
            {
                ShowStatus(error.Message);
            }
            catch (Exception)
            {
                ShowStatus("Could not save the change to this note.");
            }
            finally
            {
                activeOperation = null;
                Refresh();
            }
        }
    }

    private enum NotePopupMode
    {
        View,
        Edit,
        Preview,
        ConfirmDelete,
        Deleted
    }

    private static Visibility VisibleWhen(bool condition) => condition ? Visibility.Visible : Visibility.Collapsed;

    private static Popup CreatePopup(FrameworkElement target, string text)
    {
        Popup popup = CreateAnchoredPopup(target);

        string displayText = LimitDisplayText(text, out bool truncated);
        FlowDocumentScrollViewer preview = CreatePreviewViewer("Comment preview");
        preview.Document = CreatePreview(displayText);
        TextBox source = CreateTextBox("Comment source");
        source.Text = displayText;
        source.IsReadOnly = true;
        source.Visibility = Visibility.Collapsed;

        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        var toggle = CreateButton("Show source");
        toggle.Click += (_, _) =>
        {
            bool showSource = source.Visibility != Visibility.Visible;
            source.Visibility = showSource ? Visibility.Visible : Visibility.Collapsed;
            preview.Visibility = showSource ? Visibility.Collapsed : Visibility.Visible;
            toggle.Content = showSource ? "Show preview" : "Show source";
        };
        actions.Children.Add(toggle);

        var body = new Grid { MaxHeight = 300 };
        body.Children.Add(preview);
        body.Children.Add(source);

        var content = new StackPanel { Margin = new Thickness(12, 10, 12, 12) };
        content.Children.Add(body);
        if (truncated)
        {
            content.Children.Add(new TextBlock
            {
                Text = "Showing the beginning of this comment.",
                Margin = new Thickness(0, 6, 0, 0)
            });
        }
        ConfigureChrome(popup, target, "Comment", actions, content, toggle);
        return popup;
    }

    private static Popup CreateAnchoredPopup(FrameworkElement target) => new Popup
    {
        PlacementTarget = target,
        Placement = PlacementMode.MousePoint,
        StaysOpen = false
    };

    private static void ConfigureChrome(Popup popup, FrameworkElement target, string title,
        StackPanel actions, FrameworkElement content, Control firstControl)
    {
        var close = CreateButton(new TextBlock { Text = "×", FontSize = 16 });
        close.MinWidth = 26;
        close.Padding = new Thickness(4, 0, 4, 0);
        close.Margin = new Thickness(6, 0, 0, 0);
        close.ToolTip = "Close (Esc)";
        AutomationProperties.SetName(close, "Close " + title.ToLowerInvariant());
        close.Click += (_, _) => popup.IsOpen = false;
        actions.Children.Add(close);

        var header = new DockPanel { Margin = new Thickness(12, 8, 8, 8) };
        DockPanel.SetDock(actions, Dock.Right);
        header.Children.Add(actions);
        header.Children.Add(new TextBlock
        {
            Text = title,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        });

        var divider = new Border { Height = 1 };
        divider.SetResourceReference(Border.BackgroundProperty, EnvironmentColors.ToolWindowBorderBrushKey);

        var panel = new StackPanel();
        panel.Children.Add(header);
        panel.Children.Add(divider);
        panel.Children.Add(content);
        panel.PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape)
            {
                args.Handled = true;
                popup.IsOpen = false;
            }
        };

        var frame = new Border
        {
            Width = 440,
            UseLayoutRounding = true,
            BorderThickness = new Thickness(1),
            Child = panel
        };
        frame.SetResourceReference(Border.BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        frame.SetResourceReference(Border.BorderBrushProperty, EnvironmentColors.ToolWindowBorderBrushKey);
        frame.SetResourceReference(TextElement.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
        frame.SetResourceReference(TextElement.FontFamilyProperty, VsFonts.EnvironmentFontFamilyKey);
        frame.SetResourceReference(TextElement.FontSizeProperty, VsFonts.EnvironmentFontSizeKey);
        if (target.TryFindResource(VsResourceKeys.ScrollBarStyleKey) is Style scrollBarStyle)
            frame.Resources[typeof(ScrollBar)] = scrollBarStyle;

        void CloseOnUnload(object sender, RoutedEventArgs args) => popup.IsOpen = false;

        target.Unloaded += CloseOnUnload;
        popup.Opened += (_, _) => firstControl.Focus();
        popup.Closed += (_, _) => target.Unloaded -= CloseOnUnload;
        popup.Child = frame;
    }

    private static FlowDocumentScrollViewer CreatePreviewViewer(string accessibleName)
    {
        var preview = new FlowDocumentScrollViewer
        {
            Background = Brushes.Transparent,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            IsToolBarVisible = false
        };
        AutomationProperties.SetName(preview, accessibleName);
        return preview;
    }

    private static TextBox CreateTextBox(string accessibleName)
    {
        var textBox = new TextBox
        {
            TextWrapping = TextWrapping.Wrap,
            FontFamily = Monospace,
            Padding = new Thickness(8, 6, 8, 6),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        textBox.SetResourceReference(FrameworkElement.StyleProperty, VsResourceKeys.TextBoxStyleKey);
        AutomationProperties.SetName(textBox, accessibleName);
        return textBox;
    }

    private static TextBlock CreateStatus()
    {
        var status = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0),
            Visibility = Visibility.Collapsed
        };
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        return status;
    }

    private static Button CreateButton(object content)
    {
        var button = new Button { Content = content, MinHeight = 24, Padding = new Thickness(8, 2, 8, 2) };
        button.SetResourceReference(FrameworkElement.StyleProperty, VsResourceKeys.ButtonStyleKey);
        return button;
    }

    private static string LimitDisplayText(string text, out bool truncated)
    {
        int length = Math.Min(text.Length, MaxDisplayCharacters);
        int lines = 1;
        for (int index = 0; index < length; index++)
        {
            char value = text[index];
            if (value != '\r' && value != '\n')
                continue;

            if (++lines > MaxDisplayLines)
            {
                length = index;
                break;
            }

            if (value == '\r' && index + 1 < length && text[index + 1] == '\n')
                index++;
        }

        truncated = length < text.Length;
        if (truncated && length > 0 && char.IsHighSurrogate(text[length - 1]))
            length--;
        return truncated ? text.Substring(0, length) : text;
    }

    private static FlowDocument CreatePreview(string text, bool markdown = true)
    {
        var document = new FlowDocument
        {
            PagePadding = new Thickness(0)
        };
        document.SetResourceReference(TextElement.FontFamilyProperty, VsFonts.EnvironmentFontFamilyKey);
        document.SetResourceReference(TextElement.FontSizeProperty, VsFonts.EnvironmentFontSizeKey);
        document.SetResourceReference(TextElement.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        if (!markdown)
        {
            var paragraph = new Paragraph();
            foreach (string line in lines)
            {
                if (paragraph.Inlines.Count > 0)
                    paragraph.Inlines.Add(new LineBreak());
                paragraph.Inlines.Add(new Run(line));
            }

            document.Blocks.Add(paragraph);
            return document;
        }

        var proseLines = new List<string>();
        WpfList? list = null;
        Paragraph? code = null;
        foreach (string line in lines)
        {
            string trimmed = line.Trim();
            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                FlushProse();
                if (code == null)
                {
                    code = new Paragraph { FontFamily = Monospace };
                    document.Blocks.Add(code);
                }
                else
                {
                    code = null;
                }

                list = null;
                continue;
            }

            if (code != null)
            {
                if (code.Inlines.Count > 0)
                    code.Inlines.Add(new LineBreak());
                code.Inlines.Add(new Run(line));
                continue;
            }

            if (trimmed.Length == 0)
            {
                FlushProse();
                list = null;
                continue;
            }

            if (trimmed.Length > 2 && trimmed[1] == ' ' && "-+*".IndexOf(trimmed[0]) >= 0)
            {
                FlushProse();
                if (list == null)
                {
                    list = new WpfList { MarkerStyle = TextMarkerStyle.Disc };
                    document.Blocks.Add(list);
                }

                var item = new Paragraph();
                AddInlines(item, trimmed.Substring(2));
                list.ListItems.Add(new ListItem(item));
                continue;
            }

            list = null;
            int headingLevel = 0;
            while (headingLevel < trimmed.Length && trimmed[headingLevel] == '#')
                headingLevel++;
            if (headingLevel >= 1 && headingLevel <= 6 && headingLevel + 1 < trimmed.Length && trimmed[headingLevel] == ' ')
            {
                FlushProse();
                var heading = new Paragraph { FontSize = Math.Max(14, 20 - headingLevel), FontWeight = FontWeights.SemiBold };
                AddInlines(heading, trimmed.Substring(headingLevel + 1));
                document.Blocks.Add(heading);
                continue;
            }

            proseLines.Add(line);
        }

        FlushProse();
        return document;

        void FlushProse()
        {
            if (proseLines.Count == 0)
                return;

            document.Blocks.Add(CreateProseParagraph(proseLines));
            proseLines.Clear();
        }
    }

    private static Paragraph CreateProseParagraph(IReadOnlyList<string> lines)
    {
        var paragraph = new Paragraph();
        var softWrappedText = new StringBuilder();
        for (int index = 0; index < lines.Count - 1; index++)
        {
            string line = lines[index];
            string text = line.Trim();
            bool backslashBreak = line.EndsWith("\\", StringComparison.Ordinal) &&
                (line.Length - line.TrimEnd('\\').Length) % 2 != 0;
            if (backslashBreak || line.EndsWith("  ", StringComparison.Ordinal))
            {
                softWrappedText.Append(backslashBreak ? text.Substring(0, text.Length - 1) : text);
                AddInlines(paragraph, softWrappedText.ToString());
                paragraph.Inlines.Add(new LineBreak());
                softWrappedText.Clear();
            }
            else
            {
                softWrappedText.Append(text).Append(' ');
            }
        }

        softWrappedText.Append(lines[lines.Count - 1].Trim());
        AddInlines(paragraph, softWrappedText.ToString());
        return paragraph;
    }

    private static void AddInlines(Paragraph paragraph, string text)
    {
        // Format only WPF text runs. Comment text never becomes XAML, HTML, or a navigable link.
        InlineCollection inlines = paragraph.Inlines;
        int position = 0;
        try
        {
            foreach (Match match in InlineMarkup.Matches(text))
            {
                if (match.Index > position)
                    inlines.Add(new Run(text.Substring(position, match.Index - position)));

                if (match.Groups["code"].Success)
                    inlines.Add(new Run(match.Groups["code"].Value) { FontFamily = Monospace });
                else if (match.Groups["bold"].Success)
                    inlines.Add(new Bold(new Run(match.Groups["bold"].Value)));
                else
                    inlines.Add(new Italic(new Run(match.Groups["italic"].Value)));

                position = match.Index + match.Length;
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // Display the remainder verbatim if formatting exceeds the match budget.
        }

        if (position < text.Length)
            inlines.Add(new Run(text.Substring(position)));
    }
}
