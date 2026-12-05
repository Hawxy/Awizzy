using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;
using Awizzy.Core.Abstractions;
using Awizzy.Core.Models;
using Awizzy.Core.Services;

namespace Awizzy.App.Services;

public sealed class TrayIconManager : IDisposable
{
    private readonly WorkspaceState _state;
    private readonly ISessionManager _sessionManager;
    private readonly Action _showMainWindow;
    private readonly Action _exit;
    private readonly TrayIcon _trayIcon;
    private readonly DispatcherTimer _refreshTimer;
    private string? _menuSignature;

    public TrayIconManager(
        WorkspaceState state,
        ISessionManager sessionManager,
        Action showMainWindow,
        Action exit)
    {
        _state = state;
        _sessionManager = sessionManager;
        _showMainWindow = showMainWindow;
        _exit = exit;

        // The macOS status bar renders a small PNG; .ico is the Windows tray format.
        var iconAsset = OperatingSystem.IsMacOS()
            ? "avares://Awizzy.App/Assets/tray-icon.png"
            : "avares://Awizzy.App/Assets/app-icon.ico";
        _trayIcon = new TrayIcon
        {
            Icon = new WindowIcon(AssetLoader.Open(new Uri(iconAsset))),
            ToolTipText = "Awizzy",
        };
        _trayIcon.Clicked += (_, _) => _showMainWindow();

        _sessionManager.SessionChanged += OnSessionChanged;
        // Sync adds and removes sessions without session-state events, so refresh periodically too.
        _refreshTimer = new DispatcherTimer(
            TimeSpan.FromSeconds(15), DispatcherPriority.Background, (_, _) => RebuildMenu());
        _refreshTimer.Start();
        RebuildMenu();

        TrayIcon.SetIcons(Avalonia.Application.Current!, [_trayIcon]);
    }

    private void OnSessionChanged(object? sender, SessionChangedEventArgs e) =>
        Dispatcher.UIThread.Post(RebuildMenu);

    private void RebuildMenu()
    {
        // Only running sessions are listed; unchecking one stops it. Everything else
        // is managed from the main window.
        var active = _state.Workspace.Sessions
            .Where(s => s.State is SessionState.Active or SessionState.Refreshing or SessionState.Starting)
            .OrderBy(s => s.AccountName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(s => s.RoleName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Replacing the menu recreates native NSMenu items on macOS, which is
        // costly and exercises fragile interop, so skip no-op rebuilds.
        var signature = string.Join("\n", active.Select(s => $"{s.Id}|{s.AccountName}|{s.RoleName}"));
        if (signature == _menuSignature)
            return;
        _menuSignature = signature;

        var menu = new NativeMenu();

        var open = new NativeMenuItem("Open Awizzy");
        open.Click += (_, _) => _showMainWindow();
        menu.Add(open);
        menu.Add(new NativeMenuItemSeparator());
        foreach (var session in active)
        {
            var item = new NativeMenuItem($"{session.AccountName} / {session.RoleName}")
            {
                ToggleType = MenuItemToggleType.CheckBox,
                IsChecked = true,
            };
            var sessionId = session.Id;
            item.Click += async (_, _) =>
            {
                try
                {
                    await _sessionManager.StopSessionAsync(sessionId);
                }
                catch
                {
                    // The session lands in Error state, which the menu and main window both show.
                }
            };
            menu.Add(item);
        }
        if (active.Count > 0)
            menu.Add(new NativeMenuItemSeparator());

        var quit = new NativeMenuItem("Quit");
        quit.Click += (_, _) => _exit();
        menu.Add(quit);

        _trayIcon.Menu = menu;
    }

    public void Dispose()
    {
        _refreshTimer.Stop();
        _sessionManager.SessionChanged -= OnSessionChanged;
        _trayIcon.Dispose();
    }
}
