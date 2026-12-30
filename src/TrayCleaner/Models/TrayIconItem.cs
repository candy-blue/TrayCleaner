using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media.Imaging;
using TrayCleaner.Services;

namespace TrayCleaner.Models;

public sealed class TrayIconItem : INotifyPropertyChanged
{
    private bool _isHidden;
    private string _tooltip = string.Empty;
    private BitmapSource? _iconSource;
    private string _exeName = string.Empty;
    private string _exePath = string.Empty;

    public ulong Hwnd { get; set; }
    public uint UId { get; set; }
    public bool HasGuid { get; set; }
    public string Guid { get; set; } = string.Empty;
    public uint Pid { get; set; }

    public string ExePath
    {
        get => _exePath;
        set
        {
            if (_exePath != value)
            {
                _exePath = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(DisplayName));
                OnPropertyChanged(nameof(CardTooltip));
            }
        }
    }

    public string ExeName
    {
        get => _exeName;
        set
        {
            if (_exeName != value)
            {
                _exeName = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(DisplayName));
            }
        }
    }

    public string Tooltip
    {
        get => _tooltip;
        set
        {
            if (_tooltip != value)
            {
                _tooltip = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(DisplayName));
                OnPropertyChanged(nameof(CardTooltip));
            }
        }
    }

    public string DisplayName
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Tooltip))
            {
                var firstLine = Tooltip.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(firstLine))
                    return firstLine.Trim();
            }
            if (!string.IsNullOrWhiteSpace(ExeName))
                return ExeName;
            return LocalizationService.Format("Str_UnknownWindowFormat", Hwnd);
        }
    }

    public string? CardTooltip
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(Tooltip))
                parts.Add(Tooltip.Trim());
            if (!string.IsNullOrWhiteSpace(ExePath))
                parts.Add(ExePath.Trim());
            return parts.Count > 0 ? string.Join(Environment.NewLine, parts) : null;
        }
    }

    public void NotifyLanguageChanged()
    {
        OnPropertyChanged(nameof(DisplayName));
    }

    public BitmapSource? IconSource
    {
        get => _iconSource;
        set
        {
            if (!ReferenceEquals(_iconSource, value))
            {
                _iconSource = value;
                OnPropertyChanged();
            }
        }
    }

    public bool IsHidden
    {
        get => _isHidden;
        set
        {
            if (_isHidden != value)
            {
                _isHidden = value;
                OnPropertyChanged();
            }
        }
    }

    public string IdentityKey =>
        HasGuid && !string.IsNullOrEmpty(Guid)
            ? $"guid:{Guid.ToLowerInvariant()}"
            : $"hwnd:{Hwnd}:uid:{UId}";

    public string PersistentKey =>
        HasGuid && !string.IsNullOrEmpty(Guid)
            ? $"{ExeName.ToLowerInvariant()}|guid:{Guid.ToLowerInvariant()}"
            : $"{ExeName.ToLowerInvariant()}|uid:{UId}";

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
