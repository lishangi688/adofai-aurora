using AdofaiModManager.Services;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace AdofaiModManager.Linux;

/// <summary>把站点提供的 Markdown 转为原生控件，不执行 HTML，也不让控件自动打开任意协议。</summary>
internal static class ModDescription
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions().UseSoftlineBreakAsHardlineBreak().Build();
    private static readonly FontFamily Monospace = new("DejaVu Sans Mono, monospace");
    private static readonly IBrush Shading = Brush.Parse("#22808080");
    private static readonly IBrush Line = Brush.Parse("#55808080");

    internal static Control Render(string markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
            return new TextBlock { Text = "暂无介绍。", Classes = { "muted" } };

        // 与 Windows 版相同，限制超长 README 在 UI 线程上占用的解析和排版时间。
        if (markdown.Length > 20_000) markdown = markdown[..20_000] + "\n\n（内容过长，已截断）";
        try
        {
            var content = Blocks(Markdown.Parse(markdown, Pipeline));
            if (content.Children.Count > 0) return content;
        }
        catch (Exception ex)
        {
            AppPaths.AppendDebugLog($"[markdown] 解析失败，显示原文：{ex.Message}");
        }
        return new SelectableTextBlock { Text = markdown, TextWrapping = TextWrapping.Wrap };
    }

    private static StackPanel Blocks(IEnumerable<Block> blocks)
    {
        var panel = new StackPanel { Spacing = 8 };
        foreach (var block in blocks)
        {
            switch (block)
            {
                case HeadingBlock heading:
                    var title = Paragraph(heading.Inline);
                    title.FontSize = heading.Level switch { 1 => 22, 2 => 19, 3 => 17, _ => 15 };
                    title.FontWeight = FontWeight.SemiBold;
                    title.Margin = new Thickness(0, 6, 0, 0);
                    panel.Children.Add(title);
                    break;
                case ParagraphBlock paragraph:
                    // 单独一行的图片随对话框宽度缩放，不受文字行高限制。
                    if (paragraph.Inline?.FirstChild is LinkInline { IsImage: true, NextSibling: null } image)
                        panel.Children.Add(Picture(image));
                    else
                        panel.Children.Add(Paragraph(paragraph.Inline));
                    break;
                case ListBlock list:
                    var number = int.TryParse(list.OrderedStart, out var start) ? start : 1;
                    foreach (var item in list.OfType<ListItemBlock>())
                    {
                        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 9 };
                        row.Children.Add(new TextBlock { Text = list.IsOrdered ? $"{number++}." : "•", MinWidth = 14 });
                        var body = Blocks(item);
                        Grid.SetColumn(body, 1);
                        row.Children.Add(body);
                        panel.Children.Add(row);
                    }
                    break;
                case QuoteBlock quote:
                    var quotation = new Border
                    {
                        BorderBrush = Line, BorderThickness = new Thickness(3, 0, 0, 0),
                        Padding = new Thickness(12, 2, 0, 2), Child = Blocks(quote)
                    };
                    TextElement.SetFontStyle(quotation, FontStyle.Italic);
                    panel.Children.Add(quotation);
                    break;
                case CodeBlock code:
                    panel.Children.Add(new Border
                    {
                        Background = Shading, Padding = new Thickness(12, 9), CornerRadius = new CornerRadius(6),
                        Child = new SelectableTextBlock
                        {
                            FontFamily = Monospace, FontSize = 13, TextWrapping = TextWrapping.Wrap,
                            Text = code.Lines.ToString().TrimEnd('\r', '\n')
                        }
                    });
                    break;
                case ThematicBreakBlock:
                    panel.Children.Add(new Border { Height = 1, Background = Line, Margin = new Thickness(0, 4) });
                    break;
                case Table table:
                    panel.Children.Add(BuildTable(table));
                    break;
                case ContainerBlock container:
                    panel.Children.Add(Blocks(container));
                    break;
            }
        }
        return panel;
    }

    private static Control BuildTable(Table table)
    {
        var grid = new Grid();
        foreach (var row in table.OfType<TableRow>())
        {
            int index = grid.RowDefinitions.Count;
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            int column = 0;
            foreach (var cell in row.OfType<TableCell>())
            {
                var span = Math.Max(1, cell.ColumnSpan);
                while (grid.ColumnDefinitions.Count < column + span)
                    grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star) { MinWidth = 88 });
                var box = new Border
                {
                    Background = row.IsHeader ? Shading : null, BorderBrush = Line,
                    BorderThickness = new Thickness(column == 0 ? 1 : 0, index == 0 ? 1 : 0, 1, 1),
                    Padding = new Thickness(8, 5), Child = Blocks(cell)
                };
                if (row.IsHeader) TextElement.SetFontWeight(box, FontWeight.SemiBold);
                Grid.SetRow(box, index);
                Grid.SetColumn(box, column);
                Grid.SetColumnSpan(box, span);
                grid.Children.Add(box);
                column += span;
            }
        }
        // 宽表格单独横向滚动，避免外层说明文字跟着撑出窗口。
        return new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = grid
        };
    }

    private static TextBlock Paragraph(ContainerInline? content)
    {
        var text = new SelectableTextBlock { TextWrapping = TextWrapping.Wrap };
        if (content != null) Inlines(content, text.Inlines!);
        return text;
    }

    private static void Inlines(ContainerInline source, InlineCollection target)
    {
        foreach (var inline in source)
        {
            switch (inline)
            {
                case LiteralInline text:
                    target.Add(new Run(text.Content.ToString()));
                    break;
                case HtmlEntityInline entity:
                    target.Add(new Run(entity.Transcoded.ToString()));
                    break;
                case CodeInline code:
                    target.Add(new Run(code.Content) { FontFamily = Monospace, Background = Shading });
                    break;
                case LineBreakInline:
                case HtmlInline { Tag: "<br>" or "<br/>" or "<br />" }:
                    target.Add(new LineBreak());
                    break;
                case TaskList task:
                    target.Add(new Run(task.Checked ? "☑ " : "☐ "));
                    break;
                case EmphasisInline emphasis:
                    Span span = emphasis.DelimiterChar == '~'
                        ? new Span { TextDecorations = TextDecorations.Strikethrough }
                        : emphasis.DelimiterCount >= 2 ? new Bold() : new Italic();
                    Inlines(emphasis, span.Inlines);
                    target.Add(span);
                    break;
                case LinkInline { IsImage: true } image:
                    var picture = Picture(image);
                    picture.MaxWidth = 400;
                    target.Add(picture);
                    break;
                case LinkInline link:
                    AddLink(target, link.Url, link.Url ?? link.Label ?? "链接", link);
                    break;
                case AutolinkInline link:
                    AddLink(target, link.IsEmail ? "mailto:" + link.Url : link.Url, link.Url);
                    break;
                case ContainerInline nested:
                    Inlines(nested, target);
                    break;
            }
        }
    }

    private static void AddLink(InlineCollection target, string? url, string fallback, LinkInline? label = null)
    {
        if (!ExternalLinks.IsAllowed(url))
        {
            if (label?.FirstChild == null) target.Add(new Run(fallback));
            else Inlines(label, target);
            return;
        }

        // 不设置 NavigateUri，由 ExternalLinks 统一校验后才交给系统处理。
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap, TextDecorations = TextDecorations.Underline };
        if (label?.FirstChild == null) text.Text = fallback;
        else Inlines(label, text.Inlines!);
        var link = new HyperlinkButton { Content = text, Padding = default, MinHeight = 0, MaxWidth = 400 };
        ToolTip.SetTip(link, url);
        link.Click += (_, _) =>
        {
            try { ExternalLinks.Open(url); }
            catch (Exception ex)
            {
                AppPaths.AppendDebugLog($"[markdown] 打开链接失败：{ex.Message}");
                ToolTip.SetTip(link, "无法打开链接，请检查系统默认浏览器或邮件客户端。");
            }
        };
        target.Add(link);
    }

    private static Control Picture(LinkInline link)
    {
        var caption = string.Concat(link.OfType<LiteralInline>().Select(part => part.Content.ToString()));
        var holder = new Border
        {
            MaxWidth = 760, MaxHeight = 480, HorizontalAlignment = HorizontalAlignment.Left,
            Child = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(caption) ? "[图片]" : caption,
                TextWrapping = TextWrapping.Wrap, Classes = { "muted" }
            }
        };
        if (!Uri.TryCreate(link.Url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return holder;

        // 仅在控件实际显示时开始请求。缓存与下载大小限制和在线列表共用，失败后仍显示替代文字。
        holder.Loaded += async (_, _) =>
        {
            try
            {
                if (await ImageLoader.LoadArticleAsync(uri.AbsoluteUri) is { } source)
                    holder.Child = new Image { Source = source, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly };
            }
            catch (Exception ex)
            {
                AppPaths.AppendDebugLog($"[markdown] 加载介绍图片失败：{ex.Message}");
            }
        };
        return holder;
    }
}
