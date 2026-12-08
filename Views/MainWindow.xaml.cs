using System.Collections.Specialized;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using VlessVPN.ViewModels;
using VlessVPN.Services;

namespace VlessVPN.Views;

public partial class MainWindow : Window
{
    private BrowserVpnWindow? _browserWindow;
    private TrayWindowController? _tray;

    private void BrowserVpn_Click(object sender, RoutedEventArgs e)
    {
        if (_browserWindow != null) { _browserWindow.Activate(); return; }
        if (DataContext is not MainViewModel vm) return;
        _browserWindow = new BrowserVpnWindow(vm.Servers) { Owner = this };
        _browserWindow.Closed += (_, _) => _browserWindow = null;
        _browserWindow.Show();
    }
    // ===== DWM API для тёмного системного title bar (Win10 20H1+ / Win11) =====
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;   // до 19041 билда = 19, но на 19041+ = 20
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE_OLD = 19;
    private const int DWMWA_CAPTION_COLOR = 35;              // Win11 — кастомный фон капшена
    private const int DWMWA_TEXT_COLOR = 36;                 // Win11 — цвет текста заголовка
    private const int DWMWA_BORDER_COLOR = 34;               // Win11 — цвет рамки окна

    public MainWindow()
    {
        InitializeComponent();
        _tray = new TrayWindowController(this,
            () => App.Xray.Configuration.Settings.MinimizeToTray,
            () => App.IsExiting);
        Loaded += (_, _) =>
        {
            if (App.Xray.Configuration.Settings.StartMinimized)
                WindowState = WindowState.Minimized;
        };

        // Auto-scroll log — теперь слушаем CollectionChanged (лог — ObservableCollection<LogLine>).
        if (DataContext is MainViewModel vm)
        {
            vm.LogLines.CollectionChanged += (s, e) =>
            {
                if (e.Action == NotifyCollectionChangedAction.Add)
                    LogScrollViewer?.ScrollToEnd();
            };
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyDarkTitleBar();
    }

    private void ApplyDarkTitleBar()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        // Тёмный заголовок. На Win10 <20H1 имя атрибута 19, на 20H1+/Win11 — 20.
        int dark = 1;
        if (DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int)) != 0)
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE_OLD, ref dark, sizeof(int));

        // Подгоняем цвет капшна под фон приложения (#0D1117). DWM ждёт 0x00BBGGRR.
        int caption = 0x00171B22;       // чуть светлее фона, чтобы граница заметна
        int text = 0x00E6EDF3;          // TextPrimaryBrush
        int border = 0x001F2731;
        DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref caption, sizeof(int));
        DwmSetWindowAttribute(hwnd, DWMWA_TEXT_COLOR, ref text, sizeof(int));
        DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref border, sizeof(int));
    }

    protected override void OnClosed(EventArgs e)
    {
        _tray?.Dispose();
        base.OnClosed(e);
        Application.Current.Shutdown();
    }
}






