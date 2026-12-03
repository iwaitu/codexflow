import React, { useId, useRef, useState } from 'react';
import { createPortal } from 'react-dom';
import { Check, ChevronRight, FileText, Play, X } from 'lucide-react';
import type { BackgroundJob, SessionPlan } from '../lib/apiClient';
import { useI18n } from '../lib/i18n';
import { MarkdownRenderer } from './MarkdownRenderer';
import { VerificationBadge } from './VerificationBadge';

interface PlanApprovalCardProps {
  sessionId: string;
  conversationId: string | null;
  plan: SessionPlan;
  jobs?: readonly BackgroundJob[];
  executionBackend: string | null;
  controlPlaneAvailable: boolean;
  onRefreshPlan: () => void | Promise<void>;
  exitPlanModeForExecution?: (planIdentity: string) => Promise<string | null>;
  onRequestSwitchManaged?: () => void;
  approvalPromptTarget?: HTMLElement | null;
  onDismissApprovalPrompt?: () => void;
}

export function planApprovalIdentity(plan: SessionPlan): string {
  return JSON.stringify([plan.planArtifactId, plan.version, plan.markdownHash, plan.writeScopeHash ?? null]);
}

function PlanTaskWriteAccess({ task }: { task: SessionPlan['tasks'][number] }) {
  return (
    <dl className="mt-1 space-y-1 [overflow-wrap:anywhere]">
      {!!task.outputs?.length && <div><dt>主要交付</dt><dd>{task.outputs.join('、')}</dd></div>}
      {!!task.writeScope?.length && <div><dt>允许写入</dt><dd className="font-mono">{task.writeScope.join('、')}</dd></div>}
      {!!task.forbiddenPaths?.length && <div><dt>禁止改动</dt><dd className="font-mono">{task.forbiddenPaths.join('、')}</dd></div>}
      {!!task.sharedWriteTasks?.length && <div><dt>写入范围重叠，按计划顺序执行</dt><dd>{task.sharedWriteTasks.join('、')}</dd></div>}
    </dl>
  );
}

export const PlanApprovalCard: React.FC<PlanApprovalCardProps> = ({
  sessionId,
  conversationId,
  plan,
  jobs = [],
  executionBackend,
  controlPlaneAvailable,
  onRefreshPlan,
  exitPlanModeForExecution,
  onRequestSwitchManaged,
  approvalPromptTarget,
  onDismissApprovalPrompt,
}) => {
  const { t } = useI18n();
  const promptTitleId = useId();
  const submittingRef = useRef(false);
  const [submitting, setSubmitting] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [repairConsent, setRepairConsent] = useState<string | null>(null);

  const isActionable = plan.status === 'ReadyForApproval' || plan.status === 'Approved';
  const isLocal = executionBackend === 'Local';
  const planIdentity = planApprovalIdentity(plan);
  const approveLabel = t(exitPlanModeForExecution ? 'planPrompt.exitAndApprove' : 'planPrompt.agree');
  const executionStatusByTask = new Map<string, string>();
  // The session job list is ordered by creation time, newest first.
  for (const job of jobs) {
    if (
      job.taskId && job.status && job.sessionId === sessionId &&
      job.planArtifactId === plan.planArtifactId && job.planVersion === plan.version &&
      job.planHash === plan.markdownHash && !executionStatusByTask.has(job.taskId)
    ) {
      executionStatusByTask.set(job.taskId, job.status);
    }
  }

  const submitAction = async (
    action: 'approve' | 'reject' | 'execute' | 'planOnly',
    startExecution = true,
    message?: string,
  ) => {
    if (submittingRef.current) return;
    submittingRef.current = true;
    setSubmitting(true);
    setError(null);
    const labelMap = {
      approve: startExecution ? '批准并开始执行计划。' : '仅批准计划，暂不执行。',
      execute: '开始执行已批准计划。',
      reject: '驳回当前计划，请重新调整方案。',
      planOnly: '仅保留计划，不执行。',
    };
    try {
      if (exitPlanModeForExecution && startExecution && (action === 'approve' || action === 'execute')) {
        const failure = await exitPlanModeForExecution(planIdentity);
        if (failure) {
          setError(failure);
          return;
        }
      }
      const allowRepair = action === 'approve' && executionBackend === 'Docker' && repairConsent === planIdentity;
      try {
        const res = await window.codexflow.submitPlanChatAction({
          sessionId,
          conversationId: conversationId ?? undefined,
          message: message ?? labelMap[action],
          structuredAction: {
            action,
            planArtifactId: plan.planArtifactId,
            planVersion: plan.version,
            planHash: plan.markdownHash,
            writeScopeHash: plan.writeScopeHash ?? undefined,
            idempotencyKey: JSON.stringify([planIdentity, action, startExecution, allowRepair]),
            startExecution,
            allowCompatibleDependencyRemediation: allowRepair || undefined,
          },
        });
        if (!res.ok) {
          setError(res.errorMessage || `提交计划操作失败 (${res.status})`);
        }
      } finally {
        await onRefreshPlan();
      }
    } catch (err) {
      setError(err instanceof Error ? err.message : String(err));
    } finally {
      submittingRef.current = false;
      setSubmitting(false);
    }
  };

  return (
    <section
      aria-label={t('overview.executionPlan')}
      data-testid="plan-approval-card"
      className="conversation-execution-card min-h-0 overflow-y-auto overscroll-contain rounded-2xl border border-indigo-500/35 bg-slate-950 p-3.5 shadow-xl"
    >
      {approvalPromptTarget && plan.status === 'ReadyForApproval' && createPortal(
        <section aria-labelledby={promptTitleId} className="rounded-xl border border-indigo-500/35 bg-slate-900 px-3.5 py-3 shadow-lg">
          <div className="flex flex-wrap items-center justify-between gap-2">
            <h2 id={promptTitleId} className="flex items-center gap-2 text-sm font-semibold text-slate-100">
              <FileText aria-hidden="true" className="h-4 w-4 shrink-0 text-indigo-400" />
              {t('planPrompt.title')}
            </h2>
            <div className="flex items-center gap-2">
              <button type="button" onClick={onDismissApprovalPrompt} disabled={submitting}
                className="rounded-lg border border-slate-700 px-3 py-1.5 text-sm text-slate-200 hover:bg-slate-800 disabled:opacity-40">
                {t('planPrompt.later')}
              </button>
              <button type="button" disabled={submitting || !controlPlaneAvailable || !!plan.hostRefusal}
                onClick={() => void submitAction('approve', true, approveLabel)}
                className="rounded-lg bg-indigo-600 px-3 py-1.5 text-sm font-medium text-white hover:bg-indigo-500 disabled:opacity-40">
                {approveLabel}
              </button>
            </div>
          </div>
          <details key={planIdentity} open={Boolean(plan.writeScopeHash)} className="mt-1 text-xs text-slate-300">
            <summary className="cursor-pointer py-1 text-slate-300">{t('planPrompt.details')}</summary>
            <div className="max-h-36 space-y-2 overflow-y-auto overscroll-contain [overflow-wrap:anywhere]">
              {plan.writeScopeHash && plan.tasks.filter(task => task.writeScope?.length).map(task => (
                <div key={task.id} className="rounded bg-slate-950/60 p-2">
                  <div className="font-medium text-slate-200">{task.title}</div>
                  <PlanTaskWriteAccess task={task} />
                </div>
              ))}
              <MarkdownRenderer content={plan.markdown} />
            </div>
          </details>
          {(error || plan.hostRefusal) && <div role="alert" className="mt-1 text-xs text-rose-300">{error || plan.hostRefusal}</div>}
        </section>,
        approvalPromptTarget,
      )}
      <div className="flex flex-wrap items-center justify-between gap-1.5">
        <div className="flex flex-wrap items-center gap-1.5">
          <h2 className="flex items-center gap-1.5 text-xs font-semibold text-slate-100">
            <FileText aria-hidden="true" className="h-3.5 w-3.5 shrink-0 text-indigo-400" />
            {t('overview.executionPlan')}
          </h2>
          <span className="rounded bg-indigo-500/20 px-2 py-0.5 text-xs text-indigo-200">{plan.status}</span>
          {isLocal && (plan.status === 'Completed' || plan.status === 'Executing') && (
            <VerificationBadge unverified notice="本地执行模式下未经过容器隔离验证" />
          )}
        </div>
        <span className="font-mono text-[11px] text-slate-400">
          v{plan.version} · {plan.markdownHash.slice(0, 10)}
        </span>
      </div>

      <details className="group mt-3 rounded-md border border-slate-800">
        <summary className="flex cursor-pointer list-none items-center gap-1.5 px-2 py-1.5 text-xs text-slate-200 hover:bg-slate-800 [&::-webkit-details-marker]:hidden">
          <ChevronRight aria-hidden="true" className="h-3.5 w-3.5 shrink-0 text-slate-400 group-open:rotate-90" />
          {t('overview.planDetails')}
        </summary>
        <div className="max-h-72 overflow-auto border-t border-slate-800 p-2 [overflow-wrap:anywhere]">
          <MarkdownRenderer content={plan.markdown} />
        </div>
      </details>

      {plan.tasks.length > 0 && (
        <div className="mt-3 space-y-1 border-t border-indigo-500/20 pt-2">
          <div className="text-xs font-medium text-slate-300">任务列表 ({plan.tasks.length})</div>
          {plan.tasks.map((t) => (
            <div key={t.id} className="rounded bg-slate-900/70 px-2 py-1.5 text-xs">
              <div className="flex items-start justify-between">
                <span className="min-w-0 text-slate-200 [overflow-wrap:anywhere]">
                  <span className="mr-2 font-mono text-indigo-300">{t.id}</span>
                  {t.title}
                </span>
                <span className="ml-2 shrink-0 rounded bg-slate-800 px-1.5 py-0.5 text-[11px] text-slate-300">
                  {executionStatusByTask.get(t.id) ?? t.status}
                </span>
              </div>
              {plan.writeScopeHash && !!t.writeScope?.length && (
                <details className="mt-1 text-slate-300" open={plan.status === 'ReadyForApproval'}>
                  <summary className="cursor-pointer text-slate-400">文件授权</summary>
                  <PlanTaskWriteAccess task={t} />
                </details>
              )}
            </div>
          ))}
        </div>
      )}

      {error && <div className="mt-2 text-xs text-rose-300">{error}</div>}
      {plan.hostRefusal && <div className="mt-2 text-xs text-rose-300">{plan.hostRefusal}</div>}

      {plan.status === 'ReadyForApproval' && controlPlaneAvailable && executionBackend === 'Docker' && (
        <label className="mt-3 flex items-start gap-2 text-xs text-slate-300">
          <input
            type="checkbox"
            checked={repairConsent === planIdentity}
            disabled={submitting}
            onChange={(event) => setRepairConsent(event.target.checked ? planIdentity : null)}
          />
          允许自动应用兼容的 npm 补丁，仅修改计划允许的锁文件
        </label>
      )}

      {isActionable && (
        <div className="mt-3 flex flex-wrap items-center gap-2 border-t border-indigo-500/20 pt-3">
          {plan.status === 'ReadyForApproval' && (
            <>
              <button
                type="button"
                disabled={submitting || !controlPlaneAvailable || !!plan.hostRefusal}
                onClick={() => void submitAction('approve', true)}
                className="inline-flex items-center gap-1.5 rounded-lg bg-indigo-600 px-3 py-1.5 text-xs font-medium text-white hover:bg-indigo-500 disabled:opacity-40"
              >
                <Play className="h-3.5 w-3.5" />
                {exitPlanModeForExecution ? approveLabel : '批准并执行'}
              </button>
              <button
                type="button"
                disabled={submitting || !controlPlaneAvailable || !!plan.hostRefusal}
                onClick={() => void submitAction('approve', false)}
                className="inline-flex items-center gap-1.5 rounded-lg border border-slate-700 bg-slate-800 px-3 py-1.5 text-xs font-medium text-slate-200 hover:bg-slate-700 disabled:opacity-40"
              >
                <Check className="h-3.5 w-3.5" />
                仅批准
              </button>
              <button
                type="button"
                disabled={submitting}
                onClick={() => void submitAction('reject', false)}
                className="inline-flex items-center gap-1.5 rounded-lg border border-rose-500/40 bg-rose-500/10 px-3 py-1.5 text-xs font-medium text-rose-200 hover:bg-rose-500/20 disabled:opacity-40"
              >
                <X className="h-3.5 w-3.5" />
                驳回
              </button>
            </>
          )}
          {plan.status === 'Approved' && (
            <button
              type="button"
              disabled={submitting || !controlPlaneAvailable}
              onClick={() => void submitAction('execute', true)}
              className="inline-flex items-center gap-1.5 rounded-lg bg-indigo-600 px-3 py-1.5 text-xs font-medium text-white hover:bg-indigo-500 disabled:opacity-40"
            >
              <Play className="h-3.5 w-3.5" />
              {exitPlanModeForExecution ? t('planPrompt.exitAndExecute') : '开始执行'}
            </button>
          )}
          {!controlPlaneAvailable && (
            <div className="mt-1 flex w-full flex-wrap items-center gap-2 rounded-lg border border-amber-500/30 bg-slate-950/60 px-2.5 py-1.5 text-[11px] text-amber-200">
              <span>当前处于只读连接（无控制面），无法批准或执行开发计划。</span>
              {onRequestSwitchManaged && (
                <button
                  type="button"
                  onClick={onRequestSwitchManaged}
                  className="rounded border border-amber-400/40 bg-amber-500/20 px-2 py-0.5 font-medium text-amber-100 hover:bg-amber-500/30"
                >
                  切换为托管模式
                </button>
              )}
            </div>
          )}
        </div>
      )}
    </section>
  );
};
