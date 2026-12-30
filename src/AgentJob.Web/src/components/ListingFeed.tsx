import { FEED_STAGE_TABS } from '../applicationState';
import { applicantsLabel, postedAgo, scoreTier, sourceLabel, statusLabel, workplaceLabel } from '../format';
import { SearchIcon, StarIcon } from '../icons';
import type { ListingCounts, ListingFilters, ListingPage, ListingSummary } from '../types';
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
}: Props) {
  const tabs = tabsFor(page?.counts);

  return (
    <section className="feed" aria-label="Listings">
      <div className="feed-tools">
        <div className="status-tabs" role="tablist" aria-label="Application state">
          {tabs.map((tab) => (
            <button
              key={tab.id}
              role="tab"
              aria-selected={filters.app === tab.id}
              className={`status-tab ${filters.app === tab.id ? 'is-active' : ''}`}
              onClick={() => onFiltersChange({ app: tab.id })}
            >
              {tab.label}
              {tab.count != null && <span className="tab-count">{tab.count}</span>}
            </button>
          ))}
        </div>

        <div className="filter-row">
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
        <span>{page ? `${page.items.length} of ${page.total} listing${page.total === 1 ? '' : 's'}` : '\u00a0'}</span>
        <span className="feed-select-tools">
          {scanning && <span className="scanning-note">Scanning boards…</span>}
        </span>
      </div>

      <div className="feed-list" role="list">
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
                    {item.eligibility === 'mismatch' && (
                      <span className="tag eligibility-mismatch" title={item.eligibilityReason ?? 'Elimination rule not met'}>
                        Rule mismatch
                      </span>
                    )}
                    {item.eligibility === 'verified' && (
                      <span className="tag eligibility-verified" title="All elimination rules passed">
                        Rules passed
                      </span>
                    )}
                    {item.status !== 'new' && <span className={`tag status-${item.status}`}>{statusLabel(item.status)}</span>}
                    {!item.hasDescription && <span className="tag muted" title="Full description not saved yet">No text</span>}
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
