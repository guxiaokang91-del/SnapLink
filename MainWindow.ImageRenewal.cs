using System.Diagnostics;
using System.Text.Json;

namespace SnapLink;

internal sealed partial class MainWindow
{
    private readonly System.Windows.Forms.Timer openImageRenewalTimer = new()
    {
        Interval = (int)TimeSpan.FromMinutes(15).TotalMilliseconds
    };
    private CancellationTokenSource? openImageRenewal;
    private static readonly TimeSpan OpenImageRenewalInterval = TimeSpan.FromHours(6);

    private void StartOpenImageRenewal()
    {
        openImageRenewalTimer.Tick += (_, _) => _ = RenewSavedPublicLinksAsync();
        openImageRenewalTimer.Start();
        _ = RenewSavedPublicLinksAsync(force: true);
    }

    private static Uri? FindRegisteredImage(CaptureRecord record, Uri link) =>
        record.CdnCandidates.Cast<Uri?>().Prepend(record.Direct).OfType<Uri>().FirstOrDefault(image =>
            ToutiaoApi.TryGetOpenImageRegistration(image, link, out _, out _));

    private async Task RenewSavedPublicLinksAsync(IEnumerable<CaptureEntry>? requested = null,
        bool manual = false, bool force = false)
    {
        if (IsDisposed || Disposing || openImageRenewal is not null) return;
        if (uploading is not null || sharingImage is not null)
        {
            if (manual) SetStatus("请等待当前上传或分享操作完成，再续期公开链接。");
            return;
        }
        string? cookie = ToutiaoSession.Load();
        if (cookie is null)
        {
            if (manual) SetStatus("请先登录头条，再续期原公开链接。", true);
            return;
        }
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var targets = (requested ?? captures).Where(entry => entry.Stage == UploadStage.Uploaded &&
            entry.Record.OpenImageLink is not null && (force || entry.Record.OpenImageRenewedAt is not { } last ||
            now - last >= OpenImageRenewalInterval || last > now))
            .Select(entry => (Entry: entry, Link: entry.Record.OpenImageLink!, ImageId: entry.Record.ImageId,
                Image: FindRegisteredImage(entry.Record, entry.Record.OpenImageLink!)))
            .Where(item => item.Image is not null).ToArray();
        if (targets.Length == 0)
        {
            if (manual) SetStatus("没有可按原地址续期的头条公开链接。", true);
            return;
        }

        using var operation = new CancellationTokenSource();
        openImageRenewal = operation;
        int renewed = 0;
        bool saveFailed = false;
        try
        {
            if (manual) SetStatus("正在按原地址续期头条公开链接…");
            foreach (var batch in targets.Chunk(20))
            {
                await ToutiaoApi.RenewOpenImageLinksAsync(batch.Select(item => (item.Image!, item.Link)), cookie,
                    operation.Token);
                foreach (var item in batch)
                {
                    var (accessible, _) = await ImageLinks.CheckPublicImageAsync(item.Link, operation.Token,
                        item.Entry.Record.GifFrameCount);
                    operation.Token.ThrowIfCancellationRequested();
                    if (!accessible || !captures.Contains(item.Entry) || item.Entry.Record.ImageId != item.ImageId ||
                        item.Entry.Record.OpenImageLink != item.Link) continue;
                    item.Entry.Record = item.Entry.Record with { OpenImageRenewedAt = DateTimeOffset.UtcNow };
                    saveFailed |= !TrySaveCapture(item.Entry);
                    renewed++;
                }
            }
            if (!IsDisposed && !Disposing && uploading is null && sharingImage is null && !capturing)
            {
                bool incomplete = renewed != targets.Length || saveFailed;
                SetStatus($"已按原地址续期 {renewed} 张头条外联。" +
                    (renewed != targets.Length ? "部分链接仍无法匿名访问，将稍后重试。" : "") +
                    (saveFailed ? "部分续期记录未能保存到本地。" : ""), incomplete);
            }
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (ToutiaoApiException error) when (!operation.IsCancellationRequested)
        {
            if (IsDisposed || Disposing) return;
            if (error.Expired) ClearExpiredSession(cookie);
            if (uploading is null && sharingImage is null)
                SetStatus(error.Expired ? "头条登录已失效，原外联续期已暂停。请重新登录。" :
                    "头条外联续期暂未完成，将稍后重试。" + (manual ? error.Message : ""), true);
        }
        catch (Exception error) when (!operation.IsCancellationRequested &&
            error is HttpRequestException or OperationCanceledException or JsonException or FormatException)
        {
            Trace.TraceWarning("SnapLink link renewal failed: {0}", error.GetType().Name);
            if (manual && !IsDisposed && !Disposing) SetStatus("续期未完成，请检查网络后重试。原地址已保留。", true);
        }
        finally
        {
            if (openImageRenewal == operation) openImageRenewal = null;
        }
    }

    private void StopOpenImageRenewal()
    {
        openImageRenewalTimer.Dispose();
        openImageRenewal?.Cancel();
        openImageRenewal = null;
    }
}
