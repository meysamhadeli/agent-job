import { FEED_STAGE_TABS } from '../applicationState';
import { applicantsLabel, postedAgo, scoreTier, sourceLabel, statusLabel, workplaceLabel } from '../format';
import { SearchIcon, StarIcon } from '../icons';
import { readableError } from '../readableError';
import type { ListingCounts, ListingFilters, ListingPage, ListingSummary, SearchQueueItem } from '../types';
import ListingAvatar from './ListingAvatar';

interface Props {
  page: ListingPage | null;
  filters: ListingFilters;
  onFiltersChange: (patch: Partial<ListingFilters>) => void;
  selectedId: string | null;
  onSelect: (id: string) => void;
  onToggleStar: (listing: ListingSummary) => void;
  minScore: number;
  loading: boolean;
  scanning: boolean;
  loadingMore: boolean;
  onLoadMore: () => void;
  queue: SearchQueueItem[];
  queueView: boolean;
  onQueueViewChange: (open: boolean) => void;
  canResume: boolean;
  onRetryQueueItem: (item: SearchQueueItem) => void;
  onSkipQueueItem: (item: SearchQueueItem) => void;
}

function tabsFor(counts: ListingCounts | undefined) {
  const countOf: Record<string, number | null> = {
    // "To apply" is the open set: jobs neither applied to nor closed.
    all: counts ? counts.new + counts.shortlisted : null,
    applied: counts?.applied ?? null,
    interview: counts?.interview ?? null,
    rejected: counts?.rejected ?? null,
    dismissed: counts?.dismissed ?? null,
  };
  return FEED_STAGE_TABS.map((tab) => ({ id: tab.id, label: tab.label, count: countOf[tab.id] ?? null }));
}

export default function ListingFeed({
  page,
  filters,
  onFiltersChange,
  selectedId,
  onSelect,
  onToggleStar,
  minScore,
  loading,
  scanning,
  loadingMore,
  onLoadMore,
  queue,
  queueView,
  onQueueViewChange,
  canResume,
  onRetryQueueItem,
  onSkipQueueItem,
}: Props) {
  const tabs = tabsFor(page?.counts);
  const stateTab = (tab: { id: string; label: string; count: number | null }) => (
    <button
      key={tab.id}
      role="tab"
      aria-selected={!queueView && filters.app === tab.id}
      className={`status-tab ${!queueView && filters.app === tab.id ? 'is-active' : ''}`}
      onClick={() => {
        onQueueViewChange(false);
        onFiltersChange({ app: tab.id });
      }}
    >
      {tab.label}
      {tab.count != null && <span className="tab-count">{tab.count}</span>}
    </button>
  );

  return (
    <section className="feed" aria-label="Listings">
      <div className="feed-tools">
        <div className="status-tabs" role="tablist" aria-label="Application state">
          {tabs.slice(0, 1).map(stateTab)}
          <button
            role="tab"
            aria-selected={queueView}
            className={`status-tab ${queueView ? 'is-active' : ''}`}
            onClick={() => onQueueViewChange(!queueView)}
          >
            Failed searches
            {queue.length > 0 && <span className="tab-count">{queue.length}</span>}
          </button>
          {tabs.slice(1).map(stateTab)}
        </div>

        <div className="filter-row" hidden={queueView}>
          <div className="search-box">
            <SearchIcon />
            <input
              type="search"
              value={filters.q}
              onChange={(event) => onFiltersChange({ q: event.target.value })}
              placeholder="Search listings"
              aria-label="Search listings"
            />
          </div>
        </div>
      </div>

      <div className="feed-count">
        <span>
          {queueView
            ? `${queue.length} failed search${queue.length === 1 ? '' : 'es'}`
            : page
              ? `${page.items.length} of ${page.total} listing${page.total === 1 ? '' : 's'}`
              : '\u00a0'}
        </span>
        <span className="feed-select-tools">
          {scanning && <span className="scanning-note">Scanning boards…</span>}
        </span>
      </div>

      {queueView && (
        <div className="queue-list" role="list">
          {queue.length === 0 && (
            <div className="feed-empty">
              <h3>No failed searches</h3>
              <p>Every search of the latest scans finished.</p>
            </div>
          )}
          {queue.map((item) => (
            <div className="queue-row" role="listitem" key={item.id}>
              <div className="queue-main">
                <strong>{item.term}</strong>
                <span className="queue-board">{item.board}</span>
              </div>
              <div className="queue-state">
                Failed · {item.nextOffset} read · {item.attempts} {item.attempts === 1 ? 'attempt' : 'attempts'} of 3
              </div>
              {item.lastError && <div className="queue-error">{readableError(item.lastError)}</div>}
              <div className="queue-actions">
                <button
                  type="button"
                  className="btn ghost small"
                  disabled={!canResume}
                  title={canResume ? 'Continue this search from where it stopped' : 'Wait for the running scan to finish'}
                  onClick={() => onRetryQueueItem(item)}
                >
                  Retry
                </button>
                <button type="button" className="btn subtle small" onClick={() => onSkipQueueItem(item)}>
                  Skip
                </button>
              </div>
            </div>
          ))}
        </div>
      )}

      <div className="feed-list" role="list" hidden={queueView}>
        {!page && loading && (
          <div className="row-skeletons" aria-hidden="true">
            {Array.from({ length: 6 }).map((_, index) => (
              <div className="row-skeleton" key={index}>
                <span className="skeleton avatar" />
                <span className="skeleton-lines">
                  <span className="skeleton line wide" />
                  <span className="skeleton line medium" />
                  <span className="skeleton line short" />
                </span>
              </div>
            ))}
          </div>
        )}

        {page && page.items.length === 0 && (
          <div className="feed-empty">
            {scanning ? (
              <>
                <h3>Waiting for the first listings</h3>
                <p>The scan is still working through the boards. Results appear here as they arrive.</p>
              </>
            ) : filters.app === 'all' && !filters.q && (page.counts?.total ?? 0) > 0 ? (
              <>
                <h3>No jobs left to apply to</h3>
                <p>Every tracked listing is already applied, interviewed or closed. Check the other stages above.</p>
              </>
            ) : filters.app !== 'all' || filters.q ? (
              <>
                <h3>Nothing in this stage</h3>
                <p>Try another stage or a different search phrase.</p>
                <button
                  type="button"
                  className="btn subtle small"
                  onClick={() => onFiltersChange({ app: 'all', q: '' })}
                >
                  Clear filters
                </button>
              </>
            ) : (
              <>
                <h3>No listings yet</h3>
                <p>Run a scan to search the selected job boards for this workspace.</p>
              </>
            )}
          </div>
        )}

        {page?.items.map((item) => {
          const tier = scoreTier(item.score, item.excluded, minScore);
          const posted = postedAgo(item.postedDate, item.postedText);
          const applicants = applicantsLabel(item.applicantsText, item.applicantsCount);
          const workplace = workplaceLabel(item.isRemote, item.workFromHomeType);
          return (
            <div
              className={`listing-row ${selectedId === item.id ? 'is-selected' : ''}`}
              role="listitem"
              key={item.id}
            >
              <div
                className="listing-hit"
                role="button"
                tabIndex={0}
                onClick={() => onSelect(item.id)}
                onKeyDown={(event) => {
                  if (event.key === 'Enter' || event.key === ' ') {
                    event.preventDefault();
                    onSelect(item.id);
                  }
                }}
                aria-current={selectedId === item.id ? 'true' : undefined}
              >
                <ListingAvatar logo={item.companyLogo} company={item.company} size="sm" />
                <span className="listing-copy">
                  <span className="listing-title">{item.title || 'Untitled listing'}</span>
                  <span className="listing-company">
                    {item.company || 'Company not stated'}
                    {item.location ? ` — ${item.location}` : ''}
                  </span>
                  <span className="listing-meta">
                    {posted && <span>{posted}</span>}
                    {applicants && <span>{applicants}</span>}
                    {item.isRemote && <span className="tag remote">Remote</span>}
                    {!item.isRemote && workplace && <span className="tag workplace">{workplace}</span>}
                    {(item.listingType === 'promoted' || item.listingType === 'sponsored') && (
                      <span className="tag promoted">Promoted</span>
                    )}
                    {item.easyApply && (
                      <span className="tag easy-apply" title="You apply on the job board itself">
                        Easy apply
                      </span>
                    )}
                    <span>{sourceLabel(item.source)}</span>
                    {item.liveness === 'expired' && (
                      <span className="tag liveness-expired" title={item.livenessReason ?? 'Posting looks expired'}>
                        Expired
                      </span>
                    )}
                    {item.status !== 'new' && <span className={`tag status-${item.status}`}>{statusLabel(item.status)}</span>}
                  </span>
                </span>
              </div>
              <div className="listing-side">
                <span
                  className={`listing-score tier-${tier}`}
                  title={item.excluded ? `Excluded by ${item.excludedBy ?? 'keyword'}` : `Fit score ${item.score}`}
                >
                  <span className="listing-score-value">{item.excluded ? '—' : item.score}</span>
                  <span className="listing-score-unit">{item.excluded ? 'excluded' : 'match'}</span>
                </span>
                <button
                  type="button"
                  className={`star-btn ${item.starred ? 'is-starred' : ''}`}
                  aria-label={item.starred ? `Remove star from ${item.title}` : `Star ${item.title}`}
                  aria-pressed={item.starred}
                  onClick={() => onToggleStar(item)}
                >
                  <StarIcon filled={item.starred} />
                </button>
              </div>
            </div>
          );
        })}

        {page && page.items.length > 0 && page.items.length < page.total && (
          <div className="feed-more">
            <button
              type="button"
              className="btn subtle small"
              disabled={loadingMore}
              onClick={onLoadMore}
            >
              {loadingMore
                ? 'Loading…'
                : `Load more listings (${page.total - page.items.length} remaining)`}
            </button>
          </div>
        )}
      </div>
    </section>
  );
}
