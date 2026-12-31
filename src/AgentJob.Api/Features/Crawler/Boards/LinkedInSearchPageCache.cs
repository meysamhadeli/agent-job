using System.Collections.Concurrent;

namespace AgentJob.Api.Features.Crawler;

/// <summary>
/// The cards one LinkedIn public search page answered with, kept for the next batches of the
/// term. The page returns up to 60 cards in one request, while the scan reads a term in small
/// batches so the desk fills as the search runs: the first slice comes from the page read, the
/// following slices come out of this cache without another board request. A short-lived entry:
/// the page is read again once it is older than <see cref="Lifetime"/>.
/// </summary>
public sealed class LinkedInSearchPageCache(TimeProvider? time = null)
{
    private sealed record Entry(IReadOnlyList<LinkedInBoardScraper.Card> Cards, DateTimeOffset At);

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly TimeProvider clock = time ?? TimeProvider.System;

    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    private const int MaxEntries = 32;

    /// <summary>Keeps the cards the search page returned for the key (the query without start).</summary>
    public void Store(string key, IReadOnlyList<LinkedInBoardScraper.Card> cards)
    {
        if (cards.Count == 0) return;
        var now = clock.GetUtcNow();
        if (_entries.Count >= MaxEntries)
        {
            foreach (var pair in _entries.Where(pair => now - pair.Value.At > Lifetime).ToList())
                _entries.TryRemove(pair.Key, out _);
        }
        _entries[key] = new Entry(cards, now);
    }

    /// <summary>
    /// One page worth of cards starting at <paramref name="start"/>, or null when the cached page
    /// does not cover the whole slice: the caller then reads the page from the board.
    /// </summary>
    public List<LinkedInBoardScraper.Card>? Take(string key, int start, int count)
    {
        if (count <= 0 || start < 0 || !_entries.TryGetValue(key, out var entry)) return null;
        if (clock.GetUtcNow() - entry.At > Lifetime)
        {
            _entries.TryRemove(key, out _);
            return null;
        }
        if (start + count > entry.Cards.Count) return null;
        return entry.Cards.Skip(start).Take(count).ToList();
    }
}
