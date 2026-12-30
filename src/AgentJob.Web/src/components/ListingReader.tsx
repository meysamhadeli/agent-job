import { useEffect, useState, type CSSProperties } from 'react';
import {
  applicantsLabel,
  atsLabel,
  errorMessage,
  formatDateTime,
  formatPosted,
  formatSalary,
  jobTypeLabel,
  postedAgo,
  scoreTier,
  sourceLabel,
  workplaceLabel,
} from '../format';
import { CheckIcon, ExternalIcon, RadarIcon, StarIcon } from '../icons';
import type { ListingDetail } from '../types';
import JobDescription from './JobDescription';
import ListingAvatar from './ListingAvatar';

interface Props {
  listing: ListingDetail | null;
  minScore: number;
  onPatch: (id: string, patch: { status?: string; starred?: boolean; notes?: string }) => Promise<void>;
}

/** Only applied/rejected get a tag; untouched listings stay untagged. */
const STATUS_TAG: Record<string, { label: string; variant: string }> = {
  applied: { label: 'Applied', variant: 'success' },
  interview: { label: 'Applied', variant: 'success' },
  rejected: { label: 'Rejected', variant: 'danger' },
  dismissed: { label: 'Rejected', variant: 'danger' },
};

function capitalize(value: string): string {
  return value.length > 0 ? value[0].toUpperCase() + value.slice(1) : value;
}

export default function ListingReader({ listing, minScore, onPatch }: Props) {
  const [pending, setPending] = useState<string | null>(null);
  const [actionError, setActionError] = useState<string | null>(null);

  useEffect(() => {
    setActionError(null);
  }, [listing?.id, listing?.notes]);

  if (!listing) {
    return (
      <aside className="reader reader-empty" aria-label="Listing details">
        <div className="reader-empty-inner">
          <span className="empty-mark"><RadarIcon width={26} height={26} /></span>
          <h2>Pick a listing to read</h2>
          <p>Open a row to see why it scored the way it did, read the posting, and track what you shortlisted or applied to.</p>
        </div>
      </aside>
    );
  }

  const tier = scoreTier(listing.score, listing.excluded, minScore);
  const statusTag = STATUS_TAG[listing.status] ?? null;
  const salary = formatSalary(listing);
  // Apply is a plain link to the job posting itself: the employer's own posting page when it is
  // known, the posting on the job board otherwise — never a careers overview or company site.
  const applyUrl = listing.directUrl || listing.jobUrl;
  const posted = postedAgo(listing.postedDate, listing.postedText);
  const applicants = applicantsLabel(listing.applicantsText, listing.applicantsCount);
  const workplace = workplaceLabel(listing.isRemote, listing.workFromHomeType);
  const promoted = listing.listingType === 'promoted' || listing.listingType === 'sponsored';
  const employmentType = jobTypeLabel(listing.jobType);
  const workChips = [workplace, employmentType].filter((chip): chip is string => Boolean(chip));
  const criteria = [
    { label: 'Seniority level', value: listing.jobLevel ? capitalize(listing.jobLevel) : null },
    { label: 'Employment type', value: employmentType },
    {
      label: 'Job function',
      value: listing.jobFunction && listing.jobFunction !== listing.jobLevel ? capitalize(listing.jobFunction) : null,
    },
    { label: 'Industries', value: listing.companyIndustry },
  ].filter((entry): entry is { label: string; value: string } => Boolean(entry.value));
  const extraFacts = [
    { label: 'Experience', value: listing.experienceRange },
    { label: 'Salary', value: salary },
    { label: 'Open positions', value: listing.vacancyCount != null ? String(listing.vacancyCount) : null },
    { label: 'Posted', value: posted ? capitalize(posted) : listing.postedDate ? formatPosted(listing.postedDate) : null },
  ].filter((entry): entry is { label: string; value: string } => Boolean(entry.value));
  const hasCriteriaSection = workChips.length > 0 || criteria.length > 0 || extraFacts.length > 0;
  const companyMetaTop = [
    listing.companyRating
      ? `${listing.companyRating} ★${listing.companyReviewsCount != null
        ? ` · ${listing.companyReviewsCount.toLocaleString()} review${listing.companyReviewsCount === 1 ? '' : 's'}`
        : ''}`
      : null,
    listing.companyNumEmployees ? `${listing.companyNumEmployees} employees` : null,
    listing.companyRevenue,
  ].filter(Boolean).join(' · ');
  const companyMetaBottom = [listing.companyIndustry, listing.companyAddresses].filter(Boolean).join(' · ');
  const hasCompanySection = Boolean(
    companyMetaTop || companyMetaBottom || listing.companyDescription || listing.companyUrl || listing.companyLogo,
  );
  const listingSkills = (listing.skills ?? '')
    .split(/[,;·•\n]/)
    .map((skill) => skill.trim())
    .filter(Boolean);

  async function patch(
    update: { status?: string; starred?: boolean; notes?: string },
    label: string,
  ) {
    if (!listing) return;
    setPending(label);
    setActionError(null);
    try {
      await onPatch(listing.id, update);
    } catch (caught) {
      setActionError(errorMessage(caught));
    } finally {
      setPending(null);
    }
  }

  return (
    <aside className="reader" aria-label="Listing details">
      <div className="reader-scroll">
        <header className="reader-head li-topcard">
          <div className="li-topcard-main">
            <ListingAvatar logo={listing.companyLogo} company={listing.company} size="lg" />
            <div className="li-topcard-copy">
              <h2 className="li-title">{listing.title || 'Untitled listing'}</h2>
              <p className="li-org">
                {listing.companyUrl ? (
                  <a href={listing.companyUrl} target="_blank" rel="noreferrer noopener">
                    {listing.company || 'Company'}
                  </a>
                ) : (
                  listing.company || 'Company not stated'
                )}
              </p>
              {listing.location && <p className="li-location">{listing.location}</p>}
              {(posted || applicants) && (
                <p className="li-posted">
                  {posted && <span>{capitalize(posted)}</span>}
                  {applicants && <span>{applicants}</span>}
                </p>
              )}
              <p className="li-channel">
                {promoted ? 'Promoted by hirer · ' : ''}
                {sourceLabel(listing.source)}
                {listing.ats && listing.ats.toLowerCase() !== listing.source.toLowerCase()
                  ? ` · Apply via ${atsLabel(listing.ats)}`
                  : ''}
              </p>
            </div>
            <div
              className={`score-ring tier-${tier}`}
              style={{ '--score': listing.excluded ? 0 : listing.score } as CSSProperties}
            >
              <span className="ring-number">{listing.excluded ? '—' : listing.score}</span>
              <span className="ring-caption">{listing.excluded ? 'excluded' : 'match'}</span>
            </div>
          </div>

          <div className="li-actions">
            {statusTag && (
              <div className="reader-state">
                <span
                  className={`app-badge reader-state-chip app-badge-${statusTag.variant}`}
                  title={`Stage: ${statusTag.label}`}
                >
                  <span className="app-badge-label">{statusTag.label}</span>
                </span>
              </div>
            )}
            <div className="li-action-buttons">
              <a
                className="btn primary icon-text li-apply"
                href={applyUrl}
                target="_blank"
                rel="noreferrer noopener"
                title="Opens the job posting in a new tab — the employer's own posting page when it is known, the job board's posting otherwise. The agent-job Autofill extension fills the form, then mark it applied from the extension popup."
              >
                Apply <ExternalIcon />
              </a>
              <button
                type="button"
                className={`btn ghost icon-text ${listing.starred ? 'is-starred' : ''}`}
                disabled={pending !== null}
                onClick={() => void patch({ starred: !listing.starred }, 'star')}
              >
                <StarIcon filled={listing.starred} />
                {listing.starred ? 'Starred' : 'Star'}
              </button>
            </div>
          </div>

          {(listing.excluded || listing.eligibility) && (
            <div className="reader-flags">
              {listing.excluded && <span className="flag excluded">Excluded by “{listing.excludedBy ?? 'keyword'}”</span>}
              {listing.eligibility === 'mismatch' && (
                <span className="flag eligibility-mismatch" title={listing.eligibilityReason ?? undefined}>
                  Elimination rule not met
                </span>
              )}
              {listing.eligibility === 'unverified' && (
                <span className="flag eligibility-unverified" title={listing.eligibilityReason ?? undefined}>
                  Rules unverified
                </span>
              )}
              {listing.eligibility === 'verified' && <span className="flag eligibility-verified">Rules passed</span>}
            </div>
          )}

          {actionError && <p className="reader-error" role="alert">{actionError}</p>}
        </header>

        <section className="reader-section li-about">
          <h3>About the job</h3>
          {listing.description ? (
            <JobDescription text={listing.description} />
          ) : (
            <p className="section-note">
              No full description is saved for this listing yet. Run another scan so agent-job can read the full posting from the job board.
            </p>
          )}
          {listingSkills.length > 0 && (
            <div className="job-extras">
              <span className="job-extras-label">Skills listed</span>
              <div className="job-skill-chips">
                {listingSkills.slice(0, 24).map((skill) => (
                  <span className="skill-chip" key={skill}>{skill}</span>
                ))}
              </div>
            </div>
          )}
          {listing.emails && (
            <div className="job-extras">
              <span className="job-extras-label">Contact</span>
              <p className="job-contact">{listing.emails}</p>
            </div>
          )}
        </section>

        {hasCriteriaSection && (
          <section className="reader-section li-criteria">
            {workChips.length > 0 && (
              <div className="li-chips">
                {workChips.map((chip) => (
                  <span className="li-chip" key={chip}>
                    <CheckIcon width={13} height={13} /> {chip}
                  </span>
                ))}
              </div>
            )}
            {(criteria.length > 0 || extraFacts.length > 0) && (
              <dl className="job-meta li-criteria-grid">
                {criteria.map((entry) => (
                  <div key={entry.label}>
                    <dt>{entry.label}</dt>
                    <dd>{entry.value}</dd>
                  </div>
                ))}
                {extraFacts.map((entry) => (
                  <div key={entry.label}>
                    <dt>{entry.label}</dt>
                    <dd>{entry.value}</dd>
                  </div>
                ))}
              </dl>
            )}
          </section>
        )}

        {hasCompanySection && (
          <section className="reader-section">
            <h3>About the company</h3>
            <div className="company-card">
              <ListingAvatar logo={listing.companyLogo} company={listing.company} size="lg" />
              <div className="company-card-main">
                <p className="company-card-name">{listing.company || 'Company not stated'}</p>
                {companyMetaTop && <p className="company-card-meta">{companyMetaTop}</p>}
                {companyMetaBottom && <p className="company-card-meta">{companyMetaBottom}</p>}
                {listing.companyUrl && (
                  <a className="company-card-link" href={listing.companyUrl} target="_blank" rel="noreferrer noopener">
                    Visit website <ExternalIcon />
                  </a>
                )}
              </div>
            </div>
            {listing.companyDescription && (
              <div className="description-text company-description">{listing.companyDescription}</div>
            )}
          </section>
        )}

        <section className="reader-section">
          <h3>Match skills</h3>
          {listing.scoreLines.length === 0 ? (
            <p className="section-note">This listing has not been scored against the current profile yet.</p>
          ) : (
            <div className="score-lines">
              {listing.scoreLines.map((line) => (
                <div className="score-line" key={line.key}>
                  <div className="score-line-top">
                    <span className="score-line-label">{line.label}</span>
                    <span className="score-line-value">
                      {line.weight > 0 ? `${Math.round(line.ratio * line.weight)} / ${line.weight}` : 'Dropped'}
                    </span>
                  </div>
                  {line.weight > 0 && (
                    <div className="score-bar" aria-hidden="true">
                      <span style={{ width: `${Math.round(line.ratio * 100)}%` }} />
                    </div>
                  )}
                  {line.note && <p className="score-line-note">{line.note}</p>}
                </div>
              ))}
            </div>
          )}
        </section>

        {listing.ruleResults.length > 0 && (
          <section className="reader-section">
            <h3>Elimination rules</h3>
            {listing.eligibilityReason && <p className="rule-reason">{listing.eligibilityReason}</p>}
            <div className="rule-results">
              {listing.ruleResults.map((rule) => (
                <div className={`rule-line result-${rule.result}`} key={rule.rule}>
                  <div className="rule-line-top">
                    <span className="rule-number">#{rule.rule}</span>
                    <span className="rule-text">{rule.text}</span>
                    <span className="rule-status">
                      {rule.result === 'pass' ? 'Pass' : rule.result === 'fail' ? 'Not met' : 'Not stated'}
                    </span>
                  </div>
                  <p className="rule-meta">
                    If not stated: {rule.ifNotStated}
                    {rule.evidence ? ` — ${rule.evidence}` : ''}
                  </p>
                </div>
              ))}
            </div>
          </section>
        )}

        <p className="seen-note">
          First seen {formatDateTime(listing.firstSeenAt)} · Last seen {formatDateTime(listing.lastSeenAt)}
        </p>
      </div>
    </aside>
  );
}
