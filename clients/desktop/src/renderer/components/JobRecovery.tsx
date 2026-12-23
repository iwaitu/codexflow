import { useState } from 'react';
import { jobCounter, type BackgroundJob, type CandidateCheck, type SessionWorkMode } from '../lib/apiClient';
import { useI18n } from '../lib/i18n';
import { currentCandidateCheck, hasCandidate, hasWorkerRecovery, isCoordinatorHandledFailure, runJobRecoveryAction, useJobRecoveryActions } from '../stores/jobRecoveryActions';
import { useAppStore } from '../stores/useAppStore';

const stageLabels = {
  preparing: 'jobs.checkPreparing', restore: 'jobs.checkRestore', test: 'jobs.checkTest',
  build: 'jobs.checkBuild', finished: 'jobs.checkFinished',
} as const;

const checkReasons = {
  NodeImageNotConfigured: 'jobs.nodeImageMissing',
  DotNetImageNotConfigured: 'jobs.dotnetImageMissing',
  PythonImageNotConfigured: 'jobs.pythonImageMissing',
  ImageUnavailable: 'jobs.imageUnavailable',
  OfflineNpmCacheUnavailable: 'jobs.npmCacheMissing',
  OfflineNpmRestoreFailed: 'jobs.npmRestoreFailed',
  OfflineNuGetCacheUnavailable: 'jobs.nugetCacheMissing',
  OfflinePipWheelhouseUnavailable: 'jobs.pipWheelhouseMissing',
  UnsupportedCandidateProjectType: 'jobs.unsupportedProjectType',
  ArtifactProjectCoverageUnavailable: 'jobs.projectCoverageUnavailable',
  ArtifactRestoreFailed: 'jobs.artifactRestoreFailed',
  ArtifactBuildFailed: 'jobs.buildFailed',
  ArtifactTestsFailed: 'jobs.testsFailed',
  ArtifactEvidenceCleanupFailed: 'jobs.checkExecutionError',
  ArtifactTestEvidenceMissing: 'jobs.artifactTestEvidenceMissing',
  ArtifactTestEvidenceInvalid: 'jobs.artifactTestEvidenceInvalid',
  NodeTestsFailed: 'jobs.testsFailed',
  NodeTestEvidenceMissing: 'jobs.testEvidenceMissing',
  NodeBuildFailed: 'jobs.buildFailed',
  HostRestarted: 'jobs.hostRestarted',
  HostStopping: 'jobs.hostStopped',
  Timeout: 'jobs.checkTimeout',
  IsolationUnavailable: 'jobs.dockerUnavailable',
  RequiresDockerBackend: 'jobs.dockerUnavailable',
  WorkspaceNotFound: 'jobs.candidateMissing',
  CandidateExecutionError: 'jobs.checkExecutionError',
} as const;

function stageLabel(stage: string | null | undefined, t: ReturnType<typeof useI18n>['t']) {
  return stage && Object.hasOwn(stageLabels, stage) ? t(stageLabels[stage as keyof typeof stageLabels]) : stage;
}

export function candidateCheckLabel(check: CandidateCheck, t: ReturnType<typeof useI18n>['t']) {
  switch (check.status) {
    case 'working': return t('jobs.checkWorking', { stage: stageLabel(check.stage, t) || t('jobs.checkPreparing') });
    case 'passed': return check.testCount != null ? t('jobs.checkPassedTests', { count: check.testCount }) : t('jobs.checkPassed');
    case 'failed': return t('jobs.checkFailed');
    case 'interrupted': return t('jobs.checkInterrupted');
    default: return t('jobs.unknown');
  }
}

export function JobRecovery({ job, compact = false, workMode }: {
  job: BackgroundJob; compact?: boolean; workMode?: SessionWorkMode;
}) {
  const { t } = useI18n();
  const [guidance, setGuidance] = useState('');
  const feedback = useJobRecoveryActions(state => state[job.jobId ?? '']);
  const sessionId = useAppStore(state => state.activeSessionId);
  const activeWorkMode = useAppStore(state => state.activeWorkMode);
  const effectiveWorkMode = workMode ?? activeWorkMode;
  const coordinatorHandled = isCoordinatorHandledFailure(job, effectiveWorkMode);
  const connected = useAppStore(state => state.connection?.status === 'ready');
  const check = currentCandidateCheck(job);
  const used = jobCounter(job.manualRetryCount);
  const limit = jobCounter(job.maxManualRetries);
  const remaining = limit !== undefined && used !== undefined ? Math.max(0, limit - used) : undefined;
  const ready = connected && sessionId === job.sessionId && job.attempt != null && !feedback?.pending;
  const canRetry = !coordinatorHandled && ready && remaining !== undefined && remaining > 0 && job.failure?.retryable !== false &&
    check?.status !== 'working' && !(feedback?.action === 'retry' && feedback.accepted && feedback.attempt === jobCounter(job.attempt));
  const canCheck = !coordinatorHandled && ready && check?.status !== 'working' && check?.status !== 'passed';
  const buttonClass = 'shrink-0 whitespace-nowrap rounded border border-indigo-500/40 bg-indigo-500/10 px-2 py-1 text-[11px] text-indigo-200 hover:bg-indigo-500/20 disabled:opacity-50';
  if (!hasWorkerRecovery(job)) return null;

  const checkButton = !coordinatorHandled && hasCandidate(job) && (
    <button type="button" disabled={!canCheck} className={buttonClass} onClick={() => void runJobRecoveryAction(job, 'check')}>
      {t('jobs.checkCommit')}
    </button>
  );
  if (compact) return checkButton || null;

  const message = job.a2aTask?.status?.message?.parts?.map(part => part.text).filter(Boolean).join(' ');
  return (
    <div className="space-y-1.5 break-words text-[11px] text-slate-300">
      <div>
        {t('jobs.latestAttempt', { number: Number(job.attempt) + 1 })}
        {remaining !== undefined && <> · {t('jobs.retryUsage', { used: job.manualRetryCount!, total: job.maxManualRetries! })}</>}
      </div>
      {coordinatorHandled && (
        <p className="rounded border border-indigo-500/30 bg-indigo-950/30 px-2 py-1.5 text-indigo-200">
          {t('jobs.coordinatorHandledNotice')}
        </p>
      )}
      {!coordinatorHandled && job.status === 'Failed' && remaining !== undefined && remaining > 0 && job.failure?.retryable !== false && (
        <form className="flex flex-wrap items-center gap-1.5" onSubmit={event => {
          event.preventDefault();
          if (canRetry) void runJobRecoveryAction(job, 'retry', guidance);
        }}>
          <input value={guidance} onChange={event => setGuidance(event.target.value)}
            aria-label={t('jobs.retryGuidance')} placeholder={t('jobs.retryGuidance')}
            className="min-w-28 flex-1 rounded border border-slate-700 bg-slate-950/60 px-2 py-1 text-slate-200" />
          <button type="submit" disabled={!canRetry} className={buttonClass}>
            {t('jobs.retryRemaining', { count: remaining })}
          </button>
        </form>
      )}
      {hasCandidate(job) && (
        <div className="space-y-1">
          <div className="flex flex-wrap items-center gap-2">
            <span>{t('jobs.candidateCommit')} <code title={job.candidateCommit!}>{job.candidateCommit!.slice(0, 12)}</code></span>
            {checkButton}
          </div>
          {check && <div role="status" className="space-y-0.5">
            <div>{candidateCheckLabel(check, t)}
              {check.status !== 'passed' && check.testCount != null && <> · {t('jobs.checkTests', { count: check.testCount })}</>}
            </div>
            {check.stages?.map(stage => (
              <span key={stage.name} className="mr-2 inline-block">{stageLabel(stage.name, t)} · {stage.passed ? t('jobs.stagePassed') : t('jobs.stageFailed')}
                {stage.exitCode != null && <> ({t('jobs.exitCode', { code: stage.exitCode })})</>}
              </span>
            ))}
            {check.reason && <p>{Object.hasOwn(checkReasons, check.reason)
              ? t(checkReasons[check.reason as keyof typeof checkReasons])
              : t('jobs.otherCheckError', { reason: check.reason })}</p>}
          </div>}
        </div>
      )}
      {feedback?.error && <p role="alert" className="text-rose-300">{feedback.error}</p>}
      {feedback?.pending && <p role="status">{t('jobs.submitting')}</p>}
      {job.a2aTask?.id && <details>
        <summary className="cursor-pointer text-slate-400">{t('jobs.workerReceipt')}</summary>
        <div className="break-all">{job.a2aTask.id} · {job.a2aTask.status?.state}</div>
        {message && <p className="whitespace-pre-wrap">{message}</p>}
      </details>}
    </div>
  );
}
