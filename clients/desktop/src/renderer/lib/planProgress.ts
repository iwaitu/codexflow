import type { BackgroundJob, SessionPlan } from './apiClient';

export function planTaskStatuses(sessionId: string, plan: SessionPlan, jobs: readonly BackgroundJob[]) {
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
  return executionStatusByTask;
}
