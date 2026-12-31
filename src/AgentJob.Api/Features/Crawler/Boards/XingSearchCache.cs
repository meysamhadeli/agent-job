using System.Collections.Concurrent;

namespace AgentJob.Api.Features.Crawler;

/// <summary>
/// One XING search a scan is paging through: the postings resolved so far and the position the
/// next read continues from (the current page's cards and how far into them it got). XING serves
/// 20 cards a page while the scan reads a term in small batches, and a batch skips the cards that
/// apply on the employer's site — so counting cards and counting returned postings drift apart.
/// That is what made the following batch land on cards the previous one had already read and
/// report the same postings again (30 returned, 14 distinct). Batching now slices this list by
/// posting index, so every batch continues exactly where the previous one stopped.
/// </summary>
public sealed class XingSearchState
{
    /// <summary>One batch at a time works on this search.</summary>
    public SemaphoreSlim Gate { get; } = new(1, 1);

    /// <summary>The postings this search qualified so far, in the board's order.</summary>
    public List<CrawlerJob> Jobs { get; } = [];

    /// <summary>Every card id the search already looked at, so a posting repeated on a later page is skipped.</summary>
    public HashSet<string> Seen { get; } = new(StringComparer.Ordinal);

    /// <summary>The cards of the page being worked through, or null when the next page is read.</summary>
    public List<XingBoardScraper.XingCard>? Cards { get; set; }

    public int Page { get; set; } = 1;

    public int CardIndex { get; set; }

    /// <summary>Card ids on the current page this search had not seen before.</summary>
    public int PageFresh { get; set; }

    /// <summary>True when the board has no more results for this search.</summary>
    public bool Exhausted { get; set; }

    public DateTimeOffset At { get; set; }
}

/// <summary>
/// Keeps the state of the XING searches a scan is paging through, so the batches of a term do not
/// re-read the search pages or the job pages they already read. A short-lived entry: after
/// <see cref="Lifetime"/> the search starts over, which also keeps the feed fresh for a new scan.
/// </summary>
public sealed class XingSearchCache(TimeProvider? time = null)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    private const int MaxEntries = 16;

    private readonly ConcurrentDictionary<string, XingSearchState> _entries = new(StringComparer.Ordinal);
    private readonly TimeProvider _clock = time ?? TimeProvider.System;

    public XingSearchState Get(string key)
    {
        var now = _clock.GetUtcNow();
        if (_entries.TryGetValue(key, out var existing))
        {
            if (now - existing.At <= Lifetime) return existing;
            _entries.TryRemove(key, out _);
        }
        if (_entries.Count >= MaxEntries)
            foreach (var pair in _entries.Where(pair => now - pair.Value.At > Lifetime).ToList())
                _entries.TryRemove(pair.Key, out _);
        return _entries.GetOrAdd(key, _ => new XingSearchState { At = now });
    }
}
