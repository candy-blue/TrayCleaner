using System.Globalization;
using System.Windows;
using Application = System.Windows.Application;

namespace TrayCleaner.Services;

public static class LocalizationService
{
    public const string ZhCn = "zh-CN";
    public const string EnUs = "en-US";

    public static string CurrentLanguage { get; private set; } = ZhCn;

    public static event Action? LanguageChanged;

    public static string NormalizeLanguage(string? languageCode)
    {
        if (string.IsNullOrWhiteSpace(languageCode))
        {
            var ui = CultureInfo.CurrentUICulture.Name;
            return ui.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? ZhCn : EnUs;
        }

        return languageCode.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? ZhCn : EnUs;
    }

    public static void ApplyLanguage(string? languageCode)
    {
        var target = NormalizeLanguage(languageCode);
        CurrentLanguage = target;

        var app = Application.Current;
        if (app != null)
        {
            var dictUri = new Uri($"Resources/Strings.{target}.xaml", UriKind.Relative);
            var newDict = new ResourceDictionary { Source = dictUri };

            var merged = app.Resources.MergedDictionaries;
            ResourceDictionary? existing = null;
            foreach (var d in merged)
            {
                if (d.Source != null && d.Source.OriginalString.Contains("Resources/Strings.", StringComparison.OrdinalIgnoreCase))
                {
                    existing = d;
                    break;
                }
            }

            if (existing != null)
            {
                var idx = merged.IndexOf(existing);
                merged.RemoveAt(idx);
                merged.Insert(idx, newDict);
            }
            else
            {
                merged.Add(newDict);
            }
        }

        LanguageChanged?.Invoke();
    }

    public static string Get(string key, string fallback = "")
    {
        try
        {
            var app = Application.Current;
            if (app?.TryFindResource(key) is string str)
                return str;
        }
        catch
        {
            // Safe fallback when called outside WPF context
        }
        return fallback.Length > 0 ? fallback : key;
    }

    public static string Format(string key, params object[] args)
    {
        var fmt = Get(key);
        try
        {
            return string.Format(fmt, args);
        }
        catch
        {
            return fmt;
        }
    }

    public static string TranslateError(Exception ex)
    {
        var msg = ex.Message ?? string.Empty;
        if (msg.Contains("TrayHook.dll", StringComparison.OrdinalIgnoreCase) && msg.Contains("找不到", StringComparison.OrdinalIgnoreCase))
            return Get("Str_ErrDllNotFound", msg);
        if (msg.Contains("Shell_TrayWnd", StringComparison.OrdinalIgnoreCase))
            return Get("Str_ErrNoTrayWnd", msg);
        if (msg.Contains("线程 ID", StringComparison.OrdinalIgnoreCase))
            return Get("Str_ErrNoExplorerTid", msg);
        if (msg.Contains("加载 TrayHook.dll", StringComparison.OrdinalIgnoreCase))
            return Get("Str_ErrLoadDll", msg);
        if (msg.Contains("HookProc", StringComparison.OrdinalIgnoreCase))
            return Get("Str_ErrNoHookProc", msg);
        if (msg.Contains("SetWindowsHookExW", StringComparison.OrdinalIgnoreCase))
            return Get("Str_ErrSetHook", msg);
        return msg;
    }
}
