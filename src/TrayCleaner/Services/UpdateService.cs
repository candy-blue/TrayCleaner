using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TrayCleaner.Services;

public sealed class UpdateInfo
{
    public Version CurrentVersion { get; init; } = new(1, 0, 0);
    public Version LatestVersion { get; init; } = new(1, 0, 0);
    public string TagName { get; init; } = string.Empty;
    public string ReleaseNotes { get; init; } = string.Empty;
    public string HtmlUrl { get; init; } = string.Empty;
    public string DownloadUrl { get; init; } = string.Empty;
    public string AssetName { get; init; } = string.Empty;
    public long AssetSize { get; init; }
    public string ExpectedSha256 { get; init; } = string.Empty;

    public bool IsUpdateAvailable => LatestVersion > CurrentVersion && !string.IsNullOrEmpty(DownloadUrl);
}

public sealed class UpdateService
{
    public const string RepoOwner = "candy-blue";
    public const string RepoName = "TrayCleaner";
    public const string LatestReleaseApiUrl = $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var ver = GetCurrentVersion();
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"TrayCleaner/{ver.Major}.{ver.Minor}.{ver.Build}");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    public static Version GetCurrentVersion()
    {
        var raw = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 0, 0);
        return new Version(raw.Major, raw.Minor, Math.Max(0, raw.Build));
    }

    public static string GetCurrentVersionString()
    {
        var v = GetCurrentVersion();
        return $"{v.Major}.{v.Minor}.{v.Build}";
    }

    public static bool IsStandaloneInstall()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
                return false;
            return new FileInfo(exe).Length > 20L * 1024 * 1024;
        }
        catch
        {
            return false;
        }
    }

    public static Version ParseTagVersion(string tag)
    {
        if (string.IsNullOrWhiteSpace(tag))
            return new Version(0, 0, 0);

        var cleaned = tag.Trim().TrimStart('v', 'V');
        var dash = cleaned.IndexOf('-');
        if (dash >= 0) cleaned = cleaned[..dash];
        if (Version.TryParse(cleaned, out var parsed))
            return new Version(parsed.Major, parsed.Minor, Math.Max(0, parsed.Build));
        return new Version(0, 0, 0);
    }

    public static bool IsDirectoryWritable(string dir)
    {
        try
        {
            var probe = Path.Combine(dir, $".tc_write_test_{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task<UpdateInfo> CheckForUpdateAsync(CancellationToken ct = default)
    {
        using var resp = await Http.GetAsync(LatestReleaseApiUrl, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var tagName = root.TryGetProperty("tag_name", out var pTag) ? (pTag.GetString() ?? "") : "";
        var notes = root.TryGetProperty("body", out var pBody) ? (pBody.GetString() ?? "") : "";
        var htmlUrl = root.TryGetProperty("html_url", out var pHtml) ? (pHtml.GetString() ?? "") : "";
        var latestVer = ParseTagVersion(tagName);
        var currentVer = GetCurrentVersion();

        bool wantStandalone = IsStandaloneInstall();
        string preferredSuffix = wantStandalone ? "win-x64-standalone.zip" : "win-x64-portable.zip";

        string assetName = string.Empty;
        string downloadUrl = string.Empty;
        long assetSize = 0;
        string expectedSha256 = string.Empty;

        string fallbackName = string.Empty;
        string fallbackUrl = string.Empty;
        long fallbackSize = 0;
        string fallbackSha = string.Empty;

        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                var name = asset.TryGetProperty("name", out var pName) ? (pName.GetString() ?? "") : "";
                var url = asset.TryGetProperty("browser_download_url", out var pUrl) ? (pUrl.GetString() ?? "") : "";
                var size = asset.TryGetProperty("size", out var pSize) ? pSize.GetInt64() : 0;
                var digest = asset.TryGetProperty("digest", out var pDigest) ? (pDigest.GetString() ?? "") : "";
                var sha = digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? digest[7..].Trim() : string.Empty;

                if (name.EndsWith(preferredSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    assetName = name;
                    downloadUrl = url;
                    assetSize = size;
                    expectedSha256 = sha;
                    break;
                }

                if (string.IsNullOrEmpty(fallbackUrl) && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    fallbackName = name;
                    fallbackUrl = url;
                    fallbackSize = size;
                    fallbackSha = sha;
                }
            }
        }

        if (string.IsNullOrEmpty(downloadUrl))
        {
            assetName = fallbackName;
            downloadUrl = fallbackUrl;
            assetSize = fallbackSize;
            expectedSha256 = fallbackSha;
        }

        return new UpdateInfo
        {
            CurrentVersion = currentVer,
            LatestVersion = latestVer,
            TagName = tagName,
            ReleaseNotes = notes,
            HtmlUrl = htmlUrl,
            DownloadUrl = downloadUrl,
            AssetName = assetName,
            AssetSize = assetSize,
            ExpectedSha256 = expectedSha256
        };
    }

    public async Task<string> DownloadAndExtractAsync(
        UpdateInfo info,
        IProgress<int>? progressPercent,
        Action? onVerifying = null,
        CancellationToken ct = default)
    {
        var workDir = Path.Combine(Path.GetTempPath(), "TrayCleaner_Update");
        if (Directory.Exists(workDir))
        {
            try { Directory.Delete(workDir, recursive: true); } catch { }
        }
        Directory.CreateDirectory(workDir);

        var zipPath = Path.Combine(workDir, "update.zip");
        var extractDir = Path.Combine(workDir, "extracted");

        using (var downloadClient = new HttpClient { Timeout = TimeSpan.FromMinutes(10) })
        {
            downloadClient.DefaultRequestHeaders.UserAgent.ParseAdd($"TrayCleaner/{GetCurrentVersionString()}");
            using var resp = await downloadClient.GetAsync(info.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            var totalBytes = resp.Content.Headers.ContentLength ?? info.AssetSize;
            await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var dst = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);

            var buffer = new byte[81920];
            long received = 0;
            int lastPercent = -1;
            int read;
            while ((read = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                received += read;
                if (totalBytes > 0)
                {
                    int pct = (int)Math.Clamp(received * 100L / totalBytes, 0, 100);
                    if (pct != lastPercent)
                    {
                        lastPercent = pct;
                        progressPercent?.Report(pct);
                    }
                }
            }
        }

        onVerifying?.Invoke();

        if (!string.IsNullOrEmpty(info.ExpectedSha256))
        {
            await using var fs = File.OpenRead(zipPath);
            var hashBytes = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
            var actual = Convert.ToHexString(hashBytes);
            if (!actual.Equals(info.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"SHA256 mismatch (expected {info.ExpectedSha256}, got {actual})");
            }
        }

        Directory.CreateDirectory(extractDir);
        ZipFile.ExtractToDirectory(zipPath, extractDir, overwriteFiles: true);

        if (!File.Exists(Path.Combine(extractDir, "TrayCleaner.exe")) ||
            !File.Exists(Path.Combine(extractDir, "TrayHook.dll")))
        {
            throw new InvalidDataException("Downloaded package is missing TrayCleaner.exe or TrayHook.dll.");
        }

        return extractDir;
    }

    public void StartApplyScript(string extractedDir, string targetDir, int currentPid)
    {
        var workDir = Path.GetDirectoryName(extractedDir) ?? Path.Combine(Path.GetTempPath(), "TrayCleaner_Update");
        var scriptPath = Path.Combine(workDir, "apply_update.ps1");

        static string PsEscape(string s) => s.Replace("'", "''");

        var script = $$"""
            param()
            $ErrorActionPreference = 'SilentlyContinue'
            $src = '{{PsEscape(extractedDir)}}'
            $dst = '{{PsEscape(targetDir)}}'
            $oldPid = {{currentPid}}
            $workDir = '{{PsEscape(workDir)}}'

            for ($i = 0; $i -lt 60; $i++) {
                if (-not (Get-Process -Id $oldPid -ErrorAction SilentlyContinue)) { break }
                Start-Sleep -Milliseconds 250
            }

            Start-Sleep -Milliseconds 350

            $files = Get-ChildItem -Path $src -File
            foreach ($file in $files) {
                $targetPath = Join-Path $dst $file.Name
                $copied = $false
                for ($attempt = 0; $attempt -lt 60; $attempt++) {
                    try {
                        Copy-Item -Path $file.FullName -Destination $targetPath -Force -ErrorAction Stop
                        $copied = $true
                        break
                    } catch {
                        Start-Sleep -Milliseconds 250
                    }
                }
            }

            $exePath = Join-Path $dst 'TrayCleaner.exe'
            if (Test-Path $exePath) {
                Start-Process -FilePath $exePath -WorkingDirectory $dst
            }

            Start-Sleep -Milliseconds 500
            Remove-Item -Path $workDir -Recurse -Force -ErrorAction SilentlyContinue
            """;

        File.WriteAllText(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        });
    }
}
