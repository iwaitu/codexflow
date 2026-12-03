import type { UiToolCall } from './sessionRecovery';

export const jobLinksTool = 'background_jobs';
const jobIdPattern = /^[0-7][0-9A-HJKMNP-TV-Z]{25}$/;
const batchIdPattern = /^jobs:[0-9a-f]{32}$/;

interface JobLinks {
  batchId: string;
  ids: string[];
}

function parseJson(text: string): unknown {
  try {
    return JSON.parse(text);
  } catch {
    return null;
  }
}

export function parseJobLinks(tool: unknown, batchId: unknown, stdout: unknown): JobLinks | undefined {
  if (tool !== jobLinksTool || typeof batchId !== 'string' || !batchIdPattern.test(batchId) ||
      typeof stdout !== 'string' || stdout.length > 1024) return;
  const ids = parseJson(stdout);
  if (!Array.isArray(ids) || ids.length < 1 || ids.length > 32 ||
      !ids.every((id): id is string => typeof id === 'string' && jobIdPattern.test(id))) return;
  return { batchId, ids: [...new Set(ids)] };
}

// A turn has one dispatch scope. Its snapshots only append confirmed IDs in creation order.
function extendsLinks(current: string[], next: string[]): boolean {
  return next.length > current.length && current.every((id, i) => id === next[i]);
}

export function mergeJobLinks(tools: UiToolCall[], links: JobLinks): UiToolCall[] {
  const current = tools.find((tool) => tool.jobIds);
  if (current?.jobIds) {
    if (current.key !== links.batchId || !extendsLinks(current.jobIds, links.ids)) return tools;
    return tools.map((tool) => tool === current ? { ...tool, jobIds: links.ids } : tool);
  }
  return [...tools, {
    key: links.batchId, name: jobLinksTool, callId: null, status: 'completed', jobIds: links.ids,
    outputStdout: '', outputStderr: '', outputTruncated: false, suppressedLines: 0,
  }];
}

export function readJobLinks(history: string | null | undefined): string[] | undefined {
  if (!history?.includes(jobLinksTool)) return;
  const data = parseJson(history);
  if (!data || typeof data !== 'object' || !('outputs' in data) || !Array.isArray(data.outputs)) return;
  let latest: JobLinks | undefined;
  for (const output of data.outputs) {
    if (!output || typeof output !== 'object') continue;
    const next = parseJobLinks(output.Tool ?? output.tool, output.CommandTaskId ?? output.commandTaskId, output.Stdout ?? output.stdout);
    if (next && (!latest || (latest.batchId === next.batchId && extendsLinks(latest.ids, next.ids)))) latest = next;
  }
  return latest?.ids;
}
