using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Navigation;

namespace SteamLuaManager.Services;

// 极简 Markdown 渲染：只覆盖 release notes 里实际会出现的语法，不追求规范完整。
// 输出 FlowDocument 交给 FlowDocumentScrollViewer 显示，让标题、粗体、代码、链接、图片
// 有真实排版，而不是把标记剥掉变成一坨纯文本。
// 不支持表格、嵌套列表——更新日志用不到，真出现了也退化成普通段落。
public static class MarkdownRenderer
{
    // 字体在渲染中反复用到，静态化避免每行都新建实例；BodyFont 对外暴露，
    // 让承载文档的控件复用同一份，避免各自再 new 一次
    // 代码字体要带中文字体兜底：更新日志的行内代码常夹中文（如 `Steam 760 云端`），
    // 纯英文字体族缺中文字形时系统会回退到宋体，字形和字号观感都会跑偏
    private static readonly FontFamily MonoFont = new("Cascadia Mono, Consolas, Microsoft YaHei");
    public static readonly FontFamily BodyFont = new("Microsoft YaHei");
    // iNKORE 的 ScrollViewer 是覆盖式滚动条（滚动条浮在内容上，宽 12），右侧要留出这块余量，
    // 靠文档的 PagePadding 让文字提前换行；给控件加 Margin 只会整体缩窄，文字照样被盖住
    public const double ScrollBarGutter = 20;
    // 链接地址中允许成对的括号，如 Steam_(software)，外层右括号才结束链接。
    private static readonly Regex LinkRegex = new(@"\[([^\]]+)\]\(((?:[^()\r\n]|\([^()\r\n]*\))+)\)", RegexOptions.Compiled);
    private static readonly Regex BoldRegex = new(@"\*\*([^*]+)\*\*", RegexOptions.Compiled);
    private static readonly Regex CodeRegex = new(@"`([^`]+)`", RegexOptions.Compiled);
    private static readonly Regex UrlRegex = new(@"https?://[^\s<>""']+", RegexOptions.Compiled);
    // GitHub 的 release 正文里图片常是原生 HTML：<img width="..." alt="..." src="..." />
    private static readonly Regex ImageTagRegex = new(@"<img\b[^>]*>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ImageAttrRegex = new(@"([A-Za-z-]+)\s*=\s*(?:""([^""]*)""|'([^']*)')", RegexOptions.Compiled);
    private static readonly Regex MarkdownImageRegex = new(@"^!\[([^\]]*)\]\((\S+?)(?:\s+""[^""]*"")?\)$", RegexOptions.Compiled);
    // 更新日志弹窗的正文宽度约 400：图片等比缩到这个宽度以内，不撑出横向滚动
    private const double MaxImageWidth = 380;

    // 行内标记：粗体、代码、链接。先收集各类标记的区间，再按下标排序合并，
    // 这样一行里混排的样式才能正确呈现，多个正则也不会互相吃掉字符
    public static Paragraph BuildParagraph(string text, Brush primary, Brush secondary, Brush accent)
    {
        var paragraph = new Paragraph { Margin = new Thickness(0, 0, 0, 6) };
        AppendInline(paragraph, text, primary, secondary, accent);
        return paragraph;
    }

    private static void AppendInline(Paragraph paragraph, string text, Brush primary, Brush secondary, Brush accent)
    {
        var spans = new List<(int Start, int Length, Inline Inline)>();
        foreach (Match m in LinkRegex.Matches(text))
            spans.Add((m.Index, m.Length, BuildLink(m.Groups[1].Value, m.Groups[2].Value, accent)));
        foreach (Match m in BoldRegex.Matches(text))
            spans.Add((m.Index, m.Length, new Run(m.Groups[1].Value) { FontWeight = FontWeights.SemiBold, Foreground = primary }));
        foreach (Match m in CodeRegex.Matches(text))
            spans.Add((m.Index, m.Length, new Run(m.Groups[1].Value) { FontFamily = MonoFont, Foreground = secondary }));
        // 日志里也常直接贴裸 URL：没有 Markdown 链接语法，同样做成可点的；
        // 与链接/粗体/代码区间重叠的会在下面按游标跳过
        foreach (Match m in UrlRegex.Matches(text))
        {
            var url = TrimUrlEnd(m.Value);
            if (url.Length > 0)
                spans.Add((m.Index, url.Length, BuildLink(url, url, accent)));
        }

        spans.Sort((a, b) => a.Start.CompareTo(b.Start));
        var cursor = 0;
        foreach (var (start, length, inline) in spans)
        {
            // 区间重叠的直接跳过：先到者优先，避免同一段文字被渲染两遍
            if (start < cursor) continue;
            if (start > cursor)
                paragraph.Inlines.Add(new Run(text[cursor..start]) { Foreground = primary });
            paragraph.Inlines.Add(inline);
            cursor = start + length;
        }
        if (cursor < text.Length)
            paragraph.Inlines.Add(new Run(text[cursor..]) { Foreground = primary });
    }

    // 链接：只放行 http(s)，点击用默认浏览器打开；非 Web 链接沿用原来只做视觉呈现的样式
    private static Inline BuildLink(string text, string url, Brush accent)
    {
        if (!TryParseWebUri(url, out var uri))
        {
            return new Run(text)
            {
                Foreground = accent,
                TextDecorations = TextDecorations.Underline,
                ToolTip = url
            };
        }

        var link = new Hyperlink(new Run(text))
        {
            NavigateUri = uri,
            ToolTip = uri.AbsoluteUri,
            Foreground = accent
        };
        link.RequestNavigate += OnLinkRequestNavigate;
        return link;
    }

    private static void OnLinkRequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        e.Handled = true;
        OpenInBrowser(e.Uri);
    }

    private static void OpenInBrowser(Uri uri)
    {
        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch
        {
            // 打开失败就静默，不影响弹窗
        }
    }

    private static bool TryParseWebUri(string url, out Uri uri)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var parsed) &&
            (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps))
        {
            uri = parsed;
            return true;
        }
        uri = null!;
        return false;
    }

    // 裸 URL 末尾常跟着句号/括号之类的标点，不算 URL 的一部分
    private static string TrimUrlEnd(string url)
    {
        var end = url.Length;
        while (end > 0 && ".,;:!?)]}，。；：！？）】》".IndexOf(url[end - 1]) >= 0) end--;
        return url[..end];
    }

    // 一行是不是图片：整行只有一个 <img> 标签，或是 ![alt](url) 语法
    private static bool TryParseImageLine(string line, out string url, out string alt)
    {
        url = string.Empty;
        alt = string.Empty;

        var md = MarkdownImageRegex.Match(line);
        if (md.Success)
        {
            url = md.Groups[2].Value.Trim();
            alt = md.Groups[1].Value;
            return TryParseWebUri(url, out _);
        }

        var tag = ImageTagRegex.Match(line);
        if (!tag.Success || line.Replace(tag.Value, string.Empty).Trim().Length > 0) return false;

        var attrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in ImageAttrRegex.Matches(tag.Value))
            attrs[m.Groups[1].Value] = m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value;
        if (!attrs.TryGetValue("src", out var src) || !TryParseWebUri(src, out _)) return false;

        url = src;
        alt = attrs.TryGetValue("alt", out var altValue) ? altValue : string.Empty;
        return true;
    }

    // 图片异步下载：先放占位文案，下完换成 Image；失败也给出提示，不留一块空白
    private static Block BuildImageBlock(string url, string alt, Brush secondary, Func<string, Task<byte[]?>>? imageLoader)
    {
        var host = new StackPanel { Margin = new Thickness(0, 4, 0, 8) };
        var placeholder = new TextBlock { Text = L.Get("App_ImageLoading"), Foreground = secondary, FontSize = 12 };
        host.Children.Add(placeholder);

        if (imageLoader == null)
            placeholder.Text = L.Get("App_ImageLoadFailed");
        else
            _ = LoadImageAsync(host, placeholder, url, alt, imageLoader);

        return new BlockUIContainer(host);
    }

    private static async Task LoadImageAsync(StackPanel host, TextBlock placeholder, string url, string alt, Func<string, Task<byte[]?>> loader)
    {
        try
        {
            var bytes = await loader(url).ConfigureAwait(false);
            if (bytes is not { Length: > 0 })
            {
                await host.Dispatcher.InvokeAsync(() => placeholder.Text = L.Get("App_ImageLoadFailed"));
                return;
            }

            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = new MemoryStream(bytes);
            bitmap.EndInit();
            bitmap.Freeze();

            if (bitmap.Width <= 0 || bitmap.Height <= 0)
            {
                await host.Dispatcher.InvokeAsync(() => placeholder.Text = L.Get("App_ImageLoadFailed"));
                return;
            }

            // 原图可能比弹窗宽得多：等比缩到正文宽度，不放大。Image 是 DispatcherObject，
            // 必须回到控件所属的 UI 线程再创建（BitmapImage 已 Freeze，可跨线程用）
            var width = Math.Min(bitmap.Width, MaxImageWidth);
            await host.Dispatcher.InvokeAsync(() =>
            {
                var image = new Image
                {
                    Source = bitmap,
                    Width = width,
                    Height = bitmap.Height * width / bitmap.Width,
                    Stretch = Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Cursor = Cursors.Hand,
                    ToolTip = string.IsNullOrEmpty(alt) ? L.Get("App_ImageClickHint") : alt + "\n" + L.Get("App_ImageClickHint")
                };
                // 点击看大图：显示时图片只在内存，点了才把原图交给系统默认看图软件。
                // 必须用 Preview（隧道）而不是 MouseLeftButtonUp：FlowDocument 的文字选择会在
                // 鼠标按下时捕获鼠标，Up 事件就到不了图片上了
                image.PreviewMouseLeftButtonDown += (_, e) =>
                {
                    e.Handled = true;
                    OpenImageInViewer(bytes, url);
                };
                host.Children.Clear();
                host.Children.Add(image);
            });
        }
        catch (Exception ex)
        {
            LogService.Warn(L.Get("LogCat_Update"), L.Get("App_ImageLoadFailedLog", url, ex.Message));
            try { await host.Dispatcher.InvokeAsync(() => placeholder.Text = L.Get("App_ImageLoadFailed")); } catch { }
        }
    }

    // 点图看大图：把内存里的原图写一份到临时目录（同一张图复用同一文件名），
    // 再交给系统默认图片查看器；显示阶段不落盘
    private static void OpenImageInViewer(byte[] bytes, string url)
    {
        try
        {
            var dir = Path.Combine(Path.GetTempPath(), "FluentSteamLua", "update-log-images");
            Directory.CreateDirectory(dir);
            var hash = Convert.ToHexString(SHA256.HashData(bytes));
            var file = Path.Combine(dir, "update-log-" + hash[..16] + DetectImageExtension(bytes));
            if (!File.Exists(file)) File.WriteAllBytes(file, bytes);
            Process.Start(new ProcessStartInfo(file) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            LogService.Warn(L.Get("LogCat_Update"), L.Get("App_ImageOpenFailedLog", url, ex.Message));
        }
    }

    // 临时文件要带对后缀，看图软件才认；按文件头判断常见图片格式
    private static string DetectImageExtension(byte[] bytes)
    {
        if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47) return ".png";
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF) return ".jpg";
        if (bytes.Length >= 6 && bytes[0] == 0x47 && bytes[1] == 0x49 && bytes[2] == 0x46) return ".gif";
        if (bytes.Length >= 12 && bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46 &&
            bytes[8] == 0x57 && bytes[9] == 0x45 && bytes[10] == 0x42 && bytes[11] == 0x50) return ".webp";
        if (bytes.Length >= 2 && bytes[0] == 0x42 && bytes[1] == 0x4D) return ".bmp";
        return ".png";
    }

    // 更新日志图片默认加载器：走统一的 HttpClientProvider（系统代理 + 浏览器头 + 重试）
    public static async Task<byte[]?> LoadImageAsync(string url)
    {
        try
        {
            var http = App.ServiceProvider?.GetService(typeof(IHttpClientProvider)) as IHttpClientProvider;
            if (http == null) return null;
            return await http.SendWithProxyRetryAsync(
                "update-log-image", TimeSpan.FromSeconds(20),
                client => client.GetByteArrayAsync(url),
                HttpHeaderHelper.ConfigureBrowser, maxAttempts: 2);
        }
        catch
        {
            return null;
        }
    }

    // 主入口：Markdown 转 FlowDocument。颜色由调用方按主题传入的取色函数决定，
    // 渲染器本身不依赖窗口资源，方便复用与测试
    public static FlowDocument Render(string markdown, double baseFontSize = 13, double rightPadding = 0, Func<string, Task<byte[]?>>? imageLoader = null)
    {
        var doc = new FlowDocument
        {
            PagePadding = new Thickness(0, 0, rightPadding, 0),
            FontSize = baseFontSize,
            // FlowDocument 不继承窗口上的 TextOptions，也不继承全局 TextBlock 样式：
            // 不显式指定就会落到 WPF 默认的 Segoe UI + Ideal 渲染，中文回退字形发虚、小字号带锯齿。
            // 这里对齐项目全局设置（微软雅黑 + Display + 灰度抗锯齿）
            FontFamily = BodyFont,
            // 换行由容器宽度决定，别让文档自己撑出横向滚动
            ColumnWidth = double.PositiveInfinity
        };
        TextOptions.SetTextFormattingMode(doc, TextFormattingMode.Display);
        TextOptions.SetTextRenderingMode(doc, TextRenderingMode.Grayscale);
        var primary = ResolveBrush("TextFillColorPrimaryBrush", Colors.Black);
        var secondary = ResolveBrush("TextFillColorSecondaryBrush", Colors.Gray);
        var accent = ResolveBrush("AccentTextFillColorPrimaryBrush", Colors.DodgerBlue);

        if (string.IsNullOrWhiteSpace(markdown)) return doc;

        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd();
            var trimmed = line.TrimStart();

            if (trimmed.Length == 0)
            {
                // 空行留一点视觉间隔，但不叠加（连续空行只算一次）
                doc.Blocks.Add(new Paragraph { Margin = new Thickness(0, 0, 0, 4) });
                continue;
            }

            if (TryParseImageLine(trimmed, out var imageUrl, out var imageAlt))
            {
                doc.Blocks.Add(BuildImageBlock(imageUrl, imageAlt, secondary, imageLoader));
                continue;
            }

            if (trimmed is "---" or "***" or "___")
            {
                doc.Blocks.Add(new Paragraph(new Run(string.Empty))
                {
                    Margin = new Thickness(0, 6, 0, 10),
                    BorderBrush = secondary,
                    BorderThickness = new Thickness(0, 0, 0, 1)
                });
                continue;
            }

            if (trimmed[0] == '#')
            {
                var level = 0;
                while (level < trimmed.Length && trimmed[level] == '#') level++;
                var title = trimmed[level..].Trim();
                if (title.Length == 0) continue;
                var size = level switch
                {
                    1 => baseFontSize + 6,
                    2 => baseFontSize + 3,
                    3 => baseFontSize + 1,
                    _ => baseFontSize
                };
                doc.Blocks.Add(new Paragraph(new Run(title) { Foreground = primary })
                {
                    FontSize = size,
                    FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(0, 8, 0, 6)
                });
                continue;
            }

            if (trimmed[0] == '>')
            {
                var quoted = trimmed.TrimStart('>').Trim();
                if (quoted.Length == 0) continue;
                var p = BuildParagraph(quoted, secondary, secondary, accent);
                p.Margin = new Thickness(0, 2, 0, 6);
                p.BorderBrush = secondary;
                p.BorderThickness = new Thickness(2, 0, 0, 0);
                p.Padding = new Thickness(10, 0, 0, 0);
                doc.Blocks.Add(p);
                continue;
            }

            var indent = line.Length - trimmed.Length;
            if (trimmed.Length > 1 && trimmed[1] == ' ' && (trimmed[0] == '-' || trimmed[0] == '*'))
            {
                var item = trimmed[2..].Trim();
                var p = BuildParagraph("•  " + item, primary, secondary, accent);
                p.Margin = new Thickness(indent / 2 * 12, 0, 0, 3);
                doc.Blocks.Add(p);
                continue;
            }

            doc.Blocks.Add(BuildParagraph(trimmed, primary, secondary, accent));
        }
        return doc;
    }

    // 优先取主题资源，取不到时退回固定色，保证没有 Application 资源也能渲染
    private static Brush ResolveBrush(string key, Color fallback)
    {
        try
        {
            if (Application.Current?.TryFindResource(key) is Brush b) return b;
        }
        catch { }
        return new SolidColorBrush(fallback);
    }
}
