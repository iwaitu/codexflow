import type { UpdateModelSettingsPayload } from '@shared/ipc';

export interface ModelSettingsFormInput {
  apiUrl: string;
  apiMode: string;
  model: string;
  temperature?: string;
  topP?: string;
  apiKey: string;
  supportsMultimodal?: boolean;
}

export type ParseModelSettingsResult =
  | {
      ok: true;
      payload: UpdateModelSettingsPayload;
      hasAnyChange: boolean;
    }
  | {
      ok: false;
      error: string;
    };

function parseOptionalBoundedFloat(raw: string | undefined, min: number, max: number, label: string): {
  ok: true;
  value: number | undefined;
} | {
  ok: false;
  error: string;
} {
  const trimmed = raw?.trim() ?? '';
  if (!trimmed) {
    return { ok: true, value: undefined };
  }
  if (!/^-?\d+(?:\.\d+)?$/.test(trimmed)) {
    return { ok: false, error: `${label} 必须是 ${min} 到 ${max} 之间的数字。` };
  }
  const value = Number(trimmed);
  if (!Number.isFinite(value) || value < min || value > max) {
    return { ok: false, error: `${label} 必须在 ${min} 到 ${max} 之间。` };
  }
  return { ok: true, value };
}

/**
 * Validates and normalizes model settings fields shared between the onboarding wizard and settings modal.
 */
export function parseModelSettingsInput(input: ModelSettingsFormInput): ParseModelSettingsResult {
  const parsedTemp = parseOptionalBoundedFloat(input.temperature, 0, 2, 'Temperature');
  if (!parsedTemp.ok) {
    return parsedTemp;
  }

  const parsedTopP = parseOptionalBoundedFloat(input.topP, 0, 1, 'TopP');
  if (!parsedTopP.ok) {
    return parsedTopP;
  }

  const apiUrl = input.apiUrl.trim() || undefined;
  const model = input.model.trim() || undefined;
  const apiKey = input.apiKey.trim() || undefined;
  const payload: UpdateModelSettingsPayload = {
    apiUrl,
    apiMode: input.apiMode,
    model,
    temperature: parsedTemp.value,
    topP: parsedTopP.value,
    apiKey,
    ...(input.supportsMultimodal !== undefined ? { supportsMultimodal: input.supportsMultimodal } : {}),
  };

  const hasAnyChange = Boolean(
    apiUrl ||
      model ||
      apiKey ||
      parsedTemp.value !== undefined ||
      parsedTopP.value !== undefined ||
      input.supportsMultimodal !== undefined,
  );

  return { ok: true, payload, hasAnyChange };
}
