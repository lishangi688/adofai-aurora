using AdofaiModManager.Services;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.Text;
using MdBlock = Markdig.Syntax.Block;
using MdTable = Markdig.Extensions.Tables.Table;
using XamlSpan = Microsoft.UI.Xaml.Documents.Span;

namespace AdofaiModManager.Controls;

/// <summary>用 WinUI 文本、图片与网格呈现 Markdig 语法树。站点提供的 HTML 和脚本不执行。</summary>
public sealed partial class MarkdownViewer : UserControl
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions()
        .UseSoftlineBreakAsHardlineBreak()
        .Build();

    public static readonly DependencyProperty MarkdownProperty = DependencyProperty.Register(
        nameof(Markdown), typeof(string), typeof(MarkdownViewer), new PropertyMetadata(null, OnMarkdownChanged));
    public static readonly DependencyProperty EmptyTextProperty = DependencyProperty.Register(
        nameof(EmptyText), typeof(string), typeof(MarkdownViewer), new PropertyMetadata("暂无介绍", OnMarkdownChanged));
    public static readonly DependencyProperty DocumentFontSizeProperty = DependencyProperty.Register(
        nameof(DocumentFontSize), typeof(double), typeof(MarkdownViewer), new PropertyMetadata(14d, OnMarkdownChanged));

    public string? Markdown
    {
        get => (string?)GetValue(MarkdownProperty);
        set => SetValue(MarkdownProperty, value);
    }

    public string? EmptyText
    {
        get => (string?)GetValue(EmptyTextProperty);
        set => SetValue(EmptyTextProperty, value);
    }

    public double DocumentFontSize
    {
        get => (double)GetValue(DocumentFontSizeProperty);
        set => SetValue(DocumentFontSizeProperty, value);
    }

    private int _revision;
    private bool _pending;

    public MarkdownViewer()
    {
        InitializeComponent();
        Loaded += (_, _) => ScheduleRender();
    }

    private static void OnMarkdownChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args) =>
        ((MarkdownViewer)sender).ScheduleRender();

    private void ScheduleRender()
    {
        // 同一轮绑定可能同时修改字体、占位文字和正文，最后统一排版一次。
        ++_revision;
        if (_pending || !IsLoaded) return;
        _pending = DispatcherQueue.TryEnqueue(() =>
        {
            _pending = false;
            if (IsLoaded) Render();
        });
    }

    private void Render()
    {
        Document.Children.Clear();
        var text = Markdown;
        if (string.IsNullOrWhiteSpace(text))
        {
            if (!string.IsNullOrWhiteSpace(EmptyText))
                Document.Children.Add(PlainText(EmptyText));
            return;
        }

        const int limit = 20_000;
        if (text.Length > limit) text = text[..limit] + "\n\n（内容过长，已截断）";
        try
        {
            AddBlocks(Markdig.Markdown.Parse(text, Pipeline), Document);
            if (Document.Children.Count == 0) Document.Children.Add(PlainText(text));
        }
        catch (Exception ex)
        {
            AppPaths.AppendDebugLog($"[markdown] 无法排版，改用纯文本：{ex.Message}");
            Document.Children.Clear();
            Document.Children.Add(PlainText(text));
        }
    }

    private TextBlock PlainText(string text) => new()
    {
        Text = text, FontSize = DocumentFontSize, TextWrapping = TextWrapping.Wrap,
        IsTextSelectionEnabled = true
    };

    private static SolidColorBrush Neutral(byte alpha) => new(Color.FromArgb(alpha, 128, 128, 128));

    private void AddBlocks(IEnumerable<MdBlock> blocks, Panel target)
    {
        foreach (var block in blocks)
        {
            switch (block)
            {
                case HeadingBlock heading:
                    var size = heading.Level switch { 1 => 22, 2 => 19, 3 => 17, _ => 15 };
                    target.Children.Add(Text(heading.Inline, size, true));
                    break;
                case ParagraphBlock paragraph:
                    target.Children.Add(Text(paragraph.Inline, DocumentFontSize, false));
                    break;
                case ListBlock list:
                    var index = int.TryParse(list.OrderedStart, out var start) ? start : 1;
                    foreach (var item in list.OfType<ListItemBlock>())
                    {
                        var row = new Grid { ColumnSpacing = 7 };
                        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                        row.ColumnDefinitions.Add(new ColumnDefinition());
                        var marker = PlainText(list.IsOrdered ? $"{index++}." : "•");
                        marker.MinWidth = 14;
                        row.Children.Add(marker);
                        var body = new StackPanel { Spacing = 5 };
                        Grid.SetColumn(body, 1);
                        AddBlocks(item, body);
                        row.Children.Add(body);
                        target.Children.Add(row);
                    }
                    break;
                case QuoteBlock quote:
                    var quoted = new StackPanel { Spacing = 6 };
                    AddBlocks(quote, quoted);
                    target.Children.Add(new Border
                    {
                        BorderThickness = new Thickness(3, 0, 0, 0), BorderBrush = Neutral(115),
                        Padding = new Thickness(12, 2, 0, 2), Child = quoted
                    });
                    break;
                case CodeBlock code:
                    var sample = PlainText(code.Lines.ToString().TrimEnd('\r', '\n'));
                    sample.FontFamily = new FontFamily("Consolas");
                    sample.FontSize = 13;
                    target.Children.Add(new Border
                    {
                        Child = sample, Background = Neutral(32), Padding = new Thickness(10),
                        CornerRadius = new CornerRadius(6)
                    });
                    break;
                case ThematicBreakBlock:
                    target.Children.Add(new Border { Height = 1, Background = Neutral(96) });
                    break;
                case MdTable table:
                    target.Children.Add(BuildTable(table));
                    break;
                case ContainerBlock container:
                    AddBlocks(container, target);
                    break;
            }
        }
    }

    private RichTextBlock Text(ContainerInline? inline, double size, bool heading)
    {
        var body = new RichTextBlock
        {
            FontSize = size, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true,
            LineHeight = Math.Round(size * 1.5)
        };
        if (heading) body.FontWeight = FontWeights.SemiBold;
        var paragraph = new Paragraph();
        AddInlines(inline, paragraph.Inlines);
        body.Blocks.Add(paragraph);
        return body;
    }

    private Grid BuildTable(MdTable source)
    {
        var table = new Grid();
        var rows = source.OfType<TableRow>().ToList();
        var columns = rows.Count == 0 ? 0 : rows.Max(row => row.Count);
        for (var col = 0; col < columns; col++) table.ColumnDefinitions.Add(new ColumnDefinition());
        for (var i = 0; i < rows.Count; i++)
        {
            table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var column = 0;
            foreach (var cell in rows[i].OfType<TableCell>())
            {
                var body = new StackPanel { Spacing = 4 };
                AddBlocks(cell, body);
                var item = new Border
                {
                    Child = body, BorderThickness = new Thickness(0.5), Padding = new Thickness(7),
                    BorderBrush = Neutral(85), Background = rows[i].IsHeader ? Neutral(32) : null
                };
                Grid.SetColumn(item, column++);
                Grid.SetRow(item, i);
                table.Children.Add(item);
            }
        }
        return table;
    }

    private void AddInlines(ContainerInline? content, InlineCollection target)
    {
        if (content == null) return;
        foreach (var inline in content)
        {
            switch (inline)
            {
                case LiteralInline literal:
                    target.Add(new Run { Text = literal.Content.ToString() });
                    break;
                case CodeInline code:
                    target.Add(new Run { Text = code.Content, FontFamily = new FontFamily("Consolas") });
                    break;
                case LineBreakInline:
                    target.Add(new LineBreak());
                    break;
                case EmphasisInline emphasis:
                    XamlSpan span = emphasis.DelimiterChar == '~'
                        ? new XamlSpan { TextDecorations = TextDecorations.Strikethrough }
                        : emphasis.DelimiterCount >= 2 ? new Bold() : new Italic();
                    AddInlines(emphasis, span.Inlines);
                    target.Add(span);
                    break;
                case LinkInline { IsImage: true } image:
                    AddImage(image, target);
                    break;
                case LinkInline link:
                    AddLink(target, link.Url, link);
                    break;
                case AutolinkInline automatic:
                    AddLink(target, automatic.IsEmail ? $"mailto:{automatic.Url}" : automatic.Url, null);
                    break;
                case ContainerInline nested:
                    AddInlines(nested, target);
                    break;
            }
        }
    }

    private void AddLink(InlineCollection target, string? url, LinkInline? label)
    {
        if (!ExternalLinks.IsAllowed(url))
        {
            if (label != null) AddInlines(label, target);
            else target.Add(new Run { Text = url ?? "" });
            return;
        }

        // WinUI 的 Hyperlink 不能包含 InlineUIContainer，图片链接单独显示图片与回链。
        if (label != null && label.OfType<LinkInline>().Any(link => link.IsImage))
        {
            AddInlines(label, target);
            label = null;
        }
        var hyperlink = new Hyperlink();
        AddInlines(label, hyperlink.Inlines);
        if (hyperlink.Inlines.Count == 0) hyperlink.Inlines.Add(new Run { Text = url! });
        hyperlink.Click += (_, _) =>
        {
            try { ExternalLinks.Open(url); }
            catch (Exception ex) { AppPaths.AppendDebugLog($"[markdown] 无法打开链接：{ex.Message}"); }
        };
        target.Add(hyperlink);
    }

    private void AddImage(LinkInline link, InlineCollection target)
    {
        if (!Uri.TryCreate(link.Url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            AddInlines(link, target);
            return;
        }

        var image = new Image { Stretch = Stretch.Uniform, MaxHeight = 480 };
        var box = new InlineUIContainer { Child = image };
        target.Add(box);
        _ = LoadImageAsync(image, uri.AbsoluteUri, _revision);
    }

    private async Task LoadImageAsync(Image image, string url, int revision)
    {
        var pixels = await ImageLoader.LoadArticleAsync(url);
        if (pixels == null || revision != _revision) return;
        // InlineUIContainer 不会主动约束网络图片宽度，按可用栏宽等比缩放。
        void Fit() => image.Width = Math.Min(pixels.PixelWidth, Math.Clamp(ActualWidth - 10, 1, 760));
        Fit();
        image.Source = PixelImageConverter.ToBitmap(pixels);
        void Resize(object sender, SizeChangedEventArgs e) => Fit();
        SizeChanged += Resize;
        image.Unloaded += (_, _) => SizeChanged -= Resize;
    }
}
