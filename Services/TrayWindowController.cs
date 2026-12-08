using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using Hardcodet.Wpf.TaskbarNotification;

namespace VlessVPN.Services;

/// <summary>Hides/restores a window without touching its VPN service.</summary>
public sealed class TrayWindowController : IDisposable
{
    private readonly Window _window;
    private readonly Func<bool> _enabled;
    private readonly Func<bool> _shuttingDown;
    private readonly TaskbarIcon _icon;
    private WindowState _restoreState = WindowState.Normal;
    private bool _exitRequested;
    private bool _disposed;

    public TrayWindowController(Window window, Func<bool> enabled, Func<bool> shuttingDown)
    {
        _window = window;
        _enabled = enabled;
        _shuttingDown = shuttingDown;
        var open = new MenuItem { Header = "Открыть VlessVPN" };
        open.Click += (_, _) => Restore();
        var exit = new MenuItem { Header = "Выход (отключить VPN)" };
        exit.Click += (_, _) => Exit();
        _icon = new TaskbarIcon
        {
            IconSource = window.Icon,
            ToolTipText = "VlessVPN — дважды нажмите, чтобы открыть",
            ContextMenu = new ContextMenu { Items = { open, new Separator(), exit } }
        };
        _icon.TrayMouseDoubleClick += (_, _) => Restore();
        window.StateChanged += OnStateChanged;
        window.Closing += OnClosing;
        window.Closed += OnClosed;
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        if (_window.WindowState == WindowState.Minimized)
        {
            if (_enabled()) _window.Hide();
        }
        else _restoreState = _window.WindowState;
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_exitRequested || _shuttingDown() || !_enabled()) return;
        e.Cancel = true;
        _window.Hide();
    }

    public void Restore()
    {
        if (_disposed) return;
        _window.Show();
        _window.WindowState = _restoreState;
        _window.Activate();
    }

    public void Exit()
    {
        if (_disposed) return;
        _exitRequested = true;
        _window.Close();
    }

    private void OnClosed(object? sender, EventArgs e) => Dispose();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _window.StateChanged -= OnStateChanged;
        _window.Closing -= OnClosing;
        _window.Closed -= OnClosed;
        _icon.Dispose();
    }
}
