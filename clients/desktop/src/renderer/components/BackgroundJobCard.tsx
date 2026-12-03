import { useId, useState } from 'react';
import ReactMarkdown from 'react-markdown';
import { ChevronDown, ChevronRight, Cpu, PanelRightOpen } from 'lucide-react';
import type { BackgroundJob } from '../lib/apiClient';
import { useI18n } from '../lib/i18n';
import { useAppStore } from '../stores/useAppStore';
import { JobActivity } from './JobActivity';

const stateLabels = {
  WaitingUser: 'jobs.waiting',
  FailedRecoveryNeeded: 'jobs.recovery',
  Failed: 'jobs.failed',
  Running: 'jobs.running',
  Queued: 'jobs.queued',
  Completed: 'jobs.completed',
  Cancelled: 'jobs.cancelled',
  Syncing: 'jobs.syncing',
  Unknown: 'jobs.unknown',
} as const;

type JobState = keyof typeof stateLabels;

function getState(job: BackgroundJob | undefined): JobState {
  if (!job) return 'Syncing';
  if (job.waitingUser || job.status === 'WaitingUser') return 'WaitingUser';
  if (job.recoveryNeeded || job.stateKind === 'recovery_needed') return 'FailedRecoveryNeeded';
  const status = job.status;
  return status && Object.hasOwn(stateLabels, status) ? status as JobState : 'Unknown';
}

export function BackgroundJobCard({ jobIds }: { jobIds: string[] }) {
  const jobs = useAppStore(state => state.jobs);
  const openInspectorTab = useAppStore(state => state.openInspectorTab);
  const { t } = useI18n();
  const [expanded, setExpanded] = useState(false);
  const detailId = useId();
  const entries = jobIds.map(id => {
    const job = jobs.find(item => item.jobId === id);
    return { id, job, state: getState(job) };
  });
  const stateCounts = new Map<JobState, number>();
  for (const { state } of entries) stateCounts.set(state, (stateCounts.get(state) ?? 0) + 1);
  const summary = (Object.keys(stateLabels) as JobState[])
    .filter(state => stateCounts.has(state))
    .map(state => entries.length === 1 ? t(stateLabels[state]) : `${stateCounts.get(state)} ${t(stateLabels[state])}`)
    .join(' · ');

  return (
    <div data-testid="background-job-card" className="min-w-0 rounded-lg border border-slate-800 bg-slate-950/50 text-xs">
      <div className="flex h-9 min-w-0 items-stretch">
        <button
          type="button"
          aria-expanded={expanded}
          aria-controls={detailId}
          onClick={() => setExpanded(!expanded)}
          className="flex min-w-0 flex-1 items-center gap-2 rounded-l-lg px-2.5 text-left text-slate-200 hover:bg-slate-800/50 focus-visible:outline-indigo-400"
        >
          <Cpu aria-hidden="true" className="h-3.5 w-3.5 shrink-0 text-indigo-400" />
          <span className="shrink-0 whitespace-nowrap font-medium">{t('jobs.cardTitle')}</span>
          {entries.length === 1 && entries[0]?.job?.displayTitle && (
            <span className="min-w-0 truncate text-slate-300" title={entries[0].job.displayTitle}>{entries[0].job.displayTitle}</span>
          )}
          <span aria-live="polite" aria-atomic="true" title={summary} className="ml-auto shrink-0 max-w-[55%] truncate text-slate-300">{summary}</span>
          {expanded
            ? <ChevronDown aria-hidden="true" className="h-3.5 w-3.5 shrink-0 text-slate-400" />
            : <ChevronRight aria-hidden="true" className="h-3.5 w-3.5 shrink-0 text-slate-400" />}
        </button>
        <button
          type="button"
          title={t('jobs.openPanel')}
          aria-label={t('jobs.openPanel')}
          onClick={() => openInspectorTab('jobs')}
          className="shrink-0 rounded-r-lg border-l border-slate-800 px-2 text-slate-400 hover:bg-slate-800/50 hover:text-slate-100 focus-visible:outline-indigo-400"
        >
          <PanelRightOpen aria-hidden="true" className="h-3.5 w-3.5" />
        </button>
      </div>
      {expanded && (
        <ul id={detailId} className="h-32 divide-y divide-slate-800 overflow-y-auto border-t border-slate-800">
          {entries.map(({ id, job, state }) => {
            const detail = state === 'Completed'
              ? job?.resultExcerpt || t('jobs.noResultExcerpt')
              : job?.waitingReason || job?.recoveryReason || job?.failure?.message;
            return (
              <li key={id} className="space-y-1 px-3 py-2">
                <div className="flex items-start justify-between gap-2">
                  <span title={id} className="min-w-0 break-words font-medium text-slate-200">
                    {job?.displayTitle || job?.taskId || id}
                  </span>
                  <span className="shrink-0 text-slate-400">{t(stateLabels[state])}</span>
                </div>
                {detail && (
                  <div className="space-y-1 break-words text-slate-300 [&_code]:font-mono [&_li]:ml-4 [&_ol]:list-decimal [&_ul]:list-disc">
                    <ReactMarkdown
                      skipHtml
                      unwrapDisallowed
                      allowedElements={['p', 'strong', 'em', 'code', 'br', 'ul', 'ol', 'li', 'h1', 'h2', 'h3', 'h4', 'pre']}
                    >
                      {detail}
                    </ReactMarkdown>
                  </div>
                )}
                {state === 'Running' && <JobActivity jobId={id} />}
              </li>
            );
          })}
        </ul>
      )}
    </div>
  );
}
