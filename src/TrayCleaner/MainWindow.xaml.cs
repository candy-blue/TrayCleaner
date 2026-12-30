using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using TrayCleaner.Models;
using TrayCleaner.Services;
using CheckBox = System.Windows.Controls.CheckBox;

namespace TrayCleaner;

public partial class MainWindow : Window
{
    private const int DWMWA_CAPTION_COLOR = 35;
    private static readonly IntPtr HwndBroadcast = new(0xFFFF);

    private enum FilterMode
    {
        All,
        Visible,
        Hidden
    }

    private enum ConnectionState
    {
        Connecting,
        Connected,
        Failed,
        Error
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll")]
    private static extern bool SendNotifyMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr hObject);

    public static readonly DependencyProperty GridColumnsProperty =
        DependencyProperty.Register(nameof(GridColumns), typeof(int), typeof(MainWindow), new PropertyMetadata(3));

    public int GridColumns
    {
        get => (int)GetValue(GridColumnsProperty);
        set => SetValue(GridColumnsProperty, value);
    }

    private readonly App _app;
    private readonly List<TrayIconItem> _allItems = new();
    private readonly ObservableCollection<TrayIconItem> _filteredItems = new();
    private ConnectionState _connState = ConnectionState.Connecting;
    private FilterMode _filterMode = FilterMode.All;
    private string? _lastErrorMessage;
    private UpdateInfo? _pendingUpdate;
    private bool _isCheckingUpdate;
    private bool _isDownloadingUpdate;
    private bool _isInitialized;

    public MainWindow(App app)
    {
        InitializeComponent();
        _app = app;
        Icon = IconExtractor.LoadWindowIcon();
        IconList.ItemsSource = _filteredItems;

        AutoStartCheck.IsChecked = AutoStartService.IsEnabled();
        RestoreOnExitCheck.IsChecked = _app.ConfigService.Config.RestoreOnExit;

        ApplyLayout(_app.ConfigService.Config.ViewLayout, save: false);
        SyncLanguageButtons();
        LocalizationService.LanguageChanged += OnLanguageChanged;
        _isInitialized = true;
        UpdateFilterLabels();
        UpdateConnectionBadge();
        UpdateVersionButtonLabel();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            // Subtle light caption bar color (#F4F6FA in COLORREF BGR: 0x00FAF6F4)
            int captionColor = 0x00FAF6F4;
            DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref captionColor, sizeof(int));
        }
        catch
        {
            // Ignore on Windows 10 builds that do not support DWMWA_CAPTION_COLOR
        }
    }

    private void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (!_app.IsShuttingDown)
        {
            e.Cancel = true;
            Hide();
        }
        else
        {
            LocalizationService.LanguageChanged -= OnLanguageChanged;
        }
    }

    private void SyncLanguageButtons()
    {
        var isZh = LocalizationService.CurrentLanguage == LocalizationService.ZhCn;
        LangZhBtn.IsChecked = isZh;
        LangEnBtn.IsChecked = !isZh;
    }

    private void OnLanguageChanged()
    {
        SyncLanguageButtons();
        foreach (var item in _allItems)
        {
            item.NotifyLanguageChanged();
        }
        UpdateConnectionBadge();
        UpdateFilterLabels();
        UpdateSummary();
        UpdateVersionButtonLabel();
        if (_pendingUpdate != null && !_isDownloadingUpdate)
        {
            UpdateBannerText.Text = LocalizationService.Format("Str_UpdateAvailableFormat", _pendingUpdate.TagName);
        }
    }

    private void UpdateVersionButtonLabel()
    {
        if (!_isInitialized) return;
        var ver = UpdateService.GetCurrentVersionString();
        CheckUpdateButton.Content = _isCheckingUpdate
            ? LocalizationService.Get("Str_CheckingUpdate")
            : $"v{ver} · {LocalizationService.Get("Str_CheckUpdate")}";
    }

    private void ApplyLayout(string? layout, bool save)
    {
        bool isGrid = string.Equals(layout, "grid", StringComparison.OrdinalIgnoreCase);
        IconList.ItemsPanel = (ItemsPanelTemplate)FindResource(isGrid ? "GridItemsPanel" : "ListItemsPanel");
        IconList.ItemTemplate = (DataTemplate)FindResource(isGrid ? "GridItemTemplate" : "ListItemTemplate");
        IconList.Margin = isGrid ? new Thickness(-4, -4, -4, 0) : new Thickness(0);
        ViewListRadio.IsChecked = !isGrid;
        ViewGridRadio.IsChecked = isGrid;

        if (isGrid)
        {
            UpdateGridColumns();
        }

        if (save)
        {
            _app.ConfigService.Config.ViewLayout = isGrid ? "grid" : "list";
            _app.ConfigService.Save();
        }
    }

    private void IconScrollViewer_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (ViewGridRadio.IsChecked == true)
        {
            UpdateGridColumns();
        }
    }

    private void UpdateGridColumns()
    {
        double width = IconScrollViewer.ViewportWidth > 0
            ? IconScrollViewer.ViewportWidth
            : IconScrollViewer.ActualWidth;
        if (width <= 0) return;

        // Subtract right padding and keep cards comfortably wide (~198px+ per tile)
        double usable = Math.Max(0, width - 6.0);
        int cols = Math.Max(2, (int)Math.Floor((usable + 8.0) / 206.0));
        if (GridColumns != cols)
        {
            GridColumns = cols;
        }
    }

    private void ViewListRadio_Click(object sender, RoutedEventArgs e)
    {
        ApplyLayout("list", save: true);
    }

    private void ViewGridRadio_Click(object sender, RoutedEventArgs e)
    {
        ApplyLayout("grid", save: true);
    }

    private void LangZhBtn_Click(object sender, RoutedEventArgs e)
    {
        if (LocalizationService.CurrentLanguage == LocalizationService.ZhCn) return;
        _app.ConfigService.Config.Language = LocalizationService.ZhCn;
        _app.ConfigService.Save();
        LocalizationService.ApplyLanguage(LocalizationService.ZhCn);
    }

    private void LangEnBtn_Click(object sender, RoutedEventArgs e)
    {
        if (LocalizationService.CurrentLanguage == LocalizationService.EnUs) return;
        _app.ConfigService.Config.Language = LocalizationService.EnUs;
        _app.ConfigService.Save();
        LocalizationService.ApplyLanguage(LocalizationService.EnUs);
    }

    private void SetConnectionState(ConnectionState state, string? errorMessage = null)
    {
        _connState = state;
        _lastErrorMessage = errorMessage;
        UpdateConnectionBadge();
        UpdateSummary();
    }

    private void UpdateConnectionBadge()
    {
        bool ok = _connState == ConnectionState.Connected;
        StatusText.Text = _connState switch
        {
            ConnectionState.Connected => LocalizationService.Get("Str_StatusConnected"),
            ConnectionState.Failed => LocalizationService.Get("Str_StatusFailed"),
            ConnectionState.Error => LocalizationService.Get("Str_StatusError"),
            _ => LocalizationService.Get("Str_StatusConnecting")
        };

        StatusPill.Background = (SolidColorBrush)FindResource(ok ? "ConnectedBgBrush" : "DisconnectedBgBrush");
        StatusDot.Fill = (SolidColorBrush)FindResource(ok ? "ConnectedFgBrush" : "DisconnectedFgBrush");
        StatusText.Foreground = (SolidColorBrush)FindResource(ok ? "ConnectedFgBrush" : "DisconnectedFgBrush");
    }

    private void UpdateFilterLabels()
    {
        if (!_isInitialized) return;
        var total = _allItems.Count;
        var hidden = _allItems.Count(i => i.IsHidden);
        var visible = total - hidden;

        FilterAllRadio.Content = $"{LocalizationService.Get("Str_FilterAll")} ({total})";
        FilterVisibleRadio.Content = $"{LocalizationService.Get("Str_FilterVisible")} ({visible})";
        FilterHiddenRadio.Content = $"{LocalizationService.Get("Str_FilterHidden")} ({hidden})";

        RestoreAllButton.IsEnabled = hidden > 0 || _app.ConfigService.Config.HiddenItems.Count > 0;
    }

    private void UpdateSummary()
    {
        if (!_isInitialized) return;

        var total = _allItems.Count;
        var hidden = _allItems.Count(i => i.IsHidden);

        SummaryText.Text = _connState switch
        {
            ConnectionState.Connected => LocalizationService.Format("Str_SummaryFormat", total, hidden),
            ConnectionState.Connecting => LocalizationService.Get("Str_SummaryConnecting"),
            ConnectionState.Failed => !string.IsNullOrEmpty(_lastErrorMessage)
                ? _lastErrorMessage
                : LocalizationService.Get("Str_SummaryAttachFailed"),
            ConnectionState.Error => !string.IsNullOrEmpty(_lastErrorMessage)
                ? _lastErrorMessage
                : LocalizationService.Get("Str_SummaryDisconnected"),
            _ => LocalizationService.Get("Str_SummaryDisconnected")
        };
        SummaryText.ToolTip = (_connState is ConnectionState.Failed or ConnectionState.Error) && !string.IsNullOrEmpty(_app.HookInjector.LastAttachResult.Diagnostic)
            ? _app.HookInjector.LastAttachResult.Diagnostic
            : null;

        bool isEmpty = _filteredItems.Count == 0;
        EmptyState.Visibility = isEmpty ? Visibility.Visible : Visibility.Collapsed;
        if (isEmpty)
        {
            bool isFiltering = _allItems.Count > 0 && (!string.IsNullOrWhiteSpace(SearchBox.Text) || _filterMode != FilterMode.All);
            EmptyTitleText.Text = LocalizationService.Get(isFiltering ? "Str_EmptySearchTitle" : "Str_EmptyTitle");
            EmptyHintText.Text = LocalizationService.Get(isFiltering ? "Str_EmptySearchHint" : "Str_EmptyHint");
        }
    }

    private void ApplyFilter()
    {
        if (!_isInitialized) return;

        var q = SearchBox.Text.Trim();
        ClearSearchButton.Visibility = string.IsNullOrEmpty(SearchBox.Text) ? Visibility.Collapsed : Visibility.Visible;

        _filteredItems.Clear();

        IEnumerable<TrayIconItem> source = _allItems;
        source = _filterMode switch
        {
            FilterMode.Visible => source.Where(i => !i.IsHidden),
            FilterMode.Hidden => source.Where(i => i.IsHidden),
            _ => source
        };

        if (!string.IsNullOrEmpty(q))
        {
            source = source.Where(i =>
                i.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                i.ExeName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                i.Tooltip.Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        foreach (var item in source.OrderByDescending(i => i.IsHidden).ThenBy(i => i.DisplayName, StringComparer.OrdinalIgnoreCase))
        {
            _filteredItems.Add(item);
        }

        UpdateFilterLabels();
        UpdateSummary();
    }

    public async Task InitializeAndRefreshAsync(bool broadcastIfEmpty)
    {
        RefreshButton.IsEnabled = false;
        try
        {
            var attached = await _app.HookInjector.EnsureAttachedAsync();
            if (!attached)
            {
                var res = _app.HookInjector.LastAttachResult;
                var msg = res.HasZoneIdentifier
                    ? LocalizationService.Get("Str_SummaryAttachFailedMotw")
                    : $"{LocalizationService.Get("Str_SummaryAttachFailed")}  [{res.Diagnostic}]";
                SetConnectionState(ConnectionState.Failed, msg);
                return;
            }

            SetConnectionState(ConnectionState.Connected);

            var ownPid = (uint)Environment.ProcessId;

            if (Win10TrayEnumerator.IsSupportedOs)
            {
                var seeded = await Task.Run(Win10TrayEnumerator.Enumerate);
                seeded.RemoveAll(i => i.Pid == ownPid);
                await _app.PipeClient.SeedIconsAsync(seeded);
                // Also scan both Win10 toolbars directly inside explorer.exe to recover any TBSTATE_HIDDEN icons
                await _app.PipeClient.ScanToolbarAsync();
            }

            // Re-seed saved hidden icons that still have a live matching window (covers Win10/Win11 restarts & upgrades)
            await TrySeedSavedHiddenHwndsAsync();

            var live = await _app.PipeClient.ListIconsAsync();
            if (broadcastIfEmpty && live.Count(i => i.Pid != ownPid) == 0)
            {
                var msgTaskbar = RegisterWindowMessageW("TaskbarCreated");
                if (msgTaskbar != 0)
                {
                    SendNotifyMessageW(HwndBroadcast, msgTaskbar, IntPtr.Zero, IntPtr.Zero);
                    await Task.Delay(Win10TrayEnumerator.IsSupportedOs ? 500 : 800);
                    live = await _app.PipeClient.ListIconsAsync();
                    if (!Win10TrayEnumerator.IsSupportedOs && live.Count(i => i.Pid != ownPid) == 0)
                    {
                        await Task.Delay(700);
                        live = await _app.PipeClient.ListIconsAsync();
                    }
                }
            }

            bool configDirty = false;
            _allItems.Clear();
            foreach (var dto in live)
            {
                // Never allow hiding TrayCleaner itself
                if (dto.Pid == ownPid) continue;

                var item = new TrayIconItem
                {
                    Hwnd = dto.Hwnd,
                    UId = dto.UId,
                    HasGuid = dto.HasGuid,
                    Guid = dto.Guid,
                    Pid = dto.Pid,
                    ExePath = dto.ExePath,
                    ExeName = dto.ExeName,
                    Tooltip = dto.Tooltip,
                    IsHidden = dto.IsHidden,
                    IconSource = IconExtractor.DecodeOrFallback(dto.IconBgraBase64, dto.ExePath)
                };

                // Hydrate GUID from persisted rule if discovered via toolbar scan (which lacks GUID)
                if (!item.HasGuid)
                {
                    var guidRule = _app.ConfigService.FindRuleForGuidHydration(item);
                    if (guidRule != null)
                    {
                        item.HasGuid = true;
                        item.Guid = guidRule.Guid;
                    }
                }

                // Apply persisted user choice if not already hidden
                if (!item.IsHidden && _app.ConfigService.ShouldHide(item))
                {
                    var (ok, _) = await _app.PipeClient.SetHiddenAsync(item.Hwnd, item.UId, item.HasGuid, item.Guid, true);
                    if (ok) item.IsHidden = true;
                }

                if (item.IsHidden && _app.ConfigService.UpdateRuleMetadata(item))
                {
                    configDirty = true;
                }

                _allItems.Add(item);
            }

            if (configDirty)
            {
                _app.ConfigService.Save();
            }

            ApplyFilter();
        }
        catch (Exception ex)
        {
            SetConnectionState(ConnectionState.Error, LocalizationService.TranslateError(ex));
        }
        finally
        {
            RefreshButton.IsEnabled = true;
        }
    }

    private async Task TrySeedSavedHiddenHwndsAsync()
    {
        var saved = _app.ConfigService.Config.HiddenItems;
        if (saved.Count == 0) return;

        var toSeed = new List<PipeIconDto>();
        foreach (var rule in saved)
        {
            if (rule.LastHwnd == 0) continue;
            var hwnd = new IntPtr(unchecked((long)rule.LastHwnd));
            if (!IsWindow(hwnd)) continue;

            GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == 0 || pid == (uint)Environment.ProcessId) continue;

            var exePath = QueryProcessPath(pid);
            var exeName = !string.IsNullOrEmpty(exePath) ? Path.GetFileName(exePath) : string.Empty;
            if (!string.IsNullOrEmpty(rule.ExeName) && !string.IsNullOrEmpty(exeName) &&
                !rule.ExeName.Equals(exeName, StringComparison.OrdinalIgnoreCase))
            {
                continue; // HWND was reused by a different process
            }

            toSeed.Add(new PipeIconDto
            {
                Hwnd = rule.LastHwnd,
                UId = rule.UId,
                HasGuid = !string.IsNullOrEmpty(rule.Guid),
                Guid = rule.Guid,
                Pid = pid,
                ExePath = !string.IsNullOrEmpty(exePath) ? exePath : rule.ExePath,
                ExeName = !string.IsNullOrEmpty(exeName) ? exeName : rule.ExeName,
                Tooltip = rule.Tooltip,
                IsHidden = true
            });
        }

        if (toSeed.Count > 0)
        {
            await _app.PipeClient.SeedIconsAsync(toSeed);
        }
    }

    private static string QueryProcessPath(uint pid)
    {
        const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        var hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProc == IntPtr.Zero) return string.Empty;
        try
        {
            var sb = new StringBuilder(512);
            uint size = (uint)sb.Capacity;
            return QueryFullProcessImageNameW(hProc, 0, sb, ref size) ? sb.ToString(0, (int)size) : string.Empty;
        }
        finally
        {
            CloseHandle(hProc);
        }
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        await InitializeAndRefreshAsync(broadcastIfEmpty: !Win10TrayEnumerator.IsSupportedOs);
    }

    private async void IconToggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox cb || cb.Tag is not TrayIconItem item)
            return;

        var targetHidden = cb.IsChecked == true;
        cb.IsEnabled = false;
        try
        {
            var (ok, _) = await _app.PipeClient.SetHiddenAsync(item.Hwnd, item.UId, item.HasGuid, item.Guid, targetHidden);
            if (ok)
            {
                item.IsHidden = targetHidden;
                _app.ConfigService.SetHidden(item, targetHidden);
                ApplyFilter();
            }
            else
            {
                cb.IsChecked = item.IsHidden;
                System.Windows.MessageBox.Show(
                    LocalizationService.Format("Str_ToggleFailedFormat", item.DisplayName),
                    LocalizationService.Get("Str_AppName", "TrayCleaner"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            cb.IsChecked = item.IsHidden;
            System.Windows.MessageBox.Show(
                LocalizationService.Format("Str_OpFailedFormat", ex.Message),
                LocalizationService.Get("Str_AppName", "TrayCleaner"),
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            cb.IsEnabled = true;
        }
    }

    public async Task RestoreAllAsync()
    {
        RestoreAllButton.IsEnabled = false;
        try
        {
            if (_connState == ConnectionState.Connected)
            {
                if (Win10TrayEnumerator.IsSupportedOs)
                {
                    await _app.PipeClient.ScanToolbarAsync();
                }

                foreach (var item in _allItems.Where(i => i.IsHidden))
                {
                    await _app.PipeClient.SetHiddenAsync(item.Hwnd, item.UId, item.HasGuid, item.Guid, false);
                }

                await _app.PipeClient.UnhideAllAsync();
            }
            _app.ConfigService.ClearHidden();
            foreach (var item in _allItems)
            {
                item.IsHidden = false;
            }
            ApplyFilter();

            if (_connState == ConnectionState.Connected)
            {
                await InitializeAndRefreshAsync(broadcastIfEmpty: false);
            }
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(
                LocalizationService.Format("Str_RestoreFailedFormat", ex.Message),
                LocalizationService.Get("Str_AppName", "TrayCleaner"),
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            UpdateFilterLabels();
        }
    }

    private async void RestoreAllButton_Click(object sender, RoutedEventArgs e)
    {
        await RestoreAllAsync();
    }

    private void FilterRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        if (FilterVisibleRadio.IsChecked == true)
            _filterMode = FilterMode.Visible;
        else if (FilterHiddenRadio.IsChecked == true)
            _filterMode = FilterMode.Hidden;
        else
            _filterMode = FilterMode.All;

        ApplyFilter();
    }

    private void SearchBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        ApplyFilter();
    }

    private void ClearSearchButton_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBox.Focus();
    }

    private void AutoStartCheck_Click(object sender, RoutedEventArgs e)
    {
        AutoStartService.SetEnabled(AutoStartCheck.IsChecked == true);
    }

    private void RestoreOnExitCheck_Click(object sender, RoutedEventArgs e)
    {
        _app.ConfigService.Config.RestoreOnExit = RestoreOnExitCheck.IsChecked == true;
        _app.ConfigService.Save();
    }

    private async void CheckUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        await CheckForUpdatesAsync(userInitiated: true);
    }

    public async Task CheckForUpdatesAsync(bool userInitiated)
    {
        if (_isCheckingUpdate || _isDownloadingUpdate) return;
        _isCheckingUpdate = true;
        CheckUpdateButton.IsEnabled = false;
        UpdateVersionButtonLabel();
        try
        {
            var info = await _app.UpdateService.CheckForUpdateAsync();
            if (info.IsUpdateAvailable)
            {
                _pendingUpdate = info;
                UpdateBannerText.Text = LocalizationService.Format("Str_UpdateAvailableFormat", info.TagName);
                UpdateProgressBar.Visibility = Visibility.Collapsed;
                UpdateNowButton.IsEnabled = true;
                ReleaseNotesButton.Visibility = string.IsNullOrEmpty(info.HtmlUrl) ? Visibility.Collapsed : Visibility.Visible;
                UpdateBanner.Visibility = Visibility.Visible;
            }
            else if (userInitiated)
            {
                System.Windows.MessageBox.Show(
                    LocalizationService.Format("Str_UpToDateFormat", UpdateService.GetCurrentVersionString()),
                    LocalizationService.Get("Str_AppName", "TrayCleaner"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
        }
        catch (Exception ex)
        {
            if (userInitiated)
            {
                System.Windows.MessageBox.Show(
                    LocalizationService.Format("Str_UpdateCheckFailedFormat", ex.Message),
                    LocalizationService.Get("Str_AppName", "TrayCleaner"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }
        finally
        {
            _isCheckingUpdate = false;
            CheckUpdateButton.IsEnabled = true;
            UpdateVersionButtonLabel();
        }
    }

    private async void UpdateNowButton_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingUpdate == null || _isDownloadingUpdate) return;

        var targetDir = AppContext.BaseDirectory.TrimEnd('\\', '/');
        if (!UpdateService.IsDirectoryWritable(targetDir))
        {
            System.Windows.MessageBox.Show(
                LocalizationService.Get("Str_UpdateReadOnlyDir"),
                LocalizationService.Get("Str_AppName", "TrayCleaner"),
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            OpenUrl(_pendingUpdate.HtmlUrl);
            return;
        }

        _isDownloadingUpdate = true;
        UpdateNowButton.IsEnabled = false;
        DismissUpdateButton.IsEnabled = false;
        UpdateProgressBar.Value = 0;
        UpdateProgressBar.Visibility = Visibility.Visible;
        UpdateBannerText.Text = LocalizationService.Format("Str_UpdateDownloadingFormat", 0);

        try
        {
            var progress = new Progress<int>(pct =>
            {
                UpdateProgressBar.Value = pct;
                UpdateBannerText.Text = LocalizationService.Format("Str_UpdateDownloadingFormat", pct);
            });

            var extractedDir = await _app.UpdateService.DownloadAndExtractAsync(
                _pendingUpdate,
                progress,
                onVerifying: () => Dispatcher.Invoke(() =>
                {
                    UpdateBannerText.Text = LocalizationService.Get("Str_UpdateVerifying");
                }));

            UpdateBannerText.Text = LocalizationService.Get("Str_UpdateApplying");
            _app.UpdateService.StartApplyScript(extractedDir, targetDir, Environment.ProcessId);
            await _app.ExitApplicationAsync();
        }
        catch (Exception ex)
        {
            _isDownloadingUpdate = false;
            UpdateNowButton.IsEnabled = true;
            DismissUpdateButton.IsEnabled = true;
            UpdateProgressBar.Visibility = Visibility.Collapsed;
            UpdateBannerText.Text = LocalizationService.Format("Str_UpdateAvailableFormat", _pendingUpdate.TagName);
            System.Windows.MessageBox.Show(
                LocalizationService.Format("Str_UpdateFailedFormat", ex.Message),
                LocalizationService.Get("Str_AppName", "TrayCleaner"),
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private void ReleaseNotesButton_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingUpdate != null)
        {
            OpenUrl(_pendingUpdate.HtmlUrl);
        }
    }

    private void DismissUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        UpdateBanner.Visibility = Visibility.Collapsed;
    }

    private static void OpenUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignore browser launch errors
        }
    }
}
