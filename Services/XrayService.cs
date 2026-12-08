/*
 * XrayService.cs - Сервис управления Xray-core
 * 
 * БЕЗОПАСНОСТЬ:
 * - Запускает xray.exe как дочерний процесс (не как службу Windows)
 * - Процесс автоматически завершается при закрытии приложения
 * - Изменяет только настройки прокси в реестре (HKCU - только для текущего пользователя)
 * - Все изменения реестра откатываются при отключении VPN
 * 
 * ЧТО ДЕЛАЕТ:
 * 1. Генерирует конфигурацию JSON для Xray
 * 2. Запускает процесс xray.exe с этой конфигурацией
 * 3. Опционально устанавливает системный прокси Windows
 * 4. При отключении - останавливает процесс и очищает прокси
 */

using System.Diagnostics;
using System.IO;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VlessVPN.Models;

namespace VlessVPN.Services;

public class XrayService
{
    // Процесс xray.exe - хранится для последующего завершения
    private Process? _xrayProcess;
    
    // Кэш последнего найденного xray.exe (для KillOrphan)
    private string? _lastResolvedXrayPath;
    
    // Путь к временному файлу конфигурации
    private readonly string _configPath;
    
    // Сервис настроек для получения портов и опций
    private readonly ConfigurationService _configService;
    public ConfigurationService Configuration => _configService;

    /// <summary>Сериализация Start/Stop — иначе два параллельных Connect дают два xray на одном порту.</summary>
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);

    // События для уведомления UI о статусе
    public event EventHandler<string>? OutputReceived;      // Логи от xray (без access-строк)
    public event EventHandler<ConnectionState>? StateChanged; // Изменение состояния

    public ConnectionState CurrentState { get; private set; } = ConnectionState.Disconnected;

    /// <summary>Сервис отслеживания доменов (парсит access-строки stdout).</summary>
    public DomainTrackerService DomainTracker { get; }

    /// <summary>Сервис мониторинга трафика (опрашивает xray api statsquery).</summary>
    public NetworkMonitorService? NetworkMonitor { get; private set; }

    public XrayService()
    {
        _configService = new ConfigurationService();

        // Конфигурация сохраняется в AppData (не требует прав администратора)
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var configDir = Path.Combine(appData, "VlessVPN");
        Directory.CreateDirectory(configDir);
        _configPath = Path.Combine(configDir, "xray-config.json");

        DomainTracker = new DomainTrackerService();
    }

    /// <summary>
    /// Путь к каталогу xray-core (содержит xray.exe + geosite.dat + geoip.dat) либо null.
    /// Используется сервисами-читателями geosite.dat без доступа к внутренним методам.
    /// </summary>
    public static string? ResolveXrayCoreDirectory()
    {
        // Повторяем логику EnumerateXrayCandidatePaths, но возвращаем директорию,
        // где лежит xray.exe (rawly: Path.GetDirectoryName кандидата).
        var appDir = GetAppContentDirectory();
        var baseDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var appDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "VlessVPN", "xray-core");

        foreach (var dir in new[] { Path.Combine(appDir, "xray-core"), Path.Combine(baseDir, "xray-core"), appDataDir })
        {
            if (Directory.Exists(dir) && File.Exists(Path.Combine(dir, "xray.exe")))
                return dir;
        }
        return null;
    }

    /// <summary>
    /// Каталог, где лежит xray-core рядом с приложением (для publish single-file — папка .exe, не temp).
    /// </summary>
    private static string GetAppContentDirectory()
    {
        var baseDir = AppDomain.CurrentDomain.BaseDirectory;
        try
        {
            var proc = Environment.ProcessPath;
            if (string.IsNullOrEmpty(proc))
                return baseDir;

            var procDir = Path.GetDirectoryName(proc);
            if (string.IsNullOrEmpty(procDir))
                return baseDir;

            if (string.Equals(Path.GetFileName(proc), "dotnet.exe", StringComparison.OrdinalIgnoreCase))
                return baseDir;

            return procDir;
        }
        catch
        {
            return baseDir;
        }
    }

    /// <summary>Возможные расположения xray.exe (первый существующий выбирается при подключении).</summary>
    private IEnumerable<string> EnumerateXrayCandidatePaths()
    {
        var appDir = GetAppContentDirectory();
        var baseDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var appDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "VlessVPN", "xray-core", "xray.exe");

        yield return Path.Combine(appDir, "xray-core", "xray.exe");
        yield return Path.Combine(baseDir, "xray-core", "xray.exe");
        yield return appDataDir;
    }

    private string? ResolveXrayPath()
    {
        foreach (var p in EnumerateXrayCandidatePaths())
        {
            if (File.Exists(p))
                return p;
        }

        return null;
    }

    /// <summary>
    /// Запускает VPN подключение
    /// </summary>
    /// <param name="config">Конфигурация сервера VLESS</param>
    /// <returns>true если подключение успешно</returns>
    public async Task<bool> StartXray(VlessConfig config)
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            // Всегда освобождаем порты: «осиротевший» xray после сбоя, мёртвый Process без Dispose, гонка двух Connect
            await PrepareForFreshXrayStartAsync().ConfigureAwait(false);

            SetState(ConnectionState.Connecting);

            // ШАГ 1: Генерируем JSON конфигурацию для Xray
            var managedProfile = SubscriptionRoutingService.GetProfile(_configService.Settings, config);
            if (_configService.Settings.UseSubscriptionRouting && managedProfile == null)
                throw new InvalidOperationException("Для выбранного сервера нет проверенных правил подписки. Обновите подписку или выберите локальные правила.");
            var xrayConfig = GenerateXrayConfig(config, _configService.Settings);
            await File.WriteAllTextAsync(_configPath, xrayConfig).ConfigureAwait(false);

            // ШАГ 2: Проверяем наличие xray.exe (рядом с .exe, в BaseDirectory или в %AppData%\VlessVPN\xray-core\)
            var xrayPath = ResolveXrayPath();
            if (xrayPath == null)
            {
                OutputReceived?.Invoke(this, "Error: xray.exe not found. Checked paths:");
                foreach (var p in EnumerateXrayCandidatePaths())
                    OutputReceived?.Invoke(this, $"  - {p}");
                OutputReceived?.Invoke(this, "Download Windows x64 zip from: https://github.com/XTLS/Xray-core/releases");
                OutputReceived?.Invoke(this, "Extract xray.exe into .\\xray-core\\ next to VlessVPN.exe or into %AppData%\\VlessVPN\\xray-core\\");
                SetState(ConnectionState.Error);
                return false;
            }

            _lastResolvedXrayPath = xrayPath;

            // ШАГ 3: Запускаем процесс xray.exe
            _xrayProcess = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = xrayPath,
                    Arguments = $"run -config \"{_configPath}\"",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    WorkingDirectory = Path.GetDirectoryName(xrayPath)
                },
                EnableRaisingEvents = true
            };
            if (managedProfile != null)
                _xrayProcess.StartInfo.Environment["XRAY_LOCATION_ASSET"] = managedProfile.AssetDirectory;

            _xrayProcess.OutputDataReceived += (s, e) =>
            {
                if (string.IsNullOrEmpty(e.Data)) return;

                // Access-строки ("accepted tcp:host:port ...") идут в DomainTracker
                // и НЕ попадают в UI-лог (иначе он зафлудится при включённом info-loglevel).
                if (DomainTracker.TryProcessLogLine(e.Data))
                    return;

                OutputReceived?.Invoke(this, e.Data);
                if (e.Data.Contains("started") || e.Data.Contains("listening"))
                    SetState(ConnectionState.Connected);
            };

            _xrayProcess.ErrorDataReceived += (s, e) =>
            {
                if (!string.IsNullOrEmpty(e.Data))
                    OutputReceived?.Invoke(this, $"[ERROR] {e.Data}");
            };

            _xrayProcess.Exited += (s, e) =>
            {
                if (CurrentState != ConnectionState.Disconnecting)
                {
                    // Kill switch: сбрасываем системный прокси при неожиданном завершении xray
                    ClearSystemProxy();
                    SetState(ConnectionState.Error);
                    OutputReceived?.Invoke(this, "Xray process terminated unexpectedly. System proxy cleared.");
                }
            };

            _xrayProcess.Start();
            ChildProcessJob.TryAssign(_xrayProcess);
            _xrayProcess.BeginOutputReadLine();
            _xrayProcess.BeginErrorReadLine();
        }
        catch (Exception ex)
        {
            await DisposeXrayProcessAsync().ConfigureAwait(false);
            KillOrphanXrayByOurExecutable();
            OutputReceived?.Invoke(this, $"Error starting Xray: {ex.Message}");
            SetState(ConnectionState.Error);
            return false;
        }
        finally
        {
            _lifecycleLock.Release();
        }

        // Без удержания lock: иначе «Отключить» ждёт весь Delay; Stop может прервать ожидание и убить процесс
        await Task.Delay(2000).ConfigureAwait(false);

        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_xrayProcess == null || _xrayProcess.HasExited)
            {
                await DisposeXrayProcessAsync().ConfigureAwait(false);
                KillOrphanXrayByOurExecutable();
                SetState(ConnectionState.Error);
                return false;
            }

            if (_configService.Settings.EnableSystemProxy)
                SetSystemProxy(_configService.Settings.HttpPort);

            // Старт мониторинга скорости — через xray api statsquery раз в секунду.
            if (_lastResolvedXrayPath != null)
            {
                NetworkMonitor = new NetworkMonitorService(_lastResolvedXrayPath, ApiPort);
                NetworkMonitor.Start();
            }

            SetState(ConnectionState.Connected);
            OutputReceived?.Invoke(this, $"Connected to {config.Name} ({config.Address}:{config.Port})");
            return true;
        }
        catch (Exception ex)
        {
            await DisposeXrayProcessAsync().ConfigureAwait(false);
            KillOrphanXrayByOurExecutable();
            OutputReceived?.Invoke(this, $"Error starting Xray: {ex.Message}");
            SetState(ConnectionState.Error);
            return false;
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    /// <summary>
    /// Останавливает VPN (синхронная версия для App.OnExit)
    /// </summary>
    public void StopXray()
    {
        StopXrayAsync().GetAwaiter().GetResult();
    }

    /// <summary>
    /// Останавливает VPN подключение
    /// ВАЖНО: Обязательно вызывается при закрытии приложения
    /// </summary>
    public async Task StopXrayAsync()
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopXrayCoreAsync(notifyDisconnect: true).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    /// <summary>Перед новым запуском: без сообщения «Disconnected» в логе (тихая зачистка).</summary>
    private async Task PrepareForFreshXrayStartAsync()
    {
        await StopXrayCoreAsync(notifyDisconnect: false).ConfigureAwait(false);
        // Сокет может отпустить порт не мгновенно после Kill
        await Task.Delay(150).ConfigureAwait(false);
    }

    /// <summary>Остановка процесса и сброс прокси. notifyDisconnect — обновление UI/лог при ручном отключении.</summary>
    private async Task StopXrayCoreAsync(bool notifyDisconnect)
    {
        if (notifyDisconnect)
            SetState(ConnectionState.Disconnecting);

        NetworkMonitor?.Stop();
        NetworkMonitor = null;

        ClearSystemProxy();
        await DisposeXrayProcessAsync().ConfigureAwait(false);
        KillOrphanXrayByOurExecutable();

        // Удаляем временный конфиг (содержит UUID, адреса серверов)
        try { if (File.Exists(_configPath)) File.Delete(_configPath); }
        catch { /* best effort */ }

        if (notifyDisconnect)
        {
            SetState(ConnectionState.Disconnected);
            OutputReceived?.Invoke(this, "Disconnected");
        }
    }

    /// <summary>Синхронный WaitForExit: из UI-потока в OnExit async-продолжение с захватом Dispatcher давало взаимную блокировку и «зависший» xray.</summary>
    private Task DisposeXrayProcessAsync()
    {
        if (_xrayProcess == null)
            return Task.CompletedTask;

        var p = _xrayProcess;
        _xrayProcess = null;

        try
        {
            if (!p.HasExited)
            {
                try
                {
                    p.Kill(entireProcessTree: true);
                }
                catch (Exception ex)
                {
                    OutputReceived?.Invoke(this, $"Error stopping Xray: {ex.Message}");
                }
            }

            try
            {
                p.WaitForExit(15000);
            }
            catch (Exception ex)
            {
                OutputReceived?.Invoke(this, $"Error waiting for Xray exit: {ex.Message}");
            }
        }
        finally
        {
            p.Dispose();
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Завершает любые xray.exe, которые могут конфликтовать:
    /// 1) Сначала по совпадению пути (наш бинарник из любого известного расположения)
    /// 2) Затем любые xray.exe, слушающие наши порты (fallback — ловит сирот от старых версий из другой папки)
    /// </summary>
    private void KillOrphanXrayByOurExecutable()
    {
        var ourPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in EnumerateXrayCandidatePaths())
            ourPaths.Add(Path.GetFullPath(p));
        if (_lastResolvedXrayPath != null)
            ourPaths.Add(Path.GetFullPath(_lastResolvedXrayPath));

        try
        {
            foreach (var proc in Process.GetProcessesByName("xray"))
            {
                try
                {
                    string? path = null;
                    try
                    {
                        path = proc.MainModule?.FileName;
                    }
                    catch
                    {
                        // Нет доступа к MainModule — пропускаем проверку по пути,
                        // но ниже попробуем убить по порту если нужно
                    }

                    if (path != null)
                    {
                        var full = Path.GetFullPath(path);
                        if (ourPaths.Contains(full) && !proc.HasExited)
                        {
                            proc.Kill(entireProcessTree: true);
                            proc.WaitForExit(5000);
                        }
                    }
                }
                catch
                {
                    // ignore
                }
                finally
                {
                    proc.Dispose();
                }
            }
        }
        catch
        {
            // ignore
        }

        // Fallback: убиваем xray.exe, занимающий наши порты (ловит сирот из другой папки/версии)
        KillXrayOnOurPorts();
    }

    /// <summary>
    /// Fallback: если наши порты всё ещё заняты после path-based kill,
    /// убиваем все оставшиеся xray.exe (сироты от старых версий / другого пути).
    /// </summary>
    private void KillXrayOnOurPorts()
    {
        // Проверяем, заняты ли наши порты
        if (!IsPortInUse(_configService.Settings.LocalPort) &&
            !IsPortInUse(_configService.Settings.HttpPort))
            return;

        try
        {
            foreach (var proc in Process.GetProcessesByName("xray"))
            {
                try
                {
                    if (!proc.HasExited)
                    {
                        proc.Kill(entireProcessTree: true);
                        proc.WaitForExit(3000);
                        OutputReceived?.Invoke(this, $"Killed orphan xray.exe (PID {proc.Id}) blocking our ports");
                    }
                }
                catch
                {
                    // ignore
                }
                finally
                {
                    proc.Dispose();
                }
            }
        }
        catch
        {
            // ignore
        }
    }

    private static bool IsPortInUse(int port)
    {
        try
        {
            using var listener = new System.Net.Sockets.TcpListener(
                System.Net.IPAddress.Loopback, port);
            listener.Start();
            listener.Stop();
            return false; // Порт свободен
        }
        catch (System.Net.Sockets.SocketException)
        {
            return true; // Порт занят
        }
    }

    private void SetState(ConnectionState state)
    {
        CurrentState = state;
        try
        {
            StateChanged?.Invoke(this, state);
        }
        catch
        {
            // При выходе из приложения подписчики могут дергать уже закрывающийся Dispatcher
        }
    }

    /// <summary>
    /// Генерирует JSON конфигурацию для Xray-core
    /// Формат: https://xtls.github.io/en/config/
    /// </summary>
    /// <summary>Порт Xray gRPC API (stats). Локальный loopback, не торчит наружу.</summary>
    public const int ApiPort = 10085;

    private string GenerateXrayConfig(VlessConfig config, AppSettings settings)
    {
        var managed = SubscriptionRoutingService.GetProfile(settings, config);
        var xrayConfig = new JObject
        {
            // Логирование: access — на stdout (отдельная категория от loglevel),
            // loglevel — warning (без info-флуда). В stdout попадают ТОЛЬКО access-строки
            // вида "accepted tcp:host:port [in -> out]" — их ловит DomainTracker.
            ["log"] = new JObject
            {
                ["loglevel"] = "warning",
                ["access"] = ""           // пустая строка = stdout
            },

            // API для сбора статистики трафика (uplink/downlink по outbound).
            ["api"] = new JObject
            {
                ["tag"] = "api",
                ["services"] = new JArray { "StatsService" }
            },
            ["stats"] = new JObject(),
            ["policy"] = new JObject
            {
                ["system"] = new JObject
                {
                    ["statsInboundUplink"] = true,
                    ["statsInboundDownlink"] = true,
                    ["statsOutboundUplink"] = true,
                    ["statsOutboundDownlink"] = true
                }
            },

            // INBOUNDS - локальные точки входа (куда подключаются программы на вашем ПК)
            ["inbounds"] = new JArray
            {
                // SOCKS5 прокси (используется большинством программ)
                new JObject
                {
                    ["tag"] = "socks",
                    ["port"] = settings.LocalPort,    // По умолчанию 10808
                    ["listen"] = "127.0.0.1",         // ТОЛЬКО локальный доступ
                    ["protocol"] = "socks",
                    ["settings"] = new JObject
                    {
                        ["auth"] = "noauth",          // Без пароля (безопасно, т.к. только localhost)
                        ["udp"] = true                // Поддержка UDP (для игр, видео и т.д.)
                    },
                    ["sniffing"] = new JObject
                    {
                        ["enabled"] = true,
                        ["destOverride"] = new JArray { "http", "tls" }  // Определение типа трафика
                    }
                },
                // HTTP прокси (для браузеров и curl)
                new JObject
                {
                    ["tag"] = "http",
                    ["port"] = settings.HttpPort,     // По умолчанию 10809
                    ["listen"] = "127.0.0.1",         // ТОЛЬКО локальный доступ
                    ["protocol"] = "http",
                    ["settings"] = new JObject
                    {
                        ["allowTransparent"] = false
                    }
                },
                // API-inbound — gRPC-endpoint для xray api statsquery. НЕ слушает извне.
                new JObject
                {
                    ["tag"] = "api",
                    ["port"] = ApiPort,
                    ["listen"] = "127.0.0.1",
                    ["protocol"] = "dokodemo-door",
                    ["settings"] = new JObject
                    {
                        ["address"] = "127.0.0.1"
                    }
                }
            },

            // OUTBOUNDS - куда отправляется трафик
            ["outbounds"] = new JArray
            {
                CreateOutbound(config, settings),      // Основной: через VPN сервер
                new JObject                           // Прямой: напрямую (для локальных адресов)
                {
                    ["tag"] = "direct",
                    ["protocol"] = "freedom"
                },
                new JObject                           // Блокировка (не используется по умолчанию)
                {
                    ["tag"] = "block",
                    ["protocol"] = "blackhole"
                }
            },

            // ROUTING - правила маршрутизации
            ["routing"] = new JObject
            {
                ["domainStrategy"] = managed?.DomainStrategy ?? "IPIfNonMatch",
                ["rules"] = CreateRoutingRules(settings, managed)
            }
        };

        // TLS Fragment (Anti-DPI) — фрагментация ClientHello для обхода DPI
        if (settings.EnableTlsFragment)
        {
            ((JArray)xrayConfig["outbounds"]!).Add(new JObject
            {
                ["tag"] = "fragment",
                ["protocol"] = "freedom",
                ["settings"] = new JObject
                {
                    ["fragment"] = new JObject
                    {
                        ["packets"] = "tlshello",
                        ["length"] = settings.TlsFragmentLength,
                        ["interval"] = settings.TlsFragmentInterval
                    }
                }
            });
        }

        // WARP (Cloudflare WireGuard) — цепочка VLESS → WARP → Интернет
        if (settings.EnableWarp && !string.IsNullOrWhiteSpace(settings.WarpPrivateKey))
        {
            var warpAddresses = new JArray();
            if (!string.IsNullOrWhiteSpace(settings.WarpAddressV4))
                warpAddresses.Add(settings.WarpAddressV4);
            if (!string.IsNullOrWhiteSpace(settings.WarpAddressV6))
                warpAddresses.Add(settings.WarpAddressV6);

            var warpOutbound = new JObject
            {
                ["tag"] = "warp",
                ["protocol"] = "wireguard",
                ["settings"] = new JObject
                {
                    ["secretKey"] = settings.WarpPrivateKey,
                    ["address"] = warpAddresses,
                    ["peers"] = new JArray
                    {
                        new JObject
                        {
                            ["publicKey"] = "bmXOC+F1FxEMF9dyiK2H5/1SUtzH0JuVo51h2wPfgyo=",
                            ["allowedIPs"] = new JArray { "0.0.0.0/0", "::/0" },
                            ["endpoint"] = settings.WarpEndpoint
                        }
                    },
                    ["mtu"] = 1280
                },
                // Цепочка: WARP проксирует через VLESS outbound
                ["proxySettings"] = new JObject { ["tag"] = "proxy" }
            };

            // Парсим reserved bytes если указаны
            if (!string.IsNullOrWhiteSpace(settings.WarpReserved))
            {
                var parts = settings.WarpReserved.Split(',');
                if (parts.Length == 3 && parts.All(p => int.TryParse(p.Trim(), out _)))
                {
                    warpOutbound["settings"]!["reserved"] = new JArray(
                        parts.Select(p => (object)int.Parse(p.Trim())).ToArray());
                }
            }

            // WARP на позицию 0 — дефолтный маршрут
            ((JArray)xrayConfig["outbounds"]!).Insert(0, warpOutbound);
        }

        // DNS over HTTPS (Cloudflare 1.1.1.1) — шифрование DNS-запросов
        if (settings.UseCloudflareDns)
        {
            xrayConfig["dns"] = new JObject
            {
                ["servers"] = new JArray
                {
                    "https://1.1.1.1/dns-query",
                    "https://1.0.0.1/dns-query"
                }
            };
        }

        return JsonConvert.SerializeObject(xrayConfig, Formatting.Indented);
    }

    /// <summary>
    /// Создаёт правила маршрутизации с учётом списка обхода прокси
    /// </summary>
    private JArray CreateRoutingRules(AppSettings settings, ManagedRoutingProfile? managed = null)
    {
        var rules = new JArray();

        // API inbound → outboundTag "api" (обязательное правило первым, иначе gRPC api не работает).
        rules.Add(new JObject
        {
            ["type"] = "field",
            ["inboundTag"] = new JArray { "api" },
            ["outboundTag"] = "api"
        });

        // Определяем тег outbound для VPN трафика:
        // если WARP включён, дефолтный маршрут — "warp" (позиция 0), иначе "proxy"
        var proxyTag = (settings.EnableWarp && !string.IsNullOrWhiteSpace(settings.WarpPrivateKey))
            ? "warp" : "proxy";

        if (managed != null)
        {
            foreach (var rule in SubscriptionRoutingService.CreateRules(managed, proxyTag)) rules.Add(rule);
            return rules;
        }

        // === FORCE PROXY: домены, которые ВСЕГДА идут через VPN ===
        // Проверяются ДО bypass-правил — первое совпадение побеждает.
        // Решает проблему: domain:.ru ловит google.ru, geoip:ru ловит Google CDN в России.
        if (settings.EnableForceProxy && settings.ForceProxyDomains.Count > 0)
        {
            var forceProxyDomains = new JArray();
            foreach (var rule in settings.ForceProxyDomains)
            {
                if (string.IsNullOrWhiteSpace(rule) || rule.StartsWith("geoip:"))
                    continue;

                if (rule.StartsWith("domain:") || rule.StartsWith("full:") ||
                    rule.StartsWith("regexp:") || rule.StartsWith("geosite:"))
                    forceProxyDomains.Add(rule);
                else
                    forceProxyDomains.Add($"domain:{rule}");
            }

            if (forceProxyDomains.Count > 0)
            {
                rules.Add(new JObject
                {
                    ["type"] = "field",
                    ["domain"] = forceProxyDomains,
                    ["outboundTag"] = proxyTag
                });
            }
        }

        // === BYPASS: домены, которые идут напрямую (мимо VPN) ===
        if (settings.EnableBypass && settings.BypassDomains.Count > 0)
        {
            // Разделяем домены и IP-правила
            var domains = new JArray();
            var ips = new JArray();

            foreach (var rule in settings.BypassDomains)
            {
                if (rule.StartsWith("geoip:") || rule.StartsWith("geosite:"))
                {
                    // Специальные правила GeoIP/GeoSite
                    if (rule.StartsWith("geoip:"))
                        ips.Add(rule);
                    else
                        domains.Add(rule);
                }
                else if (rule.StartsWith("domain:"))
                {
                    // domain:example.com - точное совпадение домена и поддоменов
                    domains.Add(rule);
                }
                else if (rule.StartsWith("full:"))
                {
                    // full:example.com - только точное совпадение
                    domains.Add(rule);
                }
                else if (rule.StartsWith("regexp:"))
                {
                    // regexp:.*\.ru$ - регулярное выражение
                    domains.Add(rule);
                }
                else if (IsIpOrCidr(rule))
                {
                    // Голый IP-адрес или CIDR-диапазон (8.8.8.8, 192.168.0.0/16, ::1) → в поле "ip"
                    ips.Add(rule);
                }
                else
                {
                    // Простой домен - добавляем как domain:
                    domains.Add($"domain:{rule}");
                }
            }

            // Правило для доменов
            if (domains.Count > 0)
            {
                rules.Add(new JObject
                {
                    ["type"] = "field",
                    ["domain"] = domains,
                    ["outboundTag"] = "direct"
                });
            }

            // Правило для IP-адресов
            if (ips.Count > 0)
            {
                rules.Add(new JObject
                {
                    ["type"] = "field",
                    ["ip"] = ips,
                    ["outboundTag"] = "direct"
                });
            }
        }
        else
        {
            // Если обход отключён - только локальные адреса напрямую
            rules.Add(new JObject
            {
                ["type"] = "field",
                ["ip"] = new JArray { "geoip:private" },
                ["outboundTag"] = "direct"
            });
        }

        return rules;
    }

    /// <summary>
    /// Проверяет, является ли строка голым IP-адресом (IPv4/IPv6) или CIDR-диапазоном.
    /// Нужно, чтобы такие правила bypass попадали в поле "ip" Xray, а не в "domain"
    /// (где сравнение идёт по имени хоста и совпадения с IP никогда не будет).
    /// </summary>
    private static bool IsIpOrCidr(string value)
    {
        var slash = value.IndexOf('/');
        var host = slash >= 0 ? value.Substring(0, slash) : value;
        if (!System.Net.IPAddress.TryParse(host, out _))
            return false;
        if (slash < 0)
            return true;
        // CIDR: префикс — целое число (0..128 покрывает и IPv4, и IPv6; точную верхнюю границу валидирует сам Xray)
        var prefix = value.Substring(slash + 1);
        return int.TryParse(prefix, out var bits) && bits >= 0 && bits <= 128;
    }

    /// <summary>
    /// Создаёт конфигурацию исходящего подключения VLESS
    /// </summary>
    internal static JObject CreateOutbound(VlessConfig config, AppSettings settings)
    {
        var outbound = new JObject
        {
            ["tag"] = "proxy",
            ["protocol"] = "vless",
            ["settings"] = new JObject
            {
                ["vnext"] = new JArray
                {
                    new JObject
                    {
                        ["address"] = config.Address,     // Адрес VPN сервера
                        ["port"] = config.Port,           // Порт VPN сервера
                        ["users"] = new JArray
                        {
                            new JObject
                            {
                                ["id"] = config.UserId,   // UUID пользователя
                                ["encryption"] = config.Encryption,
                                ["flow"] = config.Flow    // Тип шифрования (xtls-rprx-vision и т.д.)
                            }
                        }
                    }
                }
            }
        };

        // Настройки транспорта
        var streamSettings = new JObject
        {
            ["network"] = config.Network  // tcp, ws, grpc, и т.д.
        };

        // Настройки безопасности (TLS или Reality)
        if (config.Security == "tls")
        {
            streamSettings["security"] = "tls";
            streamSettings["tlsSettings"] = new JObject
            {
                ["serverName"] = string.IsNullOrEmpty(config.Sni) ? config.Address : config.Sni,
                ["fingerprint"] = config.Fingerprint,     // Имитация браузера
                ["allowInsecure"] = config.AllowInsecure  // Разрешить невалидные сертификаты
            };
            
            if (!string.IsNullOrEmpty(config.Alpn))
            {
                streamSettings["tlsSettings"]!["alpn"] = new JArray(config.Alpn.Split(','));
            }
        }
        else if (config.Security == "reality")
        {
            // Reality - новый протокол маскировки
            streamSettings["security"] = "reality";
            streamSettings["realitySettings"] = new JObject
            {
                ["serverName"] = string.IsNullOrEmpty(config.Sni) ? config.Address : config.Sni,
                ["fingerprint"] = config.Fingerprint,
                ["publicKey"] = config.PublicKey,
                ["shortId"] = config.ShortId,
                ["spiderX"] = config.SpiderX
            };
        }

        // Настройки для разных типов транспорта
        switch (config.Network)
        {
            case "xhttp":
                var xhttpSettings = new JObject
                {
                    ["path"] = config.XhttpPath,
                    ["host"] = config.XhttpHost,
                    ["mode"] = config.XhttpMode
                };
                if (!string.IsNullOrWhiteSpace(config.XhttpExtra))
                {
                    var extra = JObject.Parse(config.XhttpExtra);
                    // Xray 26.10.31 applies its rotation defaults only when the entire
                    // xmux block is empty. A feed containing just maxConnections: 1
                    // otherwise disables age/request limits. Fill omissions only;
                    // explicit values (including 0) remain authoritative.
                    if (extra["xmux"] is JObject xmux && xmux.HasValues)
                    {
                        if (xmux.Property("hMaxRequestTimes") == null)
                            xmux["hMaxRequestTimes"] = "600-900";
                        if (xmux.Property("hMaxReusableSecs") == null)
                            xmux["hMaxReusableSecs"] = "1800-3000";
                    }
                    xhttpSettings["extra"] = extra;
                }
                streamSettings["xhttpSettings"] = xhttpSettings;
                break;
            case "ws":  // WebSocket
                streamSettings["wsSettings"] = new JObject
                {
                    ["path"] = config.WsPath,
                    ["headers"] = new JObject
                    {
                        ["Host"] = string.IsNullOrEmpty(config.WsHost) ? config.Address : config.WsHost
                    }
                };
                break;
            case "grpc":  // gRPC
                streamSettings["grpcSettings"] = new JObject
                {
                    ["serviceName"] = config.GrpcServiceName,
                    ["multiMode"] = false
                };
                break;
            case "tcp":  // TCP
                streamSettings["tcpSettings"] = new JObject
                {
                    ["header"] = new JObject { ["type"] = "none" }
                };
                break;
        }

        // TLS Fragment: направляем TCP через fragment dialer
        if (settings.EnableTlsFragment)
        {
            streamSettings["sockopt"] = new JObject
            {
                ["dialerProxy"] = "fragment",
                ["tcpKeepAliveIdle"] = 100,
                ["tcpNoDelay"] = true
            };
        }

        outbound["streamSettings"] = streamSettings;
        return outbound;
    }

    /// <summary>
    /// Применяет текущую настройку EnableSystemProxy к реестру Windows, если VPN сейчас активен.
    /// Если VPN выключен — ничего не делает (прокси применится при следующем Connect).
    /// Используется для «живого» переключения галки без переподключения.
    /// </summary>
    public void ApplySystemProxySetting()
    {
        if (CurrentState != ConnectionState.Connected)
            return;

        if (_configService.Settings.EnableSystemProxy)
            SetSystemProxy(_configService.Settings.HttpPort);
        else
            ClearSystemProxy();
    }

    /// <summary>
    /// Устанавливает системный HTTP прокси Windows
    ///
    /// БЕЗОПАСНОСТЬ:
    /// - Изменяет только HKEY_CURRENT_USER (не требует прав администратора)
    /// - Это стандартный способ, используемый браузерами и другими приложениями
    /// - Изменения видны в: Настройки → Сеть и Интернет → Прокси
    /// </summary>
    private void SetSystemProxy(int port)
    {
        try
        {
            // Открываем ключ реестра для настроек интернета
            // HKCU = только текущий пользователь, не влияет на других
            var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Internet Settings", true);
            
            if (key != null)
            {
                // ProxyEnable = 1 - включить прокси
                key.SetValue("ProxyEnable", 1);
                // ProxyServer - адрес прокси (только localhost!)
                key.SetValue("ProxyServer", $"127.0.0.1:{port}");
                key.Close();
                
                // Уведомляем Windows об изменении настроек
                // Это заставляет браузеры и другие программы перечитать настройки
                NativeMethods.InternetSetOption(IntPtr.Zero, 
                    NativeMethods.INTERNET_OPTION_SETTINGS_CHANGED, IntPtr.Zero, 0);
                NativeMethods.InternetSetOption(IntPtr.Zero, 
                    NativeMethods.INTERNET_OPTION_REFRESH, IntPtr.Zero, 0);
                
                OutputReceived?.Invoke(this, $"System proxy set to 127.0.0.1:{port}");
            }
        }
        catch (Exception ex)
        {
            OutputReceived?.Invoke(this, $"Failed to set system proxy: {ex.Message}");
        }
    }

    /// <summary>
    /// Отключает системный прокси Windows
    /// ВАЖНО: Вызывается при отключении VPN для восстановления прямого соединения
    /// </summary>
    private void ClearSystemProxy()
    {
        try
        {
            var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Internet Settings", true);
            
            if (key != null)
            {
                // ProxyEnable = 0 - отключить прокси
                key.SetValue("ProxyEnable", 0);
                key.Close();
                
                // Уведомляем Windows
                NativeMethods.InternetSetOption(IntPtr.Zero, 
                    NativeMethods.INTERNET_OPTION_SETTINGS_CHANGED, IntPtr.Zero, 0);
                NativeMethods.InternetSetOption(IntPtr.Zero, 
                    NativeMethods.INTERNET_OPTION_REFRESH, IntPtr.Zero, 0);
                
                OutputReceived?.Invoke(this, "System proxy cleared");
            }
        }
        catch (Exception ex)
        {
            OutputReceived?.Invoke(this, $"Failed to clear system proxy: {ex.Message}");
        }
    }
}

/// <summary>
/// Нативные методы Windows для обновления настроек прокси
/// Это стандартный Windows API, не делает ничего опасного
/// </summary>
internal static class NativeMethods
{
    public const int INTERNET_OPTION_SETTINGS_CHANGED = 39;  // Настройки изменились
    public const int INTERNET_OPTION_REFRESH = 37;           // Обновить настройки

    // Функция из wininet.dll - стандартная библиотека Windows для интернета
    [System.Runtime.InteropServices.DllImport("wininet.dll")]
    public static extern bool InternetSetOption(IntPtr hInternet, int dwOption, 
        IntPtr lpBuffer, int dwBufferLength);
}
