using Reddit.Reader.Builder.Models;
using Reddit.Reader.Builder.Services;

namespace Reddit.Reader.Builder;

public sealed class Worker(
    IRedditService redditService,
    ITextCleaningService cleaningService,
    ITtsService ttsService,
    IUploadService uploadService,
    IRssFeedService rssFeedService,
    ICatalogService catalogService,
    IConfiguration config,
    IHostApplicationLifetime lifetime,
    ILogger<Worker> logger) : BackgroundService
{
    private readonly List<PipelineItem> _items = [];

    private record PipelineItem(RedditPost Post)
    {
        public string? CleanedText { get; set; }
        public FileInfo? Mp3File { get; set; }
        public string? Mp3Url { get; set; }
        public bool Failed { get; set; }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var subreddits = config.GetSection("Reddit:Subreddits").Get<string[]>()
            ?? ["MaliciousCompliance"];
        var filter = config["Reddit:Filter"] ?? "hot";

        try
        {
            await BuildCatalogAsync(subreddits, filter, stoppingToken);
            if (config.GetValue<bool>("Pipeline:SeedCatalogOnly"))
            {
                logger.LogInformation("Seeded catalog only; skipping processing steps.");
                return;
            }

            await CleanPostsAsync(stoppingToken);
            await GenerateTtsAsync(stoppingToken);
            await UpdateRssFeedAsync(stoppingToken);
            await RecordToCatalogAsync(stoppingToken);

            var deletedKeys = await uploadService.CleanupOldFilesAsync(stoppingToken);
            await rssFeedService.RemoveEpisodesAsync(deletedKeys.ToList(), stoppingToken);
        }
        finally
        {
            lifetime.StopApplication();
        }
    }

    private async Task BuildCatalogAsync(string[] subreddits, string filter, CancellationToken ct)
    {
        // --- Seed: fetch from Reddit and add pending entries to catalog ---
        logger.LogInformation("Fetching from Reddit for r/{Subreddits} ({Filter} filter)...", string.Join(", ", subreddits), filter);
        foreach (var subreddit in subreddits)
        {
            try
            {
                var posts = await redditService.FetchNewPostsAsync(subreddit, filter, ct);
                await catalogService.SeedPostsAsync(posts, ct);
                logger.LogInformation("Seeded {Count} posts for r/{Subreddit}.", posts.Count, subreddit);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "ERROR seeding r/{Subreddit}", subreddit);
            }
        }

        if (config.GetValue<bool>("Pipeline:SeedCatalog"))
            return;

        // --- Resolve: pull pending entries and populate _items ---
        var postLimit = int.TryParse(config["Pipeline:PostLimit"], out var l) ? l : 1;
        var allPosts = await catalogService.GetPendingPostsAsync(ct);

        logger.LogInformation("Found {Count} pending post(s) in catalog.", allPosts.Count);

        if (allPosts.Count == 0)
        {
            logger.LogInformation("No pending posts to process.");
            return;
        }

        if (postLimit > 0 && allPosts.Count > postLimit)
        {
            logger.LogInformation("Capping to {Limit} post(s) ({Pending} pending).", postLimit, allPosts.Count);
            allPosts = allPosts[..postLimit];
        }

        _items.Clear();
        _items.AddRange(allPosts.Select(p => new PipelineItem(p)));

        logger.LogInformation("Resolved {Count} post(s).", _items.Count);
    }

    private async Task CleanPostsAsync(CancellationToken ct)
    {
        logger.LogInformation("=== Step 2: Clean posts ===");

        await ForEachParallelAsync(async item =>
        {
            try
            {
                item.CleanedText = await cleaningService.CleanAsync(item.Post.Title, item.Post.Selftext, ct);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "  [clean] FAILED for {PostId}", item.Post.PostId);
                item.Failed = true;
            }
        });
    }

    private async Task GenerateTtsAsync(CancellationToken ct)
    {
        logger.LogInformation("=== Step 3: Generate TTS + upload ===");

        await ForEachParallelAsync(async item =>
        {
            try
            {
                var ttsText = $"{item.Post.Title}.\n\n{item.CleanedText}";
                item.Mp3File = await ttsService.GenerateMp3Async(item.Post.PostId, ttsText, null, ct);

                // Only publish episodes whose audio actually made it to UploadThing.
                item.Mp3Url = await uploadService.UploadAsync(item.Mp3File, "audio/mpeg", ct)
                    ?? throw new InvalidOperationException("Upload to UploadThing failed.");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "  [tts/upload] FAILED for {PostId}", item.Post.PostId);
                item.Failed = true;
            }
        });
    }

    /// <summary>
    /// Runs <paramref name="work"/> for every non-failed item concurrently, capped by Pipeline:MaxConcurrency.
    /// </summary>
    private async Task ForEachParallelAsync(Func<PipelineItem, Task> work)
    {
        var maxConcurrency = int.TryParse(config["Pipeline:MaxConcurrency"], out var mc) && mc > 0 ? mc : 4;
        using var gate = new SemaphoreSlim(maxConcurrency);

        await Task.WhenAll(_items.Where(i => !i.Failed).Select(async item =>
        {
            await gate.WaitAsync();
            try { await work(item); }
            finally { gate.Release(); }
        }));
    }

    private async Task UpdateRssFeedAsync(CancellationToken ct)
    {
        logger.LogInformation("=== Step 4: Update RSS feed ===");

        foreach (var item in _items.Where(i => !i.Failed))
        {
            try
            {
                await rssFeedService.AddEpisodeAsync(item.Post, item.Mp3Url!, ct);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "  [rss] FAILED for {PostId}", item.Post.PostId);
            }
        }
    }

    private async Task RecordToCatalogAsync(CancellationToken ct)
    {
        logger.LogInformation("=== Step 5: Record to catalog ===");
        int succeeded = 0, failed = 0;

        foreach (var item in _items)
        {
            if (item.Failed)
            {
                failed++;
                continue;
            }

            try
            {
                await catalogService.AddEntryAsync(item.Post, item.Mp3File!, item.Mp3Url!, ct);
                succeeded++;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "  [catalog] FAILED for {PostId}", item.Post.PostId);
                failed++;
            }
        }

        logger.LogInformation("=== Done === Succeeded: {Succeeded} | Failed: {Failed}", succeeded, failed);
    }
}
