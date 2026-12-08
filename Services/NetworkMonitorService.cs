/*
 * NetworkMonitorService.cs — опрашивает xray api statsquery и считает скорость.
 *
 * Раз в секунду вызываем:
 *   xray.exe api statsquery --server=127.0.0.1:10085
 * Парсим JSON, выцепляем counters вида "outbound>>>proxy>>>traffic>>>uplink" и downlink,
 * суммируем по всем non-direct outbound (proxy+warp+fragment), считаем delta к прошлому опросу.
 *
 * История last-60s хранится в круговых буферах UplinkBps / DownlinkBps для графика.
 */

using System.Diagnostics;
using System.IO;
using Newtonsoft.Json.Linq;

namespace VlessVPN.Services;

public class NetworkSpeedPoint
{
    public DateTime Timestamp { get; init; }
    public double UplinkBps { get; init; }
    public double DownlinkBps { get; init; }
}

public class NetworkMonitorService
{
    private const int WindowSeconds = 60;

    private readonly string _xrayExePath;
    private readonly int _apiPort;

    private long _prevUplink;
    private long _prevDownlink;
    private DateTime _prevTs;

    private readonly Queue<NetworkSpeedPoint> _history = new();
    private readonly object _historyLock = new();

    private CancellationTokenSource? _cts;

    public long TotalUplinkBytes { get; private set; }
    public long TotalDownlinkBytes { get; private set; }
    public double CurrentUplinkBps { get; private set; }
    public double CurrentDownlinkBps { get; private set; }

    public event EventHandler? Updated;

    public NetworkMonitorService(string xrayExePath, int apiPort)
    {
        _xrayExePath = xrayExePath;
        _apiPort = apiPort;
    }

    public void Start()
    {
        Stop();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _ = Task.Run(async () =>
        {
            // Первая итерация — без вычисления скорости (только инициализация baseline).
            _prevTs = DateTime.Now;
            while (!ct.IsCancellationRequested)
            {
                try { await PollOnce().ConfigureAwait(false); }
                catch { /* глотаем, чтобы мониторинг не падал */ }
                try { await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }, ct);
    }

    public void Stop()
    {
        _cts?.Cancel();
        _cts = null;
        lock (_historyLock) _history.Clear();
        _prevUplink = 0;
        _prevDownlink = 0;
        CurrentUplinkBps = 0;
        CurrentDownlinkBps = 0;
        TotalUplinkBytes = 0;
        TotalDownlinkBytes = 0;
        Updated?.Invoke(this, EventArgs.Empty);
    }

    public IReadOnlyList<NetworkSpeedPoint> GetHistory()
    {
        lock (_historyLock) return _history.ToArray();
    }

    private async Task PollOnce()
    {
        var psi = new ProcessStartInfo
        {
            FileName = _xrayExePath,
            Arguments = $"api statsquery --server=127.0.0.1:{_apiPort}",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(_xrayExePath) ?? ""
        };

        using var proc = Process.Start(psi);
        if (proc == null) return;
        var stdout = await proc.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
        await proc.WaitForExitAsync().ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(stdout)) return;

        var json = JObject.Parse(stdout);
        var stat = json["stat"] as JArray;
        if (stat == null) return;

        long uplinkTotal = 0;
        long downlinkTotal = 0;
        foreach (var item in stat)
        {
            var name = item["name"]?.ToString() ?? "";
            if (!name.StartsWith("outbound>>>")) continue;
            // Исключаем direct/block — считаем только VPN-трафик (proxy/warp/fragment).
            if (name.Contains(">>>direct>>>") || name.Contains(">>>block>>>") || name.Contains(">>>api>>>"))
                continue;

            if (!long.TryParse(item["value"]?.ToString() ?? "0", out var value))
                continue;

            if (name.EndsWith(">>>uplink")) uplinkTotal += value;
            else if (name.EndsWith(">>>downlink")) downlinkTotal += value;
        }

        var now = DateTime.Now;
        var dt = (now - _prevTs).TotalSeconds;
        if (dt <= 0) dt = 1;

        // Xray-stats counters монотонно растут — считаем delta к прошлому опросу.
        var upDelta = Math.Max(0, uplinkTotal - _prevUplink);
        var downDelta = Math.Max(0, downlinkTotal - _prevDownlink);
        CurrentUplinkBps = _prevUplink == 0 ? 0 : upDelta / dt;
        CurrentDownlinkBps = _prevDownlink == 0 ? 0 : downDelta / dt;
        TotalUplinkBytes = uplinkTotal;
        TotalDownlinkBytes = downlinkTotal;

        _prevUplink = uplinkTotal;
        _prevDownlink = downlinkTotal;
        _prevTs = now;

        lock (_historyLock)
        {
            _history.Enqueue(new NetworkSpeedPoint
            {
                Timestamp = now,
                UplinkBps = CurrentUplinkBps,
                DownlinkBps = CurrentDownlinkBps
            });
            while (_history.Count > WindowSeconds) _history.Dequeue();
        }

        Updated?.Invoke(this, EventArgs.Empty);
    }
}
