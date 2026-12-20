using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace SteamLuaManager.Services;

// 应用内多语言服务：默认跟随 Windows 显示语言（Language=system），词库内嵌 JSON。
// 加新语言三步：1) 照抄 Resources/Lang/en.json 翻译一份（如 ja.json）；
// 2) 下方 SupportedLanguages 加一行；3) 设置页下拉框自动出现，无需改其他代码。
// 切换语言实时生效（触发全局绑定刷新），不重启；线程文化保持不动，避免影响数字日期解析。
public sealed class LocalizationService : INotifyPropertyChanged
{
    public static LocalizationService Instance { get; } = new();

    // 显示名固定用该语言自称，不随当前语言变化，方便用户认出
    public static readonly IReadOnlyList<LanguageOption> SupportedLanguages = new[]
    {
        new LanguageOption("zh", "简体中文"),
        new LanguageOption("zh-Hant", "繁體中文"),
        new LanguageOption("en", "English"),
    };

    private const string FallbackLanguage = "zh";

    // 设置里的特殊值：不存具体语言，读取时按 Windows 显示语言解析
    public const string FollowSystemLanguage = "system";

    private readonly Dictionary<string, IReadOnlyDictionary<string, string>> _cache = new();
    private readonly object _lock = new();

    private string _currentLanguage = GetSystemLanguage();

    private LocalizationService() { }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string CurrentLanguage
    {
        get => _currentLanguage;
        private set
        {
            if (_currentLanguage == value) return;
            _currentLanguage = value;
            OnPropertyChanged();
            // 空属性名=全部 indexer 绑定刷新，各页面文字即时切换
            OnPropertyChanged(string.Empty);
        }
    }

    // XAML {Loc Key} 绑定的就是这个索引器
    public string this[string key] => GetString(key);

    public static bool IsSupported(string? code) =>
        !string.IsNullOrWhiteSpace(code) &&
        SupportedLanguages.Any(l => l.Code.Equals(code, StringComparison.OrdinalIgnoreCase));

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern ushort GetUserDefaultUILanguage();

    // 跟着 Windows 显示语言走，区分简繁；其它语言用英文。
    // 直接问系统当前值（不走进程里缓存的 CultureInfo），改完显示语言重新登录后也能拿到新值
    public static string GetSystemLanguage()
    {
        var ui = CultureInfo.CurrentUICulture;
        try
        {
            var lcid = GetUserDefaultUILanguage();
            if (lcid != 0) ui = CultureInfo.GetCultureInfo(lcid);
        }
        catch { }

        if (ui.TwoLetterISOLanguageName != "zh") return "en";
        var name = ui.Name;
        return name.Contains("Hant", StringComparison.OrdinalIgnoreCase)
               || name.EndsWith("-TW", StringComparison.OrdinalIgnoreCase)
               || name.EndsWith("-HK", StringComparison.OrdinalIgnoreCase)
               || name.EndsWith("-MO", StringComparison.OrdinalIgnoreCase)
            ? "zh-Hant" : "zh";
    }

    // 中文界面（简体或繁体）都算中文：中文游戏名、中文搜索等数据源按中文处理
    public static bool IsChinese(string? code) =>
        !string.IsNullOrEmpty(code) && code.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

    public static bool IsTraditional(string? code) =>
        string.Equals(code, "zh-Hant", StringComparison.OrdinalIgnoreCase);

    // 界面语言对应的 Steam 语言代号（请求商店名称、成就等用）
    public static string ToSteamLanguage(string? code) =>
        IsTraditional(code) ? "tchinese" : IsChinese(code) ? "schinese" : "english";

    public static bool IsFollowSystem(string? code) =>
        string.Equals(code, FollowSystemLanguage, StringComparison.OrdinalIgnoreCase);

    public static string Normalize(string? code)
    {
        if (IsFollowSystem(code)) return GetSystemLanguage();
        var hit = SupportedLanguages.FirstOrDefault(l => l.Code.Equals(code, StringComparison.OrdinalIgnoreCase));
        return hit?.Code ?? GetSystemLanguage();
    }

    public void SetLanguage(string? code)
    {
        code = Normalize(code);
        // 先加载词库再切语言，避免切换瞬间大面积回退显示 key
        _ = GetDictionary(code);
        CurrentLanguage = code;
    }

    public string GetString(string key) => GetStringForLanguage(key, CurrentLanguage);

    public string GetStringForLanguage(string key, string language)
    {
        language = Normalize(language);
        if (GetDictionary(language).TryGetValue(key, out var v))
            return v;
        if (!language.Equals(FallbackLanguage, StringComparison.OrdinalIgnoreCase) &&
            GetDictionary(FallbackLanguage).TryGetValue(key, out var fallback))
            return fallback;
        return key;
    }

    public string GetString(string key, params object?[] args)
    {
        var template = GetString(key);
        if (args == null || args.Length == 0) return template;
        try
        {
            return string.Format(template, args);
        }
        catch (FormatException)
        {
            return template;
        }
    }

    private IReadOnlyDictionary<string, string> GetDictionary(string code)
    {
        lock (_lock)
        {
            if (_cache.TryGetValue(code, out var cached))
                return cached;
            var loaded = LoadFromResource(code) ?? LoadFromResource(FallbackLanguage) ??
                         new Dictionary<string, string>();
            _cache[code] = loaded;
            return loaded;
        }
    }

    private static IReadOnlyDictionary<string, string>? LoadFromResource(string code)
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            var name = $"SteamLuaManager.Resources.Lang.{code}.json";
            using var stream = asm.GetManifestResourceStream(name);
            if (stream == null) return null;
            using var reader = new StreamReader(stream);
            var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(reader.ReadToEnd());
            return dict;
        }
        catch
        {
            return null;
        }
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed record LanguageOption(string Code, string Display);
