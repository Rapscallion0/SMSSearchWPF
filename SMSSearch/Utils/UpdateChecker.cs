using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SMS_Search.Services;

namespace SMS_Search.Utils
{
    public class UpdateInfo
    {
        public string? Version { get; set; }
        public string? DownloadUrl { get; set; }
        public string? ReleaseUrl { get; set; }
        public string? Changelog { get; set; }
        public long? AssetSize { get; set; }
        public bool IsNewer { get; set; }
    }

    public enum UpdateStage
    {
        Connecting,
        Downloading,
        Extracting,
        Installing,
        Completed,
        Cancelled,
        Failed
    }

    public sealed record UpdateProgress(
        UpdateStage Stage,
        string StatusText,
        double? Percentage = null,
        long? BytesDownloaded = null,
        long? TotalBytes = null,
        double? BytesPerSecond = null);

    public sealed record UpdaterThemeColors(
        string BackgroundHex,
        string SurfaceHex,
        string BorderHex,
        string PrimaryTextHex,
        string SecondaryTextHex,
        string AccentHex)
    {
        public static UpdaterThemeColors DefaultDark { get; } = new(
            "#1E1E1E",
            "#2D2D30",
            "#3F3F46",
            "#F1F1F1",
            "#B0B0B0",
            "#007ACC");

        public static UpdaterThemeColors FromCurrentResources()
        {
            var app = System.Windows.Application.Current;
            if (app == null) return DefaultDark;

            return new UpdaterThemeColors(
                ReadBrushHex(app, "AppBackgroundBrush", DefaultDark.BackgroundHex),
                ReadBrushHex(app, "SurfaceAltBrush", DefaultDark.SurfaceHex),
                ReadBrushHex(app, "BorderBrushKey", DefaultDark.BorderHex),
                ReadBrushHex(app, "PrimaryTextBrush", DefaultDark.PrimaryTextHex),
                ReadBrushHex(app, "SecondaryTextBrush", DefaultDark.SecondaryTextHex),
                ReadBrushHex(app, "AccentBrush", DefaultDark.AccentHex));
        }

        private static string ReadBrushHex(System.Windows.Application app, string key, string fallback)
        {
            if (app.TryFindResource(key) is System.Windows.Media.SolidColorBrush brush)
            {
                var c = brush.Color;
                return $"#{c.R:X2}{c.G:X2}{c.B:X2}";
            }
            return fallback;
        }
    }

    public class UpdateChecker
    {
        private const string RepoOwner = "Rapscallion0";
        private const string RepoName = "SMSSearchWPF";
        private const string GitHubApiUrl = "https://api.github.com/repos/" + RepoOwner + "/" + RepoName + "/releases/latest";
        private const int StreamBufferSize = 65536;
        private const int ProgressThrottleMs = 75;

        private readonly IDialogService _dialogService;
        private readonly ILoggerService _loggerService;
        private readonly HttpClient _httpClient;

        public UpdateChecker(IDialogService dialogService, ILoggerService loggerService, HttpClient httpClient)
        {
            _dialogService = dialogService;
            _loggerService = loggerService;
            _httpClient = httpClient;
        }

        public async Task<UpdateInfo> CheckForUpdatesAsync(Version? currentVersionOverride = null)
        {
            try
            {
                _loggerService.LogDebug("Starting background check for updates...");
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                using var request = new HttpRequestMessage(HttpMethod.Get, GitHubApiUrl);
                request.Headers.Add("User-Agent", "SMS-Search-Updater");

                using var response = await _httpClient.SendAsync(request, cts.Token);
                response.EnsureSuccessStatusCode();
                string json = await response.Content.ReadAsStringAsync(cts.Token);

                using (JsonDocument doc = JsonDocument.Parse(json))
                {
                    var root = doc.RootElement;
                    if (root.TryGetProperty("tag_name", out JsonElement tagNameElement))
                    {
                        string? tagName = tagNameElement.GetString();
                        string? releaseUrl = root.TryGetProperty("html_url", out JsonElement urlElement) ? urlElement.GetString() : "";
                        string? body = root.TryGetProperty("body", out JsonElement bodyElement) ? bodyElement.GetString() : "";

                        if (string.IsNullOrEmpty(tagName)) return new UpdateInfo { IsNewer = false };

                        string versionStr = tagName.TrimStart('v', 'V');
                        if (Version.TryParse(versionStr, out Version? remoteVersion) && remoteVersion != null)
                        {
                            Version? currentVersion = currentVersionOverride;
                            if (currentVersion == null)
                            {
                                string? exePath = Process.GetCurrentProcess().MainModule?.FileName;
                                string? currentVersionStr = exePath != null ? FileVersionInfo.GetVersionInfo(exePath).FileVersion : null;
                                Version.TryParse(currentVersionStr, out currentVersion);
                            }

                            if (currentVersion != null && remoteVersion > currentVersion)
                            {
                                string? downloadUrl = null;
                                long? assetSize = null;
                                if (root.TryGetProperty("assets", out JsonElement assetsElement) && assetsElement.ValueKind == JsonValueKind.Array)
                                {
                                    foreach (JsonElement asset in assetsElement.EnumerateArray())
                                    {
                                        if (asset.TryGetProperty("name", out JsonElement nameElement) &&
                                            asset.TryGetProperty("browser_download_url", out JsonElement downloadUrlElement))
                                        {
                                            string? name = nameElement.GetString();
                                            if (!string.IsNullOrEmpty(name) && name.Equals("SMS_Search.zip", StringComparison.OrdinalIgnoreCase))
                                            {
                                                downloadUrl = downloadUrlElement.GetString();
                                                if (asset.TryGetProperty("size", out JsonElement sizeElement) &&
                                                    sizeElement.TryGetInt64(out long parsedSize) && parsedSize > 0)
                                                {
                                                    assetSize = parsedSize;
                                                }
                                                _loggerService.LogDebug("Found download asset: {AssetName} -> {DownloadUrl} ({AssetSize} bytes)", name, downloadUrl, assetSize);
                                                break;
                                            }
                                        }
                                    }
                                }

                                _loggerService.LogInfo("Update check: New version found ({TagName})", tagName);
                                return new UpdateInfo
                                {
                                    Version = $"v{versionStr}",
                                    DownloadUrl = downloadUrl,
                                    ReleaseUrl = releaseUrl,
                                    Changelog = body,
                                    AssetSize = assetSize,
                                    IsNewer = true
                                };
                            }
                            else
                            {
                                _loggerService.LogDebug("Update check: Current version is up to date or newer. Remote: {RemoteVersion}, Current: {CurrentVersion}", remoteVersion, currentVersion);
                            }
                        }
                        else
                        {
                            _loggerService.LogDebug("Update check: Could not parse remote version '{VersionStr}'", versionStr);
                        }
                    }
                    else
                    {
                        _loggerService.LogDebug("Update check: 'tag_name' property not found in JSON response.");
                    }
                }
            }
            catch (Exception ex)
            {
                _loggerService.LogError("Update check threw an exception.", ex);
            }

            return new UpdateInfo { IsNewer = false };
        }

        public static string FormatBytes(long bytes)
        {
            if (bytes < 0) bytes = 0;
            if (bytes < 1024) return string.Create(CultureInfo.InvariantCulture, $"{bytes} B");
            double kb = bytes / 1024.0;
            if (kb < 1024) return string.Create(CultureInfo.InvariantCulture, $"{kb:F1} KB");
            double mb = kb / 1024.0;
            if (mb < 1024) return string.Create(CultureInfo.InvariantCulture, $"{mb:F1} MB");
            double gb = mb / 1024.0;
            return string.Create(CultureInfo.InvariantCulture, $"{gb:F2} GB");
        }

        public static string FormatSpeed(double bytesPerSecond)
        {
            long rounded = (long)Math.Max(0, Math.Round(bytesPerSecond));
            return $"{FormatBytes(rounded)}/s";
        }

        public async Task<string> DownloadAndExtractAsync(
            UpdateInfo info,
            string workRootDir,
            IProgress<UpdateProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(info.DownloadUrl))
            {
                throw new InvalidOperationException("No download URL found for the new version.");
            }

            Directory.CreateDirectory(workRootDir);
            string id = Guid.NewGuid().ToString("N");
            string zipPath = Path.Combine(workRootDir, $"SMS_Search_Update_{id}.zip");
            string stageDir = Path.Combine(workRootDir, $"SMS_Search_Update_Stage_{id}");
            string versionLabel = string.IsNullOrWhiteSpace(info.Version) ? "update" : info.Version;

            try
            {
                _loggerService.LogDebug("Downloading update from {DownloadUrl} to {ZipPath}", info.DownloadUrl, zipPath);
                progress?.Report(new UpdateProgress(
                    UpdateStage.Connecting,
                    $"Connecting to download {versionLabel}...",
                    Percentage: null));

                using (var request = new HttpRequestMessage(HttpMethod.Get, info.DownloadUrl))
                {
                    request.Headers.Add("User-Agent", "SMS-Search-Updater");

                    using (var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken))
                    {
                        response.EnsureSuccessStatusCode();

                        long? totalBytes = response.Content.Headers.ContentLength ?? info.AssetSize;
                        if (totalBytes <= 0) totalBytes = null;

                        progress?.Report(new UpdateProgress(
                            UpdateStage.Downloading,
                            $"Downloading {versionLabel}...",
                            Percentage: totalBytes.HasValue ? 0.0 : null,
                            BytesDownloaded: 0,
                            TotalBytes: totalBytes,
                            BytesPerSecond: 0));

                        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                        await using (var fileStream = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None, StreamBufferSize, useAsync: true))
                        {
                            var buffer = new byte[StreamBufferSize];
                            long totalRead = 0;
                            int bytesRead;
                            var sw = Stopwatch.StartNew();
                            long lastReportMs = 0;

                            while ((bytesRead = await stream.ReadAsync(buffer, 0, buffer.Length, cancellationToken)) != 0)
                            {
                                await fileStream.WriteAsync(buffer, 0, bytesRead, cancellationToken);
                                totalRead += bytesRead;

                                long elapsedMs = sw.ElapsedMilliseconds;
                                if (progress != null && elapsedMs - lastReportMs >= ProgressThrottleMs)
                                {
                                    lastReportMs = elapsedMs;
                                    double speed = elapsedMs > 0 ? totalRead / (elapsedMs / 1000.0) : 0;
                                    double? pct = totalBytes.HasValue
                                        ? Math.Clamp((double)totalRead / totalBytes.Value * 100.0, 0.0, 100.0)
                                        : null;

                                    progress.Report(new UpdateProgress(
                                        UpdateStage.Downloading,
                                        $"Downloading {versionLabel}...",
                                        Percentage: pct,
                                        BytesDownloaded: totalRead,
                                        TotalBytes: totalBytes ?? (pct == null ? null : totalRead),
                                        BytesPerSecond: speed));
                                }
                            }

                            long finalElapsedMs = Math.Max(1, sw.ElapsedMilliseconds);
                            double finalSpeed = totalRead / (finalElapsedMs / 1000.0);
                            progress?.Report(new UpdateProgress(
                                UpdateStage.Downloading,
                                $"Downloading {versionLabel}...",
                                Percentage: totalBytes.HasValue ? 100.0 : null,
                                BytesDownloaded: totalRead,
                                TotalBytes: totalBytes ?? totalRead,
                                BytesPerSecond: finalSpeed));
                        }
                    }
                }

                await ExtractUpdateZipAsync(zipPath, stageDir, progress, cancellationToken);

                if (!Directory.EnumerateFiles(stageDir, "*.exe", SearchOption.AllDirectories).Any())
                {
                    throw new InvalidDataException("The downloaded update package did not contain an executable.");
                }

                try
                {
                    if (File.Exists(zipPath)) File.Delete(zipPath);
                }
                catch
                {
                    // Non-critical cleanup
                }

                return stageDir;
            }
            catch
            {
                CleanupTempUpdateArtifacts(zipPath, stageDir);
                throw;
            }
        }

        public static async Task ExtractUpdateZipAsync(
            string zipPath,
            string stageDir,
            IProgress<UpdateProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            Directory.CreateDirectory(stageDir);
            string fullStageRoot = Path.GetFullPath(stageDir);
            if (!fullStageRoot.EndsWith(Path.DirectorySeparatorChar))
            {
                fullStageRoot += Path.DirectorySeparatorChar;
            }

            using var archive = ZipFile.OpenRead(zipPath);
            long totalUncompressed = archive.Entries.Sum(e => e.Length);

            progress?.Report(new UpdateProgress(
                UpdateStage.Extracting,
                "Extracting update files...",
                Percentage: totalUncompressed > 0 ? 0.0 : null));

            long extractedBytes = 0;
            var sw = Stopwatch.StartNew();
            long lastReportMs = 0;
            var buffer = new byte[StreamBufferSize];

            foreach (var entry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();

                string destPath = Path.GetFullPath(Path.Combine(stageDir, entry.FullName));
                if (!destPath.StartsWith(fullStageRoot, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"Update archive contains an invalid path entry: {entry.FullName}");
                }

                if (string.IsNullOrEmpty(entry.Name))
                {
                    Directory.CreateDirectory(destPath);
                    continue;
                }

                string? destDir = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrEmpty(destDir))
                {
                    Directory.CreateDirectory(destDir);
                }

                await using var entryStream = entry.Open();
                await using var outStream = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, StreamBufferSize, useAsync: true);

                int bytesRead;
                while ((bytesRead = await entryStream.ReadAsync(buffer, 0, buffer.Length, cancellationToken)) != 0)
                {
                    await outStream.WriteAsync(buffer, 0, bytesRead, cancellationToken);
                    extractedBytes += bytesRead;

                    long elapsedMs = sw.ElapsedMilliseconds;
                    if (progress != null && totalUncompressed > 0 && elapsedMs - lastReportMs >= ProgressThrottleMs)
                    {
                        lastReportMs = elapsedMs;
                        double pct = Math.Clamp((double)extractedBytes / totalUncompressed * 100.0, 0.0, 100.0);
                        progress.Report(new UpdateProgress(
                            UpdateStage.Extracting,
                            "Extracting update files...",
                            Percentage: pct));
                    }
                }
            }

            progress?.Report(new UpdateProgress(
                UpdateStage.Extracting,
                "Extracting update files...",
                Percentage: 100.0));
        }

        public static string BuildUpdaterScript(
            string pid,
            string appDir,
            string stageDir,
            string exePath,
            string scriptPath,
            string versionLabel,
            UpdaterThemeColors theme)
        {
            static string Esc(string value) => value.Replace("'", "''");

            string safeAppDir = Esc(appDir);
            string safeStageDir = Esc(stageDir);
            string safeExePath = Esc(exePath);
            string safeScriptPath = Esc(scriptPath);
            string safeVersion = Esc(versionLabel);

            return $@"
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

$pidToWait = {pid}
$appDir = '{safeAppDir}'
$stageDir = '{safeStageDir}'
$exePath = '{safeExePath}'
$scriptPath = '{safeScriptPath}'
$versionLabel = '{safeVersion}'

function Cleanup-Temp {{
    Remove-Item -Path $stageDir -Recurse -Force -ErrorAction SilentlyContinue
    Start-Process -FilePath 'cmd.exe' -ArgumentList ""/c timeout /t 2 /nobreak > NUL & del `""$scriptPath`"""" -WindowStyle Hidden
}}

try {{
    [System.Windows.Forms.Application]::EnableVisualStyles()

    $bgColor = [System.Drawing.ColorTranslator]::FromHtml('{Esc(theme.BackgroundHex)}')
    $surfaceColor = [System.Drawing.ColorTranslator]::FromHtml('{Esc(theme.SurfaceHex)}')
    $borderColor = [System.Drawing.ColorTranslator]::FromHtml('{Esc(theme.BorderHex)}')
    $primaryText = [System.Drawing.ColorTranslator]::FromHtml('{Esc(theme.PrimaryTextHex)}')
    $secondaryText = [System.Drawing.ColorTranslator]::FromHtml('{Esc(theme.SecondaryTextHex)}')
    $accentColor = [System.Drawing.ColorTranslator]::FromHtml('{Esc(theme.AccentHex)}')

    $form = New-Object System.Windows.Forms.Form
    $form.FormBorderStyle = 'None'
    $form.StartPosition = 'CenterScreen'
    $form.Size = New-Object System.Drawing.Size(380, 120)
    $form.BackColor = $borderColor
    $form.TopMost = $true
    $form.ShowInTaskbar = $false

    $inner = New-Object System.Windows.Forms.Panel
    $inner.Location = New-Object System.Drawing.Point(1, 1)
    $inner.Size = New-Object System.Drawing.Size(378, 118)
    $inner.BackColor = $bgColor
    $form.Controls.Add($inner)

    $titleLabel = New-Object System.Windows.Forms.Label
    $titleLabel.Text = ""Updating SMS Search $versionLabel""
    $titleLabel.Font = New-Object System.Drawing.Font('Segoe UI', 10.5, [System.Drawing.FontStyle]::Bold)
    $titleLabel.ForeColor = $primaryText
    $titleLabel.Location = New-Object System.Drawing.Point(18, 16)
    $titleLabel.Size = New-Object System.Drawing.Size(342, 24)
    $inner.Controls.Add($titleLabel)

    $statusLabel = New-Object System.Windows.Forms.Label
    $statusLabel.Text = 'Closing SMS Search...'
    $statusLabel.Font = New-Object System.Drawing.Font('Segoe UI', 9)
    $statusLabel.ForeColor = $secondaryText
    $statusLabel.Location = New-Object System.Drawing.Point(18, 44)
    $statusLabel.Size = New-Object System.Drawing.Size(342, 20)
    $inner.Controls.Add($statusLabel)

    $trackWidth = 342
    $barWidth = 100
    $track = New-Object System.Windows.Forms.Panel
    $track.Location = New-Object System.Drawing.Point(18, 76)
    $track.Size = New-Object System.Drawing.Size($trackWidth, 10)
    $track.BackColor = $surfaceColor
    $inner.Controls.Add($track)

    $bar = New-Object System.Windows.Forms.Panel
    $bar.Location = New-Object System.Drawing.Point(-$barWidth, 0)
    $bar.Size = New-Object System.Drawing.Size($barWidth, 10)
    $bar.BackColor = $accentColor
    $track.Controls.Add($bar)

    $script:barX = -$barWidth
    $script:state = 'WaitExit'
    $script:ticksInState = 0
    $script:copyAttempts = 0
    $script:retryWaitTicks = 0
    $script:newProc = $null

    $timer = New-Object System.Windows.Forms.Timer
    $timer.Interval = 40
    $timer.Add_Tick({{
        $script:barX += 7
        if ($script:barX -gt $trackWidth) {{
            $script:barX = -$barWidth
        }}
        $bar.Left = $script:barX
        $script:ticksInState++

        switch ($script:state) {{
            'WaitExit' {{
                $proc = Get-Process -Id $pidToWait -ErrorAction SilentlyContinue
                if (-not $proc -or $proc.HasExited) {{
                    $script:state = 'CopyFiles'
                    $script:ticksInState = 0
                    $statusLabel.Text = ""Installing SMS Search $versionLabel...""
                }}
                elseif ($script:ticksInState -ge 375) {{
                    Stop-Process -Id $pidToWait -Force -ErrorAction SilentlyContinue
                    $script:state = 'CopyFiles'
                    $script:ticksInState = 0
                    $statusLabel.Text = ""Installing SMS Search $versionLabel...""
                }}
            }}
            'CopyFiles' {{
                if ($script:retryWaitTicks -gt 0) {{
                    $script:retryWaitTicks--
                    return
                }}
                try {{
                    Copy-Item -Path (Join-Path $stageDir '*') -Destination $appDir -Recurse -Force -ErrorAction Stop
                    Remove-Item -Path $stageDir -Recurse -Force -ErrorAction SilentlyContinue
                    $script:state = 'LaunchApp'
                    $script:ticksInState = 0
                    $statusLabel.Text = ""Starting SMS Search $versionLabel...""
                }}
                catch {{
                    $script:copyAttempts++
                    if ($script:copyAttempts -lt 15) {{
                        $script:retryWaitTicks = 6
                    }}
                    else {{
                        $timer.Stop()
                        $errMsg = $_.Exception.Message
                        $form.Close()
                        Cleanup-Temp
                        [System.Windows.Forms.MessageBox]::Show(""Failed to install SMS Search update:`n`n$errMsg"", 'SMS Search Update Error', [System.Windows.Forms.MessageBoxButtons]::OK, [System.Windows.Forms.MessageBoxIcon]::Error) | Out-Null
                    }}
                }}
            }}
            'LaunchApp' {{
                try {{
                    $script:newProc = Start-Process -FilePath $exePath -PassThru
                    $script:state = 'WaitNewWindow'
                    $script:ticksInState = 0
                }}
                catch {{
                    $timer.Stop()
                    $errMsg = $_.Exception.Message
                    $form.Close()
                    Cleanup-Temp
                    [System.Windows.Forms.MessageBox]::Show(""Update installed, but failed to launch SMS Search:`n`n$errMsg"", 'SMS Search Update Error', [System.Windows.Forms.MessageBoxButtons]::OK, [System.Windows.Forms.MessageBoxIcon]::Error) | Out-Null
                }}
            }}
            'WaitNewWindow' {{
                $done = $false
                if ($script:newProc) {{
                    try {{
                        $script:newProc.Refresh()
                        if ($script:newProc.HasExited -or $script:newProc.MainWindowHandle -ne [IntPtr]::Zero) {{
                            $done = $true
                        }}
                    }}
                    catch {{
                        $done = $true
                    }}
                }}
                if ($done -or $script:ticksInState -ge 200) {{
                    $timer.Stop()
                    $form.Close()
                    Cleanup-Temp
                }}
            }}
        }}
    }})

    $form.Add_Shown({{ $timer.Start() }})
    [System.Windows.Forms.Application]::Run($form)
}}
catch {{
    $errMsg = $_.Exception.Message
    Cleanup-Temp
    [System.Windows.Forms.MessageBox]::Show(""Update failed:`n`n$errMsg"", 'SMS Search Update Error', [System.Windows.Forms.MessageBoxButtons]::OK, [System.Windows.Forms.MessageBoxIcon]::Error) | Out-Null
}}
";
        }

        public async Task<bool> DownloadAndInstallUpdateAsync(
            UpdateInfo info,
            IProgress<UpdateProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            _loggerService.LogInfo("Starting download and install for new update...");

            if (string.IsNullOrEmpty(info.DownloadUrl))
            {
                _loggerService.LogWarning("Download URL is empty. Opening release URL in browser.");
                if (!string.IsNullOrEmpty(info.ReleaseUrl))
                {
                    Process.Start(new ProcessStartInfo(info.ReleaseUrl) { UseShellExecute = true });
                }
                else
                {
                    _loggerService.LogError("No download URL and no release URL found.");
                    _dialogService.ShowError("No download URL found for the new version.", "Update Error");
                }
                return false;
            }

            string tempPath = Path.GetTempPath();
            string scriptPath = Path.Combine(tempPath, $"sms_update_{Guid.NewGuid():N}.ps1");
            string? stageDir = null;

            try
            {
                stageDir = await DownloadAndExtractAsync(info, tempPath, progress, cancellationToken);

                _loggerService.LogDebug("Download and extraction complete. Preparing installation script...");
                progress?.Report(new UpdateProgress(
                    UpdateStage.Installing,
                    "Installing update and restarting...",
                    Percentage: null));

                string? currentExe = Process.GetCurrentProcess().MainModule?.FileName;
                if (currentExe == null)
                {
                    throw new InvalidOperationException("Unable to determine the current application executable path.");
                }

                string appDir = Path.GetDirectoryName(currentExe) ?? "";
                string pid = Process.GetCurrentProcess().Id.ToString(CultureInfo.InvariantCulture);
                string versionLabel = string.IsNullOrWhiteSpace(info.Version) ? string.Empty : info.Version;
                var theme = UpdaterThemeColors.FromCurrentResources();

                string scriptContent = BuildUpdaterScript(pid, appDir, stageDir, currentExe, scriptPath, versionLabel, theme);
                await File.WriteAllTextAsync(scriptPath, scriptContent, cancellationToken);

                _loggerService.LogInfo("Starting Powershell installation script and shutting down application.");
                var psi = new ProcessStartInfo("powershell.exe")
                {
                    Arguments = $"-STA -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    UseShellExecute = false
                };

                var launched = Process.Start(psi);
                if (launched == null)
                {
                    throw new InvalidOperationException("Failed to start the updater helper process.");
                }

                System.Windows.Application.Current?.Shutdown();
                return true;
            }
            catch (OperationCanceledException)
            {
                _loggerService.LogInfo("Update cancelled by user.");
                CleanupTempUpdateArtifacts(null, stageDir, scriptPath);
                progress?.Report(new UpdateProgress(UpdateStage.Cancelled, "Update cancelled."));
                return false;
            }
            catch (Exception ex)
            {
                _loggerService.LogError("Update failed during download/install phase.", ex);
                CleanupTempUpdateArtifacts(null, stageDir, scriptPath);
                progress?.Report(new UpdateProgress(UpdateStage.Failed, $"Update failed: {ex.Message}"));
                return false;
            }
        }

        private static void CleanupTempUpdateArtifacts(string? zipPath, string? stageDir, string? scriptPath = null)
        {
            try
            {
                if (!string.IsNullOrEmpty(zipPath) && File.Exists(zipPath)) File.Delete(zipPath);
            }
            catch { }

            try
            {
                if (!string.IsNullOrEmpty(stageDir) && Directory.Exists(stageDir)) Directory.Delete(stageDir, true);
            }
            catch { }

            try
            {
                if (!string.IsNullOrEmpty(scriptPath) && File.Exists(scriptPath)) File.Delete(scriptPath);
            }
            catch { }
        }
    }
}
