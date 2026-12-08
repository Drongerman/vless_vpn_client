/*
 * MainViewModel.cs - Логика главного окна (MVVM паттерн)
 * 
 * БЕЗОПАСНОСТЬ:
 * - Этот файл содержит ТОЛЬКО логику интерфейса
 * - Не выполняет никаких системных операций напрямую
 * - Все действия делегируются сервисам (XrayService, ConfigurationService)
 * 
 * MVVM (Model-View-ViewModel):
 * - Model = VlessConfig, AppSettings (данные)
 * - View = MainWindow.xaml (интерфейс)
 * - ViewModel = MainViewModel (связь между ними)
 */

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Data;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VlessVPN.Models;
using VlessVPN;
using VlessVPN.Services;

namespace VlessVPN.ViewModels;

/// <summary>
/// ViewModel для главного окна
/// Использует CommunityToolkit.Mvvm для упрощения кода
/// </summary>
public partial class MainViewModel : ObservableObject
{
    // Сервисы для работы с VPN и настройками
    private readonly XrayService _xrayService;
    private readonly ConfigurationService _configService;
    
    // Таймер для обновления длительности подключения
    private readonly DispatcherTimer _timer;

    // ===== Свойства для привязки данных (Data Binding) =====
    // [ObservableProperty] автоматически генерирует уведомления об изменениях

    /// <summary>Список серверов</summary>
    [ObservableProperty]
    private ObservableCollection<VlessConfig> _servers = new();

    /// <summary>Выбранный сервер в списке</summary>
    [ObservableProperty]
    private VlessConfig? _selectedServer;

    /// <summary>Текущее состояние подключения</summary>
    [ObservableProperty]
    private ConnectionState _connectionState = ConnectionState.Disconnected;

    /// <summary>Текстовое сообщение о статусе</summary>
    [ObservableProperty]
    private string _statusMessage = "Not connected";

    /// <summary>Длительность подключения (HH:MM:SS)</summary>
    [ObservableProperty]
    private string _connectionDuration = "00:00:00";

    /// <summary>Строки лога с пред-подсчитанными Inline'ами для подсветки доменов.</summary>
    public ObservableCollection<VlessVPN.Views.LogLine> LogLines { get; } = new();

    /// <summary>Флаг: подключено ли сейчас</summary>
    [ObservableProperty]
    private bool _isConnected;

    /// <summary>Флаг: идёт ли подключение</summary>
    [ObservableProperty]
    private bool _isConnecting;

    /// <summary>Порт SOCKS5 прокси</summary>
    [ObservableProperty]
    private int _localPort;

    /// <summary>Порт HTTP прокси</summary>
    [ObservableProperty]
    private int _httpPort;

    /// <summary>Использовать системный прокси</summary>
    [ObservableProperty]
    private bool _enableSystemProxy;

    [ObservableProperty]
    private bool _minimizeToTray;

    /// <summary>Поле ввода для импорта URI</summary>
    [ObservableProperty]
    private string _importUri = "";

    /// <summary>Включить принудительный VPN для указанных доменов</summary>
    [ObservableProperty]
    private bool _enableForceProxy;

    /// <summary>Текст со списком доменов для принудительного VPN (по одному на строку)</summary>
    [ObservableProperty]
    private string _forceProxyDomainsText = "";

    /// <summary>Включить обход прокси для определённых доменов</summary>
    [ObservableProperty]
    private bool _enableBypass;

    /// <summary>Текст со списком доменов для обхода (по одному на строку)</summary>
    [ObservableProperty]
    private string _bypassDomainsText = "";

    [ObservableProperty]
    private bool _useSubscriptionRouting;

    [ObservableProperty]
    private string _routingStatus = "Локальные правила";

    public bool IsLocalRouting => !UseSubscriptionRouting;

    /// <summary>Шифровать DNS через Cloudflare (DoH 1.1.1.1)</summary>
    [ObservableProperty]
    private bool _enableCloudflareDns;

    // ===== TLS Fragment (Anti-DPI) =====

    /// <summary>Включить фрагментацию TLS ClientHello</summary>
    [ObservableProperty]
    private bool _enableTlsFragment;

    /// <summary>Диапазон длины фрагментов</summary>
    [ObservableProperty]
    private string _tlsFragmentLength = "100-200";

    /// <summary>Диапазон интервала между фрагментами</summary>
    [ObservableProperty]
    private string _tlsFragmentInterval = "10-20";

    // ===== WARP (Cloudflare WireGuard) =====

    /// <summary>Включить WARP</summary>
    [ObservableProperty]
    private bool _enableWarp;

    /// <summary>WireGuard private key</summary>
    [ObservableProperty]
    private string _warpPrivateKey = "";

    /// <summary>WARP IPv4 адрес</summary>
    [ObservableProperty]
    private string _warpAddressV4 = "172.16.0.2/32";

    /// <summary>WARP IPv6 адрес</summary>
    [ObservableProperty]
    private string _warpAddressV6 = "";

    /// <summary>WARP reserved bytes</summary>
    [ObservableProperty]
    private string _warpReserved = "";

    /// <summary>WARP endpoint</summary>
    [ObservableProperty]
    private string _warpEndpoint = "engage.cloudflareclient.com:2408";

    // Время начала подключения для расчёта длительности
    private DateTime? _connectedSince;

    // ===== Geosite (выбор категорий .dat через UI) =====

    /// <summary>Все категории из geosite.dat (google, telegram, netflix, ...).</summary>
    public ObservableCollection<GeositeCategoryViewModel> GeositeCategories { get; } = new();

    /// <summary>CollectionView поверх GeositeCategories — используется для фильтрации по поиску.</summary>
    public ICollectionView GeositeCategoriesView { get; private set; } = null!;

    /// <summary>Текст поиска по категориям geosite.</summary>
    [ObservableProperty]
    private string _geositeSearchText = "";

    /// <summary>Суммарное число видимых (после фильтра) категорий — для заголовка.</summary>
    [ObservableProperty]
    private int _geositeVisibleCount;

    // Когда true — игнорируем обратную синхронизацию из OnBypass/ForceProxyDomainsTextChanged.
    // Нужно, когда мы САМИ только что изменили текст из-за toggle категории, иначе получаем петлю.
    private bool _suppressDomainsTextHandler;

    // ===== Мониторинг сети =====

    /// <summary>Скорость восходящего трафика (текст, авто-юниты).</summary>
    [ObservableProperty]
    private string _uplinkSpeedText = "0 B/s";

    /// <summary>Скорость нисходящего трафика (текст, авто-юниты).</summary>
    [ObservableProperty]
    private string _downlinkSpeedText = "0 B/s";

    /// <summary>Суммарно отправлено/принято с подключения (текст).</summary>
    [ObservableProperty]
    private string _totalTransferText = "↑ 0 B   ↓ 0 B";

    /// <summary>Число уникальных доменов за последний час.</summary>
    [ObservableProperty]
    private int _uniqueDomainsCount;

    /// <summary>Домены, замеченные за последний час.</summary>
    public ObservableCollection<DomainStat> RecentDomains { get; } = new();

    /// <summary>Точки графика (60 сек). Меняется целиком — триггерит перерисовку.</summary>
    [ObservableProperty]
    private NetworkSpeedPoint[] _speedHistory = Array.Empty<NetworkSpeedPoint>();

    public MainViewModel()
    {
        // Инициализация сервисов (Xray — один экземпляр с App, иначе при выходе прокси не сбрасывается)
        _xrayService = DesignerProperties.GetIsInDesignMode(new DependencyObject())
            ? new XrayService()
            : App.Xray;
        _configService = _xrayService.Configuration;

        // Загрузка настроек из файла
        LocalPort = _configService.Settings.LocalPort;
        HttpPort = _configService.Settings.HttpPort;
        EnableSystemProxy = _configService.Settings.EnableSystemProxy;
        MinimizeToTray = _configService.Settings.MinimizeToTray;
        // Force/Bypass мастер-тогглов в UI больше нет — считаем их всегда включёнными.
        // Кто не хочет Force/Bypass — просто оставляет соответствующий список пустым.
        _configService.Settings.EnableBypass = true;
        _configService.Settings.EnableForceProxy = true;
        EnableBypass = true;
        EnableForceProxy = true;
        EnableCloudflareDns = _configService.Settings.UseCloudflareDns;
        ForceProxyDomainsText = string.Join("\n", _configService.Settings.ForceProxyDomains);
        EnableTlsFragment = _configService.Settings.EnableTlsFragment;
        TlsFragmentLength = _configService.Settings.TlsFragmentLength;
        TlsFragmentInterval = _configService.Settings.TlsFragmentInterval;
        EnableWarp = _configService.Settings.EnableWarp;
        WarpPrivateKey = _configService.Settings.WarpPrivateKey;
        WarpAddressV4 = _configService.Settings.WarpAddressV4;
        WarpAddressV6 = _configService.Settings.WarpAddressV6;
        WarpReserved = _configService.Settings.WarpReserved;
        WarpEndpoint = _configService.Settings.WarpEndpoint;
        BypassDomainsText = string.Join("\n", _configService.Settings.BypassDomains);
        ImportUri = _configService.Settings.LastSubscriptionUrl ?? "";
        UseSubscriptionRouting = _configService.Settings.UseSubscriptionRouting;

        // Загружаем geosite-категории (может быть пусто, если geosite.dat не найден — это не фатально)
        LoadGeositeCategories();

        // Загрузка списка серверов
        foreach (var server in _configService.Settings.Servers)
        {
            Servers.Add(server);
        }

        // Выбор последнего использованного сервера или первого в списке
        if (!string.IsNullOrEmpty(_configService.Settings.LastConnectedServerId))
        {
            SelectedServer = Servers.FirstOrDefault(s => s.Id == _configService.Settings.LastConnectedServerId);
        }
        SelectedServer ??= Servers.FirstOrDefault();
        UpdateRoutingStatus();

        // Подписка на события от XrayService
        
        // Получение логов от xray.
        // BeginInvoke, а не Invoke: при выходе App.OnExit ждёт StopXray на UI-потоке,
        // а StopXray синхронно поднимает это событие. Invoke() ждал бы UI-поток,
        // которого в этот момент нет → зависание процесса на выходе (процесс остаётся
        // висеть в Диспетчере задач). BeginInvoke безопасно игнорируется при завершении.
        _xrayService.OutputReceived += (s, msg) =>
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
                return;
            dispatcher.BeginInvoke(() =>
            {
                // Таблица host -> outbound тег из DomainTracker: чтобы лог подкрашивал
                // совпадающие домены в том же цвете, что и бейджи в Network Monitor.
                var known = _xrayService.DomainTracker.Snapshot()
                    .GroupBy(d => d.Host, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First().OutboundTag, StringComparer.OrdinalIgnoreCase);

                var line = new VlessVPN.Views.LogLine($"[{DateTime.Now:HH:mm:ss}] {msg}", known);
                LogLines.Add(line);
                while (LogLines.Count > 300) LogLines.RemoveAt(0);
            });
        };

        // Изменение состояния подключения
        _xrayService.StateChanged += (s, state) =>
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
                return;
            dispatcher.BeginInvoke(() =>
            {
                ConnectionState = state;
                UpdateStatusFromState(state);
            });
        };

        // Таймер для обновления длительности каждую секунду
        _timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _timer.Tick += (s, e) => UpdateDuration();

        // Подписка на обновление мониторинга: DomainTracker + NetworkMonitor
        // NetworkMonitor создаётся при каждом Connect — привязываем обработчик в StateChanged.
        _xrayService.DomainTracker.DomainsChanged += OnDomainsChanged;
        _xrayService.StateChanged += (s, state) =>
        {
            if (state == ConnectionState.Connected && _xrayService.NetworkMonitor != null)
            {
                _xrayService.NetworkMonitor.Updated -= OnNetworkMonitorUpdated;
                _xrayService.NetworkMonitor.Updated += OnNetworkMonitorUpdated;
            }
            else if (state == ConnectionState.Disconnected)
            {
                var dispatcher = Application.Current?.Dispatcher;
                dispatcher?.BeginInvoke(() =>
                {
                    UplinkSpeedText = "0 B/s";
                    DownlinkSpeedText = "0 B/s";
                    TotalTransferText = "↑ 0 B   ↓ 0 B";
                    SpeedHistory = Array.Empty<NetworkSpeedPoint>();
                });
            }
        };
    }

    private void OnNetworkMonitorUpdated(object? sender, EventArgs e)
    {
        var monitor = sender as NetworkMonitorService;
        if (monitor == null) return;

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            return;

        dispatcher.BeginInvoke(() =>
        {
            UplinkSpeedText = FormatSpeed(monitor.CurrentUplinkBps);
            DownlinkSpeedText = FormatSpeed(monitor.CurrentDownlinkBps);
            TotalTransferText = $"↑ {FormatBytes(monitor.TotalUplinkBytes)}   ↓ {FormatBytes(monitor.TotalDownlinkBytes)}";

            SpeedHistory = monitor.GetHistory().ToArray();
        });
    }

    private void OnDomainsChanged(object? sender, EventArgs e)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            return;

        dispatcher.BeginInvoke(() =>
        {
            var snapshot = _xrayService.DomainTracker.Snapshot()
                .OrderByDescending(d => d.LastSeen)
                .ToList();

            RecentDomains.Clear();
            foreach (var d in snapshot) RecentDomains.Add(d);
            UniqueDomainsCount = snapshot.Count;
        });
    }

    /// <summary>Добавляет строку в лог с подсветкой доменов (public — на случай внешнего использования).</summary>
    public void AppendLog(string message)
    {
        var dispatcher = Application.Current?.Dispatcher;
        Action run = () =>
        {
            var line = new VlessVPN.Views.LogLine(message, null);
            LogLines.Add(line);
            while (LogLines.Count > 300) LogLines.RemoveAt(0);
        };
        if (dispatcher != null && !dispatcher.CheckAccess()) dispatcher.BeginInvoke(run);
        else run();
    }

    [RelayCommand]
    private void CopyDomains()
    {
        var text = string.Join("\n", RecentDomains.Select(d => d.Host));
        if (string.IsNullOrEmpty(text)) return;
        try { System.Windows.Clipboard.SetText(text); }
        catch { /* clipboard bывает недоступен мгновенно — best effort */ }
    }

    [RelayCommand]
    private void ClearDomains()
    {
        _xrayService.DomainTracker.Clear();
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double v = bytes;
        int i = 0;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{(long)v} {units[i]}" : $"{v:0.0} {units[i]}";
    }

    private static string FormatSpeed(double bps)
    {
        return $"{FormatBytes((long)bps)}/s";
    }

    /// <summary>
    /// Обновляет UI в зависимости от состояния подключения
    /// </summary>
    private void UpdateStatusFromState(ConnectionState state)
    {
        IsConnecting = state == ConnectionState.Connecting;
        IsConnected = state == ConnectionState.Connected;

        // Текстовое сообщение для пользователя
        StatusMessage = state switch
        {
            ConnectionState.Disconnected => "Not connected",
            ConnectionState.Connecting => "Connecting...",
            ConnectionState.Connected => $"Connected to {SelectedServer?.Name ?? "server"}",
            ConnectionState.Disconnecting => "Disconnecting...",
            ConnectionState.Error => "Connection error",
            _ => "Unknown"
        };

        // Запуск/остановка таймера длительности
        if (state == ConnectionState.Connected)
        {
            _connectedSince = DateTime.Now;
            _timer.Start();
        }
        else
        {
            _timer.Stop();
            _connectedSince = null;
            ConnectionDuration = "00:00:00";
        }
    }

    /// <summary>
    /// Обновляет отображение длительности подключения
    /// </summary>
    private void UpdateDuration()
    {
        if (_connectedSince.HasValue)
        {
            var duration = DateTime.Now - _connectedSince.Value;
            ConnectionDuration = duration.ToString(@"hh\:mm\:ss");
        }
    }

    // ===== Geosite categories =====

    private void LoadGeositeCategories()
    {
        var dir = XrayService.ResolveXrayCoreDirectory();
        if (dir == null) return;

        var categories = GeositeService.LoadCategories(dir);
        foreach (var cat in categories)
        {
            var vm = new GeositeCategoryViewModel(cat);
            vm.PropertyChanged += OnGeositeCategoryChanged;
            GeositeCategories.Add(vm);
        }

        // Начальное состояние флажков — из текущих списков правил.
        SyncGeositeFlagsFromSettings();

        GeositeCategoriesView = CollectionViewSource.GetDefaultView(GeositeCategories);
        GeositeCategoriesView.Filter = FilterGeositeCategory;
        GeositeVisibleCount = categories.Count;
    }

    /// <summary>Прогоняет IsForce/IsBypass каждой категории по текущим BypassDomains/ForceProxyDomains.</summary>
    private void SyncGeositeFlagsFromSettings()
    {
        var force = new HashSet<string>(
            _configService.Settings.ForceProxyDomains.Select(r => r.Trim()),
            StringComparer.OrdinalIgnoreCase);
        var bypass = new HashSet<string>(
            _configService.Settings.BypassDomains.Select(r => r.Trim()),
            StringComparer.OrdinalIgnoreCase);

        foreach (var vm in GeositeCategories)
        {
            vm.SetStateSilently(force.Contains(vm.Rule), bypass.Contains(vm.Rule));
        }
    }

    private void OnGeositeCategoryChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not GeositeCategoryViewModel vm || vm.IsNotificationSuppressed)
            return;

        if (e.PropertyName == nameof(GeositeCategoryViewModel.IsForce))
            ApplyCategoryToList(vm.Rule, vm.IsForce, _configService.Settings.ForceProxyDomains, isForceList: true);
        else if (e.PropertyName == nameof(GeositeCategoryViewModel.IsBypass))
            ApplyCategoryToList(vm.Rule, vm.IsBypass, _configService.Settings.BypassDomains, isForceList: false);
    }

    private void ApplyCategoryToList(string rule, bool include, List<string> list, bool isForceList)
    {
        var idx = list.FindIndex(r =>
            string.Equals(r?.Trim(), rule, StringComparison.OrdinalIgnoreCase));
        var changed = false;
        if (include && idx < 0)
        {
            list.Add(rule);
            changed = true;
        }
        else if (!include && idx >= 0)
        {
            list.RemoveAt(idx);
            changed = true;
        }
        if (!changed) return;

        _configService.SaveSettings();

        // Обновляем соответствующий TextBox — но подавляем петлю через парный
        // OnBypass/ForceProxyDomainsTextChanged-обработчик.
        _suppressDomainsTextHandler = true;
        try
        {
            if (isForceList)
                ForceProxyDomainsText = string.Join("\n", list);
            else
                BypassDomainsText = string.Join("\n", list);
        }
        finally { _suppressDomainsTextHandler = false; }
    }

    private bool FilterGeositeCategory(object item)
    {
        if (item is not GeositeCategoryViewModel vm) return false;
        var q = GeositeSearchText?.Trim();
        if (string.IsNullOrEmpty(q)) return true;
        return vm.Name.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    partial void OnGeositeSearchTextChanged(string value)
    {
        GeositeCategoriesView?.Refresh();
        GeositeVisibleCount = GeositeCategoriesView?.Cast<object>().Count() ?? 0;
    }

    // ===== Команды (вызываются из UI) =====
    // [RelayCommand] автоматически создаёт ICommand для привязки к кнопкам

    /// <summary>
    /// Подключение к выбранному серверу
    /// </summary>
    [RelayCommand]
    private async Task Connect()
    {
        if (SelectedServer == null)
        {
            StatusMessage = "Please select a server";
            return;
        }

        // Сохраняем настройки перед подключением
        _configService.Settings.LocalPort = LocalPort;
        _configService.Settings.HttpPort = HttpPort;
        _configService.Settings.EnableSystemProxy = EnableSystemProxy;
        _configService.Settings.LastConnectedServerId = SelectedServer.Id;
        _configService.SaveSettings();

        // Запускаем подключение (делегируем XrayService)
        await _xrayService.StartXray(SelectedServer);
    }

    /// <summary>
    /// Отключение от VPN
    /// </summary>
    [RelayCommand]
    private async Task Disconnect()
    {
        await _xrayService.StopXrayAsync();
    }

    /// <summary>
    /// Переключение подключения (кнопка Connect/Disconnect)
    /// </summary>
    [RelayCommand]
    private async Task ToggleConnection()
    {
        if (IsConnected || IsConnecting)
        {
            await Disconnect();
        }
        else
        {
            await Connect();
        }
    }

    /// <summary>
    /// Добавление нового пустого сервера
    /// </summary>
    [RelayCommand]
    private void AddServer()
    {
        var server = new VlessConfig { Name = $"Server {Servers.Count + 1}" };
        Servers.Add(server);
        _configService.AddServer(server);
        SelectedServer = server;
    }

    /// <summary>
    /// Удаление выбранного сервера
    /// </summary>
    [RelayCommand]
    private void RemoveServer()
    {
        if (SelectedServer == null) return;

        // Нельзя удалить сервер к которому подключены
        if (IsConnected && _configService.Settings.LastConnectedServerId == SelectedServer.Id)
        {
            MessageBox.Show("Please disconnect before removing this server.", "Warning", 
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var server = SelectedServer;
        Servers.Remove(server);
        _configService.RemoveServer(server.Id);
        SelectedServer = Servers.FirstOrDefault();
    }

    /// <summary>
    /// Импорт серверов из буфера обмена
    /// Поддерживает:
    /// - Несколько VLESS ссылок (по одной на строку)
    /// - URL подписки (subscription)
    /// </summary>
    [RelayCommand]
    private async Task ImportFromClipboard()
    {
        try
        {
            var text = Clipboard.GetText();
            ImportUri = text;
            
            if (string.IsNullOrWhiteSpace(text))
            {
                AppendLog("[INFO] Clipboard is empty\n");
                return;
            }

            var trimmedText = text.Trim();

            // Если это URL подписки - загружаем её
            if (_configService.IsSubscriptionUrl(trimmedText))
            {
                await ImportFromSubscription(trimmedText);
                return;
            }

            // Иначе парсим как список VLESS ссылок
            var lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            int imported = 0;

            foreach (var line in lines)
            {
                var config = _configService.ParseVlessUri(line.Trim());
                if (config != null)
                {
                    Servers.Add(config);
                    _configService.AddServer(config);
                    imported++;
                }
            }

            if (imported > 0)
            {
                AppendLog($"[INFO] Imported {imported} server(s)\n");
                SelectedServer = Servers.LastOrDefault();
            }
            else
            {
                AppendLog("[INFO] No valid VLESS links found in clipboard\n");
            }
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] Import failed: {ex.Message}\n");
        }
    }

    /// <summary>
    /// Импорт сервера из поля ввода URI
    /// Поддерживает:
    /// - vless:// ссылки
    /// - https:// подписки (subscription URLs)
    /// </summary>
    [RelayCommand]
    private async Task ImportFromUri()
    {
        if (string.IsNullOrWhiteSpace(ImportUri))
        {
            AppendLog("[INFO] Please enter a VLESS URI or subscription URL\n");
            return;
        }

        var uri = ImportUri.Trim();

        // Проверяем, это подписка (http/https) или прямая ссылка (vless://)
        if (_configService.IsSubscriptionUrl(uri))
        {
            await ImportFromSubscription(uri);
        }
        else
        {
            // Обычная VLESS ссылка
            var config = _configService.ParseVlessUri(uri);
            if (config != null)
            {
                Servers.Add(config);
                _configService.AddServer(config);
                SelectedServer = config;
                ImportUri = "";
                AppendLog($"[INFO] Imported: {config.Name}\n");
            }
            else
            {
                AppendLog("[ERROR] Invalid VLESS URI format\n");
            }
        }
    }

    /// <summary>
    /// Импорт серверов из URL подписки (subscription). Синхронизирует записи с этой подпиской:
    /// сохраняет совпадающие записи и заменяет устаревшие записи этой подписки.
    /// </summary>
    private async Task ImportFromSubscription(string subscriptionUrl)
    {
        try
        {
            subscriptionUrl = subscriptionUrl.Trim();
            AppendLog("[INFO] Fetching subscription...\n");

            // Сохраняем URL сразу, до фетча. Иначе при ошибке сети (например,
            // недоступный сервер подписки) URL не попадёт в settings.json и
            // исчезнет из поля после рестарта приложения.
            if (!string.Equals(_configService.Settings.LastSubscriptionUrl, subscriptionUrl, StringComparison.Ordinal))
            {
                _configService.Settings.LastSubscriptionUrl = subscriptionUrl;
                _configService.SaveSettings();
            }
            ImportUri = subscriptionUrl;

            // Если VPN подключён — тянем подписку через наш же HTTP-прокси.
            // Это обходит блокировку сервера подписки провайдером (симптом: 502).
            var viaProxy = IsConnected ? $"http://127.0.0.1:{HttpPort}" : null;
            var response = await _configService.FetchSubscription(subscriptionUrl, viaProxy);
            var configs = response.Servers;

            if (configs.Count == 0)
            {
                AppendLog("[WARNING] No VLESS servers found in subscription\n");
                return;
            }

            static bool SameEndpoint(VlessConfig a, VlessConfig b) =>
                a.Port == b.Port && string.Equals(a.Address, b.Address, StringComparison.OrdinalIgnoreCase);

            var unmatched = Servers
                .Where(s => string.Equals(s.SourceSubscriptionUrl, subscriptionUrl, StringComparison.Ordinal))
                .ToList();

            var added = 0;
            var updated = 0;
            foreach (var config in configs)
            {
                // Несколько записей подписки могут иметь один адрес и порт.
                var existing = unmatched.FirstOrDefault(s => SameEndpoint(s, config) &&
                    string.Equals(s.Name, config.Name, StringComparison.Ordinal));
                // При переименовании сохраняем ID, только если совпадение однозначно.
                if (existing == null && configs.Count(c => SameEndpoint(c, config)) == 1 &&
                    unmatched.Count(s => SameEndpoint(s, config)) == 1)
                    existing = unmatched.First(s => SameEndpoint(s, config));

                if (existing != null)
                {
                    unmatched.Remove(existing);
                    var changed = false;
                    if (existing.Name != config.Name) { existing.Name = config.Name; changed = true; }
                    if (existing.UserId != config.UserId) { existing.UserId = config.UserId; changed = true; }
                    if (existing.Network != config.Network) { existing.Network = config.Network; changed = true; }
                    if (existing.Security != config.Security) { existing.Security = config.Security; changed = true; }
                    if (existing.Sni != config.Sni) { existing.Sni = config.Sni; changed = true; }
                    if (existing.Flow != config.Flow) { existing.Flow = config.Flow; changed = true; }
                    if (existing.Fingerprint != config.Fingerprint) { existing.Fingerprint = config.Fingerprint; changed = true; }
                    if (existing.PublicKey != config.PublicKey) { existing.PublicKey = config.PublicKey; changed = true; }
                    if (existing.ShortId != config.ShortId) { existing.ShortId = config.ShortId; changed = true; }
                    if (existing.WsPath != config.WsPath) { existing.WsPath = config.WsPath; changed = true; }
                    if (existing.WsHost != config.WsHost) { existing.WsHost = config.WsHost; changed = true; }
                    if (existing.XhttpPath != config.XhttpPath) { existing.XhttpPath = config.XhttpPath; changed = true; }
                    if (existing.XhttpHost != config.XhttpHost) { existing.XhttpHost = config.XhttpHost; changed = true; }
                    if (existing.XhttpMode != config.XhttpMode) { existing.XhttpMode = config.XhttpMode; changed = true; }
                    if (existing.XhttpExtra != config.XhttpExtra) { existing.XhttpExtra = config.XhttpExtra; changed = true; }
                    if (existing.Alpn != config.Alpn) { existing.Alpn = config.Alpn; changed = true; }
                    if (existing.AllowInsecure != config.AllowInsecure) { existing.AllowInsecure = config.AllowInsecure; changed = true; }
                    if (existing.Encryption != config.Encryption) { existing.Encryption = config.Encryption; changed = true; }
                    if (existing.GrpcServiceName != config.GrpcServiceName) { existing.GrpcServiceName = config.GrpcServiceName; changed = true; }
                    if (existing.SpiderX != config.SpiderX) { existing.SpiderX = config.SpiderX; changed = true; }
                    if (changed)
                    {
                        _configService.UpdateServer(existing);
                        updated++;
                    }
                }
                else
                {
                    config.SourceSubscriptionUrl = subscriptionUrl;
                    Servers.Add(config);
                    _configService.AddServer(config);
                    added++;
                }
            }

            var removedIds = new HashSet<string>();
            foreach (var server in unmatched)
            {
                Servers.Remove(server);
                _configService.RemoveServer(server.Id);
                removedIds.Add(server.Id);
            }

            if (updated > 0)
            {
                CollectionViewSource.GetDefaultView(Servers).Refresh();
                OnPropertyChanged(nameof(SelectedServer));
            }

            _configService.Settings.LastSubscriptionUrl = subscriptionUrl;

            if (SelectedServer != null && removedIds.Contains(SelectedServer.Id))
                SelectedServer = Servers.FirstOrDefault();
            else
                SelectedServer ??= Servers.FirstOrDefault();

            if (!string.IsNullOrEmpty(_configService.Settings.LastConnectedServerId) &&
                !Servers.Any(s => s.Id == _configService.Settings.LastConnectedServerId))
            {
                _configService.Settings.LastConnectedServerId = SelectedServer?.Id;
            }

            _configService.SaveSettings();
            ImportUri = subscriptionUrl;

            if (!string.IsNullOrWhiteSpace(response.RoutingHeader))
            {
                try
                {
                    var profile = await SubscriptionRoutingService.PrepareAsync(response.RoutingHeader, subscriptionUrl, viaProxy);
                    var firstProfile = _configService.Settings.SubscriptionRoutingProfiles.Count == 0;
                    _configService.Settings.SubscriptionRoutingProfiles[SubscriptionRoutingService.SubscriptionKey(subscriptionUrl)] = profile;
                    if (firstProfile) UseSubscriptionRouting = true;
                    _configService.SaveSettings();
                    UpdateRoutingStatus();
                    AppendLog(IsConnected
                        ? "[INFO] Правила подписки обновлены; для применения переподключитесь. DNS профиля пока не применяется.\n"
                        : "[INFO] Правила подписки обновлены. DNS профиля пока не применяется.\n");
                }
                catch (Exception ex)
                {
                    AppendLog($"[WARNING] Правила подписки не обновлены: {(ex is InvalidDataException ? ex.Message : "ошибка загрузки или проверки")}. Ранее сохранённые правила не изменены.\n");
                    RoutingStatus = "Не удалось обновить правила подписки";
                }
            }
            else
            {
                AppendLog("[INFO] Подписка не передала правила маршрутизации; предыдущие правила сохранены.\n");
            }

            var removedCount = removedIds.Count;
            if (added == 0 && removedCount == 0 && updated == 0)
                AppendLog($"[INFO] Subscription synced: {configs.Count} server(s) in feed, no changes");
            else
                AppendLog($"[INFO] Subscription synced: {configs.Count} in feed, +{added} new, ~{updated} updated, -{removedCount} removed");
        }
        catch (Exception ex)
        {
            AppendLog("[ERROR] Не удалось загрузить подписку. Проверьте соединение и ссылку.\n");
            System.Diagnostics.Debug.WriteLine(ex.GetType().Name);
        }
    }

    partial void OnSelectedServerChanged(VlessConfig? value) => UpdateRoutingStatus();

    partial void OnUseSubscriptionRoutingChanged(bool value)
    {
        _configService.Settings.UseSubscriptionRouting = value;
        _configService.SaveSettings();
        OnPropertyChanged(nameof(IsLocalRouting));
        UpdateRoutingStatus();
    }

    private void UpdateRoutingStatus()
    {
        if (!UseSubscriptionRouting) { RoutingStatus = "Локальные правила"; return; }
        var profile = SelectedServer == null ? null : SubscriptionRoutingService.GetProfile(_configService.Settings, SelectedServer);
        RoutingStatus = profile == null ? "Для выбранного сервера нет правил подписки" :
            $"Подписка: {profile.Name}. DNS профиля не применяется; переподключитесь после изменения.";
    }

    /// <summary>
    /// Повторная загрузка списка с сохранённого URL подписки
    /// </summary>
    [RelayCommand]
    private async Task RefreshSubscription()
    {
        var url = (ImportUri ?? "").Trim();
        if (string.IsNullOrEmpty(url))
            url = (_configService.Settings.LastSubscriptionUrl ?? "").Trim();
        if (string.IsNullOrEmpty(url))
        {
            AppendLog("[INFO] Укажите URL подписки в поле импорта или импортируйте подписку один раз\n");
            return;
        }

        if (!_configService.IsSubscriptionUrl(url))
        {
            AppendLog("[INFO] Обновление доступно только для URL подписки (http/https)\n");
            return;
        }

        if (IsConnecting)
        {
            MessageBox.Show("Дождитесь окончания подключения, затем обновите подписку.", "VlessVPN",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // При включённом VPN обновление идёт через локальный HTTP-прокси (обход блокировок).
        // Активное подключение при этом не прерывается — меняется только список серверов.
        await ImportFromSubscription(url);
    }

    /// <summary>
    /// Копирование URI выбранного сервера в буфер обмена
    /// </summary>
    [RelayCommand]
    private void CopyServerUri()
    {
        if (SelectedServer == null) return;
        
        var uri = _configService.GenerateVlessUri(SelectedServer);
        Clipboard.SetText(uri);
        AppendLog($"[INFO] Copied URI for {SelectedServer.Name}\n");
    }

    /// <summary>
    /// Сохранение изменений в настройках сервера
    /// </summary>
    [RelayCommand]
    private void SaveServerChanges()
    {
        if (SelectedServer == null) return;
        _configService.UpdateServer(SelectedServer);
        AppendLog($"[INFO] Saved changes for {SelectedServer.Name}\n");
    }

    /// <summary>
    /// Очистка лога
    /// </summary>
    [RelayCommand]
    private void ClearLog()
    {
        LogLines.Clear();
    }

    // ===== Обработчики изменения свойств =====
    // Автоматически сохраняют настройки при изменении

    partial void OnLocalPortChanged(int value)
    {
        if (value < 1 || value > 65535) return;
        if (value == HttpPort)
        {
            AppendLog($"[{DateTime.Now:HH:mm:ss}] [WARNING] SOCKS5 and HTTP ports must be different\n");
            return;
        }
        _configService.Settings.LocalPort = value;
        _configService.SaveSettings();
    }

    partial void OnHttpPortChanged(int value)
    {
        if (value < 1 || value > 65535) return;
        if (value == LocalPort)
        {
            AppendLog($"[{DateTime.Now:HH:mm:ss}] [WARNING] HTTP and SOCKS5 ports must be different\n");
            return;
        }
        _configService.Settings.HttpPort = value;
        _configService.SaveSettings();
    }

    partial void OnEnableSystemProxyChanged(bool value)
    {
        _configService.Settings.EnableSystemProxy = value;
        _configService.SaveSettings();
        // Применяем на лету, если VPN уже активен. Если нет — применится при Connect.
        _xrayService.ApplySystemProxySetting();
    }

    partial void OnMinimizeToTrayChanged(bool value)
    {
        _configService.Settings.MinimizeToTray = value;
        _configService.SaveSettings();
    }

    partial void OnEnableForceProxyChanged(bool value)
    {
        _configService.Settings.EnableForceProxy = value;
        _configService.SaveSettings();
    }

    partial void OnForceProxyDomainsTextChanged(string value)
    {
        if (_suppressDomainsTextHandler) return;
        _configService.Settings.ForceProxyDomains = SplitDomainsUnique(value);
        _configService.SaveSettings();
        SyncGeositeFlagsFromSettings();
    }

    partial void OnEnableBypassChanged(bool value)
    {
        _configService.Settings.EnableBypass = value;
        _configService.SaveSettings();
    }

    partial void OnEnableCloudflareDnsChanged(bool value)
    {
        _configService.Settings.UseCloudflareDns = value;
        _configService.SaveSettings();
        if (!value)
            AppendLog($"[{DateTime.Now:HH:mm:ss}] [WARNING] DNS encryption disabled. DNS queries may be visible to your ISP.\n");
    }

    partial void OnBypassDomainsTextChanged(string value)
    {
        if (_suppressDomainsTextHandler) return;
        _configService.Settings.BypassDomains = SplitDomainsUnique(value);
        _configService.SaveSettings();
        SyncGeositeFlagsFromSettings();
    }

    /// <summary>
    /// Разбивает многострочный текст на список правил, убирая пустые, пробельные
    /// и регистронезависимые дубли (сохраняя порядок первого вхождения).
    /// </summary>
    private static List<string> SplitDomainsUnique(string value)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var raw in value.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = raw.Trim();
            if (trimmed.Length == 0) continue;
            if (!seen.Add(trimmed)) continue;
            result.Add(trimmed);
        }
        return result;
    }

    // ===== TLS Fragment =====

    partial void OnEnableTlsFragmentChanged(bool value)
    {
        _configService.Settings.EnableTlsFragment = value;
        _configService.SaveSettings();
    }

    partial void OnTlsFragmentLengthChanged(string value)
    {
        _configService.Settings.TlsFragmentLength = value;
        _configService.SaveSettings();
    }

    partial void OnTlsFragmentIntervalChanged(string value)
    {
        _configService.Settings.TlsFragmentInterval = value;
        _configService.SaveSettings();
    }

    // ===== WARP =====

    partial void OnEnableWarpChanged(bool value)
    {
        _configService.Settings.EnableWarp = value;
        _configService.SaveSettings();
    }

    partial void OnWarpPrivateKeyChanged(string value)
    {
        _configService.Settings.WarpPrivateKey = value;
        _configService.SaveSettings();
    }

    partial void OnWarpAddressV4Changed(string value)
    {
        _configService.Settings.WarpAddressV4 = value;
        _configService.SaveSettings();
    }

    partial void OnWarpAddressV6Changed(string value)
    {
        _configService.Settings.WarpAddressV6 = value;
        _configService.SaveSettings();
    }

    partial void OnWarpReservedChanged(string value)
    {
        _configService.Settings.WarpReserved = value;
        _configService.SaveSettings();
    }

    partial void OnWarpEndpointChanged(string value)
    {
        _configService.Settings.WarpEndpoint = value;
        _configService.SaveSettings();
    }
}
