using System.Drawing.Imaging;
using System.Text.Json;

namespace SnapLink;

internal sealed record CaptureRecord(Guid ImageId, string Filename, DateTimeOffset CreatedAt)
{
    public UploadStage Stage { get; init; }
    public string? UploadError { get; init; }
    public Uri[] CdnCandidates { get; init; } = [];
    public Uri? Direct { get; init; }
    public Uri? OpenImageLink { get; init; }
    public DateTimeOffset? OpenImageRenewedAt { get; init; }
    public Uri? BaijiahaoDirect { get; init; }
    public string? BaijiahaoUploadError { get; init; }
    public int GifFrameCount { get; init; }
    internal bool IsGif => GifFrameCount > 0;
}

internal sealed class CaptureHistory(string directory)
{
    internal string ImagePath(CaptureRecord record) =>
        Path.Combine(directory, $"{record.ImageId:N}.{(record.IsGif ? "gif" : "png")}");

    internal CaptureRecord Add(Guid id, Image image, string filename, string? originalGif = null)
    {
        Directory.CreateDirectory(directory);
        var record = new CaptureRecord(id, filename, DateTimeOffset.UtcNow)
        {
            GifFrameCount = originalGif is null ? 0 : image.FrameDimensionsList.Contains(FrameDimension.Time.Guid)
                ? image.GetFrameCount(FrameDimension.Time) : 1
        };
        SaveImageAndRecord(id, record, image, originalGif);
        return record;
    }

    internal CaptureRecord ReplaceImage(Guid id, CaptureRecord previous, Image image, string filename)
    {
        var updated = new CaptureRecord(Guid.NewGuid(), filename, previous.CreatedAt);
        SaveImageAndRecord(id, updated, image);
        TryDelete(ImagePath(previous));
        return updated;
    }

    private void SaveImageAndRecord(Guid id, CaptureRecord record, Image image, string? originalGif = null)
    {
        string imagePath = ImagePath(record);
        try
        {
            if (originalGif is not null) File.Copy(originalGif, imagePath);
            else
            {
                using var file = new FileStream(imagePath, FileMode.CreateNew, FileAccess.Write);
                image.Save(file, ImageFormat.Png);
            }
            Save(id, record);
        }
        catch
        {
            TryDelete(imagePath);
            throw;
        }
    }

    internal void Save(Guid id, CaptureRecord record)
    {
        string path = Path.Combine(directory, $"{id:N}.json");
        string temporary = path + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(record));
            File.Move(temporary, path, overwrite: true);
        }
        finally { TryDelete(temporary); }
    }

    // Remove the record first: if that fails, the visible item must stay intact.
    // Images here are app-owned copies, never the user's imported source file.
    internal bool Remove(Guid id, CaptureRecord record)
    {
        File.Delete(Path.Combine(directory, $"{id:N}.json"));
        try
        {
            File.Delete(ImagePath(record));
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { return false; }
    }

    internal List<(Guid Id, CaptureRecord Record)> Load(out int unreadable)
    {
        unreadable = 0;
        var captures = new List<(Guid Id, CaptureRecord Record)>();
        if (!Directory.Exists(directory)) return captures;
        foreach (string path in Directory.EnumerateFiles(directory, "*.json"))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out Guid id)) continue;
            try
            {
                var record = JsonSerializer.Deserialize<CaptureRecord>(File.ReadAllBytes(path));
                if (record is null || record.ImageId == Guid.Empty || string.IsNullOrWhiteSpace(record.Filename) ||
                    record.Filename.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                    !File.Exists(ImagePath(record)))
                {
                    unreadable++;
                    continue;
                }

                if (record.Stage == UploadStage.Uploaded)
                {
                    var links = (record.CdnCandidates ?? []).Select(uri => ImageLinks.ImageUri(uri?.OriginalString))
                        .OfType<Uri>().Distinct().ToArray();
                    var baijiahao = ImageLinks.BaijiahaoImageUri(record.BaijiahaoDirect?.OriginalString);
                    record = record with
                    {
                        CdnCandidates = links,
                        Direct = ImageLinks.ImageUri(record.Direct?.OriginalString) ?? links.FirstOrDefault(),
                        OpenImageLink = ImageLinks.IsOpenImageUri(record.OpenImageLink) ? record.OpenImageLink : null,
                        BaijiahaoDirect = baijiahao
                    };
                }
                else
                {
                    bool failed = record.Stage == UploadStage.Failed;
                    record = new CaptureRecord(record.ImageId, record.Filename, record.CreatedAt)
                    {
                        GifFrameCount = record.GifFrameCount,
                        Stage = failed ? UploadStage.Failed : UploadStage.Ready,
                        UploadError = failed ? record.UploadError : null,
                        BaijiahaoUploadError = failed ? record.BaijiahaoUploadError : null
                    };
                }
                captures.Add((id, record));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            { unreadable++; }
        }
        return captures;
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
