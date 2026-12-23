export const swarmToolName = 'swarm_delegate';

type SwarmState = 'running' | 'completed' | 'failed' | 'cancelled';

export interface SwarmProgress {
  batchId: string;
  seq: number;
  items: { label: string; state: SwarmState }[];
}

function parseJson(text: unknown): unknown {
  if (typeof text !== 'string') return null;
  try {
    return JSON.parse(text);
  } catch {
    return null;
  }
}

function record(value: unknown): value is Record<string, unknown> {
  return value !== null && typeof value === 'object' && !Array.isArray(value);
}

export function parseSwarmOutput(tool: unknown, batchId: unknown, stdout: unknown): SwarmProgress | undefined {
  if (tool !== swarmToolName || typeof batchId !== 'string' || !/^swarm:[a-f\d]{32}$/i.test(batchId)) return;
  const data = parseJson(stdout);
  if (!record(data) || data.kind !== 'swarm_progress' || data.version !== 1 ||
      typeof data.seq !== 'number' || !Number.isSafeInteger(data.seq) || data.seq < 1 ||
      !Array.isArray(data.items) || data.items.length < 1 || data.items.length > 4) return;

  const items: SwarmProgress['items'] = [];
  for (const item of data.items) {
    if (!record(item) || typeof item.label !== 'string' || item.label.length > 36 || /[\r\n]/.test(item.label)) return;
    const state = item.state;
    if (state !== 'running' && state !== 'completed' && state !== 'failed' && state !== 'cancelled') return;
    items.push({ label: item.label, state });
  }
  return { batchId, seq: data.seq, items };
}

// Old histories can lack progress snapshots. Only complete, well-formed A2A replies establish an outcome.
function legacySwarmResult(result: Record<string, unknown>): SwarmProgress | undefined {
  if ((result.ToolName ?? result.toolName) !== swarmToolName ||
      (result.Truncated ?? result.truncated) || (result.Success ?? result.success) !== true) return;
  const replies = parseJson(result.Result ?? result.result);
  if (!Array.isArray(replies) || replies.length < 1 || replies.length > 4) return;
  const items: SwarmProgress['items'] = [];
  const ids = new Set<string>();
  for (const reply of replies) {
    const task = reply?.result?.task;
    if (reply?.jsonrpc !== '2.0' || typeof task?.id !== 'string' || !task.id || ids.has(task.id)) return;
    const state = task.status?.state;
    if (state !== 'TASK_STATE_COMPLETED' && state !== 'TASK_STATE_FAILED') return;
    ids.add(task.id);
    items.push({ label: '', state: state === 'TASK_STATE_COMPLETED' ? 'completed' : 'failed' });
  }
  return { batchId: `legacy:${[...ids][0]}`, seq: 1, items };
}

export function readSwarmHistory(raw: string | null | undefined): SwarmProgress | undefined {
  const history = parseJson(raw);
  if (!record(history)) return;
  let latest: SwarmProgress | undefined;
  for (const o of Array.isArray(history.outputs) ? history.outputs : []) {
    if (!record(o)) continue;
    const next = parseSwarmOutput(o.Tool ?? o.tool, o.CommandTaskId ?? o.commandTaskId, o.Stdout ?? o.stdout);
    if (next && (!latest || (next.batchId === latest.batchId && next.seq > latest.seq))) latest = next;
  }
  if (latest) return latest;
  for (const r of Array.isArray(history.results) ? history.results : []) {
    const result = record(r) ? legacySwarmResult(r) : undefined;
    if (result) return result;
  }
}

export function endSwarmProgress(progress: SwarmProgress | undefined): SwarmProgress | undefined {
  if (!progress?.items.some((item) => item.state === 'running')) return progress;
  return { ...progress, items: progress.items.map((item) =>
    item.state === 'running' ? { ...item, state: 'cancelled' } : item) };
}
