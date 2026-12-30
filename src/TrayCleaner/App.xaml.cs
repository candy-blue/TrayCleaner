using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Forms;
using TrayCleaner.Services;
using Application = System.Windows.Application;

namespace TrayCleaner;

public partial class App : Application
{
    private const string SingleInstanceMutexName = @"Local\TrayCleaner_SingleInstance_Mutex";

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    private Mutex? _singleInstanceMutex;
    private NotifyIcon? _notifyIcon;
    private ToolStripMenuItem? _menuOpen;
    private ToolStripMenuItem? _menuRestoreAll;
    private ToolStripMenuItem? _menuCheckUpdate;
    private ToolStripMenuItem? _menuExit;
    private System.Drawing.Icon? _trayIconHandle;
    private TaskbarCreatedWatcher? _taskbarWatcher;
    private MainWindow? _mainWindow;

    public PipeClient PipeClient { get; } = new();
    public HookInjector HookInjector { get; private set; } = null!;
    public ConfigService ConfigService { get; } = new();
    public UpdateService UpdateService { get; } = new();
    public bool IsShuttingDown { get; private set; }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        LocalizationService.ApplyLanguage(ConfigService.Config.Language);

        _singleInstanceMutex = new Mutex(true, SingleInstanceMutexName, out var createdNew);
        if (!createdNew)
        {
            System.Windows.MessageBox.Show(
                LocalizationService.Get("Str_AlreadyRunning"),
                LocalizationService.Get("Str_AppName", "TrayCleaner"),
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown();
            return;
        }

        HookInjector = new HookInjector(PipeClient);
        SetupTrayIcon();
        LocalizationService.LanguageChanged += OnLanguageChanged;
        SetupTaskbarWatcher();

        _mainWindow = new MainWindow(this);
        var startMinimized = e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        if (!startMinimized)
        {
            _mainWindow.Show();
        }

        await _mainWindow.InitializeAndRefreshAsync(broadcastIfEmpty: true);

        if (ConfigService.Config.AutoCheckUpdates)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(3000);
                if (!IsShuttingDown && _mainWindow != null)
                {
                    await Dispatcher.InvokeAsync(async () =>
                    {
                        await _mainWindow.CheckForUpdatesAsync(userInitiated: false);
                    });
                }
            });
        }
    }

    private void SetupTrayIcon()
    {
        _trayIconHandle = IconExtractor.CreateAppTrayIcon();
        var menu = new ContextMenuStrip();

        _menuOpen = new ToolStripMenuItem(LocalizationService.Get("Str_TrayOpen"), null, (_, _) => ShowMainWindow());
        _menuRestoreAll = new ToolStripMenuItem(LocalizationService.Get("Str_TrayRestoreAll"), null, async (_, _) =>
        {
            if (_mainWindow != null)
                await _mainWindow.RestoreAllAsync();
        });
        _menuCheckUpdate = new ToolStripMenuItem(LocalizationService.Get("Str_TrayCheckUpdate"), null, async (_, _) =>
        {
            ShowMainWindow();
            if (_mainWindow != null)
                await _mainWindow.CheckForUpdatesAsync(userInitiated: true);
        });
        _menuExit = new ToolStripMenuItem(LocalizationService.Get("Str_TrayExit"), null, async (_, _) => await ExitApplicationAsync());

        menu.Items.Add(_menuOpen);
        menu.Items.Add(_menuRestoreAll);
        menu.Items.Add(_menuCheckUpdate);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_menuExit);

        _notifyIcon = new NotifyIcon
        {
            Icon = _trayIconHandle,
            Text = LocalizationService.Get("Str_TrayTooltip"),
            Visible = true,
            ContextMenuStrip = menu
        };
        _notifyIcon.DoubleClick += (_, _) => ShowMainWindow();
    }

    private void OnLanguageChanged()
    {
        if (_notifyIcon != null)
        {
            var tip = LocalizationService.Get("Str_TrayTooltip");
            _notifyIcon.Text = tip.Length > 63 ? tip[..63] : tip;
        }
        if (_menuOpen != null) _menuOpen.Text = LocalizationService.Get("Str_TrayOpen");
        if (_menuRestoreAll != null) _menuRestoreAll.Text = LocalizationService.Get("Str_TrayRestoreAll");
        if (_menuCheckUpdate != null) _menuCheckUpdate.Text = LocalizationService.Get("Str_TrayCheckUpdate");
        if (_menuExit != null) _menuExit.Text = LocalizationService.Get("Str_TrayExit");
    }

    private void SetupTaskbarWatcher()
    {
        _taskbarWatcher = new TaskbarCreatedWatcher();
        _taskbarWatcher.TaskbarCreated += async () =>
        {
            await Task.Delay(800);
            if (_mainWindow != null && !IsShuttingDown)
            {
                await Dispatcher.InvokeAsync(async () =>
                {
                    await _mainWindow.InitializeAndRefreshAsync(broadcastIfEmpty: true);
                });
            }
        };
    }

    public void ShowMainWindow()
    {
        if (_mainWindow == null) return;
        _mainWindow.Show();
        if (_mainWindow.WindowState == WindowState.Minimized)
            _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Activate();
    }

    public async Task ExitApplicationAsync()
    {
        if (IsShuttingDown) return;
        IsShuttingDown = true;

        LocalizationService.LanguageChanged -= OnLanguageChanged;

        try
        {
            await HookInjector.DetachAsync(ConfigService.Config.RestoreOnExit);
        }
        catch
        {
            // Ignore detach errors on exit
        }

        _taskbarWatcher?.Dispose();
        if (_notifyIcon != null)
        {
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _notifyIcon = null;
        }
        _trayIconHandle?.Dispose();
        _trayIconHandle = null;

        _singleInstanceMutex?.ReleaseMutex();
        _singleInstanceMutex?.Dispose();
        _singleInstanceMutex = null;

        Shutdown();
    }

    private sealed class TaskbarCreatedWatcher : NativeWindow, IDisposable
    {
        private readonly uint _msgTaskbarCreated;
        public event Action? TaskbarCreated;

        public TaskbarCreatedWatcher()
        {
            _msgTaskbarCreated = RegisterWindowMessageW("TaskbarCreated");
            CreateHandle(new CreateParams { Caption = "TrayCleanerWatcher" });
        }

        protected override void WndProc(ref Message m)
        {
            if (_msgTaskbarCreated != 0 && (uint)m.Msg == _msgTaskbarCreated)
            {
                TaskbarCreated?.Invoke();
            }
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            DestroyHandle();
        }
    }
}
