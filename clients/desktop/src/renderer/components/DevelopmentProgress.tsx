import { Circle, CircleCheck, CircleAlert, Loader2 } from 'lucide-react';
import type { BackgroundJob, SessionPlan } from '../lib/apiClient';
import { planTaskStatuses } from '../lib/planProgress';
import { BackgroundJobCard } from './BackgroundJobCard';

const labels: Record<string, string> = {
  Pending: '待执行', Planning: '规划中', Executing: '执行中', Running: '运行中',
  Success: '已完成', Completed: '已完成', Failed: '失败', Skipped: '已跳过',
  CompletedWithWarnings: '完成，有警告', BlockedByDependency: '等待依赖',
  WaitingUser: '等待确认', Queued: '排队中', Cancelled: '已取消',
  ReadyForApproval: '待审批', Approved: '已批准', Rejected: '已驳回', Draft: '草稿',
};

function PlanSummary({ plan, jobs, sessionId }: {
  plan: SessionPlan;
  jobs: readonly BackgroundJob[];
  sessionId: string;
}) {
  const statuses = planTaskStatuses(sessionId, plan, jobs);
  const rows = plan.tasks.map(task => {
    const status = statuses.get(task.id) ?? task.status;
    const done = ['Completed', 'Success', 'CompletedWithWarnings'].includes(status);
    const busy = ['Executing', 'Running', 'Planning'].includes(status);
    const warning = ['Failed', 'CompletedWithWarnings', 'WaitingUser'].includes(status);
    const Icon = warning ? CircleAlert : busy ? Loader2 : done ? CircleCheck : Circle;
    return { task, status, done, busy, warning, Icon };
  });
  const completed = rows.filter(row => row.done).length;
  return (
    <details open={plan.status !== 'Completed' && rows.length <= 8} className="rounded-xl border border-slate-800">
      <summary className="cursor-pointer px-3 py-2 text-slate-300">
        <span className="float-right ml-2 text-xs tabular-nums text-slate-400">
          {labels[plan.status] ?? plan.status}{rows.length > 0 && ` · ${completed}/${rows.length} 已完成`}
        </span>
        <span className="[overflow-wrap:anywhere]">{plan.goal || '执行计划'}</span>
      </summary>
      {rows.length > 0 && <>
        <div className="mx-3 h-1 overflow-hidden rounded bg-slate-800" role="progressbar" aria-label="计划进度"
          aria-valuenow={completed} aria-valuemax={rows.length}>
          <div className="h-full bg-indigo-400 transition-all" style={{ width: `${completed / rows.length * 100}%` }} />
        </div>
        <ol className="max-h-64 space-y-2 overflow-y-auto p-3">
          {rows.map(({ task, status, done, busy, warning, Icon }) => (
            <li key={task.id} className={`flex items-center gap-2 ${warning ? 'text-amber-400' : busy ? 'text-slate-100' : done ? 'text-slate-400' : 'text-slate-300'}`}>
              <Icon aria-hidden className={`h-4 w-4 shrink-0 ${busy ? 'motion-safe:animate-spin text-indigo-400' : ''}`} />
              <span className="min-w-0 flex-1 truncate" title={task.title}>{task.title}</span>
              <span className="shrink-0 text-xs">{labels[status] ?? status}</span>
            </li>
          ))}
        </ol>
      </>}
    </details>
  );
}

export function DevelopmentProgress({ sessionId, plan, jobs, liveJobs }: {
  sessionId: string;
  plan?: SessionPlan | null;
  jobs: readonly BackgroundJob[];
  liveJobs: readonly BackgroundJob[];
}) {
  return (
    <section aria-label="开发进度" className="mt-3 ml-10 max-w-[85%] space-y-2 text-sm">
      {plan && <PlanSummary key={plan.planArtifactId + plan.version} sessionId={sessionId} plan={plan} jobs={jobs} />}
      {liveJobs.map(job => job.jobId &&
        <BackgroundJobCard key={job.jobId} jobIds={[job.jobId]} />)}
    </section>
  );
}
