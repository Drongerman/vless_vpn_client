using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using Newtonsoft.Json.Linq;
using VlessVPN.Models;

namespace VlessVPN.Services;

/// <summary>Owns only browser-specific cores. Never changes the system proxy.</summary>
public sealed class BrowserVpnService : IDisposable
{
    private Process? _core;
    private string? _sessionDirectory;
    private int _port;
    private string? _browserPath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _disposed;
    public bool IsStarting => _gate.CurrentCount == 0;
    public bool IsRunning => _core is { HasExited: false };
    public string ServerName { get; private set; } = "";
    public string ExitIp { get; private set; } = "";
    public bool IsDirect { get; private set; }
    public BrowserLanguageProfile Language { get; private set; } = BrowserLanguageProfile.ForCountry(null, "");
    public string LanguageStatus => $"Язык: {Language.Locale} · {Language.Source}";

    public static JObject CreateConfiguration(VlessConfig? server, int port) => new()
    {
        ["log"] = new JObject { ["loglevel"] = "warning" },
        ["inbounds"] = new JArray(new JObject
        {
            ["listen"] = "127.0.0.1", ["port"] = port, ["protocol"] = "http",
            ["settings"] = new JObject()
        }),
        // Direct is an explicit session mode, never a fallback from a failed VPN.
        ["outbounds"] = new JArray(server == null
            ? new JObject { ["tag"] = "DIRECT", ["protocol"] = "freedom" }
            : XrayService.CreateOutbound(server,
                new AppSettings { EnableTlsFragment = false, EnableWarp = false }))
    };

    public static string? FindBrowser(string browser)
    {
        var relative = browser == "Microsoft Edge"
            ? @"Microsoft\Edge\Application\msedge.exe" : @"Google\Chrome\Application\chrome.exe";
        return new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86,
            Environment.SpecialFolder.LocalApplicationData }
            .Select(folder => Path.Combine(Environment.GetFolderPath(folder), relative))
            .FirstOrDefault(File.Exists);
    }

    public static IReadOnlyList<string> BrowserArguments(string profile, int port, string locale = "en-US") => new[]
    {
        "--user-data-dir=" + profile, $"--proxy-server=http://127.0.0.1:{port}",
        "--lang=" + locale,
        "--disable-quic", "--force-webrtc-ip-handling-policy=disable_non_proxied_udp",
        "--proxy-bypass-list=<-loopback>", "--disable-background-networking",
        "--disable-extensions", "--no-first-run", "--no-default-browser-check", "--new-window",
        "https://api.ipify.org", "https://www.youtube.com/"
    };

    public async Task StartAsync(VlessConfig? server, string browser)
    {
        await _gate.WaitAsync();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (IsRunning) throw new InvalidOperationException("Сначала остановите отдельное подключение браузера.");
            StopCore();
            _browserPath = FindBrowser(browser) ?? throw new InvalidOperationException($"{browser} не установлен.");
            var source = XrayService.ResolveXrayCoreDirectory()
                ?? throw new InvalidOperationException("Не найден xray-core рядом с приложением.");
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "VlessVPN", "BrowserSessions");
            _sessionDirectory = Path.Combine(root, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_sessionDirectory);
            // Different executable name protects this core from the main VPN's orphan cleanup.
            var binary = Path.Combine(_sessionDirectory, "browser-xray.exe");
            File.Copy(Path.Combine(source, "xray.exe"), binary);
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            _port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            var configPath = Path.Combine(_sessionDirectory, "config.json");
            await File.WriteAllTextAsync(configPath, CreateConfiguration(server, _port).ToString());
            var info = new ProcessStartInfo(binary)
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = source,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            info.ArgumentList.Add("-config");
            info.ArgumentList.Add(configPath);
            ObjectDisposedException.ThrowIf(_disposed, this);
            _core = Process.Start(info) ?? throw new IOException("Не удалось запустить отдельное подключение.");
            _core.OutputDataReceived += (_, _) => { };
            _core.ErrorDataReceived += (_, _) => { };
            _core.BeginOutputReadLine();
            _core.BeginErrorReadLine();
            await Task.Delay(500);
            if (!IsRunning) throw new IOException("Отдельный Xray завершился при запуске. Проверьте профиль сервера.");
            IsDirect = server == null;
            ServerName = server?.Name ?? "Без VPN — напрямую";
            await CheckAsync();
            Language = IsDirect ? BrowserLanguageProfile.ForSystemLanguage()
                : await DetectLanguageAsync(server!.Name);
            ObjectDisposedException.ThrowIf(_disposed, this);
            Language.PrepareNewProfile(Path.Combine(_sessionDirectory, "profile"));
            OpenWindow();
        }
        catch
        {
            StopCore();
            throw;
        }
        finally { _gate.Release(); }
    }

    public async Task<string> CheckAsync()
    {
        if (!IsRunning) throw new InvalidOperationException("Отдельное подключение выключено.");
        using var handler = new HttpClientHandler
        {
            UseProxy = true, Proxy = new WebProxy($"http://127.0.0.1:{_port}"), AllowAutoRedirect = false
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        var ip = (await client.GetStringAsync("https://api.ipify.org")).Trim();
        if (!IPAddress.TryParse(ip, out _)) throw new IOException("Не удалось проверить внешний IP.");
        if (!IsRunning) throw new IOException("Соединение завершилось во время проверки.");
        ExitIp = ip;
        return ip;
    }

    public void OpenWindow()
    {
        if (!IsRunning || _browserPath == null || _sessionDirectory == null)
            throw new InvalidOperationException("Отдельное подключение выключено.");
        var info = new ProcessStartInfo(_browserPath) { UseShellExecute = false };
        foreach (var argument in BrowserArguments(Path.Combine(_sessionDirectory, "profile"), _port, Language.Locale))
            info.ArgumentList.Add(argument);
        Process.Start(info)?.Dispose();
    }

    public void Stop() => StopCore();

    private async Task<BrowserLanguageProfile> DetectLanguageAsync(string serverName)
    {
        using var handler = new HttpClientHandler
        {
            UseProxy = true, Proxy = new WebProxy($"http://127.0.0.1:{_port}"), AllowAutoRedirect = false
        };
        using var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(5), MaxResponseContentBufferSize = 8192
        };
        try
        {
            var trace = await client.GetStringAsync("https://www.cloudflare.com/cdn-cgi/trace");
            var country = BrowserLanguageProfile.CountryFromTrace(trace);
            if (country != null) return BrowserLanguageProfile.ForCountry(country, "По стране выхода VPN");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { }
        return BrowserLanguageProfile.ForCountry(BrowserLanguageProfile.CountryFromName(serverName), "По названию сервера");
    }

    private void StopCore()
    {
        if (_core != null)
        {
            try { if (!_core.HasExited) { _core.Kill(); _core.WaitForExit(3000); } }
            finally { _core.Dispose(); _core = null; }
        }
        // A stopped browser retains its dead proxy; it never gets direct fallback.
        if (_sessionDirectory != null)
        {
            try { File.Delete(Path.Combine(_sessionDirectory, "config.json")); } catch (IOException) { }
            try { File.Delete(Path.Combine(_sessionDirectory, "browser-xray.exe")); } catch (IOException) { }
        }
        ExitIp = "";
        IsDirect = false;
    }

    public void Dispose() { _disposed = true; StopCore(); }
}
