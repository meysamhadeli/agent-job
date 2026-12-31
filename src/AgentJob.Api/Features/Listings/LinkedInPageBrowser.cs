using AgentJob.Api.Features.Applications;
using Microsoft.Playwright;

namespace AgentJob.Api.Features.Listings;

/// <summary>
/// Reads a public LinkedIn page through the Playwright headless browser. LinkedIn answers
/// plain HttpClient requests from .NET with HTTP 403 (its bot wall fingerprints the TLS
/// handshake), while the browser session loads the same public page normally. The headless
/// lookup browser keeps the reads out of the user's way: polishing a feed shows no tabs.
/// </summary>
public sealed class LinkedInPageBrowser(HeadlessBrowser browser, ILogger<LinkedInPageBrowser> logger)
{
    /// <summary>
    /// True when the headless browser can take a page read right now. False in the Docker image
    /// (no Chromium), where a blocked LinkedIn request cannot be read at all.
    /// </summary>
    public bool CanRead => browser.CanLaunch;

    public async Task<string?> FetchHtmlAsync(string url, CancellationToken cancellationToken = default)
    {
        IPage? page = null;
        try
        {
            page = await browser.OpenPageAsync(cancellationToken);
            await page.GotoAsync(url, new PageGotoOptions
            {
                WaitUntil = WaitUntilState.DOMContentLoaded,
                Timeout = 30000,
            });
            try
            {
                await page.WaitForSelectorAsync(
                    "div.show-more-less-html__markup, div.description__text, li.description__job-criteria-item",
                    new PageWaitForSelectorOptions { Timeout = 6000 });
            }
            catch (Exception error) when (error is PlaywrightException or TimeoutException)
            {
                // A bot check page ("Just a moment...") solves itself after a few seconds.
                try
                {
                    await page.WaitForSelectorAsync(
                        "div.show-more-less-html__markup, div.description__text, li.description__job-criteria-item",
                        new PageWaitForSelectorOptions { Timeout = 12000 });
                }
                catch (Exception second) when (second is PlaywrightException or TimeoutException)
                {
                    // Still walled: return whatever the browser shows so the caller reports it.
                }
            }
            var content = await page.ContentAsync();
            logger.LogInformation(
                "LinkedIn browser read {Url} -> {FinalUrl} ({Title}), {Length} chars",
                url, page.Url, await page.TitleAsync(), content.Length);
            return content;
        }
        catch (InvalidOperationException error)
        {
            // No Chromium build (or a driver that cannot start): the lookup is skipped, not retried.
            logger.LogDebug("LinkedIn page {Url} skipped: {Error}", url, error.Message);
            return null;
        }
        catch (Exception error) when (error is PlaywrightException or TimeoutException)
        {
            logger.LogWarning(error, "LinkedIn page {Url} could not be read in the automation browser", url);
            return null;
        }
        finally
        {
            await browser.ClosePageAsync(page);
        }
    }
}
