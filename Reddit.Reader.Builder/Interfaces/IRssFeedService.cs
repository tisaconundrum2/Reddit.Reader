using Reddit.Reader.Builder.Models;

namespace Reddit.Reader.Builder.Services;

public interface IRssFeedService
{
    /// <summary>
    /// Appends a new episode entry to feed-0001.xml. No-ops if the post ID is already present.
    /// </summary>
    Task AddEpisodeAsync(RedditPost post, string mp3Url, CancellationToken ct = default);

    /// <summary>
    /// Removes episodes whose enclosure URL ends with one of the given UploadThing file keys.
    /// </summary>
    Task RemoveEpisodesAsync(IReadOnlyCollection<string> fileKeys, CancellationToken ct = default);
}
