using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace SteamLuaManager.Services;

// Upstream language sections take precedence. Bundled translations apply only
// to the exact reviewed source section, including when a release body is edited.
public static class ReleaseNotesLocalization
{
    private sealed record KnownTranslation(string Project, string Tag, string SourceDigest, string ResourceKey);
    private sealed record Heading(int Line, int Level, string Title, string? Language, bool IsNotes);

    private static readonly Regex HeadingRegex = new(@"^(#{1,6})\s+(.+?)\s*#*$");
    private static readonly Regex FenceRegex = new(@"^ {0,3}(`{3,}|~{3,})(.*)$");

    private static readonly KnownTranslation[] KnownTranslations =
    {
        new("Fluent-Steam-Lua", "1.5.5.2", "ED3A87C72AB7987AC9EBC94C1300D2CF8806FCB6DF15B3B4B5154B38DBCB14F7", "ReleaseNotes_App_1_5_5_2"),
        new("OpenSteamTool", "1.5.5.4", "173869E2B24612E3AFD249A5C885F5F2008332D211FE82ABD7EA4405D1CB0D9A", "ReleaseNotes_Kernel_1_5_5_4")
    };

    public static string Select(string? body, string project, string? tag, string? language = null)
    {
        if (string.IsNullOrWhiteSpace(body)) return "";
        language = LocalizationService.Normalize(language ?? LocalizationService.Instance.CurrentLanguage);
        var headingLanguage = LocalizationService.IsTraditional(language) ? "zh" : language;
        var isApp = project.Equals("Fluent-Steam-Lua", StringComparison.OrdinalIgnoreCase);
        var lines = body.Replace("\r\n", "\n").Split('\n');
        var headings = new List<Heading>();
        string? fence = null;
        for (var i = 0; i < lines.Length; i++)
        {
            // Example headings inside fenced code are neither language labels nor section boundaries.
            var marker = FenceRegex.Match(lines[i]);
            if (marker.Success)
            {
                var token = marker.Groups[1].Value;
                var info = marker.Groups[2].Value;
                if (fence == null)
                {
                    if (token[0] == '~' || !info.Contains('`')) fence = token;
                }
                else if (token.StartsWith(fence, StringComparison.Ordinal) && string.IsNullOrWhiteSpace(info))
                    fence = null;
            }
            if (fence != null) continue;
            var match = HeadingRegex.Match(lines[i].Trim());
            if (!match.Success) continue;
            var title = match.Groups[2].Value;
            headings.Add(new Heading(i, match.Groups[1].Length, title, HeadingLanguage(title), IsNotesHeading(title)));
        }

        string Extract(Heading? heading)
        {
            string section;
            if (heading == null) section = body.Trim();
            else
            {
                var next = headings.FirstOrDefault(h => h.Line > heading.Line && h.Level <= heading.Level);
                section = string.Join('\n', lines[(heading.Line + 1)..(next?.Line ?? lines.Length)]).Trim();
            }
            return isApp ? TrimAppInstallationFooter(section, tag) : section;
        }

        foreach (var heading in headings.Where(h => h.Language == headingLanguage))
        {
            // A bare English/中文 subheading is a language section only inside
            // the release notes, never an unrelated installation section.
            var parent = headings.LastOrDefault(h => h.Line < heading.Line && h.Level < heading.Level);
            if (heading.IsNotes || parent?.IsNotes == true
                || headings.All(h => !h.IsNotes) && IsLanguageLabel(heading.Title))
            {
                var section = Extract(heading);
                if (section.Length > 0) return section;
            }
        }

        // Try later notes when the first section is empty. Use the whole body only without a notes heading.
        var original = headings.Where(h => h.IsNotes).DefaultIfEmpty()
            .Select(Extract).FirstOrDefault(section => section.Length > 0) ?? "";
        if (language != "en" || !ContainsChinese(original)) return original;

        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(NormalizeSource(original))));
        var known = KnownTranslations.FirstOrDefault(k => k.Project.Equals(project, StringComparison.OrdinalIgnoreCase)
            && k.Tag.Equals((tag ?? "").Trim().TrimStart('v', 'V'), StringComparison.OrdinalIgnoreCase)
            && k.SourceDigest == digest);
        if (known != null)
        {
            var translated = LocalizationService.Instance.GetStringForLanguage(known.ResourceKey, language);
            if (translated != known.ResourceKey) return translated;
        }
        // Preserve every source change and the caller's existing release link.
        // This notice does not claim that unknown upstream text was translated.
        return LocalizationService.Instance.GetStringForLanguage("ReleaseNotes_EnglishUnavailable", language) + "\n\n" + original;
    }

    private static bool IsLanguageLabel(string title) =>
        Regex.IsMatch(title, @"^(?:English|EN|中文|Chinese|ZH)$", RegexOptions.IgnoreCase);

    private static string? HeadingLanguage(string title)
    {
        if (Regex.IsMatch(title, @"\b(?:english|en)\b|英文|英语", RegexOptions.IgnoreCase)) return "en";
        if (Regex.IsMatch(title, @"\b(?:chinese|zh|schinese)\b|中文|简体", RegexOptions.IgnoreCase)) return "zh";
        return null;
    }

    private static bool IsNotesHeading(string title) =>
        Regex.IsMatch(title, @"更新内容|更新日志|变更日志|\b(?:changelog|release notes|what['’]s new|updates|changes)\b", RegexOptions.IgnoreCase);

    private static string NormalizeSource(string source) =>
        string.Join('\n', source.Replace("\r\n", "\n").Split('\n').Select(line => line.Trim())).Trim();

    private static bool ContainsChinese(string text) => text.Any(c => c is >= '\u3400' and <= '\u9fff');

    // Only the complete .github/RELEASE_FOOTER.md at the end of this section is boilerplate.
    private static string TrimAppInstallationFooter(string source, string? tag)
    {
        var footer = Regex.Match(source,
            @"(?m)^---\r?\n> 包体不包含运行所需依赖，需自行安装 \[\.NET [^\]\r\n]+\]\(https://dotnet\.microsoft\.com/[^)\r\n]+\)\r?\n" +
            @">\r?\n> \*\*系统要求：\*\* [^\r\n]+\r?\n>\r?\n" +
            @"> - `[^`\r\n]+` — 散文件版本\r?\n> - `[^`\r\n]+` — 单文件版本\z");
        if (!footer.Success) return source;

        // The release workflow can publish just its title and installation instructions.
        var notes = source[..footer.Index].TrimEnd();
        if (notes == $"# Fluent Steam Lua 管理工具 {tag}") return "";

        // Empty language sections can leave just their headings in the fallback text.
        foreach (var line in notes.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var match = HeadingRegex.Match(line);
            if (!match.Success || !IsLanguageLabel(match.Groups[2].Value)) return notes;
        }
        return "";
    }
}
