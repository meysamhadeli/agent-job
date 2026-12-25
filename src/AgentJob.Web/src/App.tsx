import { useCallback, useEffect, useRef, useState } from 'react';
import { api } from './api';
import AssistantDialog from './components/AssistantDialog';
import ListingFeed from './components/ListingFeed';
import ListingReader from './components/ListingReader';
import SettingsDialog from './components/SettingsDialog';
import WorkspaceDialog from './components/WorkspaceDialog';
import { errorMessage } from './format';
import { CloseIcon, PlusIcon, RadarIcon, SettingsIcon, TrashIcon, TuneIcon } from './icons';
import { CSHARP_GERMANY_PRESET } from './presets';
import type {
  Health,
  ListingDetail,
  ListingFilters,
  ListingPage,
  ListingSummary,
  WorkspaceDetail,
  WorkspacePayload,
  WorkspaceSummary,
} from './types';

const DEFAULT_FILTERS: ListingFilters = { app: 'all', q: '', sort: 'score', minScore: '' };
const STORAGE_KEY = 'autojob.workspace';
const NOTICE_DISMISSED_KEY = 'autojob.dismissedRunNotices';

export default function App() {
  const [workspaces, setWorkspaces] = useState<WorkspaceSummary[]>([]);
  const [workspacesLoaded, setWorkspacesLoaded] = useState(false);
  const [activeId, setActiveId] = useState<string | null>(() => localStorage.getItem(STORAGE_KEY));
  const [detail, setDetail] = useState<WorkspaceDetail | null>(null);
  const [page, setPage] = useState<ListingPage | null>(null);
  const [pageLoading, setPageLoading] = useState(false);
  const [loadingMore, setLoadingMore] = useState(false);
  const [selectedId, setSelectedId] = useState<string | null>(null);
  const [selected, setSelected] = useState<ListingDetail | null>(null);
  const [filters, setFilters] = useState<ListingFilters>(DEFAULT_FILTERS);
  const [qDebounced, setQDebounced] = useState('');
  const [health, setHealth] = useState<Health | null>(null);
  const [healthLoading, setHealthLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [dialog, setDialog] = useState<'create' | 'edit' | null>(null);
  const [deleteTarget, setDeleteTarget] = useState<WorkspaceSummary | null>(null);
  const [deletingWorkspace, setDeletingWorkspace] = useState(false);
  const [settingsOpen, setSettingsOpen] = useState(false);
  const [assistantOpen, setAssistantOpen] = useState(false);
  const [scanStarting, setScanStarting] = useState(false);
  const [scanStopping, setScanStopping] = useState(false);
  const [presetCreating, setPresetCreating] = useState(false);
  const [dismissedNoticeIds, setDismissedNoticeIds] = useState<string[]>(() => {
    try {
      const parsed = JSON.parse(sessionStorage.getItem(NOTICE_DISMISSED_KEY) ?? '[]');
      return Array.isArray(parsed) ? parsed.filter((value): value is string => typeof value === 'string') : [];
    } catch {
      return [];
    }
  });
  const [issuesOpen, setIssuesOpen] = useState(false);
  const [reloadToken, setReloadToken] = useState(0);
  const selectedIdRef = useRef(selectedId);
  selectedIdRef.current = selectedId;
  const activeIdRef = useRef(activeId);
  activeIdRef.current = activeId;
  const effectiveRef = useRef<ListingFilters>(DEFAULT_FILTERS);
  effectiveRef.current = { ...filters, q: qDebounced };

  const refreshWorkspaces = useCallback(async (preferredId?: string) => {
    try {
      const list = await api.listWorkspaces();
      setWorkspaces(list);
      setWorkspacesLoaded(true);
      setActiveId((previous) => {
        if (preferredId) return preferredId;
        if (previous && list.some((workspace) => workspace.id === previous)) return previous;
        const stored = localStorage.getItem(STORAGE_KEY);
        return list.find((workspace) => workspace.id === stored)?.id ?? list[0]?.id ?? null;
      });
    } catch (caught) {
      setError(errorMessage(caught));
      setWorkspacesLoaded(true);
    }
  }, []);

  const refreshHealth = useCallback(async () => {
    setHealthLoading(true);
    try {
      setHealth(await api.health());
    } catch {
      setHealth(null);
    } finally {
      setHealthLoading(false);
    }
  }, []);

  useEffect(() => {
    void refreshWorkspaces();
    void refreshHealth();
  }, [refreshWorkspaces, refreshHealth]);

  useEffect(() => {
    const timer = window.setTimeout(() => setQDebounced(filters.q), 220);
    return () => window.clearTimeout(timer);
  }, [filters.q]);

  // Reset per-workspace UI when switching workspaces.
  useEffect(() => {
    setSelectedId(null);
    setSelected(null);
    setFilters(DEFAULT_FILTERS);
    setQDebounced('');
    setIssuesOpen(false);
  }, [activeId]);

  useEffect(() => {
    if (!activeId) {
      setDetail(null);
      setPage(null);
      return;
    }
    localStorage.setItem(STORAGE_KEY, activeId);
    let cancelled = false;
    setDetail((previous) => (previous?.id === activeId ? previous : null));
    api
      .getWorkspace(activeId)
      .then((workspace) => {
        if (!cancelled) setDetail(workspace);
      })
      .catch((caught) => {
        if (!cancelled) setError(errorMessage(caught));
      });
    return () => {
      cancelled = true;
    };
  }, [activeId, reloadToken]);

  useEffect(() => {
    if (!activeId) {
      setPage(null);
      return;
    }
    let cancelled = false;
    setPageLoading(true);
    api
      .listListings(activeId, { app: filters.app, sort: filters.sort, minScore: filters.minScore, q: qDebounced })
      .then((result) => {
        if (!cancelled) setPage(result);
      })
      .catch((caught) => {
        if (!cancelled) setError(errorMessage(caught));
      })
      .finally(() => {
        if (!cancelled) setPageLoading(false);
      });
    return () => {
      cancelled = true;
    };
  }, [activeId, filters.app, filters.sort, filters.minScore, qDebounced, reloadToken]);

  useEffect(() => {
    if (!selectedId) {
      setSelected(null);
      return;
    }
    let cancelled = false;
    api
      .getListing(selectedId)
      .then((listing) => {
        if (!cancelled) setSelected(listing);
      })
      .catch((caught) => {
        if (!cancelled) setError(errorMessage(caught));
      });
    return () => {
      cancelled = true;
    };
  }, [selectedId, reloadToken]);

  const activeRunId = detail?.activeRun?.id ?? null;
  useEffect(() => {
    if (!activeId || !activeRunId) return;
    let cancelled = false;
    const tick = async () => {
      try {
        const workspace = await api.getWorkspace(activeId);
        if (cancelled) return;
        const [listPage, workspaceList] = await Promise.all([
          api.listListings(activeId, effectiveRef.current),
          api.listWorkspaces(),
        ]);
        if (cancelled) return;
        setPage(listPage);
        setWorkspaces(workspaceList);
        setDetail(workspace);
        if (!workspace.activeRun) {
          // The scan finished since the previous tick. Reload once more so the final
          // scores and the best-match order replace the in-progress snapshot.
          setReloadToken((value) => value + 1);
          return;
        }
        const currentSelected = selectedIdRef.current;
        if (currentSelected) {
          try {
            const listing = await api.getListing(currentSelected);
            if (!cancelled) setSelected(listing);
          } catch {
            // The listing may have been removed with a workspace switch.
          }
        }
      } catch {
        // A transient poll failure: the next tick tries again.
      }
    };
    const timer = window.setInterval(() => {
      void tick();
    }, 2000);
    return () => {
      cancelled = true;
      window.clearInterval(timer);
    };
  }, [activeId, activeRunId]);

  const patchListing = useCallback(
    async (id: string, patch: { status?: string; starred?: boolean; notes?: string }) => {
      const updated = await api.updateListing(id, patch);
      if (selectedIdRef.current === id) setSelected(updated);
      setPage((previous) =>
        previous
          ? {
              ...previous,
              items: previous.items.map((item) =>
                item.id === id
                  ? { ...item, status: updated.status, starred: updated.starred, hasCoverLetter: Boolean(updated.coverLetter) }
                  : item,
              ),
            }
          : previous,
      );
      if (patch.status !== undefined && activeIdRef.current) {
        const workspaceId = activeIdRef.current;
        const [listPage, workspace, workspaceList] = await Promise.all([
          api.listListings(workspaceId, effectiveRef.current),
          api.getWorkspace(workspaceId),
          api.listWorkspaces(),
        ]);
        setPage(listPage);
        setDetail(workspace);
        setWorkspaces(workspaceList);
      }
    },
    [],
  );

  async function toggleStar(item: ListingSummary) {
    setError(null);
    try {
      await patchListing(item.id, { starred: !item.starred });
    } catch (caught) {
      setError(errorMessage(caught));
    }
  }

  async function loadMore() {
    if (!activeId || !page || loadingMore || page.items.length >= page.total) return;
    setLoadingMore(true);
    try {
      const next = await api.listListings(activeId, effectiveRef.current, page.items.length);
      setPage((previous) =>
        previous ? { ...next, items: [...previous.items, ...next.items] } : next,
      );
    } catch (caught) {
      setError(errorMessage(caught));
    } finally {
      setLoadingMore(false);
    }
  }

  async function startScan() {
    if (!activeId || scanStarting || detail?.activeRun) return;
    setScanStarting(true);
    setError(null);
    try {
      const { run } = await api.startScan(activeId);
      setDetail((previous) => (previous && previous.id === activeId ? { ...previous, activeRun: run } : previous));
      setWorkspaces((previous) =>
        previous.map((workspace) => (workspace.id === activeId ? { ...workspace, scanning: true } : workspace)),
      );
    } catch (caught) {
      setError(errorMessage(caught));
    } finally {
      setScanStarting(false);
    }
  }

  async function stopScan() {
    if (!activeId || scanStopping || !detail?.activeRun) return;
    setScanStopping(true);
    setError(null);
    try {
      await api.cancelScan(activeId);
      // The scan unwinds at its next checkpoint; the poll picks up the stopped run.
      setDetail((previous) =>
        previous && previous.activeRun
          ? { ...previous, activeRun: { ...previous.activeRun, stage: 'Stopping…' } }
          : previous,
      );
    } catch (caught) {
      setError(errorMessage(caught));
      setScanStopping(false);
    }
  }

  // A stop request stays "in flight" until the poll reports that the scan run ended.
  useEffect(() => {
    if (!detail?.activeRun) setScanStopping(false);
  }, [detail?.activeRun]);

  async function createPreset(payload: WorkspacePayload) {
    setPresetCreating(true);
    setError(null);
    try {
      const workspace = await api.createWorkspace(payload);
      setDetail(workspace);
      setActiveId(workspace.id);
      setDialog(null);
      await refreshWorkspaces(workspace.id);
    } catch (caught) {
      setError(errorMessage(caught));
      setDialog(null);
    } finally {
      setPresetCreating(false);
    }
  }

  function handleSaved(workspace: WorkspaceDetail) {
    setDialog(null);
    setDetail(workspace);
    setActiveId(workspace.id);
    setReloadToken((value) => value + 1);
    void refreshWorkspaces(workspace.id);
  }

  function handleDeleted(id: string) {
    setDialog(null);
    if (activeIdRef.current === id) {
      localStorage.removeItem(STORAGE_KEY);
      setActiveId(null);
      setDetail(null);
      setPage(null);
      setSelected(null);
      setSelectedId(null);
    }
    void refreshWorkspaces();
  }

  async function removeWorkspace(target: WorkspaceSummary) {
    setDeletingWorkspace(true);
    setError(null);
    try {
      await api.deleteWorkspace(target.id);
      setDeleteTarget(null);
      handleDeleted(target.id);
    } catch (caught) {
      setError(errorMessage(caught));
    } finally {
      setDeletingWorkspace(false);
    }
  }

  const activeWorkspace = workspaces.find((workspace) => workspace.id === activeId) ?? null;
  const strong = detail?.stats.strongMatches ?? activeWorkspace?.strongMatches ?? 0;
  const total = detail?.stats.total ?? activeWorkspace?.totalListings ?? 0;
  const lastRun = detail?.lastRun ?? null;
  const showRunNotice =
    !detail?.activeRun &&
    lastRun !== null &&
    lastRun.status !== 'running' &&
    (lastRun.status === 'failed' ||
      lastRun.status === 'partial' ||
      lastRun.status === 'cancelled' ||
      lastRun.issues.length > 0);
  const noticeRunId = showRunNotice && lastRun && !dismissedNoticeIds.includes(lastRun.id) ? lastRun.id : null;

  const dismissNotice = useCallback((runId: string) => {
    setDismissedNoticeIds((current) => {
      if (current.includes(runId)) return current;
      return [...current, runId].slice(-50);
    });
  }, []);

  useEffect(() => {
    try {
      sessionStorage.setItem(NOTICE_DISMISSED_KEY, JSON.stringify(dismissedNoticeIds));
    } catch {
      // Storage may be unavailable in private windows; the notice still closes for this session.
    }
  }, [dismissedNoticeIds]);

  // Auto-hide transient error popups so the desk stays quiet.
  useEffect(() => {
    if (!error) return;
    const timer = window.setTimeout(() => setError(null), 10000);
    return () => window.clearTimeout(timer);
  }, [error]);

  // Hide the scan notice on its own after a few seconds; the close button dismisses it at once.
  useEffect(() => {
    if (!noticeRunId) return;
    const timer = window.setTimeout(() => dismissNotice(noticeRunId), 10000);
    return () => window.clearTimeout(timer);
  }, [noticeRunId, issuesOpen, dismissNotice]);

  return (
    <div className="app-shell">
      <aside className="rail">
        <div className="brand">
          <span className="brand-mark"><RadarIcon width={18} height={18} /></span>
          <div className="brand-copy">
            <span className="brand-name">agentjob</span>
            <span className="brand-sub">search desk</span>
          </div>
        </div>

        <button type="button" className="rail-new" onClick={() => setDialog('create')}>
          <PlusIcon /> New workspace
        </button>

        <nav className="rail-workspaces" aria-label="Workspaces">
          {workspaces.map((workspace) => (
            <div key={workspace.id} className="rail-item-row">
              <button
                type="button"
                className={`rail-item ${workspace.id === activeId ? 'is-active' : ''}`}
                onClick={() => setActiveId(workspace.id)}
              >
                <span className="rail-item-title">{workspace.title}</span>
                <span className="rail-item-meta">
                  {workspace.strongMatches} strong of {workspace.totalListings}
                </span>
                {workspace.scanning && <span className="rail-scan-dot" title="Scanning" />}
              </button>
              <button
                type="button"
                className="rail-item-delete"
                aria-label={`Delete ${workspace.title}`}
                title="Delete workspace"
                onClick={(event) => {
                  event.stopPropagation();
                  setDeleteTarget(workspace);
                }}
              >
                <TrashIcon />
              </button>
            </div>
          ))}
          {workspacesLoaded && workspaces.length === 0 && <p className="rail-empty">No workspaces yet.</p>}
        </nav>

        <div className="rail-foot">
          <button
            type="button"
            className="rail-gear"
            aria-label="Open settings"
            title="Settings"
            onClick={() => setSettingsOpen(true)}
          >
            <SettingsIcon />
          </button>
          <span className="rail-ai" title="AI model in use">
            {healthLoading
              ? 'Checking AI…'
              : health?.ai.enabled
                ? health.ai.model || 'No AI model'
                : 'AI Assistant off'}
          </span>
        </div>
      </aside>

      {!workspacesLoaded ? (
        <main className="desk desk-loading">
          <p>Opening the desk…</p>
        </main>
      ) : !activeId || !activeWorkspace ? (
        <main className="desk welcome">
          <div className="welcome-inner">
            <p className="welcome-kicker">Job search, kept on one desk</p>
            <h1>Find the roles worth reading.</h1>
            <p className="welcome-lead">
              AgentJob searches job boards through JobSpy, scores every posting against your profile, and keeps the
              results in one ranked reading list.
            </p>
            <div className="welcome-actions">
              <button
                type="button"
                className="btn primary large"
                disabled={presetCreating}
                onClick={() => void createPreset(CSHARP_GERMANY_PRESET)}
              >
                <RadarIcon /> {presetCreating ? 'Creating…' : 'Start C# / .NET — Germany'}
              </button>
              <button type="button" className="btn ghost large" onClick={() => setDialog('create')}>
                <PlusIcon /> Build a custom workspace
              </button>
            </div>
            <p className="preset-note">
              The preset searches LinkedIn and Indeed for C# and .NET roles in Germany, posted in the last 30 days. It
              scores titles and descriptions against C#, .NET, ASP.NET Core, SQL, and Azure.
            </p>
            <ol className="welcome-steps">
              <li>
                <span className="step-num">1</span>
                <div>
                  <h2>Search the boards</h2>
                  <p>JobSpy pulls live listings from LinkedIn, Indeed, and Glassdoor without needing a login. LinkedIn is the default; add Indeed or Glassdoor in workspace settings.</p>
                </div>
              </li>
              <li>
                <span className="step-num">2</span>
                <div>
                  <h2>Score against your profile</h2>
                  <p>Every listing gets a 0–100 fit score with a visible breakdown for title, skills, search keywords, seniority, and salary.</p>
                </div>
              </li>
              <li>
                <span className="step-num">3</span>
                <div>
                  <h2>Read, shortlist, track</h2>
                  <p>Open the full posting, keep notes, star the good ones, follow the To apply, Applied and Rejected stages, then let the extension fill the form (and AI-write any cover letter the posting asks for) before you submit. Export or back up anytime.</p>
                </div>
              </li>
            </ol>
          </div>
        </main>
      ) : (
        <main className="desk">
          <header className="topbar">
            <div className="topbar-title">
              <h1>{detail?.title ?? activeWorkspace.title}</h1>
              <p>{detail?.goal || activeWorkspace.goal || 'No goal set for this workspace.'}</p>
            </div>
            <div className="topbar-actions">
              <div className="topbar-group">
                <button
                  type="button"
                  className="btn ghost icon-text"
                  disabled={!detail}
                  title="Workspace settings"
                  onClick={() => setDialog('edit')}
                >
                  <TuneIcon /> Workspace settings
                </button>
              </div>
              {detail?.activeRun ? (
                <button
                  type="button"
                  className="btn danger-ghost icon-text scan-btn"
                  disabled={scanStopping}
                  onClick={() => void stopScan()}
                  title="Stop the running scan and keep the listings found so far"
                >
                  <CloseIcon /> {scanStopping ? 'Stopping…' : 'Stop scan'}
                </button>
              ) : (
                <button
                  type="button"
                  className="btn primary icon-text scan-btn"
                  disabled={scanStarting}
                  onClick={() => void startScan()}
                >
                  <RadarIcon /> {scanStarting ? 'Starting…' : 'Run scan'}
                </button>
              )}
            </div>
          </header>
          <div className="desk-sub">
            <span><strong>{strong}</strong> strong {strong === 1 ? 'match' : 'matches'}</span>
            <span><strong>{total}</strong> tracked</span>
          </div>

          {detail?.activeRun && (
            <div className="scan-ribbon" role="status">
              <span className="scan-pulse" aria-hidden="true" />
              <div className="scan-ribbon-copy">
                <strong>{detail.activeRun.stage || 'Scanning'}</strong>
                <span>
                  {detail.activeRun.terms.length > 0
                    ? `Search terms: ${detail.activeRun.terms.join(', ')}`
                    : 'Preparing search terms'}
                </span>
              </div>
              <div className="scan-ribbon-actions">
                <span className="scan-meta">{detail.activeRun.requestsCount} requests</span>
                <button
                  type="button"
                  className="scan-stop"
                  disabled={scanStopping || detail.activeRun.stage === 'Stopping…'}
                  onClick={() => void stopScan()}
                >
                  {scanStopping || detail.activeRun.stage === 'Stopping…' ? 'Stopping…' : 'Stop'}
                </button>
              </div>
            </div>
          )}

          {noticeRunId && lastRun && (
            <div className={`run-notice ${lastRun.status === 'failed' ? 'is-failed' : 'is-partial'}`} role="status">
              <button
                type="button"
                className="run-notice-close"
                onClick={() => dismissNotice(lastRun.id)}
                aria-label="Dismiss scan notice"
                title="Dismiss"
              >
                <CloseIcon />
              </button>
              <div className="run-notice-main">
                <span className="run-notice-title">
                  {lastRun.status === 'failed'
                    ? 'Last scan failed'
                    : lastRun.status === 'partial'
                      ? 'Last scan finished with issues'
                      : lastRun.status === 'cancelled'
                        ? 'Last scan stopped'
                        : 'Last scan notes'}
                </span>
                <span className="run-notice-text">
                  {lastRun.error ??
                    (lastRun.status === 'cancelled'
                      ? `Stopped early; ${lastRun.foundCount} found, ${lastRun.newCount} new kept.`
                      : `${lastRun.foundCount} found, ${lastRun.newCount} new, ${lastRun.issues.length} issue${lastRun.issues.length === 1 ? '' : 's'}.`)}
                </span>
                {lastRun.issues.length > 0 && (
                  <button type="button" className="link-btn" onClick={() => setIssuesOpen((value) => !value)}>
                    {issuesOpen ? 'Hide details' : 'Show details'}
                  </button>
                )}
              </div>
              {issuesOpen && lastRun.issues.length > 0 && (
                <ul className="issue-list">
                  {lastRun.issues.slice(0, 20).map((issue, index) => (
                    <li key={index} className={`issue-${issue.severity}`}>
                      <span className="issue-board">
                        {issue.board ? issue.board : 'scan'}
                        {issue.term ? ` / ${issue.term}` : ''}
                      </span>
                      <span>{issue.message}</span>
                    </li>
                  ))}
                  {lastRun.issues.length > 20 && (
                    <li className="issue-more">…and {lastRun.issues.length - 20} more.</li>
                  )}
                </ul>
              )}
            </div>
          )}

          {error && (
            <div className="info-popup info-popup-error" role="alert">
              <button
                type="button"
                className="info-popup-close"
                onClick={() => setError(null)}
                aria-label="Dismiss error"
                title="Close"
              >
                <CloseIcon />
              </button>
              <strong>Something went wrong</strong>
              <p>{error}</p>
            </div>
          )}

          <div className="workspace-body">
            <ListingFeed
              page={page}
              filters={filters}
              onFiltersChange={(patch) => setFilters((current) => ({ ...current, ...patch }))}
              selectedId={selectedId}
              onSelect={setSelectedId}
              onToggleStar={(item) => void toggleStar(item)}
              minScore={detail?.profile.minScore ?? 70}
              loading={pageLoading}
              scanning={Boolean(detail?.activeRun)}
              loadingMore={loadingMore}
              onLoadMore={() => void loadMore()}
            />
            <ListingReader
              listing={selected}
              minScore={detail?.profile.minScore ?? 70}
              onPatch={patchListing}
            />
          </div>
        </main>
      )}

      {dialog === 'create' && (
        <WorkspaceDialog
          mode="create"
          workspace={null}
          onClose={() => setDialog(null)}
          onSaved={handleSaved}
        />
      )}
      {dialog === 'edit' && detail && (
        <WorkspaceDialog
          mode="edit"
          workspace={detail}
          onClose={() => setDialog(null)}
          onSaved={handleSaved}
          onDeleted={handleDeleted}
        />
      )}
      {settingsOpen && (
        <SettingsDialog
          workspaceId={activeId}
          onClose={() => {
            setSettingsOpen(false);
            void refreshHealth();
          }}
          onOpenAssistant={() => {
            setSettingsOpen(false);
            setAssistantOpen(true);
            void refreshHealth();
          }}
          onRestored={() => {
            setSelectedId(null);
            setSelected(null);
            setReloadToken((value) => value + 1);
            void refreshWorkspaces();
          }}
        />
      )}
      {assistantOpen && (
        <AssistantDialog
          workspaceId={activeId}
          listingId={selectedId}
          onClose={() => setAssistantOpen(false)}
        />
      )}
      {deleteTarget && (
        <div
          className="dialog-backdrop"
          onMouseDown={(event) => {
            if (event.target === event.currentTarget && !deletingWorkspace) setDeleteTarget(null);
          }}
        >
          <div className="dialog confirm-dialog" role="alertdialog" aria-modal="true" aria-labelledby="delete-workspace-title">
            <header className="dialog-head">
              <div className="confirm-head">
                <span className="confirm-icon" aria-hidden="true">
                  <TrashIcon width={18} height={18} />
                </span>
                <div>
                  <h2 id="delete-workspace-title">Delete workspace</h2>
                  <p>
                    This removes “{deleteTarget.title}” and its listings, applications, and notes. This cannot be undone.
                  </p>
                </div>
              </div>
            </header>
            <footer className="dialog-foot">
              <div className="dialog-foot-left" />
              <div className="dialog-foot-right">
                <button
                  type="button"
                  className="btn ghost"
                  disabled={deletingWorkspace}
                  onClick={() => setDeleteTarget(null)}
                >
                  Cancel
                </button>
                <button
                  type="button"
                  className="btn danger"
                  disabled={deletingWorkspace}
                  onClick={() => void removeWorkspace(deleteTarget)}
                >
                  {deletingWorkspace ? 'Deleting…' : 'Delete workspace'}
                </button>
              </div>
            </footer>
          </div>
        </div>
      )}
    </div>
  );
}
