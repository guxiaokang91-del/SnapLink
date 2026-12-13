using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Velopack;

namespace SnapLink;

internal sealed partial class MainWindow
{
    private readonly bool startInTray;
    private readonly System.Windows.Forms.Timer updateTimer = new()
    {
        Interval = (int)TimeSpan.FromHours(4).TotalMilliseconds
    };
    private readonly System.Windows.Forms.Timer telemetryTimer = new()
    {
        Interval = (int)TimeSpan.FromHours(12).TotalMilliseconds
    };
    private CancellationTokenSource? updateOperation;
    private CancellationTokenSource? telemetryOperation;

    private enum UpdateChannelOutcome { Applied, UpToDate, Unavailable }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        if (IsDisposed || Disposing) return;
        if (startInTray) HideToTray();
        StartAds();
        StartOpenImageRenewal();
        updateTimer.Tick += (_, _) => _ = CheckForUpdatesAsync(manual: false);
        updateTimer.Start();
        _ = CheckForUpdatesAsync(manual: false);
        telemetryTimer.Tick += (_, _) => _ = ReportTelemetryAsync();
        telemetryTimer.Start();
        _ = ReportTelemetryAsync();
    }

    private async Task ReportTelemetryAsync()
    {
        if (IsDisposed || Disposing) return;
        telemetryOperation?.Cancel();
        telemetryOperation?.Dispose();
        var cts = new CancellationTokenSource();
        telemetryOperation = cts;
        try { await UsageTelemetry.ReportAsync(cts.Token); }
        catch { }
    }

    private bool CanApplyUpdate => Enabled && !capturing && !exiting && uploading is null && sharingImage is null &&
        !batchSelecting && openEditors.Count == 0 && toutiao?.Visible != true &&
        !Application.OpenForms.Cast<Form>().Any(window => window.Visible && window.Modal);

    private async Task CheckForUpdatesAsync(bool manual)
    {
        if (IsDisposed || Disposing) return;
        if (updateOperation is not null)
        {
            if (manual) SetStatus("正在检查或下载更新。");
            return;
        }

        using var operation = new CancellationTokenSource();
        updateOperation = operation;
        var token = operation.Token;
        bool downloading = false;
        try
        {
            var channels = await UpdateFeed.ResolveChannelsAsync(token);
            bool anyUpToDate = false;
            string? lastError = null;

            // 通道 1：优先尝试服务器直链更新
            if (manual) SetStatus("正在检查更新…");
            var (srvOutcome, srvError, srvDownloading) = await TryDirectChannelAsync(channels.ServerFeed, "服务器", token);
            downloading |= srvDownloading;
            if (srvOutcome == UpdateChannelOutcome.Applied) return;
            if (srvOutcome == UpdateChannelOutcome.UpToDate) anyUpToDate = true;
            else lastError ??= srvError;

            // 通道 2：服务器无新版包或不可用时，自动检查内置蓝奏云直连通道
            var (lzOutcome, lzError, lzDownloading) = await TryLanzouChannelAsync(channels.LanzouFeed, manual, token);
            downloading |= lzDownloading;
            if (lzOutcome == UpdateChannelOutcome.Applied) return;
            if (lzOutcome == UpdateChannelOutcome.UpToDate) anyUpToDate = true;
            else lastError ??= lzError;

            if (anyUpToDate)
            {
                if (manual) SetStatus("当前已是最新版本。");
            }
            else if (manual || downloading)
            {
                SetStatus(lastError ?? "更新检查未完成，请检查网络连接后重试。", true);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            Trace.TraceWarning("SnapLink update failed: {0}", error.GetType().Name);
            if (!IsDisposed && !Disposing && (manual || downloading))
                SetStatus("更新未完成，请稍后重试。", true);
        }
        finally
        {
            if (updateOperation == operation) updateOperation = null;
        }
    }

    private async Task<(UpdateChannelOutcome Outcome, string? Error, bool Downloading)> TryDirectChannelAsync(
        Uri baseUri, string label, CancellationToken token)
    {
        bool downloading = false;
        try
        {
            var source = new ServerWebUpdateSource(baseUri, token);
            var manager = new UpdateManager(source);
            if (!manager.IsInstalled)
                return (UpdateChannelOutcome.Unavailable, null, false);

            var update = await manager.CheckForUpdatesAsync();
            token.ThrowIfCancellationRequested();
            if (update is null)
                return (UpdateChannelOutcome.UpToDate, null, false);

            if (!await source.HasPackageAsync(update.TargetFullRelease, token))
                return (UpdateChannelOutcome.Unavailable, $"{label}未放置新版更新包。", false);

            downloading = true;
            string version = update.TargetFullRelease.Version.ToString();
            SetStatus($"正在从{label}下载更新 {version}…");
            await manager.DownloadUpdatesAsync(update,
                percent => BeginInvokeIfReady(() => SetStatus($"正在从{label}下载更新 {version}（{percent}%）…")),
                cancelToken: token);
            token.ThrowIfCancellationRequested();

            await ApplyVelopackAndRestartAsync(manager, update.TargetFullRelease, token);
            return (UpdateChannelOutcome.Applied, null, true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            Trace.TraceWarning("SnapLink {0} update channel failed: {1}", label, error.GetType().Name);
            return (UpdateChannelOutcome.Unavailable, $"{label}更新通道暂不可用。", downloading);
        }
    }

    private async Task<(UpdateChannelOutcome Outcome, string? Error, bool Downloading)> TryLanzouChannelAsync(
        LanzouShare share, bool manual, CancellationToken token)
    {
        bool downloading = false;
        try
        {
            var source = new LanzouUpdateSource(share, token);
            var files = await source.GetFilesAsync(token);
            token.ThrowIfCancellationRequested();

            // 方式 A：若蓝奏云文件夹内放了 releases.win.txt + .nupkg.zip，优先走 Velopack 更新器
            if (LanzouUpdateSource.FindFeedFile(files, "win") is not null)
            {
                var manager = new UpdateManager(source);
                if (manager.IsInstalled)
                {
                    var update = await manager.CheckForUpdatesAsync();
                    token.ThrowIfCancellationRequested();
                    if (update is null)
                        return (UpdateChannelOutcome.UpToDate, null, false);

                    downloading = true;
                    string version = update.TargetFullRelease.Version.ToString();
                    SetStatus($"正在通过蓝奏云直连下载更新 {version}…");
                    await manager.DownloadUpdatesAsync(update,
                        percent => BeginInvokeIfReady(() => SetStatus($"正在通过蓝奏云直连下载更新 {version}（{percent}%）…")),
                        cancelToken: token);
                    token.ThrowIfCancellationRequested();

                    await ApplyVelopackAndRestartAsync(manager, update.TargetFullRelease, token);
                    return (UpdateChannelOutcome.Applied, null, true);
                }
            }

            // 方式 B：直接识别蓝奏云文件夹内的便携压缩包（如 SnapLink-Windows-x64-1.1.8.zip），直连静默自更新并重启
            if (LanzouUpdateSource.FindNewestPortableZip(files) is { } portable &&
                TryGetCurrentVersion(out var currentVersion))
            {
                if (portable.Version <= currentVersion)
                    return (UpdateChannelOutcome.UpToDate, null, false);

                downloading = true;
                string versionStr = portable.Version.ToString();
                string stageDir = Path.Combine(Path.GetTempPath(), $"SnapLink-AutoUpdate-{versionStr}-{Guid.NewGuid():N}");
                Directory.CreateDirectory(stageDir);
                try
                {
                    string zipPath = Path.Combine(stageDir, portable.File.Name);
                    SetStatus($"正在通过蓝奏云直连下载更新 {versionStr}…");
                    await LanzouClient.DownloadToFileAsync(share, portable.File, zipPath,
                        percent => BeginInvokeIfReady(() => SetStatus($"正在通过蓝奏云直连下载更新 {versionStr}（{percent}%）…")),
                        token);
                    token.ThrowIfCancellationRequested();

                    SetStatus($"正在校验更新包 {versionStr}…");
                    string extractedDir = await Task.Run(() => PortableZipSelfUpdater.ExtractAndValidateZip(zipPath, stageDir), token);
                    File.Delete(zipPath);
                    token.ThrowIfCancellationRequested();

                    if (!CanApplyUpdate) SetStatus("更新已就绪，当前操作结束后将自动重启完成更新。");
                    while (!CanApplyUpdate) await Task.Delay(TimeSpan.FromSeconds(1), token);

                    PortableZipSelfUpdater.LaunchReplaceAndRestart(stageDir, extractedDir, hiddenInTray);
                    ExitApplication();
                    return (UpdateChannelOutcome.Applied, null, true);
                }
                catch
                {
                    try { if (Directory.Exists(stageDir)) Directory.Delete(stageDir, recursive: true); }
                    catch (IOException) { }
                    throw;
                }
            }

            if (files.Count == 0)
                return (UpdateChannelOutcome.UpToDate, null, false);

            return (UpdateChannelOutcome.Unavailable, "未检测到可用更新包。", false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (LanzouWebVerificationException verifyError)
        {
            if (manual && !IsDisposed && !Disposing)
            {
                OfferBrowserFallback(verifyError.Share, verifyError.Message);
                return (UpdateChannelOutcome.Applied, null, false);
            }
            return (UpdateChannelOutcome.Unavailable, verifyError.Message, downloading);
        }
        catch (InvalidOperationException error)
        {
            return (UpdateChannelOutcome.Unavailable, error.Message, downloading);
        }
        catch (Exception error)
        {
            Trace.TraceWarning("SnapLink Lanzou update channel failed: {0}", error.GetType().Name);
            return (UpdateChannelOutcome.Unavailable, "网盘更新通道暂不可用。", downloading);
        }
    }

    private async Task ApplyVelopackAndRestartAsync(UpdateManager manager, VelopackAsset release, CancellationToken token)
    {
        if (!CanApplyUpdate) SetStatus("更新已下载完成，当前操作结束后将自动重启。");
        while (!CanApplyUpdate) await Task.Delay(TimeSpan.FromSeconds(1), token);

        manager.WaitExitThenApplyUpdates(release, silent: true, restart: true,
            restartArgs: hiddenInTray ? ["--start-in-tray"] : null);
        ExitApplication();
    }

    private void OfferBrowserFallback(LanzouShare share, string reason)
    {
        string pwdTip = !string.IsNullOrEmpty(share.Password)
            ? $"提取码：{share.Password}（点击确定后将自动复制提取码并打开浏览器下载）"
            : "点击确定后将在浏览器中打开下载页。";
        if (MessageBox.Show(this, $"{reason}\r\n\r\n{pwdTip}", "下载新版更新",
                MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK)
        {
            SetStatus(reason, true);
            return;
        }
        if (!string.IsNullOrEmpty(share.Password))
        {
            try { Clipboard.SetText(share.Password); }
            catch (ExternalException) { }
        }
        try
        {
            Process.Start(new ProcessStartInfo(share.Url.AbsoluteUri) { UseShellExecute = true });
            SetStatus(!string.IsNullOrEmpty(share.Password)
                ? $"已打开网盘页面，提取码 {share.Password} 已复制到剪贴板。"
                : "已在浏览器中打开更新页面。");
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            SetStatus("无法启动系统默认浏览器。", true);
        }
    }

    private void BeginInvokeIfReady(Action action)
    {
        if (!IsDisposed && !Disposing && IsHandleCreated)
        {
            try { BeginInvoke(action); }
            catch (InvalidOperationException) { }
        }
    }

    private static bool TryGetCurrentVersion(out Version version)
    {
        string raw = Application.ProductVersion.Split('+')[0].Split('-')[0];
        return Version.TryParse(raw, out version!);
    }

    private void StopUpdates()
    {
        updateTimer.Dispose();
        updateOperation?.Cancel();
        updateOperation = null;
        telemetryTimer.Dispose();
        telemetryOperation?.Cancel();
        telemetryOperation?.Dispose();
        telemetryOperation = null;
    }
}
