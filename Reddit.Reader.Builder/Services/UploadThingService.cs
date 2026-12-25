using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Reddit.Reader.Builder.Services;

public sealed class UploadThingService : IUploadService
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<UploadThingService> _logger;

    private readonly string? _apiKey;
    private readonly string? _appId;
    private readonly string? _region;

    private const string ApiBase = "https://api.uploadthing.com";

    public UploadThingService(
        IHttpClientFactory httpClientFactory,
        IConfiguration config,
        ILogger<UploadThingService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;

        var token = config["UploadThing:Token"]
            ?? Environment.GetEnvironmentVariable("UPLOADTHING_TOKEN");

        if (string.IsNullOrWhiteSpace(token)) return;

        try
        {
            var json = Encoding.UTF8.GetString(Convert.FromBase64String(token));
            using var doc = JsonDocument.Parse(json);
            _apiKey = doc.RootElement.GetProperty("apiKey").GetString();
            _appId = doc.RootElement.GetProperty("appId").GetString();
            _region = doc.RootElement.GetProperty("regions")[0].GetString();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to decode UPLOADTHING_TOKEN; uploads disabled.");
        }
    }

    public async Task<string?> UploadAsync(FileInfo file, string contentType = "audio/mpeg", CancellationToken ct = default)
    {
        if (_apiKey is null || _appId is null)
            return null;

        using var client = CreateAuthenticatedClient();

        // Step 1: Request presigned URL
        var prepareBody = new
        {
            files = new[]
            {
                new { name = file.Name, size = file.Length, type = contentType }
            },
            acl = "public-read",
            contentDisposition = "inline"
        };

        _logger.LogInformation("[upload] Preparing upload for {File} ({Bytes} bytes)...", file.Name, file.Length);
        var prepareResponse = await client.PostAsJsonAsync($"{ApiBase}/v6/prepareUpload", prepareBody, ct);

        if (!prepareResponse.IsSuccessStatusCode)
        {
            var err = await prepareResponse.Content.ReadAsStringAsync(ct);
            _logger.LogError("[upload] prepareUpload failed ({Status}): {Err}", (int)prepareResponse.StatusCode, err);
            return null;
        }

        var prepareResult = await prepareResponse.Content.ReadFromJsonAsync<PrepareUploadResponse[]>(ct);
        var upload = prepareResult?.FirstOrDefault();

        if (upload?.PresignedUrl is null)
        {
            _logger.LogWarning("[upload] No presigned URL returned for {File}", file.Name);
            return null;
        }

        // Step 2: PUT file to presigned URL
        await using var stream = file.OpenRead();
        using var putContent = new StreamContent(stream);
        putContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(contentType);

        using var putRequest = new HttpRequestMessage(HttpMethod.Put, upload.PresignedUrl)
        {
            Content = putContent
        };

        var putResponse = await client.SendAsync(putRequest, ct);

        if (!putResponse.IsSuccessStatusCode)
        {
            var err = await putResponse.Content.ReadAsStringAsync(ct);
            _logger.LogError("[upload] PUT failed ({Status}): {Err}", (int)putResponse.StatusCode, err);
            return null;
        }

        // Step 3: Poll for completion
        var fileUrl = await PollForCompletionAsync(client, upload.Key!, ct);

        if (fileUrl is not null)
            _logger.LogInformation("[upload] {File} -> {Url}", file.Name, fileUrl);
        else
            _logger.LogWarning("[upload] Upload completed but no URL returned for {File}", file.Name);

        return fileUrl;
    }

    /// <summary>
    /// Delete oldest files to stay within storage budget (keeps newest <paramref name="keepCount"/> files).
    /// </summary>
    public async Task CleanupOldFilesAsync(int keepCount = 600, CancellationToken ct = default)
    {
        if (_apiKey is null) return;

        using var client = CreateAuthenticatedClient();

        var listResponse = await client.PostAsJsonAsync($"{ApiBase}/v6/listFiles", new { limit = 1000 }, ct);
        if (!listResponse.IsSuccessStatusCode)
        {
            _logger.LogWarning("[upload-cleanup] listFiles failed ({Status})", (int)listResponse.StatusCode);
            return;
        }

        var listResult = await listResponse.Content.ReadFromJsonAsync<ListFilesResponse>(ct);
        var files = listResult?.Files ?? [];

        if (files.Count <= keepCount)
        {
            _logger.LogInformation("[upload-cleanup] {Count} files stored, under limit of {Keep}. No cleanup needed.",
                files.Count, keepCount);
            return;
        }

        var toDelete = files
            .OrderBy(f => f.UploadedAt)
            .Take(files.Count - keepCount)
            .Select(f => f.Key!)
            .Where(k => k is not null)
            .ToList();

        if (toDelete.Count == 0) return;

        _logger.LogInformation("[upload-cleanup] Deleting {Count} oldest files...", toDelete.Count);

        var deleteResponse = await client.PostAsJsonAsync($"{ApiBase}/v6/deleteFiles",
            new { fileKeys = toDelete }, ct);

        if (deleteResponse.IsSuccessStatusCode)
            _logger.LogInformation("[upload-cleanup] Deleted {Count} files.", toDelete.Count);
        else
            _logger.LogWarning("[upload-cleanup] deleteFiles failed ({Status})", (int)deleteResponse.StatusCode);
    }

    private async Task<string?> PollForCompletionAsync(HttpClient client, string fileKey, CancellationToken ct)
    {
        for (var i = 0; i < 10; i++)
        {
            await Task.Delay(2000, ct);

            var pollResponse = await client.GetAsync($"{ApiBase}/v6/pollUpload/{fileKey}", ct);
            if (!pollResponse.IsSuccessStatusCode) continue;

            var body = await pollResponse.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);

            if (doc.RootElement.TryGetProperty("fileData", out var fileData))
            {
                if (fileData.TryGetProperty("ufsUrl", out var ufsUrl))
                    return ufsUrl.GetString();
                if (fileData.TryGetProperty("url", out var url))
                    return url.GetString();
            }
        }

        return null;
    }

    private HttpClient CreateAuthenticatedClient()
    {
        var client = _httpClientFactory.CreateClient();
        client.DefaultRequestHeaders.TryAddWithoutValidation("x-uploadthing-api-key", _apiKey);
        return client;
    }
}

internal sealed class PrepareUploadResponse
{
    [JsonPropertyName("presignedUrl")]
    public string? PresignedUrl { get; set; }

    [JsonPropertyName("key")]
    public string? Key { get; set; }

    [JsonPropertyName("url")]
    public string? Url { get; set; }
}

internal sealed class ListFilesResponse
{
    [JsonPropertyName("files")]
    public List<UploadedFile> Files { get; set; } = [];

    [JsonPropertyName("hasMore")]
    public bool HasMore { get; set; }
}

internal sealed class UploadedFile
{
    [JsonPropertyName("key")]
    public string? Key { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("uploadedAt")]
    public long UploadedAt { get; set; }
}
