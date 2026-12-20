// HTTP client for the ClaudeCity in-game mod.
export const GAME_URL = process.env.CLAUDECITY_URL ?? "http://127.0.0.1:8650";

export class GameError extends Error {
  constructor(message: string, public status: number, public details?: unknown) { super(message); }
}

export async function call(method: "GET" | "POST", path: string, args: Record<string, unknown> = {}, timeoutMs = 300_000): Promise<unknown> {
  const clean: Record<string, unknown> = {};
  for (const [k, v] of Object.entries(args)) if (v !== undefined && v !== null) clean[k] = v;
  let url = GAME_URL + path;
  const init: RequestInit = { method, headers: { "content-type": "application/json" }, signal: AbortSignal.timeout(timeoutMs + 5_000) };
  if (method === "GET") {
    const qs = new URLSearchParams();
    for (const [k, v] of Object.entries(clean)) qs.set(k, typeof v === "object" ? JSON.stringify(v) : String(v));
    const s = qs.toString(); if (s) url += "?" + s;
  } else {
    init.body = JSON.stringify({ ...clean, timeoutMs });
  }
  let res: Response;
  try { res = await fetch(url, init); }
  catch (e) {
    throw new GameError(`Cannot reach the ClaudeCity mod at ${GAME_URL}. Is Cities: Skylines II running with a city loaded and the ClaudeCity mod enabled? (${(e as Error).message})`, 0);
  }
  const text = await res.text();
  let body: any; try { body = text ? JSON.parse(text) : {}; } catch { body = { raw: text }; }
  if (!res.ok) throw new GameError(body?.error ?? `HTTP ${res.status}`, res.status, body?.details);
  return body;
}

/**
 * Long actions: start with async=true and wait at most ~40 s per MCP call (the remote bridge drops calls after 60 s).
 * Returns the action result when it finishes in time, otherwise {status:"running", job} to continue with job_status.
 */
export async function callAction(path: string, args: Record<string, unknown> = {}, timeoutMs = 600_000): Promise<unknown> {
  const r: any = await call("POST", path, { ...args, async: true, waitMs: 38_000 }, timeoutMs);
  if (r && r.status === "running" && r.job) {
    return { status: "running", job: r.job, path, note: "Still running in the game (it keeps going). Call job_status with this job id to wait for the result." };
  }
  return r;
}

export async function jobStatus(id: string, waitMs = 40_000): Promise<unknown> {
  const r: any = await call("GET", "/job", { id, waitMs }, waitMs + 5_000);
  if (r?.status === "failed") throw new GameError(r?.result?.error ?? "action failed", r?.httpStatus ?? 500, r?.result?.details);
  if (r?.status === "done") return r.result;
  return r;
}
