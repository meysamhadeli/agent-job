import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { api } from './api';
import AssistantDialog from './components/AssistantDialog';
import ListingFeed from './components/ListingFeed';
import ListingReader from './components/ListingReader';
import SettingsDialog from './components/SettingsDialog';
import WorkspaceDialog from './components/WorkspaceDialog';
import { errorMessage } from './format';
import { BellIcon, CloseIcon, PlusIcon, RadarIcon, SettingsIcon, TrashIcon, TuneIcon } from './icons';
import { CSHARP_GERMANY_PRESET } from './presets';
import type {
  Health,
  ListingDetail,
  ListingFilters,
  ListingPage,
  ListingSummary,
  ScanIssue,
  ScanRun,
  ScanTask,
  SearchQueueItem,
  WorkspaceDetail,
  WorkspacePayload,
  WorkspaceSummary,
} from './types';

const DEFAULT_FILTERS: ListingFilters = { app: 'all', q: '', sort: 'score', minScore: '' };
const STORAGE_KEY = 'autojob.workspace';
/** Per scan run: how much of the report the bell has already shown the user. */
const NOTIFICATION_SEEN_KEY = 'autojob.notificationSeen';

import { readableError } from './readableError';

const RETRY_ATTEMPT = /retry (\d+) of (\d+)/;
const KEPT_JOBS = /(\d+) jobs? from (?:this batch|the batch)/;

/** What one scan run still owes the bell: the results it found are counted in listings, a board
 * problem or an unopened finished report counts as one notification each. */
interface SeenRun {
  found: number;
  finished: boolean;
  alerts: string[];
  at: number;
}

function isAlertIssue(issue: ScanIssue) {
  return issue.severity === 'error' || issue.severity === 'warning';
}

/** A board problem is remembered by who and where it happened, so the same pause counts once. */
function alertKey(issue: ScanIssue) {
  return `${issue.severity}|${issue.board ?? ''}|${issue.term ?? ''}|${issue.message}`;
}

function alertKeysOf(run: ScanRun) {
  return Array.from(new Set(run.issues.filter(isAlertIssue).map(alertKey)));
}

/**
 * What the scan ribbon says: during a search just the terms that are being searched, anything
 * else (logos, full listing reads, scoring) in the server's words.
 */
function scanStageLabel(run: ScanRun): string {
  const stage = run.stage ?? '';
  if (/^searching\b/i.test(stage)) {
    const terms = run.terms.length > 0 ? run.terms.join(', ') : stage.replace(/^searching\s+/i, '').split(/ on /i)[0];
    return `Searching ${terms}`;
  }
  if (/^preparing\b/i.test(stage)) return 'Preparing search';
  return stage || 'Scanning';
}

function runNotificationTitle(run: ScanRun): string {
  if (run.status === 'failed') return 'Scan failed';
  if (run.status === 'partial') return 'Scan finished with issues';
  if (run.status === 'cancelled') return 'Scan stopped';
  return 'Scan complete';
}

function timeAgo(iso: string | null | undefined): string {
  if (!iso) return '';
  const then = new Date(iso).getTime();
  if (Number.isNaN(then)) return '';
  const seconds = Math.max(0, Math.round((Date.now() - then) / 1000));
  if (seconds < 60) return 'just now';
  const minutes = Math.round(seconds / 60);
  if (minutes < 60) return `${minutes} min ago`;
  const hours = Math.round(minutes / 60);
  if (hours < 24) return `${hours} h ago`;
  return `${Math.round(hours / 24)} d ago`;
}

function isWaitingIssue(issue: ScanIssue) {
  return issue.severity === 'warning' && Boolean(issue.retryAt);
}

const BOARD_LABELS: Record<string, string> = { linkedin: 'LinkedIn', indeed: 'Indeed', xing: 'XING' };

function capitalizeBoard(value: string) {
  if (!value) return '';
  return BOARD_LABELS[value.toLowerCase()] ?? value.charAt(0).toUpperCase() + value.slice(1);
}

function clock(seconds: number) {
  const minutes = Math.floor(seconds / 60);
  return `${minutes}:${String(seconds % 60).padStart(2, '0')}`;
}

/** Ticking countdown to the next retry of a rate-limited board; the deadline comes from the server. */
function useRetryCountdown(until: string | null) {
  const [, setTick] = useState(0);
  useEffect(() => {
    if (!until) return;
    const timer = window.setInterval(() => setTick((value) => value + 1), 1000);
    return () => window.clearInterval(timer);
  }, [until]);
  if (!until) return null;
  return Math.max(0, Math.round((new Date(until).getTime() - Date.now()) / 1000));
}

type IssueTone = 'success' | 'error' | 'warning' | 'info';

/** A row that reports a board refusing a call: HTTP 429, or the same block in the board's words. */
const RATE_LIMIT_TEXT =
  /\b429\b|rate[- ]?limit|asked us to slow down|cooling down|stopped answering|refused \d+ (?:listing page|company)/i;

function issueTone(issue: ScanIssue): IssueTone {
  // A rate-limit pause is a 429, so it reads red like the failure it may become; the countdown and
  // the Retry now / Skip buttons say that the scan is still waiting, not dead.
  if (issue.severity === 'error') return 'error';
  if (issue.severity === 'warning' && issue.retryAt) return 'error';
  // Any note that names a 429 is a board block, never a grey aside: runs kept from an earlier
  // build stored those as plain info rows, and they must read red in the bell too.
  if (RATE_LIMIT_TEXT.test(issue.message)) return 'error';
  if (issue.severity === 'success') return 'success';
  if (issue.severity === 'warning') return 'warning';
  return 'info';
}

/**
 * One row per board batch, all in the same banner style: green when the batch came back, red for a
 * 429 pause or a failure, amber for a plain warning, grey for notes. The rate-limited row carries
 * the countdown to the next retry and the Retry now / Skip buttons while the scan runs.
 */
function ScanIssueRow({
  issue,
  live,
  busy,
  onRetryNow,
  onSkipBoard,
}: {
  issue: ScanIssue;
  live: boolean;
  busy: string | null;
  onRetryNow?: () => void;
  onSkipBoard?: (board: string) => void;
}) {
  const waiting = issue.severity === 'warning' && Boolean(issue.retryAt);
  const seconds = useRetryCountdown(live && waiting ? (issue.retryAt ?? null) : null);
  const board = (issue.board ?? '').toLowerCase();
  const attempt = issue.message.match(RETRY_ATTEMPT);
  const keptMatch = issue.message.match(KEPT_JOBS);
  const kept = keptMatch ? Number(keptMatch[1]) : 0;
  const tone = issueTone(issue);
  const total = issue.retrySeconds ?? seconds ?? 0;
  const ratio = seconds !== null && total > 0 ? Math.min(1, Math.max(0, (total - seconds) / total)) : 0;

  // A retry pause is the board refusing a call; a row without an attempt number is the rest
  // between two batches, so it speaks of the cooldown, not of an HTTP 429 that never happened.
  const title = waiting
    ? attempt
      ? `${capitalizeBoard(board)} asked us to slow down (HTTP 429) — pausing before retry ${attempt[1]} of ${attempt[2]}`
      : `${capitalizeBoard(board) || 'Board'} is cooling down`
    : `${capitalizeBoard(board) || 'Scan'}${issue.term ? ` · ${issue.term}` : ''}`;
  // A retry pause says what survived of the batch; a cooldown row between two batches keeps its
  // own words ("Pausing linkedin for 2 minute(s), then continuing with .NET"), because the term
  // in the box is no longer the one being searched. A rate-limit note from an earlier build that
  // does not name the status gets the HTTP 429 appended, so every such row states the problem.
  const rateLimited = RATE_LIMIT_TEXT.test(issue.message);
  const text = waiting
    ? attempt
      ? `Rate limit for “${issue.term ?? 'the term'}”${
          kept > 0 ? ` · ${kept} job${kept === 1 ? '' : 's'} from the batch kept` : ''
        } · the other boards keep scanning`
      : issue.message
    : rateLimited && !/\b429\b/.test(issue.message)
      ? `${issue.message} (HTTP 429)`
      : issue.message;

  return (
    <li className={`scan-row is-${tone}`}>
      <div className="scan-row-main">
        <span className={`scan-row-dot${live && waiting ? ' is-pulse' : ''}`} aria-hidden="true" />
        <div className="scan-row-copy">
          <strong>{title}</strong>
          <span>{text}</span>
        </div>
        {kept > 0 && waiting && (
          <span className="scan-row-kept">
            <i aria-hidden="true" />
            {kept} kept
          </span>
        )}
        {seconds !== null && (
          <span className="scan-row-countdown mono">
            retry in <b>{clock(seconds)}</b>
          </span>
        )}
        {live && waiting && (
          <div className="scan-row-actions">
            <button
              type="button"
              className="scan-row-btn"
              disabled={busy === 'retry'}
              onClick={onRetryNow}
              title="Ask the board again now instead of waiting"
            >
              Retry now
            </button>
            <button
              type="button"
              className="scan-row-btn"
              disabled={busy === `skip:${board}`}
              onClick={() => onSkipBoard?.(board)}
              title={`Leave ${capitalizeBoard(board)} alone for the rest of this scan`}
            >
              Skip {capitalizeBoard(board)}
            </button>
          </div>
        )}
      </div>
      {seconds !== null && (
        <div className="scan-row-track" aria-hidden="true">
          <i style={{ width: `${Math.round(ratio * 100)}%` }} />
        </div>
      )}
    </li>
  );
}

function ScanIssueRows({
  issues,
  live = false,
  busy = null,
  onRetryNow,
  onSkipBoard,
}: {
  issues: ScanIssue[];
  live?: boolean;
  busy?: string | null;
  onRetryNow?: () => void;
  onSkipBoard?: (board: string) => void;
}) {
  // Newest first: a batch row is re-written every time its running total grows, so the last
  // entries are the freshest. A board waiting out a retry pause stays on top with its countdown
  // and Retry now / Skip buttons, even when newer rows arrive underneath.
  const waiting = issues.filter(isWaitingIssue);
  const recent = issues.filter((issue) => !isWaitingIssue(issue)).reverse();
  const ordered = [...waiting, ...recent];
  return (
    <ul className="scan-rows">
      {ordered.map((issue, index) => (
        <ScanIssueRow
          key={`${issue.board ?? 'scan'}-${issue.term ?? ''}-${index}`}
          issue={issue}
          live={live}
          busy={busy}
          onRetryNow={onRetryNow}
          onSkipBoard={onSkipBoard}
        />
      ))}
    </ul>
  );
}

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
  const [polishBusy, setPolishBusy] = useState(false);
  const [presetCreating, setPresetCreating] = useState(false);
  const [bellOpen, setBellOpen] = useState(false);
  const [runHistory, setRunHistory] = useState<ScanRun[]>([]);
  const [seenRuns, setSeenRuns] = useState<Record<string, SeenRun>>(() => {
    try {
      const parsed = JSON.parse(localStorage.getItem(NOTIFICATION_SEEN_KEY) ?? '{}');
      return parsed && typeof parsed === 'object' && !Array.isArray(parsed)
        ? (parsed as Record<string, SeenRun>)
        : {};
    } catch {
      return {};
    }
  });
  const [scanControlBusy, setScanControlBusy] = useState<string | null>(null);
  const [reloadToken, setReloadToken] = useState(0);
  const [searchQueue, setSearchQueue] = useState<SearchQueueItem[]>([]);
  const [queueView, setQueueView] = useState(false);
  const notifRef = useRef<HTMLDivElement | null>(null);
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
    setBellOpen(false);
    setRunHistory([]);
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
    if (!activeId) {
      setSearchQueue([]);
      return;
    }
    let cancelled = false;
    const load = () =>
      api
        .listSearchQueue(activeId)
        .then((rows) => {
          if (!cancelled) setSearchQueue(rows);
        })
        .catch(() => {
          // The queue is extra detail; the bell and feed still show the scan outcome.
        });
    load();
    const timer = window.setInterval(load, 15000);
    return () => {
      cancelled = true;
      window.clearInterval(timer);
    };
  }, [activeId, reloadToken]);

  useEffect(() => {
    if (!selectedId) {
      setSelected(null);
      return;
    }
    let cancelled = false;
    api
      .getListing(selectedId)
      .then(async (listing) => {
        if (cancelled) return;
        setSelected(listing);
        // LinkedIn cards skipped by the detail threshold are read when opened.
        if (listing.source === 'linkedin' && (!listing.description || !listing.companyLogo)) {
          try {
            const detailed = await api.refreshListing(selectedId);
            if (!cancelled) setSelected(detailed);
          } catch {
            // The card keeps what it already has; the reader shows nothing extra.
          }
        }
      })
      .catch((caught) => {
        if (!cancelled) setError(errorMessage(caught));
      });
    return () => {
      cancelled = true;
    };
  }, [selectedId, reloadToken]);

  const activeRunId = detail?.activeRun?.id ?? null;
  const finishing = Boolean(detail?.polishing);
  useEffect(() => {
    if (!activeId || (!activeRunId && !finishing)) return;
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
        if (!workspace.activeRun && !workspace.polishing) {
          // The scan and the background finish are over since the previous tick. Reload once more
          // so the final scores and the best-match order replace the in-progress snapshot.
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
  }, [activeId, activeRunId, finishing]);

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

  async function rescanNow() {
    if (!activeId || scanStarting || scanStopping) return;
    if (!window.confirm('Rescan now? The live scan stops, the feed and unfinished searches are cleared, and a new scan starts.')) return;
    setScanStarting(true);
    setError(null);
    try {
      if (detail?.activeRun) {
        setScanStopping(true);
        await api.cancelScan(activeId);
        // The fresh run may only start once the stopped one has written its final state.
        let stillRunning = true;
        for (let attempt = 0; attempt < 120 && stillRunning; attempt += 1) {
          await new Promise((resolve) => window.setTimeout(resolve, 1000));
          const current = await api.getWorkspace(activeId);
          stillRunning = Boolean(current.activeRun);
        }
        if (stillRunning) throw new Error('The stopped scan is still finishing. Try Rescan again in a moment.');
      }
      const { run } = await api.startScan(activeId);
      setDetail((previous) => (previous && previous.id === activeId ? { ...previous, activeRun: run } : previous));
      setWorkspaces((previous) =>
        previous.map((workspace) => (workspace.id === activeId ? { ...workspace, scanning: true } : workspace)),
      );
    } catch (caught) {
      setError(errorMessage(caught));
    } finally {
      setScanStopping(false);
      setScanStarting(false);
    }
  }

  async function skipQueueItem(item: SearchQueueItem) {
    if (!activeId) return;
    try {
      await api.skipSearchQueueItem(activeId, item.id);
      setSearchQueue((current) => current.filter((row) => row.id !== item.id));
    } catch (caught) {
      setError(errorMessage(caught));
    }
  }

  async function resumeRun(runId: string) {
    if (!activeId || scanStarting || detail?.activeRun) return;
    setScanStarting(true);
    setError(null);
    try {
      const { run } = await api.resumeRun(runId);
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

  async function stopPolish() {
    if (!activeId || polishBusy) return;
    setPolishBusy(true);
    setError(null);
    try {
      await api.stopPolish(activeId);
      setDetail(await api.getWorkspace(activeId));
    } catch (caught) {
      setError(errorMessage(caught));
    } finally {
      setPolishBusy(false);
    }
  }

  async function resumePolish() {
    if (!activeId || polishBusy) return;
    setPolishBusy(true);
    setError(null);
    try {
      await api.resumePolish(activeId);
      setDetail(await api.getWorkspace(activeId));
    } catch (caught) {
      setError(errorMessage(caught));
    } finally {
      setPolishBusy(false);
    }
  }

  async function retryScanNow() {
    if (!activeId || scanControlBusy) return;
    setScanControlBusy('retry');
    setError(null);
    try {
      await api.retryScanNow(activeId);
    } catch (caught) {
      setError(errorMessage(caught));
    } finally {
      setScanControlBusy(null);
    }
  }

  async function skipScanBoard(board: string) {
    if (!activeId || scanControlBusy) return;
    setScanControlBusy(`skip:${board}`);
    setError(null);
    try {
      await api.skipScanBoard(activeId, board);
    } catch (caught) {
      setError(errorMessage(caught));
    } finally {
      setScanControlBusy(null);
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
  const activeRun = detail?.activeRun ?? null;

  // The runs the bell counts: the one running now and the last finished one (it stays in the badge
  // while the next scan runs, so results that were never opened are not lost).
  const bellRuns = useMemo(() => {
    const runs: ScanRun[] = [];
    if (activeRun) runs.push(activeRun);
    if (lastRun && lastRun.id !== activeRun?.id) runs.push(lastRun);
    return runs;
  }, [activeRun, lastRun]);

  // Unread = listings that arrived since the bell last showed them, plus board problems that were
  // not opened yet. A finished report with nothing else to show counts once, so a failure is never
  // silent.
  const unreadOf = (run: ScanRun) => {
    const entry = seenRuns[run.id];
    const results = Math.max(0, run.foundCount - (entry?.found ?? 0));
    const seenAlerts = new Set(entry?.alerts ?? []);
    const alerts = alertKeysOf(run).filter((key) => !seenAlerts.has(key)).length;
    const report =
      run.status !== 'running' && !entry?.finished && results + alerts === 0 && run.status !== 'completed' ? 1 : 0;
    return results + alerts + report;
  };
  const unreadCount = bellRuns.reduce((sum, run) => sum + unreadOf(run), 0);

  // While the bell is open everything it shows is seen: the next batch counts again from zero and
  // adds to whatever is still unopened.
  useEffect(() => {
    if (!bellOpen) return;
    setSeenRuns((previous) => {
      let next: Record<string, SeenRun> | null = null;
      for (const run of bellRuns) {
        const entry = previous[run.id];
        const alerts = alertKeysOf(run);
        const known = entry?.alerts ?? [];
        const fresh = alerts.filter((key) => !known.includes(key));
        const found = Math.max(entry?.found ?? 0, run.foundCount);
        const finished = Boolean(entry?.finished) || run.status !== 'running';
        if (entry && entry.found === found && entry.finished === finished && fresh.length === 0) continue;
        next ??= { ...previous };
        next[run.id] = {
          found,
          finished,
          alerts: [...new Set([...known, ...alerts])].slice(-40),
          at: entry?.at ?? Date.now(),
        };
      }
      return next ?? previous;
    });
  }, [bellOpen, bellRuns]);

  useEffect(() => {
    try {
      localStorage.setItem(NOTIFICATION_SEEN_KEY, JSON.stringify(seenRuns));
    } catch {
      // Storage may be unavailable in private windows; the badge still works for this session.
    }
  }, [seenRuns]);

  // Recent runs for the bell panel: fetched when the bell opens and again when a scan ends. The
  // live and last runs come straight from the workspace poll, so they are never stale.
  useEffect(() => {
    if (!bellOpen || !activeId) return;
    let cancelled = false;
    api
      .listRuns(activeId, 8)
      .then((list) => {
        if (!cancelled) setRunHistory(list);
      })
      .catch(() => {
        // History is a nicety: the panel still shows the live and last run from the workspace.
      });
    return () => {
      cancelled = true;
    };
  }, [bellOpen, activeId, activeRunId, lastRun?.id, lastRun?.status]);

  const notificationRuns = useMemo(() => {
    if (!bellOpen) return [] as ScanRun[];
    const byId = new Map<string, ScanRun>();
    for (const run of runHistory) {
      if (run.status === 'running') continue;
      byId.set(run.id, run);
    }
    if (lastRun && lastRun.status !== 'running') byId.set(lastRun.id, lastRun);
    return [...byId.values()].sort((left, right) => Date.parse(right.startedAt) - Date.parse(left.startedAt));
  }, [bellOpen, runHistory, lastRun]);

  // Close the bell on an outside click or Escape.
  useEffect(() => {
    if (!bellOpen) return;
    const onPointerDown = (event: MouseEvent) => {
      if (notifRef.current && !notifRef.current.contains(event.target as Node)) setBellOpen(false);
    };
    const onKeyDown = (event: KeyboardEvent) => {
      if (event.key === 'Escape') setBellOpen(false);
    };
    document.addEventListener('mousedown', onPointerDown);
    document.addEventListener('keydown', onKeyDown);
    return () => {
      document.removeEventListener('mousedown', onPointerDown);
      document.removeEventListener('keydown', onKeyDown);
    };
  }, [bellOpen]);

  // Keep the "5 min ago" labels of an open bell fresh without fetching anything.
  const [, setClockTick] = useState(0);
  useEffect(() => {
    if (!bellOpen) return;
    const timer = window.setInterval(() => setClockTick((value) => value + 1), 30000);
    return () => window.clearInterval(timer);
  }, [bellOpen]);

  // Auto-hide transient error popups so the desk stays quiet.
  useEffect(() => {
    if (!error) return;
    const timer = window.setTimeout(() => setError(null), 10000);
    return () => window.clearTimeout(timer);
  }, [error]);

  return (
    <div className="app-shell">
      <aside className="rail">
        <div className="brand">
          <span className="brand-mark"><RadarIcon width={18} height={18} /></span>
          <div className="brand-copy">
            <span className="brand-name">agent-job</span>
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
              agent-job searches job boards with its built-in crawler, scores every posting against your profile, and keeps the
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
                  <p>The crawler pulls live listings from LinkedIn, Indeed, and XING without needing a login. LinkedIn is the default; add Indeed or XING in workspace settings.</p>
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
                  <p>Open the full posting, star the good ones, follow the To apply, Applied and Rejected stages, then let the extension fill the form (and AI-write any cover letter the posting asks for) before you submit.</p>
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
              <p>
                {detail?.sourceOptions.description ||
                  (detail?.sourceOptions.terms.length ? detail.sourceOptions.terms.join(', ') : '') ||
                  detail?.goal ||
                  'Describe the job you want in workspace settings.'}
              </p>
            </div>
            <div className="topbar-actions">
              <div className="notif" ref={notifRef}>
                <button
                  type="button"
                  className={`notif-bell${bellOpen ? ' is-open' : ''}`}
                  aria-label={unreadCount > 0 ? `Notifications, ${unreadCount} new` : 'Notifications'}
                  aria-expanded={bellOpen}
                  title="Notifications"
                  onClick={() => setBellOpen((value) => !value)}
                >
                  <BellIcon />
                  {unreadCount > 0 && (
                    <span className="notif-badge">{unreadCount > 999 ? '999+' : unreadCount}</span>
                  )}
                </button>
                {bellOpen && (
                  <div className="notif-panel" role="dialog" aria-label="Notifications">
                    <header className="notif-head">
                      <strong>Notifications</strong>
                      <button
                        type="button"
                        className="notif-close"
                        onClick={() => setBellOpen(false)}
                        aria-label="Close notifications"
                      >
                        <CloseIcon />
                      </button>
                    </header>
                    <div className="notif-list">
                      {activeRun && (
                        <section className="notif-run is-live">
                          <div className="notif-run-head">
                            <span className="scan-pulse" aria-hidden="true" />
                            <strong>{scanStageLabel(activeRun)}</strong>
                            <span className="notif-run-meta">
                              {activeRun.foundCount} found · {activeRun.newCount} new
                              {activeRun.droppedCount > 0 ? ` · ${activeRun.droppedCount} dropped` : ''}
                              {activeRun.mergedCount > 0 ? ` · ${activeRun.mergedCount} merged` : ''}
                            </span>
                          </div>
                          {activeRun.issues.length > 0 && (
                            <ScanIssueRows
                              issues={activeRun.issues}
                              live
                              busy={scanControlBusy}
                              onRetryNow={() => void retryScanNow()}
                              onSkipBoard={(board) => void skipScanBoard(board)}
                            />
                          )}
                        </section>
                      )}
                      {notificationRuns.map((run) => (
                        <section key={run.id} className={`notif-run is-${run.status}`}>
                          <div className="notif-run-head">
                            <span className="notif-run-dot" aria-hidden="true" />
                            <strong>{runNotificationTitle(run)}</strong>
                            <span className="notif-run-time">{timeAgo(run.finishedAt ?? run.startedAt)}</span>
                            <span className="notif-run-meta">
                              {run.error ??
                                `${run.foundCount} found · ${run.newCount} new · ${run.strongMatchCount} strong` +
                                  (run.droppedCount > 0 ? ` · ${run.droppedCount} dropped` : '') +
                                  (run.mergedCount > 0 ? ` · ${run.mergedCount} merged` : '')}
                            </span>
                          </div>
                          {run.issues.length > 0 && <ScanIssueRows issues={run.issues} />}
                        </section>
                      ))}
                      {!activeRun && notificationRuns.length === 0 && (
                        <p className="notif-empty">No scan results yet.</p>
                      )}
                    </div>
                  </div>
                )}
              </div>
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
                <>
                  <button
                    type="button"
                    className="btn primary icon-text scan-btn is-scanning"
                    disabled
                    title="A scan is running. Use Stop in the scan bar to end it."
                  >
                    <RadarIcon /> Scanning…
                  </button>
                  <button
                    type="button"
                    className="btn subtle small"
                    disabled={scanStarting || scanStopping}
                    title="Stop the live scan, clear the feed and start over."
                    onClick={() => void rescanNow()}
                  >
                    {scanStarting ? 'Starting…' : 'New scan'}
                  </button>
                </>
              ) : detail?.lastRun && detail.remainingSearches > 0 ? (
                <>
                  <button
                    type="button"
                    className="btn subtle small"
                    disabled={scanStarting}
                    title="Start a new scan and clear the unfinished one."
                    onClick={() => void startScan()}
                  >
                    New scan
                  </button>
                </>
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
              <strong className="scan-ribbon-label">{scanStageLabel(detail.activeRun)}</strong>
              <button
                type="button"
                className="scan-stop"
                disabled={scanStopping || detail.activeRun.stage === 'Stopping…'}
                onClick={() => void stopScan()}
              >
                {scanStopping || detail.activeRun.stage === 'Stopping…' ? 'Stopping…' : 'Stop'}
              </button>
            </div>
          )}

          {!detail?.activeRun && detail?.lastRun && detail.remainingSearches > 0 && (
            <div className="scan-ribbon" role="status">
              <strong className="scan-ribbon-label">
                Scan stopped — {detail.remainingSearches} {detail.remainingSearches === 1 ? 'search' : 'searches'} left
              </strong>
              <button
                type="button"
                className="btn primary small"
                disabled={scanStarting}
                onClick={() => void resumeRun(detail.lastRun!.id)}
              >
                {scanStarting ? 'Resuming…' : 'Resume'}
              </button>
            </div>
          )}

          {!detail?.activeRun && finishing && (
            <div className="scan-ribbon" role="status">
              <span className="scan-pulse" aria-hidden="true" />
              <strong className="scan-ribbon-label">
                Finishing listings — reading company logos, full descriptions and match scores
              </strong>
              <button
                type="button"
                className="scan-stop"
                disabled={polishBusy}
                onClick={() => void stopPolish()}
              >
                {polishBusy ? 'Stopping…' : 'Stop'}
              </button>
            </div>
          )}

          {!detail?.activeRun && !finishing && detail?.polishStopped && (
            <div className="scan-ribbon" role="status">
              <strong className="scan-ribbon-label">
                Finishing paused — resume to read company logos, full descriptions and match scores
              </strong>
              <button
                type="button"
                className="btn primary small"
                disabled={polishBusy}
                onClick={() => void resumePolish()}
              >
                {polishBusy ? 'Resuming…' : 'Resume'}
              </button>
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
              queue={searchQueue}
              queueView={queueView}
              onQueueViewChange={setQueueView}
              canResume={!scanStarting && !detail?.activeRun}
              onRetryQueueItem={(item) => void resumeRun(item.runId)}
              onSkipQueueItem={(item) => void skipQueueItem(item)}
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
