import React, { useId, useState } from 'react';
import { Check, ChevronDown, ChevronRight, CircleMinus, GitFork, Loader2, X } from 'lucide-react';
import { useI18n } from '../lib/i18n';
import type { SwarmProgress } from '../lib/swarmProgress';

const states = {
  running: { Icon: Loader2, color: 'text-indigo-400 motion-safe:animate-spin', text: 'swarm.running' },
  completed: { Icon: Check, color: 'text-emerald-400', text: 'swarm.completed' },
  failed: { Icon: X, color: 'text-rose-400', text: 'swarm.failed' },
  cancelled: { Icon: CircleMinus, color: 'text-slate-400', text: 'swarm.cancelled' },
} as const;

export function SwarmProgressCard({ progress }: { progress: SwarmProgress }) {
  const { t } = useI18n();
  const listId = useId();
  const [openByUser, setOpenByUser] = useState<boolean | null>(null);
  const counts = { running: 0, completed: 0, failed: 0, cancelled: 0 };
  for (const item of progress.items) counts[item.state]++;
  const expanded = openByUser ?? counts.running > 0;
  const summary = [
    t('swarm.count', { completed: counts.completed, total: progress.items.length }),
    counts.failed > 0 && t('swarm.failedCount', { count: counts.failed }),
    counts.cancelled > 0 && t('swarm.cancelledCount', { count: counts.cancelled }),
  ].filter(Boolean).join(' · ');

  return (
    <div className="rounded-lg border border-slate-800 bg-slate-950/50 text-xs">
      <button
        type="button"
        aria-expanded={expanded}
        aria-controls={listId}
        onClick={() => setOpenByUser(!expanded)}
        className="flex w-full flex-wrap items-center gap-x-2 gap-y-1 rounded-lg px-3 py-2 text-left text-slate-200 hover:bg-slate-800/50 focus-visible:outline-indigo-400"
      >
        <GitFork aria-hidden="true" className="h-3.5 w-3.5 text-indigo-400" />
        <span className="font-medium">{t('swarm.title')}</span>
        <span aria-live="polite" aria-atomic="true" className="ml-auto text-slate-400 tabular-nums">{summary}</span>
        {expanded
          ? <ChevronDown aria-hidden="true" className="h-3.5 w-3.5 text-slate-400" />
          : <ChevronRight aria-hidden="true" className="h-3.5 w-3.5 text-slate-400" />}
      </button>
      <ul id={listId} className={expanded
        ? 'space-y-1.5 border-t border-slate-800 px-3 py-2'
        : 'flex flex-wrap gap-x-3 gap-y-1 px-3 pb-2'}>
        {progress.items.map((item, index) => {
          const { Icon, color, text } = states[item.state];
          return (
            <li key={index} className={`flex min-w-0 items-center text-slate-200 ${expanded ? 'gap-2' : 'gap-1'}`}>
              <Icon aria-hidden="true" className={`h-3.5 w-3.5 shrink-0 ${color}`} />
              <span className={expanded ? 'min-w-0 break-words' : 'truncate'}>{item.label || t('swarm.task', { number: index + 1 })}</span>
              <span className={expanded ? 'ml-auto shrink-0 text-slate-400' : 'sr-only'}>{t(text)}</span>
            </li>
          );
        })}
      </ul>
    </div>
  );
}
