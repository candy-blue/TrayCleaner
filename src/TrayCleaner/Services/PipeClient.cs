using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace TrayCleaner.Services;

public sealed class PipeIconDto
{
    public ulong Hwnd { get; set; }
    public uint UId { get; set; }
    public bool HasGuid { get; set; }
    public string Guid { get; set; } = string.Empty;
    public uint Pid { get; set; }
    public bool IsHidden { get; set; }
    public string ExePath { get; set; } = string.Empty;
    public string ExeName { get; set; } = string.Empty;
    public string Tooltip { get; set; } = string.Empty;
    public string IconBgraBase64 { get; set; } = string.Empty;
}

public sealed class PingResult
{
    public bool Ok { get; set; }
    public uint Pid { get; set; }
    public string Version { get; set; } = string.Empty;
}

public sealed class ToolbarVisibilityResult
{
    public bool Ok { get; set; }
    public bool InTaskbarVisible { get; set; }
    public bool InOverflowVisible { get; set; }
    public bool InTaskbarHidden { get; set; }
    public bool InOverflowHidden { get; set; }
    public bool IsVisible => InTaskbarVisible || InOverflowVisible;

    public override string ToString() =>
        $"taskbarVis={InTaskbarVisible}, overflowVis={InOverflowVisible}, taskbarHidden={InTaskbarHidden}, overflowHidden={InOverflowHidden}";
}

public sealed class PipeClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private static string GetPipeName()
    {
        var sessionId = Process.GetCurrentProcess().SessionId;
        return $"TrayCleanerPipe_{sessionId}";
    }

    private static async Task<string?> SendRawAsync(object payload, int connectTimeoutMs = 800, CancellationToken ct = default)
    {
        using var pipe = new NamedPipeClientStream(".", GetPipeName(), PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(connectTimeoutMs, ct).ConfigureAwait(false);

        var json = JsonSerializer.Serialize(payload, JsonOptions) + "\n";
        var bytes = Encoding.UTF8.GetBytes(json);
        await pipe.WriteAsync(bytes, ct).ConfigureAwait(false);
        await pipe.FlushAsync(ct).ConfigureAwait(false);

        using var reader = new StreamReader(pipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
        return await reader.ReadLineAsync(ct).ConfigureAwait(false);
    }

    public string LastPingError { get; private set; } = string.Empty;

    public async Task<PingResult?> PingAsync(int timeoutMs = 400, CancellationToken ct = default)
    {
        try
        {
            var resp = await SendRawAsync(new { cmd = "PING" }, timeoutMs, ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(resp))
            {
                LastPingError = "Empty pipe response";
                return null;
            }
            var parsed = JsonSerializer.Deserialize<PingResult>(resp, JsonOptions);
            LastPingError = parsed is { Ok: true } ? string.Empty : $"Invalid ping response: {resp}";
            return parsed;
        }
        catch (Exception ex)
        {
            LastPingError = $"{ex.GetType().Name}: {ex.Message}";
            return null;
        }
    }

    public async Task<List<PipeIconDto>> ListIconsAsync(CancellationToken ct = default)
    {
        var resp = await SendRawAsync(new { cmd = "LIST" }, 1500, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(resp)) return new List<PipeIconDto>();

        using var doc = JsonDocument.Parse(resp);
        if (!doc.RootElement.TryGetProperty("icons", out var iconsElem) || iconsElem.ValueKind != JsonValueKind.Array)
            return new List<PipeIconDto>();

        var result = new List<PipeIconDto>();
        foreach (var el in iconsElem.EnumerateArray())
        {
            result.Add(new PipeIconDto
            {
                Hwnd = el.TryGetProperty("hwnd", out var pHwnd) ? pHwnd.GetUInt64() : 0,
                UId = el.TryGetProperty("uId", out var pUid) ? pUid.GetUInt32() : 0,
                HasGuid = el.TryGetProperty("hasGuid", out var pHasGuid) && pHasGuid.GetBoolean(),
                Guid = el.TryGetProperty("guid", out var pGuid) ? (pGuid.GetString() ?? "") : "",
                Pid = el.TryGetProperty("pid", out var pPid) ? pPid.GetUInt32() : 0,
                IsHidden = el.TryGetProperty("isHidden", out var pHidden) && pHidden.GetBoolean(),
                ExePath = el.TryGetProperty("exePath", out var pPath) ? (pPath.GetString() ?? "") : "",
                ExeName = el.TryGetProperty("exeName", out var pName) ? (pName.GetString() ?? "") : "",
                Tooltip = el.TryGetProperty("tooltip", out var pTip) ? (pTip.GetString() ?? "") : "",
                IconBgraBase64 = el.TryGetProperty("iconBgraBase64", out var pIcon) ? (pIcon.GetString() ?? "") : ""
            });
        }
        return result;
    }

    public async Task<bool> SeedIconsAsync(IEnumerable<PipeIconDto> icons, CancellationToken ct = default)
    {
        var list = icons.Select(i => new
        {
            hwnd = i.Hwnd,
            uId = i.UId,
            hasGuid = i.HasGuid,
            guid = i.Guid,
            exePath = i.ExePath,
            exeName = i.ExeName,
            tooltip = i.Tooltip,
            iconBgraBase64 = i.IconBgraBase64,
            isHidden = i.IsHidden
        }).ToList();

        if (list.Count == 0) return true;
        var resp = await SendRawAsync(new { cmd = "SEED", icons = list }, 1500, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(resp)) return false;
        using var doc = JsonDocument.Parse(resp);
        return doc.RootElement.TryGetProperty("ok", out var ok) && ok.GetBoolean();
    }

    public string LastSetHiddenResponse { get; private set; } = string.Empty;

    public async Task<(bool Ok, long RawResult)> SetHiddenAsync(ulong hwnd, uint uId, bool hasGuid, string guid, bool hidden, CancellationToken ct = default)
    {
        var resp = await SendRawAsync(new
        {
            cmd = "SET_HIDDEN",
            hwnd,
            uId,
            hasGuid,
            guid,
            hidden
        }, 2000, ct).ConfigureAwait(false);

        LastSetHiddenResponse = resp ?? string.Empty;
        if (string.IsNullOrEmpty(resp)) return (false, 0);
        using var doc = JsonDocument.Parse(resp);
        bool ok = doc.RootElement.TryGetProperty("ok", out var pOk) && pOk.GetBoolean();
        long raw = doc.RootElement.TryGetProperty("rawResult", out var pRaw) ? pRaw.GetInt64() : 0;
        return (ok, raw);
    }

    public async Task<int> UnhideAllAsync(CancellationToken ct = default)
    {
        var resp = await SendRawAsync(new { cmd = "UNHIDE_ALL" }, 2000, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(resp)) return 0;
        using var doc = JsonDocument.Parse(resp);
        return doc.RootElement.TryGetProperty("restored", out var pRestored) ? pRestored.GetInt32() : 0;
    }

    public async Task<ToolbarVisibilityResult> CheckToolbarAsync(string tip, CancellationToken ct = default)
    {
        var resp = await SendRawAsync(new { cmd = "CHECK_TOOLBAR", tip }, 2000, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(resp)) return new ToolbarVisibilityResult();
        return JsonSerializer.Deserialize<ToolbarVisibilityResult>(resp, JsonOptions) ?? new ToolbarVisibilityResult();
    }

    public async Task<int> ScanToolbarAsync(CancellationToken ct = default)
    {
        try
        {
            var resp = await SendRawAsync(new { cmd = "SCAN_TOOLBAR" }, 3000, ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(resp)) return 0;
            using var doc = JsonDocument.Parse(resp);
            return doc.RootElement.TryGetProperty("count", out var pCount) ? pCount.GetInt32() : 0;
        }
        catch
        {
            return 0;
        }
    }

    public async Task<bool> UninstallAsync(bool unhideAll, CancellationToken ct = default)
    {
        try
        {
            var resp = await SendRawAsync(new { cmd = "UNINSTALL", unhideAll }, 2000, ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(resp)) return false;
            using var doc = JsonDocument.Parse(resp);
            return doc.RootElement.TryGetProperty("ok", out var ok) && ok.GetBoolean();
        }
        catch
        {
            return false;
        }
    }
}
