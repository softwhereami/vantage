using System.ComponentModel;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DocumentList = System.Windows.Documents.List;

namespace CodexControlCenter.App;

public enum ConversationMessageFormat { Markdown, Plain, Streaming }

public sealed partial class ConversationMessageBody : RichTextBox
{
    private static readonly FontFamily CodeFont = new("Consolas");

    public static readonly DependencyProperty BodyTextProperty = DependencyProperty.Register(
        nameof(BodyText), typeof(string), typeof(ConversationMessageBody), new PropertyMetadata("", OnTextPropertyChanged));

    public static readonly DependencyProperty OpenLocalFileProperty = DependencyProperty.Register(
        nameof(OpenLocalFile), typeof(Action<string, int>), typeof(ConversationMessageBody),
        new PropertyMetadata(null, OnTextPropertyChanged));

    public static readonly DependencyProperty RevealLocalFileProperty = DependencyProperty.Register(
        nameof(RevealLocalFile), typeof(Action<string>), typeof(ConversationMessageBody),
        new PropertyMetadata(null, OnTextPropertyChanged));

    public static readonly DependencyProperty FormatProperty = DependencyProperty.Register(
        nameof(Format), typeof(ConversationMessageFormat), typeof(ConversationMessageBody),
        new PropertyMetadata(ConversationMessageFormat.Markdown, OnTextPropertyChanged));
    public static readonly DependencyProperty ResolveImageProperty = DependencyProperty.Register(
        nameof(ResolveImage), typeof(Func<string, string>), typeof(ConversationMessageBody),
        new PropertyMetadata(null, OnTextPropertyChanged));

    public Func<string, string?>? ResolveImage
    {
        get => (Func<string, string?>?)GetValue(ResolveImageProperty);
        set => SetValue(ResolveImageProperty, value);
    }

    private bool _renderQueued;
    private Run? _streamingRun;

    public ConversationMessageBody()
    {
        IsReadOnly = true;
        IsDocumentEnabled = true;
        Background = Brushes.Transparent;
        BorderThickness = new Thickness(0);
        Padding = new Thickness(0);
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        FontSize = 14;
        SetResourceReference(ForegroundProperty, "Ink");
        Document.PagePadding = new Thickness(0);
    }

    public string BodyText
    {
        get => (string)GetValue(BodyTextProperty);
        set => SetValue(BodyTextProperty, value);
    }

    public Action<string, int>? OpenLocalFile
    {
        get => (Action<string, int>?)GetValue(OpenLocalFileProperty);
        set => SetValue(OpenLocalFileProperty, value);
    }

    public ConversationMessageFormat Format
    {
        get => (ConversationMessageFormat)GetValue(FormatProperty);
        set => SetValue(FormatProperty, value);
    }

    public Action<string>? RevealLocalFile
    {
        get => (Action<string>?)GetValue(RevealLocalFileProperty);
        set => SetValue(RevealLocalFileProperty, value);
    }

    protected override void OnContextMenuOpening(ContextMenuEventArgs e)
    {
        SelectionAttachmentReveal = null;
        if (e.CursorLeft >= 0 && HandleAttachmentContext(Mouse.GetPosition(this)))
        {
            e.Handled = true;
            return;
        }
        base.OnContextMenuOpening(e);
    }

    internal Action? SelectionAttachmentReveal { get; private set; }

    private bool HandleAttachmentContext(Point point)
    {
        var position = GetPositionFromPoint(point, snapToText: false);
        for (var inline = position?.Parent as Inline; inline is not null; inline = inline.Parent as Inline)
        {
            if (inline is not Hyperlink { Tag: Action reveal }) continue;
            if (!Selection.IsEmpty && Selection.Contains(position!))
            {
                SelectionAttachmentReveal = reveal;
                return false;
            }
            reveal();
            return true;
        }
        return false;
    }

    private static void OnTextPropertyChanged(DependencyObject target, DependencyPropertyChangedEventArgs e) =>
        ((ConversationMessageBody)target).QueueRender();

    private void QueueRender()
    {
        if (_renderQueued) return;
        _renderQueued = true;
        Dispatcher.InvokeAsync(RenderText, DispatcherPriority.DataBind);
    }

    private void RenderText()
    {
        _renderQueued = false;
        var text = BodyText ?? "";
        if (Format == ConversationMessageFormat.Streaming)
        {
            if (_streamingRun is null)
            {
                Document.Blocks.Clear();
                var paragraph = NewParagraph();
                _streamingRun = new Run();
                paragraph.Inlines.Add(_streamingRun);
                Document.Blocks.Add(paragraph);
            }
            _streamingRun.Text = text;
            return;
        }

        _streamingRun = null;
        Document.Blocks.Clear();
        if (text.Length == 0) return;

        var lines = text.ReplaceLineEndings("\n").Split('\n');
        if (Format == ConversationMessageFormat.Plain)
        {
            var paragraph = NewParagraph();
            for (var index = 0; index < lines.Length; index++)
            {
                if (index != 0) paragraph.Inlines.Add(new LineBreak());
                AddInlines(paragraph.Inlines, lines[index], markdown: false);
            }
            Document.Blocks.Add(paragraph);
            return;
        }

        for (var index = 0; index < lines.Length;)
        {
            var line = lines[index];
            if (string.IsNullOrWhiteSpace(line))
            {
                index++;
                continue;
            }
            if (TryFence(line, out var marker, out var count, out _))
            {
                Document.Blocks.Add(ReadCodeBlock(lines, ref index, marker, count));
                continue;
            }
            if (TryListItem(line, out var item))
            {
                Document.Blocks.Add(ReadList(lines, ref index, item));
                continue;
            }

            var paragraph = NewParagraph();
            var heading = HeadingPattern().Match(line);
            if (heading.Success)
            {
                var level = heading.Groups["marker"].Length;
                paragraph.FontSize = level switch { 1 => 20, 2 => 17, _ => 14 };
                paragraph.FontWeight = FontWeights.SemiBold;
                paragraph.Margin = new Thickness(0, 5, 0, 4);
                AutomationProperties.SetHeadingLevel(paragraph, (AutomationHeadingLevel)level);
                AddInlines(paragraph.Inlines, HeadingTitle(heading.Groups["title"].Value));
                index++;
            }
            else if (TryQuote(line, out var quoted))
            {
                paragraph.BorderThickness = new Thickness(2, 0, 0, 0);
                paragraph.Padding = new Thickness(10, 2, 0, 2);
                paragraph.SetResourceReference(Block.BorderBrushProperty, "Accent");
                paragraph.SetResourceReference(TextElement.ForegroundProperty, "Muted");
                do
                {
                    if (paragraph.Inlines.Count != 0) paragraph.Inlines.Add(new LineBreak());
                    AddInlines(paragraph.Inlines, quoted);
                    index++;
                } while (index < lines.Length && TryQuote(lines[index], out quoted));
            }
            else
            {
                do
                {
                    if (paragraph.Inlines.Count != 0) paragraph.Inlines.Add(new LineBreak());
                    AddInlines(paragraph.Inlines, lines[index]);
                    index++;
                } while (index < lines.Length && !StartsBlock(lines[index]));
            }
            Document.Blocks.Add(paragraph);
        }
    }

    private static Paragraph NewParagraph() => new() { Margin = new Thickness(0, 0, 0, 5), LineHeight = 21 };

    private static bool StartsBlock(string line) => string.IsNullOrWhiteSpace(line) ||
        TryFence(line, out _, out _, out _) || TryListItem(line, out _) ||
        TryQuote(line, out _) || HeadingPattern().IsMatch(line);

    private static string HeadingTitle(string text)
    {
        var title = text.AsSpan().TrimEnd();
        var beforeMarkers = title.TrimEnd('#');
        if (beforeMarkers.Length != title.Length &&
            (beforeMarkers.IsEmpty || char.IsWhiteSpace(beforeMarkers[^1])))
            title = beforeMarkers.TrimEnd();
        return title.ToString();
    }

    private static bool TryQuote(string line, out string content)
    {
        var trimmed = line.TrimStart();
        if (!trimmed.StartsWith('>'))
        {
            content = "";
            return false;
        }
        content = trimmed[1..];
        if (content.StartsWith(' ')) content = content[1..];
        return true;
    }

    private static bool TryFence(string line, out char marker, out int count, out bool bare)
    {
        var trimmed = line.AsSpan().TrimStart();
        marker = trimmed.IsEmpty ? '\0' : trimmed[0];
        count = 0;
        bare = false;
        if (marker is not ('`' or '~')) return false;
        while (count < trimmed.Length && trimmed[count] == marker) count++;
        if (count < 3) return false;
        bare = trimmed[count..].Trim().IsEmpty;
        return true;
    }

    private static Paragraph ReadCodeBlock(string[] lines, ref int index, char marker, int count)
    {
        var code = NewParagraph();
        code.FontFamily = CodeFont;
        code.FontSize = 13;
        code.Padding = new Thickness(10, 5, 10, 5);
        code.SetResourceReference(TextElement.BackgroundProperty, "Raised");
        index++;
        for (; index < lines.Length; index++)
        {
            var line = lines[index];
            if (TryFence(line, out var nextMarker, out var nextCount, out var bare) &&
                bare && nextMarker == marker && nextCount >= count)
            {
                index++;
                break;
            }
            if (code.Inlines.Count != 0) code.Inlines.Add(new LineBreak());
            code.Inlines.Add(new Run(line));
        }
        return code;
    }

    private static bool TryListItem(string line, out ListEntry item)
    {
        var match = ListPattern().Match(line);
        item = default;
        if (!match.Success) return false;
        var number = match.Groups["number"];
        item = new(match.Groups["indent"].Length,
            number.Success ? Math.Max(1, int.Parse(number.Value, System.Globalization.CultureInfo.InvariantCulture)) : null,
            match.Groups["body"].Value);
        return true;
    }

    private DocumentList ReadList(string[] lines, ref int index, ListEntry first)
    {
        var list = new DocumentList
        {
            MarkerStyle = first.Number.HasValue ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc,
            StartIndex = first.Number ?? 1,
            Margin = new Thickness(Math.Min(first.Indent, 12) * 5, 0, 0, 5),
            Padding = new Thickness(24, 0, 0, 0)
        };
        var item = first;
        do
        {
            var paragraph = NewParagraph();
            paragraph.Margin = new Thickness(0, 0, 0, 2);
            AddInlines(paragraph.Inlines, item.Body);
            list.ListItems.Add(new ListItem(paragraph));
            index++;
        } while (index < lines.Length && TryListItem(lines[index], out item) &&
            item.Indent == first.Indent && item.Number.HasValue == first.Number.HasValue);
        return list;
    }

    private readonly record struct ListEntry(int Indent, int? Number, string Body);

    private void AddInlines(InlineCollection inlines, string text, bool markdown = true, bool allowBold = true)
    {
        var start = 0;
        var pattern = markdown ? MarkdownInlines() : LinkPattern();
        foreach (Match match in pattern.Matches(text))
        {
            if (match.Index > start) inlines.Add(new Run(text[start..match.Index]));
            if (match.Groups["escaped"] is { Success: true } escaped)
                inlines.Add(new Run(escaped.Value));
            else if (match.Groups["code"] is { Success: true } code)
            {
                var literal = new Run(code.Value) { FontFamily = CodeFont, FontSize = 13 };
                literal.SetResourceReference(TextElement.BackgroundProperty, "Raised");
                if (CodeFileReference().IsMatch(code.Value) && GetLinkAction(code.Value, out var reveal) is { } action)
                    AddClickableLink(inlines, literal, code.Value, action, reveal);
                else inlines.Add(literal);
            }
            else if (allowBold && match.Groups["bold"] is { Success: true } bold)
            {
                var element = new Bold();
                AddInlines(element.Inlines, bold.Value, allowBold: false);
                inlines.Add(element);
            }
            else if (match.Groups["italic"] is { Success: true } italic)
            {
                var element = new Italic();
                AddInlines(element.Inlines, italic.Value, allowBold: false);
                inlines.Add(element);
            }
            else if (match.Groups["strike"] is { Success: true } strike)
            {
                var element = new Span { TextDecorations = TextDecorations.Strikethrough };
                AddInlines(element.Inlines, strike.Value, allowBold: false);
                inlines.Add(element);
            }
            else if (match.Groups["image"].Success)
            {
                var description = match.Groups["label"].Value.Trim();
                if (OpenLocalFile is { } openFile && TryFileLink(MarkdownDestination(match), out var path, out var line, decodeMarkdown: true)
                    && MainWindow.IsImageFile(path))
                {
                    var thumbnail = new InlineImageButton(description.Length == 0 ? System.IO.Path.GetFileName(path) : description,
                        path, 240, 148, () => ResolveImage?.Invoke(path), () => openFile(path, line), RevealAction(path));
                    inlines.Add(new InlineUIContainer(thumbnail));
                }
                else
                {
                    var label = new Run(description.Length == 0 ? "Image unavailable locally" : $"Image unavailable locally · {description}");
                    label.SetResourceReference(TextElement.ForegroundProperty, "Muted");
                    inlines.Add(label);
                }
            }
            else
                AddLink(inlines, match);

            start = match.Index + match.Length;
        }
        if (start < text.Length) inlines.Add(new Run(text[start..]));
    }

    private void AddLink(InlineCollection inlines, Match match)
    {
        var markdown = match.Groups["label"].Success;
        var destination = markdown ? MarkdownDestination(match) : match.Value.TrimEnd('.', ',', ';', '!', '?');
        var action = GetLinkAction(destination, out var reveal, decodeMarkdown: markdown);
        if (action is null)
        {
            inlines.Add(new Run(match.Value));
            return;
        }

        var label = markdown ? match.Groups["label"].Value : destination;
        AddClickableLink(inlines, label.Length == 0 ? destination : label, destination, action, reveal);
        if (!markdown && destination.Length < match.Length) inlines.Add(new Run(match.Value[destination.Length..]));
    }

    private static string MarkdownDestination(Match match)
    {
        var destination = match.Groups["target"].Value.Trim();
        return destination.StartsWith('<') && destination.EndsWith('>') ? destination[1..^1] : destination;
    }

    private static void AddClickableLink(InlineCollection inlines, string label, string destination, Action action, Action? reveal)
        => AddClickableLink(inlines, new Run(label), destination, action, reveal);

    private static void AddClickableLink(InlineCollection inlines, Run label, string destination, Action action, Action? reveal)
    {
        var link = new Hyperlink(label)
        {
            ToolTip = destination,
            Cursor = Cursors.Hand,
            Tag = reveal
        };
        link.SetResourceReference(TextElement.ForegroundProperty, "Accent");
        link.Click += (_, args) => { args.Handled = true; action(); };
        inlines.Add(link);
    }

    private Action? RevealAction(string path) => RevealLocalFile is { } reveal ? () => reveal(path) : null;

    private Action? GetLinkAction(string destination, out Action? reveal, bool decodeMarkdown = false)
    {
        reveal = null;
        if (Uri.TryCreate(destination, UriKind.Absolute, out var uri) &&
            uri.Scheme is "http" or "https" && uri.Host.Length > 0 && uri.UserInfo.Length == 0)
            return () => OpenBrowser(uri);

        if (OpenLocalFile is not { } openFile || !TryFileLink(destination, out var path, out var line, decodeMarkdown))
            return null;
        reveal = RevealAction(path);
        return () => openFile(path, line);
    }

    private static void OpenBrowser(Uri uri)
    {
        try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            MessageBox.Show("Windows could not open this link.", "Open link", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private static bool TryFileLink(string destination, out string path, out int line, bool decodeMarkdown = false)
    {
        path = "";
        line = 1;
        if (destination.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(destination, UriKind.Absolute, out var uri) || !uri.IsFile || uri.IsUnc) return false;
            destination = uri.LocalPath + uri.Fragment;
        }
        else if (decodeMarkdown) destination = Uri.UnescapeDataString(destination);

        var lineMatch = LineSuffix().Match(destination);
        if (lineMatch.Success)
        {
            if (!int.TryParse(lineMatch.Groups["line"].Value, out line) || line < 1) return false;
            destination = destination[..lineMatch.Index];
        }

        if (destination.Length == 0 || destination.StartsWith(@"\\") || destination.StartsWith("//") ||
            destination.Contains("://", StringComparison.Ordinal) || destination.EndsWith('/') || destination.EndsWith('\\'))
            return false;
        var withoutDrive = destination.Length >= 3 && char.IsAsciiLetter(destination[0]) &&
            destination[1] == ':' && destination[2] is '\\' or '/' ? destination[2..] : destination;
        if (withoutDrive.Contains(':') || withoutDrive.IndexOfAny(['\r', '\n', '\0', '<', '>', '"', '|', '?', '*', '#']) >= 0)
            return false;

        path = destination;
        return true;
    }

    private const string InlineLink = """(?<image>!)?\[(?<label>[^\[\]\r\n]*)\]\((?<target><[^<>\r\n]+>|(?:[^\[\]()\r\n]|\([^()\r\n]*\))+)\)""";
    private const string BareLink = """https?://[^\s<>"'\[\]()]+|(?<![\w:/\\])(?:[A-Za-z]:[\\/]|\.{1,2}[\\/]|/)?(?:[\w.@+\-]+[\\/])*[\w.@+\-]+\.[A-Za-z0-9]{1,16}(?::[0-9]+(?::[0-9]+)?|#L[0-9]+(?:-L[0-9]+)?)|(?<![\w:/\\])(?:[A-Za-z]:[\\/]|/)?(?:[\w.@+\-]+[\\/])+[\w.@+\-]+\.[A-Za-z0-9]{1,16}(?![\w/\\-])|(?<![\w:/\\])[\w.@+\-]+\.(?:jar|zip|pdf|docx?|xlsx?|pptx?|csv|png|jpe?g|gif|webp|bmp|mp4|webm|mov|avi|wmv|ogg|mp3|wav)(?![\w/\\-])""";

    [GeneratedRegex(@"^(?:[A-Za-z]:)?[\w \t.@+\\/()\-]+\.[A-Za-z0-9]{1,16}(?::[0-9]+(?::[0-9]+)?|#L[0-9]+(?:-L[0-9]+)?)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CodeFileReference();

    [GeneratedRegex(InlineLink + "|" + BareLink, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LinkPattern();

    [GeneratedRegex("""\\(?<escaped>[\\`*_\[\]()~>#.!+-])|(?<!`)(?<ticks>`{1,8})(?!`)(?<code>[^`\r\n]+)\k<ticks>(?!`)|\*\*(?<bold>[^*]+)\*\*|(?<!\w)__(?<bold>[^_]+)__(?!\w)|\*(?<italic>[^*\r\n]+)\*|(?<!\w)_(?<italic>[^_\r\n]+)_(?!\w)|~~(?<strike>[^~\r\n]+)~~|""" +
        InlineLink + "|" + BareLink, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MarkdownInlines();

    [GeneratedRegex(@"^ {0,3}(?<marker>#{1,6})[ \t]+(?<title>.*)$")]
    private static partial Regex HeadingPattern();

    [GeneratedRegex(@"^(?<indent>[ \t]*)(?:[-*+]|(?<number>[0-9]{1,9})[.)])[ \t]+(?<body>.+)$")]
    private static partial Regex ListPattern();

    [GeneratedRegex(@"(?::(?<line>[0-9]+)(?::[0-9]+)?|#L(?<line>[0-9]+)(?:-L[0-9]+)?)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LineSuffix();
}

