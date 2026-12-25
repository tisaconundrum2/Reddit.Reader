namespace Reddit.Reader.Builder.Services;

public interface IUploadService
{
    /// <summary>
    /// Uploads a file and returns its public URL. Returns null if uploads are not configured.
    /// </summary>
    Task<string?> UploadAsync(FileInfo file, string contentType = "audio/mpeg", CancellationToken ct = default);

    /// <summary>
    /// Delete oldest files to stay within storage budget.
    /// </summary>
    Task CleanupOldFilesAsync(int keepCount = 600, CancellationToken ct = default);
}
