using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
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

    private readonly App _app;
    private readonly List<TrayIconItem> _allItems = new();
    private readonly ObservableCollection<TrayIconItem> _filteredItems = new();
    private ConnectionState _connState = ConnectionState.Connecting;
    private FilterMode _filterMode = FilterMode.All;
    private string? _lastErrorMessage;
    private bool _isInitialized;

    public MainWindow(App app)
    {
        InitializeComponent();
        _app = app;
        Icon = IconExtractor.LoadWindowIcon();
        IconList.ItemsSource = _filteredItems;

        AutoStartCheck.IsChecked = AutoStartService.IsEnabled();
        RestoreOnExitCheck.IsChecked = _app.ConfigService.Config.RestoreOnExit;

        SyncLanguageButtons();
        LocalizationService.LanguageChanged += OnLanguageChanged;
        _isInitialized = true;
        UpdateFilterLabels();
        UpdateConnectionBadge();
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
            }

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

                // Apply persisted user choice if not already hidden
                if (!item.IsHidden && _app.ConfigService.ShouldHide(item))
                {
                    var (ok, _) = await _app.PipeClient.SetHiddenAsync(item.Hwnd, item.UId, item.HasGuid, item.Guid, true);
                    if (ok) item.IsHidden = true;
                }

                _allItems.Add(item);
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
                await _app.PipeClient.UnhideAllAsync();
            }
            _app.ConfigService.ClearHidden();
            foreach (var item in _allItems)
            {
                item.IsHidden = false;
            }
            ApplyFilter();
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
}
