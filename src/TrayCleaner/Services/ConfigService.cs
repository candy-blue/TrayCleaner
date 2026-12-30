using System.IO;
using System.Text.Json;
using TrayCleaner.Models;

namespace TrayCleaner.Services;

public sealed class HiddenIconRule
{
    public string ExeName { get; set; } = string.Empty;
    public string ExePath { get; set; } = string.Empty;
    public string Guid { get; set; } = string.Empty;
    public uint UId { get; set; }
    public ulong LastHwnd { get; set; }
    public string Tooltip { get; set; } = string.Empty;

    public bool Matches(TrayIconItem item)
    {
        if (!string.IsNullOrEmpty(ExeName) && !string.IsNullOrEmpty(item.ExeName))
        {
            if (!ExeName.Equals(item.ExeName, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        else if (!string.IsNullOrEmpty(ExeName) || !string.IsNullOrEmpty(item.ExeName))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(Guid) && item.HasGuid && !string.IsNullOrEmpty(item.Guid))
            return Guid.Equals(item.Guid, StringComparison.OrdinalIgnoreCase);

        if (!string.IsNullOrEmpty(Guid))
            return false;

        return !item.HasGuid && UId == item.UId;
    }
}

public sealed class AppConfig
{
    public List<HiddenIconRule> HiddenItems { get; set; } = new();
    public bool RestoreOnExit { get; set; } = true;
    public string Language { get; set; } = string.Empty;
    public string ViewLayout { get; set; } = "list";
    public bool AutoCheckUpdates { get; set; } = true;
}

public sealed class ConfigService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public string ConfigPath { get; }
    public AppConfig Config { get; private set; } = new();

    public ConfigService()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "TrayCleaner");
        Directory.CreateDirectory(dir);
        ConfigPath = Path.Combine(dir, "config.json");
        Load();
    }

    public void Load()
    {
        try
        {
            if (!File.Exists(ConfigPath))
            {
                Config = new AppConfig();
                return;
            }
            var json = File.ReadAllText(ConfigPath);
            Config = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions) ?? new AppConfig();
            Config.HiddenItems ??= new List<HiddenIconRule>();
        }
        catch
        {
            Config = new AppConfig();
        }
    }

    public void Save()
    {
        try
        {
            var dir = Path.GetDirectoryName(ConfigPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(Config, JsonOptions);
            File.WriteAllText(ConfigPath, json);
        }
        catch
        {
            // Ignore write errors on read-only environments
        }
    }

    public bool ShouldHide(TrayIconItem item)
        => Config.HiddenItems.Any(r => r.Matches(item));

    public void SetHidden(TrayIconItem item, bool hidden)
    {
        Config.HiddenItems.RemoveAll(r => r.Matches(item));
        if (hidden)
        {
            Config.HiddenItems.Add(new HiddenIconRule
            {
                ExeName = item.ExeName,
                ExePath = item.ExePath,
                Guid = item.HasGuid ? item.Guid : string.Empty,
                UId = item.UId,
                LastHwnd = item.Hwnd,
                Tooltip = item.Tooltip
            });
        }
        Save();
    }

    public HiddenIconRule? FindRuleForGuidHydration(TrayIconItem item)
    {
        if (item.HasGuid || string.IsNullOrEmpty(item.ExeName))
            return null;

        var candidates = Config.HiddenItems
            .Where(r => !string.IsNullOrEmpty(r.Guid) &&
                        r.ExeName.Equals(item.ExeName, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (candidates.Count == 0)
            return null;

        if (item.UId != 0)
        {
            var byUid = candidates.FirstOrDefault(r => r.UId == item.UId);
            if (byUid != null) return byUid;
        }

        if (!string.IsNullOrWhiteSpace(item.Tooltip))
        {
            var firstLine = item.Tooltip.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
            if (!string.IsNullOrEmpty(firstLine))
            {
                var byTip = candidates.FirstOrDefault(r =>
                {
                    var rf = r.Tooltip.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
                    return !string.IsNullOrEmpty(rf) && rf.Equals(firstLine, StringComparison.OrdinalIgnoreCase);
                });
                if (byTip != null) return byTip;
            }
        }

        return candidates.Count == 1 ? candidates[0] : null;
    }

    public bool UpdateRuleMetadata(TrayIconItem item)
    {
        var rule = Config.HiddenItems.FirstOrDefault(r => r.Matches(item));
        if (rule == null) return false;

        bool changed = false;
        if (item.Hwnd != 0 && rule.LastHwnd != item.Hwnd)
        {
            rule.LastHwnd = item.Hwnd;
            changed = true;
        }
        if (!string.IsNullOrEmpty(item.ExePath) && !string.Equals(rule.ExePath, item.ExePath, StringComparison.OrdinalIgnoreCase))
        {
            rule.ExePath = item.ExePath;
            changed = true;
        }
        if (!string.IsNullOrEmpty(item.Tooltip) && rule.Tooltip != item.Tooltip)
        {
            rule.Tooltip = item.Tooltip;
            changed = true;
        }
        return changed;
    }

    public void ClearHidden()
    {
        Config.HiddenItems.Clear();
        Save();
    }
}
