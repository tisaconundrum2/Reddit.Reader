namespace Reddit.Reader.Builder.Services;

public interface IUploadService
{
    /// <summary>
    /// Uploads a file and returns its public URL. Returns null if uploads are not configured.
    /// </summary>
    Task<string?> UploadAsync(FileInfo file, string contentType = "audio/mpeg", CancellationToken ct = default);

    /// <summary>
    /// Deletes the oldest files until storage is under budget. Returns the deleted file keys.
    /// </summary>
    Task<IReadOnlyList<string>> CleanupOldFilesAsync(CancellationToken ct = default);
}
