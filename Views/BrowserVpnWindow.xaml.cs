using System.Windows;
using System.Windows.Threading;
using VlessVPN.Models;
using VlessVPN.Services;

namespace VlessVPN.Views;

public partial class BrowserVpnWindow : Window
{
    private readonly BrowserVpnService _service = App.BrowserVpn;
    private readonly ConfigurationService _settings = App.Xray.Configuration;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool _busy;
    private bool DirectSelected => ModeChoice.SelectedIndex == 1;
    private string ConnectedStatus => $"{_service.ServerName} · последний проверенный IP: {_service.ExitIp}\n{_service.LanguageStatus}";

    public BrowserVpnWindow(IEnumerable<VlessConfig> servers)
    {
        InitializeComponent();
        ModeChoice.ItemsSource = new[] { "Через VPN-сервер", "Без VPN — напрямую" };
        ModeChoice.SelectedIndex = _settings.Settings.BrowserDirect ? 1 : 0;
        BrowserChoice.ItemsSource = new[] { "Google Chrome", "Microsoft Edge" };
        BrowserChoice.SelectedItem = _settings.Settings.BrowserName;
        var choices = servers.ToList();
        ServerChoice.ItemsSource = choices;
        ServerChoice.SelectedItem = choices.FirstOrDefault(s => s.Id == _settings.Settings.BrowserServerId)
            ?? choices.FirstOrDefault(s => s.Name.Contains("Kazakhstan", StringComparison.OrdinalIgnoreCase) && s.Network == "tcp")
            ?? choices.FirstOrDefault();
        StatusText.Text = _service.IsRunning
            ? ConnectedStatus : "Отдельное подключение выключено.";
        _timer.Tick += (_, _) => Refresh();
        _timer.Start();
        Closed += (_, _) => _timer.Stop();
        Refresh();
    }

    private void Refresh()
    {
        var running = _service.IsRunning;
        var busy = _busy || _service.IsStarting;
        BrowserChoice.IsEnabled = ModeChoice.IsEnabled = !busy && !running;
        ServerChoice.IsEnabled = !busy && !running && !DirectSelected;
        var direct = running ? _service.IsDirect : DirectSelected;
        ServerChoice.Visibility = ServerLabel.Visibility = direct ? Visibility.Collapsed : Visibility.Visible;
        ModeHint.Text = direct
            ? "Выход напрямую, минуя прокси приложения. Язык сайтов — из Windows. Если включён другой VPN в режиме TUN или VPN на роутере, трафик может идти через него."
            : "Язык сайтов — по стране VPN, английский — запасной. При недоступности сервера прямое подключение не используется.";
        StartButton.IsEnabled = !busy;
        StartButton.Content = running ? "Ещё окно" : "Открыть браузер";
        CheckButton.IsEnabled = StopButton.IsEnabled = !busy && running;
        if (!running && !_busy && StatusText.Text.Contains("последний проверенный IP"))
            StatusText.Text = "Подключение завершилось. Страницы отдельного браузера заблокированы прокси.";
    }

    private void Mode_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (StatusText != null) Refresh();
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (_service.IsRunning) { _service.OpenWindow(); return; }
        if (BrowserChoice.SelectedItem is not string browser) return;
        var server = DirectSelected ? null : ServerChoice.SelectedItem as VlessConfig;
        if (!DirectSelected && server == null) { StatusText.Text = "Выберите VPN-сервер."; return; }
        _busy = true;
        Refresh();
        StatusText.Text = "Подключение и проверка внешнего IP…";
        try
        {
            _settings.Settings.BrowserName = browser;
            _settings.Settings.BrowserDirect = DirectSelected;
            if (server != null) _settings.Settings.BrowserServerId = server.Id;
            _settings.SaveSettings();
            await _service.StartAsync(server, browser);
            StatusText.Text = ConnectedStatus;
        }
        catch (Exception ex) { StatusText.Text = "Браузер не открыт: " + ErrorText(ex); }
        finally { _busy = false; Refresh(); }
    }

    private async void Check_Click(object sender, RoutedEventArgs e)
    {
        _busy = true;
        Refresh();
        try { await _service.CheckAsync(); StatusText.Text = ConnectedStatus; }
        catch (Exception ex) { StatusText.Text = "Проверка не прошла: " + ErrorText(ex); }
        finally { _busy = false; Refresh(); }
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        _service.Stop();
        StatusText.Text = "Подключение браузера остановлено. Закройте его окна; основной VPN продолжает работать.";
        Refresh();
    }

    private string ErrorText(Exception ex) => ex is TaskCanceledException
        ? (DirectSelected ? "не удалось проверить IP прямого подключения за 20 секунд."
            : "сервер не ответил за 20 секунд. Прямое подключение не используется.") : ex.Message;
}
