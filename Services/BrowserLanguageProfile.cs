using System.IO;
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace VlessVPN.Services;

public sealed record BrowserLanguageProfile(string CountryCode, string Locale, string Languages, string Source)
{
    public static BrowserLanguageProfile ForSystemLanguage()
    {
        var locale = CultureInfo.CurrentUICulture.Name;
        if (string.IsNullOrEmpty(locale)) locale = "en-US";
        return new("", locale,
            string.Join(",", new[] { locale, locale.Split('-')[0], "en-US", "en" }.Distinct()),
            "Язык системы Windows");
    }

    // Explicit choices for multilingual countries; never inherit the Windows locale.
    private static readonly Dictionary<string, string> Locales = new(StringComparer.OrdinalIgnoreCase)
    {
        ["PL"] = "pl-PL", ["KZ"] = "kk-KZ", ["TR"] = "tr-TR", ["NL"] = "nl-NL",
        ["DE"] = "de-DE", ["AT"] = "de-AT", ["CH"] = "de-CH", ["FR"] = "fr-FR",
        ["BE"] = "nl-BE", ["LU"] = "fr-LU", ["GB"] = "en-GB", ["IE"] = "en-IE",
        ["US"] = "en-US", ["CA"] = "en-CA", ["AU"] = "en-AU", ["NZ"] = "en-NZ",
        ["SG"] = "en-SG", ["IN"] = "hi-IN", ["ZA"] = "en-ZA", ["AE"] = "ar-AE",
        ["SA"] = "ar-SA", ["IL"] = "he-IL", ["EG"] = "ar-EG", ["IT"] = "it-IT",
        ["ES"] = "es-ES", ["PT"] = "pt-PT", ["BR"] = "pt-BR", ["MX"] = "es-MX",
        ["AR"] = "es-AR", ["CL"] = "es-CL", ["CO"] = "es-CO", ["CZ"] = "cs-CZ",
        ["SK"] = "sk-SK", ["HU"] = "hu-HU", ["RO"] = "ro-RO", ["BG"] = "bg-BG",
        ["HR"] = "hr-HR", ["RS"] = "sr-RS", ["SI"] = "sl-SI", ["GR"] = "el-GR",
        ["FI"] = "fi-FI", ["SE"] = "sv-SE", ["NO"] = "nb-NO", ["DK"] = "da-DK",
        ["EE"] = "et-EE", ["LV"] = "lv-LV", ["LT"] = "lt-LT", ["UA"] = "uk-UA",
        ["RU"] = "ru-RU", ["BY"] = "be-BY", ["GE"] = "ka-GE", ["AM"] = "hy-AM",
        ["AZ"] = "az-AZ", ["UZ"] = "uz-UZ", ["KG"] = "ky-KG", ["JP"] = "ja-JP",
        ["KR"] = "ko-KR", ["CN"] = "zh-CN", ["TW"] = "zh-TW", ["HK"] = "zh-HK",
        ["TH"] = "th-TH", ["VN"] = "vi-VN", ["ID"] = "id-ID", ["MY"] = "ms-MY"
    };

    public static BrowserLanguageProfile ForCountry(string? country, string source)
    {
        var code = country?.Trim().ToUpperInvariant() ?? "";
        var found = Locales.TryGetValue(code, out var locale);
        locale ??= "en-US";
        var languages = string.Join(",", new[] { locale, locale.Split('-')[0], "en-US", "en" }.Distinct());
        return new(found ? code : "", locale, languages, found ? source : "Страна не определена — английский");
    }

    public static string? CountryFromTrace(string trace)
    {
        // Reject HTML/error pages and malformed responses instead of guessing a country.
        var fields = trace.Split('\n').Select(l => l.Trim().Split('=', 2))
            .Where(p => p.Length == 2).GroupBy(p => p[0]).ToDictionary(g => g.Key, g => g.Last()[1]);
        return fields.TryGetValue("ip", out var ip) && IPAddress.TryParse(ip, out _)
            && fields.TryGetValue("loc", out var loc) && Locales.ContainsKey(loc) ? loc.ToUpperInvariant() : null;
    }

    public static string? CountryFromName(string name)
    {
        var runes = name.EnumerateRunes().ToArray();
        for (var i = 0; i + 1 < runes.Length; i++)
        {
            var a = runes[i].Value - 0x1F1E6;
            var b = runes[i + 1].Value - 0x1F1E6;
            if (a is >= 0 and < 26 && b is >= 0 and < 26)
            {
                var code = $"{(char)('A' + a)}{(char)('A' + b)}";
                if (Locales.ContainsKey(code)) return code;
            }
        }
        var aliases = new Dictionary<string, string>
        {
            ["Poland|Польша|Польши"] = "PL", ["Kazakhstan|Казахстан"] = "KZ",
            ["Netherlands|Нидерланды"] = "NL", ["Germany|Германия"] = "DE",
            ["Turkey|Türkiye|Турция"] = "TR", ["France|Франция"] = "FR",
            ["Finland|Финляндия"] = "FI", ["Sweden|Швеция"] = "SE",
            ["United States|USA|США"] = "US", ["United Kingdom|UK|Великобритания"] = "GB"
        };
        foreach (var (pattern, code) in aliases)
            if (Regex.IsMatch(name, $@"\b({pattern})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return code;
        return null;
    }

    public void PrepareNewProfile(string profileDirectory)
    {
        var defaults = Path.Combine(profileDirectory, "Default");
        Directory.CreateDirectory(defaults);
        var preferences = Path.Combine(defaults, "Preferences");
        var localState = Path.Combine(profileDirectory, "Local State");
        if (File.Exists(preferences) || File.Exists(localState))
            throw new InvalidOperationException("Язык задаётся до первого запуска нового профиля браузера.");
        File.WriteAllText(preferences, new JObject
        {
            ["intl"] = new JObject { ["selected_languages"] = Languages, ["accept_languages"] = Languages },
            ["browser"] = new JObject { ["check_default_browser"] = false }
        }.ToString());
        File.WriteAllText(localState, new JObject { ["intl"] = new JObject { ["app_locale"] = Locale } }.ToString());
    }
}
