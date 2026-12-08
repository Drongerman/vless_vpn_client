/*
 * DomainTrackerService.cs — отслеживает домены, идущие через xray.
 *
 * Источник: строки access-лога xray на stdout, вида
 *   2026/04/21 13:45:12.345 from 127.0.0.1:54321 accepted tcp:example.com:443 [socks -> proxy]
 * Мы регуляркой выделяем host, складываем в словарь, помечаем first/last seen.
 * Каждые 60 сек чистим entries старше 1 часа.
 *
 * Строки access-формата НЕ прокидываются в общий UI-лог — фильтруются в XrayService.
 */

using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace VlessVPN.Services;

public class DomainStat
{
    public string Host { get; init; } = "";
    public DateTime FirstSeen { get; init; }
    public DateTime LastSeen { get; set; }
    public int RequestCount { get; set; }
    public string OutboundTag { get; set; } = "";
    public string DisplayOutbound => string.IsNullOrEmpty(OutboundTag) ? "неизвестно" : OutboundTag;
}

public class DomainTrackerService
{
    // Покрываем оба формата xray:
    //   ... accepted tcp:example.com:443 [socks -> proxy]
    //   ... accepted tcp://example.com:443 [socks -> proxy]
    //   ... accepted //example.com:443 [socks -> proxy]
    // Плюс sniffed-детур (если access-лог вдруг не соберётся):
    //   ... taking detour [proxy] for [tcp:example.com:443]
    private static readonly Regex AccessLineRegex = new(
        @"\baccepted\s+(?<destination>\S+)(?:\s+\[(?<in>[^\s\]]+)\s*(?:->|>>)\s*(?<out>[^\s\]]+)\])?",
        RegexOptions.Compiled);

    private static readonly Regex DestinationRegex = new(
        @"^(?:(?:[a-z][a-z0-9+.-]*:)?//|(?:tcp|udp):)?(?<host>\[[^\]]+\]|[^:/?#]+)(?::\d+)?(?:[/?#].*)?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex DetourLineRegex = new(
        @"taking\s+detour\s+\[(?<out>[^\]]+)\]\s+for\s+\[(?:\w+:)?/{0,2}(?<host>[^:/\]]+):\d+\]",
        RegexOptions.Compiled);

    private readonly ConcurrentDictionary<string, DomainStat> _domains = new();
    private readonly TimeSpan _ttl = TimeSpan.FromHours(1);
    private readonly object _eventLock = new();

    public event EventHandler? DomainsChanged;

    public DomainTrackerService()
    {
        // Периодически подчищаем просроченное.
        _ = Task.Run(async () =>
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(60)).ConfigureAwait(false);
                if (PruneExpired() > 0)
                    RaiseChanged();
            }
        });
    }

    /// <summary>
    /// Пробует разобрать строку как access-запись xray. Возвращает true, если это access-строка
    /// (и тогда её НЕ нужно показывать в общем логе), иначе false.
    /// </summary>
    public bool TryProcessLogLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return false;

        // Пробуем access-формат, если не совпало — детур (info-loglevel fallback).
        string host = "";
        string outTag = "";
        var m = AccessLineRegex.Match(line);
        if (m.Success)
        {
            var destination = DestinationRegex.Match(m.Groups["destination"].Value);
            if (!destination.Success) return true;
            host = destination.Groups["host"].Value.Trim('[', ']');
            if (m.Groups["out"].Success) outTag = m.Groups["out"].Value;
        }
        else
        {
            m = DetourLineRegex.Match(line);
            if (!m.Success) return false;
            host = m.Groups["host"].Value;
            outTag = m.Groups["out"].Value;
        }

        if (string.IsNullOrEmpty(host)) return true;
        if (IsBareIp(host)) return true;  // bare IP пропускаем — нам нужны домены

        var now = DateTime.Now;
        _domains.AddOrUpdate(host,
            _ => new DomainStat { Host = host, FirstSeen = now, LastSeen = now, RequestCount = 1, OutboundTag = outTag },
            (_, existing) =>
            {
                existing.LastSeen = now;
                existing.RequestCount++;
                existing.OutboundTag = outTag;
                return existing;
            });

        RaiseChanged();
        return true;
    }

    public IReadOnlyCollection<DomainStat> Snapshot()
    {
        return _domains.Values.ToArray();
    }

    public int UniqueCount => _domains.Count;

    public void Clear()
    {
        _domains.Clear();
        RaiseChanged();
    }

    private int PruneExpired()
    {
        var cutoff = DateTime.Now - _ttl;
        var removed = 0;
        foreach (var kv in _domains)
        {
            if (kv.Value.LastSeen < cutoff && _domains.TryRemove(kv.Key, out _))
                removed++;
        }
        return removed;
    }

    private void RaiseChanged()
    {
        EventHandler? handler;
        lock (_eventLock) handler = DomainsChanged;
        handler?.Invoke(this, EventArgs.Empty);
    }

    private static bool IsBareIp(string host)
    {
        return System.Net.IPAddress.TryParse(host, out _);
    }
}
