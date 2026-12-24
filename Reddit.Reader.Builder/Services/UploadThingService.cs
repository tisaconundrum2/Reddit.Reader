using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Reddit.Reader.Builder.Services;

public sealed class UploadThingService : IUploadService
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<UploadThingService> _logger;

    // Decoded from the base64 UPLOADTHING_TOKEN env var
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
        var ingestBase = $"https://{_region}.ingest.uploadthing.com/{fileKey}";
        var signedUrl = GenerateSignedUrl(ingestBase, _apiKey, _appId, file.Name, file.Length, contentType);

        using var client = _httpClientFactory.CreateClient();
        using var content = new MultipartFormDataContent();
        await using var stream = file.OpenRead();
        content.Add(new StreamContent(stream), "file", file.Name);

        using var request = new HttpRequestMessage(HttpMethod.Put, signedUrl) { Content = content };
        request.Headers.TryAddWithoutValidation("Range", "bytes=0-");

        _logger.LogInformation("[upload] Uploading {File} ({Bytes} bytes)...", file.Name, file.Length);
        var response = await client.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();

        var body = await response.Content.ReadAsStringAsync(ct);
        using var result = JsonDocument.Parse(body);

        if (result.RootElement.TryGetProperty("ufsUrl", out var ufsUrl))
        {
            var url = ufsUrl.GetString()!;
            _logger.LogInformation("[upload] {File} -> {Url}", file.Name, url);
            return url;
        }

        _logger.LogWarning("[upload] No ufsUrl in response for {File}: {Body}", file.Name, body);
        return null;
    }

    // ── Key generation (matches UploadThing's Sqids-based scheme) ─────────

    private static string GenerateFileKey(string appId)
    {
        var alphabet = Shuffle(SqidsAlphabet, appId);
        var encodedAppId = SqidsEncode(alphabet, 12, (ulong)Math.Abs(Djb2(appId)));
        var fileSeed = Convert.ToBase64String(Guid.NewGuid().ToByteArray())
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');
        return encodedAppId + fileSeed;
    }

    private static string GenerateSignedUrl(
        string baseUrl, string apiKey, string appId,
        string fileName, long fileSize, string fileType)
    {
        var expires = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds();
        var sb = new StringBuilder(baseUrl);
        sb.Append("?expires=").Append(expires);
        sb.Append("&x-ut-identifier=").Append(Uri.EscapeDataString(appId));
        sb.Append("&x-ut-file-name=").Append(Uri.EscapeDataString(fileName));
        sb.Append("&x-ut-file-size=").Append(fileSize);
        sb.Append("&x-ut-file-type=").Append(Uri.EscapeDataString(fileType));
        sb.Append("&x-ut-content-disposition=inline");
        sb.Append("&x-ut-acl=public-read");

        var url = sb.ToString();
        var sig = HmacSha256Hex(apiKey, url);
        return $"{url}&signature=hmac-sha256={sig}";
    }

    private static string HmacSha256Hex(string key, string data)
    {
        var hash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(data));
        return Convert.ToHexStringLower(hash);
    }

    // ── Minimal Sqids implementation (encode a single number) ─────────────

    private const string SqidsAlphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";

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
            var j = (int)(((seedNum % (i + 1)) + i) % chars.Length);
            (chars[i], chars[j]) = (chars[j], chars[i]);
        }
        return new string(chars);
    }

    private static string SqidsEncode(string alphabet, int minLength, ulong number)
    {
        var result = new StringBuilder();
        var alpha = alphabet.ToCharArray();
        var len = (ulong)alpha.Length;

        do
        {
            result.Insert(0, alpha[number % len]);
            number /= len;
        } while (number > 0);

        // Pad to minLength using the alphabet
        while (result.Length < minLength)
            result.Insert(0, alpha[0]);

        return result.ToString();
    }
}
