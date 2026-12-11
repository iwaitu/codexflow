import { create } from 'zustand';
import { ApiError, apiClient, jobCounter, type BackgroundJob, type SessionWorkMode } from '../lib/apiClient';
import { translate } from '../lib/i18n';
import { usePreferencesStore } from './usePreferencesStore';
import { useAppStore } from './useAppStore';

type Action = 'retry' | 'check';
type ActionState = {
  action: Action;
  attempt: number;
  guidance: string;
  requestId: string;
  pending: boolean;
  error?: string;
  accepted?: boolean;
};

// Both the transcript and the jobs panel refer to the same operation on this session's job.
export const useJobRecoveryActions = create<Record<string, ActionState>>(() => ({}));
useAppStore.subscribe((current, previous) => {
  if (current.sessionGeneration !== previous.sessionGeneration ||
      current.connectionGeneration !== previous.connectionGeneration) {
    useJobRecoveryActions.setState({}, true);
  }
});

export function hasWorkerRecovery(job: BackgroundJob) {
  // Non-worker jobs receive the numeric DTO defaults but no worker task or retry budget.
  return jobCounter(job.attempt) !== undefined && (Boolean(job.a2aTask) || (jobCounter(job.maxManualRetries) ?? 0) > 0);
}

export function currentCandidateCheck(job: BackgroundJob) {
  const check = job.candidateCheck;
  const attempt = jobCounter(job.attempt);
  return check && attempt !== undefined && jobCounter(check.attempt) === attempt && check.commit === job.candidateCommit ? check : undefined;
}

export function hasCandidate(job: BackgroundJob) {
  return job.jobType === 'ForgeWorker' && (job.status === 'Failed' || job.status === 'FailedRecoveryNeeded') &&
    typeof job.candidateCommit === 'string' && /^(?:[a-f\d]{40}|[a-f\d]{64})$/i.test(job.candidateCommit);
}

const TRANSIENT_FAILURE_CODES = new Set([
  'provider_transport_failed',
  'transient_provider_failure',
  'transport_failure',
]);

const WORKER_JOB_TYPES = new Set(['ForgeWorker', 'ExploreWorker', 'PlanWorker', 'VerifyWorker']);

export function hasDetailedFailureInfo(job: BackgroundJob): boolean {
  const failure = job.failure;
  if (!failure) return false;
  const code = failure.code?.trim().toLowerCase() ?? '';
  if (failure.remedy === 'retry_as_is' || (code && TRANSIENT_FAILURE_CODES.has(code))) {
    return false;
  }
  return Boolean(
    failure.message?.trim() ||
    (failure.evidence && failure.evidence.length > 0) ||
    code,
  );
}

export function isCoordinatorHandledFailure(
  job: BackgroundJob,
  workMode: SessionWorkMode = 'Development',
): boolean {
  if (workMode !== 'Development') return false;
  if (!job.jobType || !WORKER_JOB_TYPES.has(job.jobType)) return false;
  if (job.status !== 'Failed' && job.status !== 'FailedRecoveryNeeded') return false;
  return hasDetailedFailureInfo(job);
}

export async function runJobRecoveryAction(job: BackgroundJob, action: Action, guidance = '') {
  const store = useAppStore.getState();
  const { connection, activeSessionId, sessionGeneration, connectionGeneration } = store;
  const jobId = job.jobId;
  const attempt = jobCounter(job.attempt);
  if (!jobId || attempt === undefined || !activeSessionId || job.sessionId !== activeSessionId ||
      connection?.status !== 'ready' || !connection.baseUrl || !connection.accessToken) return;
  const current = store.jobs.find(item => item.jobId === jobId);
  if (!current || jobCounter(current.attempt) !== attempt || current.status !== job.status || current.candidateCommit !== job.candidateCommit) {
    await store.refreshJobs().catch(() => undefined);
    return;
  }
  const prior = useJobRecoveryActions.getState()[jobId];
  if (prior?.pending || (action === 'retry' && prior?.action === 'retry' && prior.accepted && prior.attempt === attempt)) return;
  const check = currentCandidateCheck(current);
  if (check?.status === 'working') return;
  if (action === 'check' && (!hasCandidate(current) || check?.status === 'passed' ||
      check?.operationId !== currentCandidateCheck(job)?.operationId)) return;
  const used = jobCounter(current.manualRetryCount);
  const limit = jobCounter(current.maxManualRetries);
  if (action === 'retry' && (job.status !== 'Failed' || current.failure?.retryable === false ||
      used === undefined || limit === undefined || used >= limit)) return;

  const text = guidance.trim();
  // Re-sending an unacknowledged retry with the same input uses its original idempotency key.
  const requestId = prior?.action === action && prior.attempt === attempt && prior.guidance === text
    ? prior.requestId : crypto.randomUUID();
  const request: ActionState = { action, attempt, guidance: text, requestId, pending: true };
  useJobRecoveryActions.setState({ [jobId]: request });
  const auth = { baseUrl: connection.baseUrl, accessToken: connection.accessToken };
  let error: string | undefined;
  let accepted = false;
  const stillHere = () => {
    const now = useAppStore.getState();
    return now.sessionGeneration === sessionGeneration && now.connectionGeneration === connectionGeneration;
  };
  try {
    if (action === 'retry') {
      await apiClient.retryJob(auth, jobId, { expectedAttempt: attempt, requestId, guidance: text || undefined });
    } else {
      await apiClient.checkCandidate(auth, {
        sessionId: activeSessionId, jobId, expectedAttempt: attempt, expectedCommit: job.candidateCommit!,
        ...(check?.operationId && (check.status === 'failed' || check.status === 'interrupted')
          ? { expectedOperationId: check.operationId } : {}),
      });
    }
    accepted = true;
  } catch (err) {
    error = action === 'check' && err instanceof ApiError && err.status === 409
      ? translate(usePreferencesStore.getState().language, 'jobs.candidateConflict')
      : err instanceof Error ? err.message : String(err);
  }
  if (!stillHere()) return;
  try {
    // GET is authoritative, including when a stale request was refused or its POST response was lost.
    await store.refreshJobs();
  } catch (err) {
    error ??= err instanceof Error ? err.message : String(err);
  }
  if (stillHere()) useJobRecoveryActions.setState({ [jobId]: { ...request, pending: false, error, accepted } });
}
