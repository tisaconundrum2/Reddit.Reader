using System.Xml.Linq;
using Reddit.Reader.Builder.Models;

namespace Reddit.Reader.Builder.Services;

public sealed class RssFeedService(
    IConfiguration config,
    ILogger<RssFeedService> logger) : IRssFeedService
{
    private const string FeedTitle = "Reddit Reader — Automated Podcast";
    private const string FeedDescription = "Daily Reddit posts read aloud by Kokoro TTS, cleaned by Gemini.";
    private const string FeedLanguage = "en";
    private const string FeedLink = "https://tisaconundrum2.github.io/Reddit.Reader";

    public Task AddEpisodeAsync(RedditPost post, string mp3Url, CancellationToken ct = default)
    {
        var feedFile = config["Pipeline:FeedFile"] ?? "feed-0001.xml";

        var doc = LoadOrCreateFeed(feedFile);
        var channel = doc.Root!.Element("channel")!;

        var existingIds = channel.Elements("item")
            .Select(i => i.Element("guid")?.Value)
            .Where(id => id is not null)
            .ToHashSet();

        if (existingIds.Contains(post.PostId))
        {
            logger.LogInformation("[rss] {PostId} already in feed, skipping.", post.PostId);
            return Task.CompletedTask;
        }

        var title = $"[r/{post.Subreddit}] {post.Title}";
        var description = post.Selftext.Length > 500 ? post.Selftext[..500] : post.Selftext;
        var pubDate = DateTimeOffset.UtcNow.ToString("R"); // RFC 1123

        var item = new XElement("item",
            new XElement("title", title),
            new XElement("guid", post.PostId),
            new XElement("description", description),
            new XElement("pubDate", pubDate),
            new XElement("enclosure",
                new XAttribute("url", mp3Url),
                new XAttribute("length", "0"),
                new XAttribute("type", "audio/mpeg"))
        );

        channel.Add(item);
        doc.Save(feedFile);

        logger.LogInformation("[rss] Added episode {PostId} to feed.", post.PostId);
        return Task.CompletedTask;
    }

    public Task RemoveEpisodesAsync(IReadOnlyCollection<string> fileKeys, CancellationToken ct = default)
    {
        var feedFile = config["Pipeline:FeedFile"] ?? "feed-0001.xml";
        if (fileKeys.Count == 0 || !File.Exists(feedFile))
            return Task.CompletedTask;

        var keys = fileKeys.ToHashSet();
        var doc = XDocument.Load(feedFile);
        var stale = doc.Root!.Element("channel")!.Elements("item")
            .Where(i => i.Element("enclosure")?.Attribute("url")?.Value is { } url
                        && keys.Contains(url[(url.LastIndexOf('/') + 1)..]))
            .ToList();

        foreach (var item in stale)
            item.Remove();

        doc.Save(feedFile);
        logger.LogInformation("[rss] Removed {Count} episode(s) whose audio was deleted.", stale.Count);
        return Task.CompletedTask;
    }

    private static XDocument LoadOrCreateFeed(string path)
    {
        if (File.Exists(path))
        {
            try { return XDocument.Load(path); }
            catch { /* fall through to create a fresh feed */ }
        }

        return new XDocument(
            new XDeclaration("1.0", "utf-8", null),
            new XElement("rss",
                new XAttribute("version", "2.0"),
                new XAttribute(XNamespace.Xmlns + "itunes", "http://www.itunes.com/dtds/podcast-1.0.dtd"),
                new XElement("channel",
                    new XElement("title", FeedTitle),
                    new XElement("link", FeedLink),
                    new XElement("description", FeedDescription),
                    new XElement("language", FeedLanguage)
                )
            )
        );
    }
}
