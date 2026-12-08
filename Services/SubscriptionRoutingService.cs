using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json.Linq;
using VlessVPN.Models;

namespace VlessVPN.Services;

/// <summary>Подготовка проверенного комплекта правил и изолированных геобаз подписки.</summary>
public static class SubscriptionRoutingService
{
    private const string Prefix = "happ://routing/onadd/";
    private static readonly HashSet<string> KnownFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "Name", "GlobalProxy", "DomainStrategy", "DirectSites", "DirectIp", "ProxySites", "ProxyIp",
        "BlockSites", "BlockIp", "Geoipurl", "Geositeurl", "RemoteDNSType", "RemoteDNSDomain",
        "RemoteDNSIP", "DomesticDNSType", "DomesticDNSDomain", "DomesticDNSIP", "DnsHosts", "FakeDNS", "LastUpdated"
    };

    public static string SubscriptionKey(string url) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url)));

    public static ManagedRoutingProfile? GetProfile(AppSettings settings, VlessConfig server)
    {
        if (!settings.UseSubscriptionRouting || string.IsNullOrWhiteSpace(server.SourceSubscriptionUrl)) return null;
        return settings.SubscriptionRoutingProfiles.TryGetValue(SubscriptionKey(server.SourceSubscriptionUrl), out var profile) ? profile : null;
    }

    public static async Task<ManagedRoutingProfile> PrepareAsync(string header, string subscriptionUrl, string? proxy, string? assetsRoot = null, string? coreDirectory = null)
    {
        if (!header.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Неподдерживаемая команда маршрутизации подписки.");
        JObject json;
        try
        {
            var encoded = Uri.UnescapeDataString(header[Prefix.Length..]).Replace('-', '+').Replace('_', '/');
            encoded = encoded.PadRight((encoded.Length + 3) / 4 * 4, '=');
            if (encoded.Length > 256 * 1024) throw new InvalidDataException();
            json = JObject.Parse(new UTF8Encoding(false, true).GetString(Convert.FromBase64String(encoded)));
        }
        catch (Exception ex) when (ex is FormatException or DecoderFallbackException or Newtonsoft.Json.JsonException or InvalidDataException)
        { throw new InvalidDataException("Некорректный профиль маршрутизации."); }

        if (json.Properties().Any(p => !KnownFields.Contains(p.Name)))
            throw new InvalidDataException("Профиль содержит неподдерживаемые поля.");
        string StringField(string key, string fallback = "")
        {
            var token = json.GetValue(key, StringComparison.OrdinalIgnoreCase);
            if (token == null) return fallback;
            if (token.Type != JTokenType.String) throw new InvalidDataException($"Неверное поле {key}.");
            return (string)token!;
        }
        List<string> ListField(string key)
        {
            var token = json.GetValue(key, StringComparison.OrdinalIgnoreCase);
            if (token == null) return new();
            if (token is not JArray values || values.Any(v => v.Type != JTokenType.String || string.IsNullOrWhiteSpace((string?)v)))
                throw new InvalidDataException($"Неверный список {key}.");
            var result = values.Select(v => ((string)v!).Trim()).ToList();
            if (result.Count > 10000 || result.Any(v => v.Length > 2048 ||
                v.StartsWith("ext:", StringComparison.OrdinalIgnoreCase) || v.StartsWith("ext-ip:", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException($"Неподдерживаемые правила в {key}.");
            return result;
        }
        var name = StringField("Name").Trim();
        var global = StringField("GlobalProxy", "true");
        var fake = StringField("FakeDNS", "false");
        var strategy = StringField("DomainStrategy", "IPIfNonMatch");
        if (name.Length is 0 or > 200 || !string.Equals(global, "true", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(fake, "false", StringComparison.OrdinalIgnoreCase) ||
            strategy is not ("AsIs" or "IPIfNonMatch" or "IPOnDemand"))
            throw new InvalidDataException("Неподдерживаемая стратегия или режим маршрутизации.");
        var profile = new ManagedRoutingProfile
        {
            Name = name, DomainStrategy = strategy, LastUpdated = StringField("LastUpdated"),
            BlockSites = ListField("BlockSites"), BlockIp = ListField("BlockIp"),
            ProxySites = ListField("ProxySites"), ProxyIp = ListField("ProxyIp"),
            DirectSites = ListField("DirectSites"), DirectIp = ListField("DirectIp")
        };
        var coreDir = coreDirectory ?? XrayService.ResolveXrayCoreDirectory() ?? throw new InvalidOperationException("Ядро Xray не найдено.");
        var root = Path.Combine(assetsRoot ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VlessVPN", "routing"), SubscriptionKey(subscriptionUrl));
        var directory = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var sites = profile.BlockSites.Concat(profile.ProxySites).Concat(profile.DirectSites).Any(v => v.StartsWith("geosite:", StringComparison.OrdinalIgnoreCase));
            var ips = profile.BlockIp.Concat(profile.ProxyIp).Concat(profile.DirectIp).Any(v => v.StartsWith("geoip:", StringComparison.OrdinalIgnoreCase));
            await PrepareGeoFile(StringField("Geositeurl"), "geosite.dat", sites, directory);
            await PrepareGeoFile(StringField("Geoipurl"), "geoip.dat", ips, directory);
            profile.AssetDirectory = directory;
            await ValidateWithXray(profile, coreDir);
            return profile;
        }
        catch
        {
            try { Directory.Delete(directory, true); } catch { }
            throw;
        }
    }

    private static async Task PrepareGeoFile(string url, string file, bool required, string target)
    {
        if (!required) return;
        if (!ConfigurationService.TryCreateSafeSubscriptionUri(url, out var uri, out _))
            throw new InvalidDataException("Недопустимый HTTPS-адрес геобазы.");
        // Подключаемся к проверенному IP напрямую: системный прокси и DNS-подмена не
        // должны направить запрос, инициированный подпиской, в локальную сеть.
        using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false };
        handler.ConnectCallback = async (context, token) =>
        {
            var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, token);
            if (addresses.Length == 0 || addresses.Any(ConfigurationService.IsUnsafeIp))
                throw new InvalidDataException("Недопустимый адрес геобазы.");
            Exception? last = null;
            foreach (var address in addresses)
            {
                var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                try { await socket.ConnectAsync(address, context.DnsEndPoint.Port, token); return new NetworkStream(socket, ownsSocket: true); }
                catch (Exception ex) { socket.Dispose(); last = ex; }
            }
            throw new HttpRequestException("Не удалось подключиться к геобазе.", last);
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead);
        if ((int)response.StatusCode is >= 300 and < 400) throw new InvalidDataException("Перенаправление геобазы запрещено.");
        response.EnsureSuccessStatusCode();
        const int limit = 32 * 1024 * 1024;
        if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException("Геобаза слишком велика.");
        await using var input = await response.Content.ReadAsStreamAsync();
        await using var output = File.Create(Path.Combine(target, file));
        var buffer = new byte[16384]; int read; long total = 0;
        while ((read = await input.ReadAsync(buffer)) > 0)
        {
            total += read; if (total > limit) throw new InvalidDataException("Геобаза слишком велика.");
            await output.WriteAsync(buffer.AsMemory(0, read));
        }
        if (total == 0) throw new InvalidDataException("Геобаза пуста.");
    }

    public static JArray CreateRules(ManagedRoutingProfile profile, string proxyTag)
    {
        var rules = new JArray();
        void Add(List<string> values, string field, string tag)
        {
            if (values.Count > 0) rules.Add(new JObject { ["type"] = "field", [field] = new JArray(values), ["outboundTag"] = tag });
        }
        Add(profile.BlockSites, "domain", "block"); Add(profile.BlockIp, "ip", "block");
        Add(profile.ProxySites, "domain", proxyTag); Add(profile.ProxyIp, "ip", proxyTag);
        Add(profile.DirectSites, "domain", "direct"); Add(profile.DirectIp, "ip", "direct");
        return rules;
    }

    private static async Task ValidateWithXray(ManagedRoutingProfile profile, string coreDir)
    {
        var config = new JObject
        {
            ["outbounds"] = new JArray(new JObject { ["tag"] = "proxy", ["protocol"] = "freedom" }, new JObject { ["tag"] = "direct", ["protocol"] = "freedom" }, new JObject { ["tag"] = "block", ["protocol"] = "blackhole" }),
            ["routing"] = new JObject { ["domainStrategy"] = profile.DomainStrategy, ["rules"] = CreateRules(profile, "proxy") }
        };
        var path = Path.Combine(profile.AssetDirectory, "validate.json");
        await File.WriteAllTextAsync(path, config.ToString());
        try
        {
            var start = new ProcessStartInfo(Path.Combine(coreDir, "xray.exe")) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add("run"); start.ArgumentList.Add("-test"); start.ArgumentList.Add("-config"); start.ArgumentList.Add(path);
            start.Environment["XRAY_LOCATION_ASSET"] = profile.AssetDirectory;
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Не удалось запустить проверку Xray.");
            var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try { await process.WaitForExitAsync(timeout.Token); } catch (OperationCanceledException) { process.Kill(true); throw new InvalidDataException("Проверка правил Xray не завершилась вовремя."); }
            await Task.WhenAll(stdout, stderr);
            if (process.ExitCode != 0) throw new InvalidDataException("Xray не принял правила или нужная геокатегория отсутствует.");
        }
        finally { File.Delete(path); }
    }
}
