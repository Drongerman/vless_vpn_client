/*
 * LogLineHelpers.cs — подсветка доменов в Connection Log и цветовая схема outbound-тегов.
 *
 * WPF TextBox не умеет per-range coloring, поэтому лог перевожу на ItemsControl
 * (ViewModel.LogLines: ObservableCollection<LogLine>) с TextBlock на строку.
 * Inlines для TextBlock'а пересобираются при создании LogLine — регуляркой ищем
 * доменные токены и красим их по OutboundTag (из DomainTracker.Snapshot).
 */

using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace VlessVPN.Views;

public static class OutboundPalette
{
    // Совпадают с градиентом Network Monitor (DOWN #4FC3F7, UP #81C784) и акцентами UI.
    public static readonly SolidColorBrush VpnBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x4F, 0xC3, 0xF7)));
    public static readonly SolidColorBrush DirectBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x81, 0xC7, 0x84)));
    public static readonly SolidColorBrush BlockBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xF8, 0x51, 0x49)));
    public static readonly SolidColorBrush UnknownBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x8B, 0x94, 0x9E)));

    public static SolidColorBrush Resolve(string? outboundTag)
    {
        return outboundTag switch
        {
            "proxy" or "warp" or "fragment" => VpnBrush,
            "direct" or "freedom" => DirectBrush,
            "block" or "blackhole" => BlockBrush,
            _ => UnknownBrush
        };
    }

    private static SolidColorBrush Freeze(SolidColorBrush b) { b.Freeze(); return b; }
}

public class OutboundTagToBrushConverter : System.Windows.Data.IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture)
    {
        return OutboundPalette.Resolve(value as string);
    }
    public object ConvertBack(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>
/// Attached property для TextBlock: получает массив Inline и заменяет им Inlines.
/// Inlines шарить между TextBlock'ами нельзя, поэтому кладутся созданные заново под строку.
/// </summary>
public static class InlineBinder
{
    public static readonly DependencyProperty InlinesProperty = DependencyProperty.RegisterAttached(
        "Inlines",
        typeof(IEnumerable<Inline>),
        typeof(InlineBinder),
        new PropertyMetadata(null, OnChanged));

    public static IEnumerable<Inline>? GetInlines(DependencyObject d) =>
        (IEnumerable<Inline>?)d.GetValue(InlinesProperty);

    public static void SetInlines(DependencyObject d, IEnumerable<Inline>? value) =>
        d.SetValue(InlinesProperty, value);

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBlock tb) return;
        tb.Inlines.Clear();
        if (e.NewValue is IEnumerable<Inline> list)
            tb.Inlines.AddRange(list);
    }
}

public class LogLine
{
    // Домен: не обязан иметь TLD, но как минимум 2 лейбла с точкой посередине.
    private static readonly Regex DomainRegex = new(
        @"\b[a-z0-9][a-z0-9_-]*(?:\.[a-z0-9][a-z0-9_-]*)+\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public string Raw { get; }
    public Inline[] Inlines { get; }

    public LogLine(string raw, IReadOnlyDictionary<string, string>? knownDomains)
    {
        Raw = raw;
        Inlines = BuildInlines(raw, knownDomains ?? new Dictionary<string, string>());
    }

    private static Inline[] BuildInlines(string raw, IReadOnlyDictionary<string, string> known)
    {
        var result = new List<Inline>();
        var matches = DomainRegex.Matches(raw);
        if (matches.Count == 0)
        {
            result.Add(new Run(raw));
            return result.ToArray();
        }

        int cursor = 0;
        foreach (Match m in matches)
        {
            if (m.Index > cursor)
                result.Add(new Run(raw.Substring(cursor, m.Index - cursor)));

            var tag = known.TryGetValue(m.Value, out var t) ? t : "";
            var brush = string.IsNullOrEmpty(tag) ? OutboundPalette.VpnBrush : OutboundPalette.Resolve(tag);
            result.Add(new Run(m.Value) { Foreground = brush, FontWeight = FontWeights.SemiBold });

            cursor = m.Index + m.Length;
        }
        if (cursor < raw.Length)
            result.Add(new Run(raw.Substring(cursor)));

        return result.ToArray();
    }
}
