using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Sqids;

namespace Reddit.Reader.Builder.Services;

/// <summary>
/// Uploads to UploadThing via the ingest API (same scheme as the official SDK and upload_to_uploadthing.py),
/// and prunes the oldest files to stay under the storage budget.
/// </summary>
public sealed class UploadThingService : IUploadService
{
    private const string ApiBase = "https://api.uploadthing.com";
    private const string SqidsDefaultAlphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<UploadThingService> _logger;
    private readonly long _maxBytes;

    private readonly string? _apiKey;
    private readonly string? _appId;
    private readonly string? _region;

    public UploadThingService(
        IHttpClientFactory httpClientFactory,
        IConfiguration config,
        ILogger<UploadThingService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _maxBytes = long.TryParse(config["UploadThing:MaxBytes"], out var mb) ? mb : 1_800_000_000; // stay under the 2 GB plan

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
        if (_apiKey is null || _appId is null || _region is null)
            return null;

        var fileKey = GenerateFileKey(_appId);
        var signedUrl = GenerateSignedUrl(
            $"https://{_region}.ingest.uploadthing.com/{fileKey}", _apiKey, _appId, file.Name, file.Length, contentType);

        using var client = _httpClientFactory.CreateClient();
        using var content = new MultipartFormDataContent();
        await using var stream = file.OpenRead();
        var filePart = new StreamContent(stream);
        filePart.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        content.Add(filePart, "file", file.Name);

        using var request = new HttpRequestMessage(HttpMethod.Put, signedUrl) { Content = content };
        request.Headers.TryAddWithoutValidation("Range", "bytes=0-");

        _logger.LogInformation("[upload] Uploading {File} ({Bytes} bytes)...", file.Name, file.Length);
        using var response = await client.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogError("[upload] {File} failed ({Status}): {Body}", file.Name, (int)response.StatusCode, body);
            return null;
        }

        using var result = JsonDocument.Parse(body);
        var url = result.RootElement.TryGetProperty("ufsUrl", out var ufsUrl) ? ufsUrl.GetString()
            : result.RootElement.TryGetProperty("url", out var u) ? u.GetString()
            : null;

        if (url is null)
            _logger.LogWarning("[upload] No URL in response for {File}: {Body}", file.Name, body);
        else
            _logger.LogInformation("[upload] {File} -> {Url}", file.Name, url);

        return url;
    }

    public async Task<IReadOnlyList<string>> CleanupOldFilesAsync(CancellationToken ct = default)
    {
        if (_apiKey is null) return [];

        using var client = _httpClientFactory.CreateClient();
        client.DefaultRequestHeaders.TryAddWithoutValidation("x-uploadthing-api-key", _apiKey);

        var files = new List<UploadedFile>();
        for (var offset = 0; ; offset += 500)
        {
            using var listResponse = await client.PostAsJsonAsync($"{ApiBase}/v6/listFiles", new { limit = 500, offset }, ct);
            if (!listResponse.IsSuccessStatusCode)
            {
                _logger.LogWarning("[upload-cleanup] listFiles failed ({Status}); skipping cleanup.", (int)listResponse.StatusCode);
                return [];
            }

            var page = await listResponse.Content.ReadFromJsonAsync<ListFilesResponse>(ct);
            files.AddRange(page?.Files ?? []);
            if (page is not { HasMore: true }) break;
        }

        var totalBytes = files.Sum(f => f.Size);
        _logger.LogInformation("[upload-cleanup] {Count} files, {MB:F0} MB used (budget {Budget:F0} MB).",
            files.Count, totalBytes / 1e6, _maxBytes / 1e6);

        var toDelete = new List<string>();
        foreach (var f in files.OrderBy(f => f.UploadedAt))
        {
            if (totalBytes <= _maxBytes) break;
            if (f.Key is null) continue;
            toDelete.Add(f.Key);
            totalBytes -= f.Size;
        }

        if (toDelete.Count == 0) return [];

        using var deleteResponse = await client.PostAsJsonAsync($"{ApiBase}/v6/deleteFiles", new { fileKeys = toDelete }, ct);
        if (!deleteResponse.IsSuccessStatusCode)
        {
            _logger.LogWarning("[upload-cleanup] deleteFiles failed ({Status}): {Body}",
                (int)deleteResponse.StatusCode, await deleteResponse.Content.ReadAsStringAsync(ct));
            return [];
        }

        _logger.LogInformation("[upload-cleanup] Deleted {Count} oldest files.", toDelete.Count);
        return toDelete;
    }

    // ── Ingest URL signing (mirrors the UploadThing SDK) ──────────────────

    private static string GenerateFileKey(string appId)
    {
        var encoder = new SqidsEncoder<long>(new SqidsOptions
        {
            Alphabet = Shuffle(SqidsDefaultAlphabet, appId),
            MinLength = 12
        });
        var fileSeed = Convert.ToBase64String(Guid.NewGuid().ToByteArray())
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');
        return encoder.Encode(Math.Abs(Djb2(appId))) + fileSeed;
    }

    private static string GenerateSignedUrl(
        string baseUrl, string apiKey, string appId, string fileName, long fileSize, string fileType)
    {
        // SDK does encodeURIComponent(value) and then URLSearchParams.append(), i.e. values are encoded twice.
        static string Enc(string v) => WebUtility.UrlEncode(Uri.EscapeDataString(v));

        var expires = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds();
        var url = $"{baseUrl}?expires={expires}"
            + $"&x-ut-identifier={Enc(appId)}"
            + $"&x-ut-file-name={Enc(fileName)}"
            + $"&x-ut-file-size={Enc(fileSize.ToString())}"
            + $"&x-ut-file-type={Enc(fileType)}"
            + "&x-ut-content-disposition=inline"
            + "&x-ut-acl=public-read";

        var sig = Convert.ToHexStringLower(
            HMACSHA256.HashData(Encoding.UTF8.GetBytes(apiKey), Encoding.UTF8.GetBytes(url)));
        return $"{url}&signature={WebUtility.UrlEncode($"hmac-sha256={sig}")}";
    }

    private static long Djb2(string s)
    {
        long h = 5381;
        for (var i = s.Length - 1; i >= 0; i--)
        {
            h = (h * 33) ^ s[i];
            h &= 0xFFFFFFFF;
        }
        h = (h & 0xBFFFFFFF) | ((h >> 1) & 0x40000000);
        if (h >= 0x80000000) h -= 0x100000000;
        return h;
    }

    private static string Shuffle(string input, string seed)
    {
        var chars = input.ToCharArray();
        var seedNum = Djb2(seed);
        for (var i = 0; i < chars.Length; i++)
        {
            var j = ((seedNum % (i + 1)) + i) % chars.Length;
            if (j < 0) j += chars.Length; // JS/Python wrap negative indices
            (chars[i], chars[j]) = (chars[j], chars[i]);
        }
        return new string(chars);
    }

    private sealed class ListFilesResponse
    {
        [JsonPropertyName("files")] public List<UploadedFile> Files { get; set; } = [];
        [JsonPropertyName("hasMore")] public bool HasMore { get; set; }
    }

    private sealed class UploadedFile
    {
        [JsonPropertyName("key")] public string? Key { get; set; }
        [JsonPropertyName("size")] public long Size { get; set; }
        [JsonPropertyName("uploadedAt")] public long UploadedAt { get; set; }
    }
}
