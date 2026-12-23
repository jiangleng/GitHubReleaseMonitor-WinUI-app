using System.Text;
using System.Text.RegularExpressions;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using UIFontStyle = Windows.UI.Text.FontStyle;

namespace GitHubReleaseMonitor.Controls;

/// <summary>
/// 轻量级 Markdown 渲染控件（不依赖 WebView2）：
/// 支持标题、段落、粗体/斜体/行内代码/链接、围栏代码块、引用、无序列表、有序列表、分割线、管道表格。
/// 用于渲染 GitHub Release 的更新说明。
/// </summary>
public sealed class MarkdownTextBlock : ContentControl
{
    private static readonly SolidColorBrush CodeBackground = new(Color.FromArgb(255, 240, 240, 240));
    private static readonly SolidColorBrush SeparatorBrush = new(Color.FromArgb(255, 220, 220, 220));
    private static readonly SolidColorBrush QuoteBorderBrush = new(Color.FromArgb(255, 200, 200, 200));
    private static readonly FontFamily MonoFont = new("Consolas");

    private static readonly Regex BulletRegex = new(@"^\s*[-*+]\s+(.*)$", RegexOptions.Compiled);
    private static readonly Regex OrderedRegex = new(@"^\s*(\d+)[.)]\s+(.*)$", RegexOptions.Compiled);
    private static readonly Regex HeadingRegex = new(@"^(#{1,6})\s+(.*?)\s*#*\s*$", RegexOptions.Compiled);
    private static readonly Regex TableSeparatorRegex = new(@"^\s*\|?\s*:?-{2,}:?\s*(\|\s*:?-{2,}:?\s*)+\|?\s*$", RegexOptions.Compiled);

    public static readonly DependencyProperty MarkdownProperty = DependencyProperty.Register(
        nameof(Markdown),
        typeof(string),
        typeof(MarkdownTextBlock),
        new PropertyMetadata(null, OnMarkdownChanged));

    public string? Markdown
    {
        get => (string?)GetValue(MarkdownProperty);
        set => SetValue(MarkdownProperty, value);
    }

    private static void OnMarkdownChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((MarkdownTextBlock)d).Rebuild();
    }

    private void Rebuild()
    {
        var root = new StackPanel { Spacing = 8 };
        var raw = (Markdown ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = raw.Split('\n');
        var i = 0;

        while (i < lines.Length)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line))
            {
                i++;
                continue;
            }

            var trimmed = line.Trim();

            // 围栏代码块
            if (trimmed.StartsWith("```"))
            {
                i++;
                var sb = new StringBuilder();
                while (i < lines.Length && !lines[i].Trim().StartsWith("```"))
                {
                    sb.AppendLine(lines[i]);
                    i++;
                }
                i++;
                root.Children.Add(CreateCodeBlock(sb.ToString().TrimEnd()));
                continue;
            }

            // 标题
            var heading = HeadingRegex.Match(line);
            if (heading.Success)
            {
                root.Children.Add(CreateHeading(heading.Groups[2].Value.Trim(), heading.Groups[1].Value.Length));
                i++;
                continue;
            }

            // 分割线
            if (trimmed.Length >= 3 && (trimmed is "---" or "***" or "___" || trimmed.All(c => c == '-' || c == ' ')))
            {
                if (trimmed.Replace(" ", "").All(c => c == trimmed.Replace(" ", "")[0]) && trimmed.Replace(" ", "").Length >= 3)
                {
                    root.Children.Add(new Border { Height = 1, Background = SeparatorBrush, Margin = new Thickness(0, 4, 0, 4) });
                    i++;
                    continue;
                }
            }

            // 引用
            if (trimmed.StartsWith(">"))
            {
                var parts = new List<string>();
                while (i < lines.Length && lines[i].TrimStart().StartsWith(">"))
                {
                    parts.Add(Regex.Replace(lines[i].TrimStart(), @"^>\s?", string.Empty));
                    i++;
                }
                root.Children.Add(CreateQuote(parts));
                continue;
            }

            // 表格
            if (IsTableStart(lines, i))
            {
                root.Children.Add(CreateTable(lines, ref i));
                continue;
            }

            // 无序列表
            if (BulletRegex.IsMatch(line))
            {
                var items = new List<string>();
                while (i < lines.Length)
                {
                    var m = BulletRegex.Match(lines[i]);
                    if (m.Success)
                    {
                        items.Add(m.Groups[1].Value.TrimEnd());
                        i++;
                    }
                    else if (!string.IsNullOrWhiteSpace(lines[i]) &&
                             (lines[i].StartsWith("  ") || lines[i].StartsWith('\t')) &&
                             items.Count > 0)
                    {
                        // 续行归并到上一项
                        items[^1] += " " + lines[i].Trim();
                        i++;
                    }
                    else
                    {
                        break;
                    }
                }
                root.Children.Add(CreateList(items, ordered: false));
                continue;
            }

            // 有序列表
            if (OrderedRegex.IsMatch(line))
            {
                var items = new List<string>();
                while (i < lines.Length)
                {
                    var m = OrderedRegex.Match(lines[i]);
                    if (m.Success)
                    {
                        items.Add(m.Groups[2].Value.TrimEnd());
                        i++;
                    }
                    else if (!string.IsNullOrWhiteSpace(lines[i]) &&
                             (lines[i].StartsWith("  ") || lines[i].StartsWith('\t')) &&
                             items.Count > 0)
                    {
                        items[^1] += " " + lines[i].Trim();
                        i++;
                    }
                    else
                    {
                        break;
                    }
                }
                root.Children.Add(CreateList(items, ordered: true));
                continue;
            }

            // 普通段落
            var paragraph = new List<string> { line };
            i++;
            while (i < lines.Length && !string.IsNullOrWhiteSpace(lines[i]) &&
                   !IsBlockStart(lines[i]) &&
                   !BulletRegex.IsMatch(lines[i]) &&
                   !OrderedRegex.IsMatch(lines[i]))
            {
                paragraph.Add(lines[i]);
                i++;
            }
            root.Children.Add(CreateParagraph(string.Join("\n", paragraph)));
        }

        Content = root;
    }

    private static bool IsBlockStart(string line)
    {
        var t = line.TrimStart();
        if (t.StartsWith("```") || t.StartsWith(">")) return true;
        if (HeadingRegex.IsMatch(line)) return true;
        var bare = t.Replace(" ", string.Empty);
        if (bare.Length >= 3 && (bare.All(c => c == '-') || bare.All(c => c == '*') || bare.All(c => c == '_'))) return true;
        return false;
    }

    private static bool IsTableStart(string[] lines, int index)
    {
        if (index + 1 >= lines.Length) return false;
        return lines[index].Contains('|') && TableSeparatorRegex.IsMatch(lines[index + 1]);
    }

    private static List<string> SplitTableRow(string line)
    {
        var t = line.Trim();
        if (t.StartsWith("|")) t = t[1..];
        if (t.EndsWith("|")) t = t[..^1];
        return t.Split('|').Select(c => c.Trim()).ToList();
    }

    private static Grid CreateTable(string[] lines, ref int index)
    {
        var header = SplitTableRow(lines[index]);
        var columns = Math.Max(1, header.Count);

        var grid = new Grid { ColumnSpacing = 16, RowSpacing = 4 };
        for (var c = 0; c < columns; c++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // 表头行
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (var c = 0; c < columns; c++)
        {
            var cell = CreateCell(header.ElementAtOrDefault(c) ?? string.Empty, bold: true);
            Grid.SetRow(cell, 0);
            Grid.SetColumn(cell, c);
            grid.Children.Add(cell);
        }

        index += 2; // 跳过表头与分隔行
        var row = 1;
        while (index < lines.Length && !string.IsNullOrWhiteSpace(lines[index]) && lines[index].Contains('|'))
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var cells = SplitTableRow(lines[index]);
            for (var c = 0; c < columns; c++)
            {
                var cell = CreateCell(cells.ElementAtOrDefault(c) ?? string.Empty, bold: false);
                Grid.SetRow(cell, row);
                Grid.SetColumn(cell, c);
                grid.Children.Add(cell);
            }
            row++;
            index++;
        }

        return grid;
    }

    private static TextBlock CreateCell(string text, bool bold)
    {
        var tb = new TextBlock { TextWrapping = TextWrapping.Wrap, LineHeight = 20 };
        AppendInlines(tb.Inlines, text, bold, italic: false, code: false);
        return tb;
    }

    private static TextBlock CreateParagraph(string text)
    {
        var tb = new TextBlock { TextWrapping = TextWrapping.Wrap, LineHeight = 21 };
        AppendInlines(tb.Inlines, text, bold: false, italic: false, code: false);
        return tb;
    }

    private static TextBlock CreateHeading(string text, int level)
    {
        var tb = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontWeight = FontWeights.SemiBold,
            FontSize = level switch { 1 => 22, 2 => 18, 3 => 16, _ => 14 },
            Margin = new Thickness(0, level <= 2 ? 8 : 4, 0, 0),
        };
        tb.Inlines.Add(new Run { Text = text });
        return tb;
    }

    private static Border CreateCodeBlock(string code)
    {
        return new Border
        {
            Background = CodeBackground,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(10, 8, 10, 8),
            Child = new TextBlock
            {
                Text = code,
                FontFamily = MonoFont,
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 18,
            },
        };
    }

    private static Border CreateQuote(IReadOnlyList<string> parts)
    {
        var tb = new TextBlock { TextWrapping = TextWrapping.Wrap, LineHeight = 21 };
        AppendInlines(tb.Inlines, string.Join("\n", parts), bold: false, italic: false, code: false);
        return new Border
        {
            BorderBrush = QuoteBorderBrush,
            BorderThickness = new Thickness(3, 0, 0, 0),
            Padding = new Thickness(10, 2, 0, 2),
            Child = tb,
        };
    }

    private static StackPanel CreateList(IReadOnlyList<string> items, bool ordered)
    {
        var panel = new StackPanel { Spacing = 4 };
        for (var n = 0; n < items.Count; n++)
        {
            var tb = new TextBlock { TextWrapping = TextWrapping.Wrap, LineHeight = 21, Margin = new Thickness(10, 0, 0, 0) };
            tb.Inlines.Add(new Run { Text = ordered ? $"{n + 1}.  " : "•  " });
            AppendInlines(tb.Inlines, items[n], bold: false, italic: false, code: false);
            panel.Children.Add(tb);
        }
        return panel;
    }

    private static bool IsEscapable(char c) => "\\`*_{}[]()#+-.!>~|".Contains(c);

    private static void FlushBuffer(InlineCollection inlines, StringBuilder buffer, bool bold, bool italic, bool code)
    {
        if (buffer.Length == 0) return;

        var s = buffer.ToString();
        buffer.Clear();

        s = Regex.Replace(s, @"[ \t]*\n[ \t]*", " ");
        s = Regex.Replace(s, @"[ \t]{2,}", " ");
        if (s.Length == 0) return;

        var run = new Run { Text = s };
        if (bold) run.FontWeight = FontWeights.SemiBold;
        if (italic) run.FontStyle = UIFontStyle.Italic;
        if (code)
        {
            run.FontFamily = MonoFont;
            run.FontSize = 13;
        }
        inlines.Add(run);
    }

    private static int FindMatchingBracket(string text, int openIndex)
    {
        var depth = 0;
        for (var j = openIndex; j < text.Length; j++)
        {
            if (text[j] == '[') depth++;
            else if (text[j] == ']')
            {
                depth--;
                if (depth == 0) return j;
            }
        }
        return -1;
    }

    private static void AppendInlines(InlineCollection inlines, string text, bool bold, bool italic, bool code)
    {
        var buffer = new StringBuilder();
        var i = 0;

        while (i < text.Length)
        {
            var c = text[i];

            // 反斜杠转义
            if (c == '\\' && i + 1 < text.Length && IsEscapable(text[i + 1]))
            {
                buffer.Append(text[i + 1]);
                i += 2;
                continue;
            }

            // 行内代码
            if (c == '`')
            {
                var close = text.IndexOf('`', i + 1);
                if (close > i + 1)
                {
                    FlushBuffer(inlines, buffer, bold, italic, code);
                    var run = new Run
                    {
                        Text = text.Substring(i + 1, close - i - 1),
                        FontFamily = MonoFont,
                        FontSize = 13,
                    };
                    inlines.Add(run);
                    i = close + 1;
                    continue;
                }
            }

            // 链接 [label](url)
            if (c == '[')
            {
                var closeBracket = FindMatchingBracket(text, i);
                if (closeBracket > i && closeBracket + 1 < text.Length && text[closeBracket + 1] == '(')
                {
                    var closeParen = text.IndexOf(')', closeBracket + 2);
                    if (closeParen > closeBracket)
                    {
                        var label = text.Substring(i + 1, closeBracket - i - 1);
                        var url = text.Substring(closeBracket + 2, closeParen - closeBracket - 2).Trim();

                        FlushBuffer(inlines, buffer, bold, italic, code);

                        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                            url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                        {
                            var hyperlink = new Hyperlink { NavigateUri = new Uri(url) };
                            hyperlink.Inlines.Add(new Run { Text = Regex.Replace(label, @"\s+", " ") });
                            inlines.Add(hyperlink);
                        }
                        else
                        {
                            inlines.Add(new Run { Text = label });
                        }

                        i = closeParen + 1;
                        continue;
                    }
                }
            }

            // 粗体 **text** / __text__
            if ((c == '*' || c == '_') && i + 1 < text.Length && text[i + 1] == c)
            {
                var marker = new string(c, 2);
                var close = text.IndexOf(marker, i + 2, StringComparison.Ordinal);
                if (close > i + 1)
                {
                    FlushBuffer(inlines, buffer, bold, italic, code);
                    AppendInlines(inlines, text.Substring(i + 2, close - i - 2), bold: true, italic, code);
                    i = close + 2;
                    continue;
                }
            }

            // 斜体 *text* / _text_（要求内部无空白，避免误伤方法名与乘号）
            if (c == '*' || c == '_')
            {
                var close = text.IndexOf(c, i + 1);
                if (close > i + 1 && !char.IsWhiteSpace(text[i + 1]))
                {
                    var inner = text.Substring(i + 1, close - i - 1);
                    if (!inner.Contains('\n') && !inner.Contains(' '))
                    {
                        FlushBuffer(inlines, buffer, bold, italic, code);
                        AppendInlines(inlines, inner, bold, italic: true, code);
                        i = close + 1;
                        continue;
                    }
                }
            }

            buffer.Append(c);
            i++;
        }

        FlushBuffer(inlines, buffer, bold, italic, code);
    }
}
