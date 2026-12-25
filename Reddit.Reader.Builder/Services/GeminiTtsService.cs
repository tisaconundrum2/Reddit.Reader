using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Reddit.Reader.Builder.Services;

/// <summary>
/// Google Gemini TTS — uses the generateContent REST API with response_modalities=["AUDIO"].
/// Returns raw PCM (24 kHz, 16-bit, mono) which we convert to MP3 via ffmpeg.
/// Long texts are chunked and concatenated to avoid quality drift.
/// </summary>
public sealed class GeminiTtsService(
    IHttpClientFactory httpClientFactory,
    IConfiguration config,
    ILogger<GeminiTtsService> logger) : ITtsService
{
    private const int MaxCharsPerRequest = 4000;

    public async Task<FileInfo> GenerateMp3Async(string postId, string text, string? voice = null, CancellationToken ct = default)
    {
        var defaultVoice = config["GeminiTts:Voice"] ?? "Charon";
        var outputDir = config["Pipeline:OutputDir"] ?? "output";

        Directory.CreateDirectory(outputDir);
        var outPath = Path.Combine(outputDir, $"{postId}.mp3");

        var selectedVoice = voice ?? defaultVoice;

        if (text.Length <= MaxCharsPerRequest)
        {
            var pcmBytes = await CallTtsAsync(text, selectedVoice, ct);
            await ConvertPcmToMp3Async(pcmBytes, outPath, ct);
        }
        else
        {
            await GenerateChunkedAsync(text, selectedVoice, outPath, ct);
        }

        await AppendBingAsync(outPath, ct);

        var fileInfo = new FileInfo(outPath);
        logger.LogInformation("[gemini-tts] Wrote {Path} ({Bytes} bytes)", outPath, fileInfo.Length);
        return fileInfo;
    }

    // ─── Chunked generation ──────────────────────────────────────────────

    private async Task GenerateChunkedAsync(string text, string voice, string outputPath, CancellationToken ct)
    {
        var chunks = ChunkText(text);
        logger.LogInformation("[gemini-tts] Text exceeds {Limit} chars, splitting into {Count} chunks",
            MaxCharsPerRequest, chunks.Count);

        var chunkFiles = new List<string>();
        try
        {
            for (var i = 0; i < chunks.Count; i++)
            {
                var chunkPath = outputPath + $".chunk{i:D3}.mp3";
                var pcmBytes = await CallTtsAsync(chunks[i], voice, ct);
                await ConvertPcmToMp3Async(pcmBytes, chunkPath, ct);
                chunkFiles.Add(chunkPath);
                logger.LogInformation("[gemini-tts] Chunk {Index}/{Total} done", i + 1, chunks.Count);
            }

            await ConcatenateChunksAsync(chunkFiles, outputPath, ct);
            logger.LogInformation("[gemini-tts] Concatenated {Count} chunks → {Path}", chunks.Count, outputPath);
        }
        finally
        {
            foreach (var file in chunkFiles.Where(File.Exists))
            {
                try { File.Delete(file); }
                catch { /* best effort */ }
            }
        }
    }

    private static List<string> ChunkText(string text)
    {
        var chunks = new List<string>();
        var remaining = text.AsSpan();

        while (remaining.Length > 0)
        {
            if (remaining.Length <= MaxCharsPerRequest)
            {
                chunks.Add(remaining.ToString());
                break;
            }

            // Find a sentence boundary near the limit
            var slice = remaining[..MaxCharsPerRequest];
            var breakIdx = slice.LastIndexOfAny(['.', '!', '?', '\n']);
            var splitAt = breakIdx > MaxCharsPerRequest / 2 ? breakIdx + 1 : MaxCharsPerRequest;

            chunks.Add(remaining[..splitAt].ToString());
            remaining = remaining[splitAt..].TrimStart();
        }

        return chunks;
    }

    // ─── API call ────────────────────────────────────────────────────────

    private async Task<byte[]> CallTtsAsync(string text, string voiceName, CancellationToken ct)
    {
        var apiKey = config["GEMINI_API_KEY"]
            ?? throw new InvalidOperationException("GEMINI_API_KEY is not configured.");
        var model = config["GeminiTts:Model"] ?? "gemini-2.5-flash-preview-tts";

        var requestBody = new
        {
            contents = new[]
            {
                new { parts = new[] { new { text } } }
            },
            generationConfig = new
            {
                responseModalities = new[] { "AUDIO" },
                speechConfig = new
                {
                    voiceConfig = new
                    {
                        prebuiltVoiceConfig = new { voiceName }
                    }
                }
            }
        };

        using var client = httpClientFactory.CreateClient();
        var url = $"https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent?key={apiKey}";

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var response = await client.PostAsJsonAsync(url, requestBody, ct);

            if (!response.IsSuccessStatusCode)
            {
                var errorBody = await response.Content.ReadAsStringAsync(ct);
                logger.LogError("[gemini-tts] API error {Status} (attempt {Attempt}): {Body}",
                    (int)response.StatusCode, attempt + 1, errorBody);

                var status = (int)response.StatusCode;
                if ((status >= 500 || status == 429) && attempt < 2)
                {
                    // Rate limits are likely when running in parallel; back off longer for 429s.
                    await Task.Delay((status == 429 ? 15000 : 1000) * (attempt + 1), ct);
                    continue;
                }

                response.EnsureSuccessStatusCode();
            }

            var json = await response.Content.ReadAsStringAsync(ct);
            var geminiResponse = JsonSerializer.Deserialize<GeminiTtsResponse>(json);

            var inlineData = geminiResponse?.Candidates?.FirstOrDefault()
                ?.Content?.Parts?.FirstOrDefault()?.InlineData;

            if (inlineData?.Data is null)
            {
                if (attempt < 2)
                {
                    logger.LogWarning("[gemini-tts] No audio data in response (attempt {Attempt}), retrying...", attempt + 1);
                    await Task.Delay(1000 * (attempt + 1), ct);
                    continue;
                }
                throw new InvalidOperationException("Gemini TTS returned no audio data after retries.");
            }

            return Convert.FromBase64String(inlineData.Data);
        }

        throw new InvalidOperationException("Gemini TTS failed after all retry attempts.");
    }

    // ─── Audio conversion ────────────────────────────────────────────────

    private async Task ConvertPcmToMp3Async(byte[] pcmBytes, string outputPath, CancellationToken ct)
    {
        var pcmPath = outputPath + ".pcm";
        try
        {
            await File.WriteAllBytesAsync(pcmPath, pcmBytes, ct);

            var args = $"-y -f s16le -ar 24000 -ac 1 -i \"{pcmPath}\" -codec:a libmp3lame -b:a 128k \"{outputPath}\"";

            using var proc = new Process();
            proc.StartInfo = new ProcessStartInfo
            {
                FileName = "ffmpeg",
                Arguments = args,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            proc.Start();
            await proc.WaitForExitAsync(ct);

            if (proc.ExitCode != 0)
            {
                var err = await proc.StandardError.ReadToEndAsync(ct);
                logger.LogError("[gemini-tts] ffmpeg PCM→MP3 failed (exit {Code}): {Err}", proc.ExitCode, err);
                throw new InvalidOperationException($"ffmpeg PCM→MP3 conversion failed with exit code {proc.ExitCode}");
            }
        }
        finally
        {
            if (File.Exists(pcmPath))
                File.Delete(pcmPath);
        }
    }

    private async Task AppendBingAsync(string mp3Path, CancellationToken ct)
    {
        var tmpPath = mp3Path + ".bing.tmp.mp3";
        try
        {
            var args = $"-y -i \"{mp3Path}\" "
                + "-f lavfi -i \"sine=frequency=880:duration=0.5,afade=t=out:st=0.3:d=0.2\" "
                + "-filter_complex \"[0:a][1:a]concat=n=2:v=0:a=1[out]\" "
                + $"-map \"[out]\" \"{tmpPath}\"";

            using var proc = new Process();
            proc.StartInfo = new ProcessStartInfo
            {
                FileName = "ffmpeg",
                Arguments = args,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            proc.Start();
            await proc.WaitForExitAsync(ct);

            if (proc.ExitCode == 0 && File.Exists(tmpPath))
            {
                File.Move(tmpPath, mp3Path, overwrite: true);
                logger.LogInformation("[gemini-tts] Bing appended to {Path}", mp3Path);
            }
            else
            {
                var err = await proc.StandardError.ReadToEndAsync(ct);
                logger.LogWarning("[gemini-tts] ffmpeg bing failed (exit {Code}): {Err}", proc.ExitCode, err);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[gemini-tts] Could not append bing, skipping.");
        }
        finally
        {
            if (File.Exists(tmpPath)) File.Delete(tmpPath);
        }
    }

    // ─── Concatenation ───────────────────────────────────────────────────

    private async Task ConcatenateChunksAsync(List<string> chunkFiles, string outputPath, CancellationToken ct)
    {
        if (chunkFiles.Count == 1)
        {
            File.Copy(chunkFiles[0], outputPath, overwrite: true);
            return;
        }

        var listFile = outputPath + ".concat.txt";
        try
        {
            var lines = chunkFiles.Select(f => $"file '{Path.GetFullPath(f)}'");
            await File.WriteAllLinesAsync(listFile, lines, ct);

            var args = $"-y -f concat -safe 0 -i \"{listFile}\" -c copy \"{outputPath}\"";

            using var proc = new Process();
            proc.StartInfo = new ProcessStartInfo
            {
                FileName = "ffmpeg",
                Arguments = args,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            proc.Start();
            await proc.WaitForExitAsync(ct);

            if (proc.ExitCode != 0)
            {
                var err = await proc.StandardError.ReadToEndAsync(ct);
                logger.LogError("[gemini-tts] ffmpeg concat failed (exit {Code}): {Err}", proc.ExitCode, err);
                throw new InvalidOperationException($"ffmpeg concat failed with exit code {proc.ExitCode}");
            }
        }
        finally
        {
            if (File.Exists(listFile))
                File.Delete(listFile);
        }
    }
}

// ─── Response DTOs ───────────────────────────────────────────────────────

internal sealed class GeminiTtsResponse
{
    [JsonPropertyName("candidates")]
    public List<GeminiTtsCandidate>? Candidates { get; set; }
}

internal sealed class GeminiTtsCandidate
{
    [JsonPropertyName("content")]
    public GeminiTtsContent? Content { get; set; }
}

internal sealed class GeminiTtsContent
{
    [JsonPropertyName("parts")]
    public List<GeminiTtsPart>? Parts { get; set; }
}

internal sealed class GeminiTtsPart
{
    [JsonPropertyName("inlineData")]
    public GeminiTtsInlineData? InlineData { get; set; }
}

internal sealed class GeminiTtsInlineData
{
    [JsonPropertyName("mimeType")]
    public string? MimeType { get; set; }

    [JsonPropertyName("data")]
    public string? Data { get; set; }
}
