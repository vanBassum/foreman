import { useEffect, useState } from "react"
import { useQuery } from "@tanstack/react-query"

import { apiFetch } from "@/lib/api"

/* -------------------------------------------------------------------------- */
/*  The Claude subscription usage of the user's own workers, in the shapes    */
/*  the API sends (api/Foreman.Api/Workers/WorkerUsage.cs). Each worker's     */
/*  daemon reads it from Claude Code: /usage and what comes with the turns.  */
/*  It is the user's own account, so the API gives it to them alone.          */
/* -------------------------------------------------------------------------- */

/**
 * One limit: `session` (the five hours), `weekly_all`, `weekly_scoped` (one
 * model's week), or another kind Claude Code names. `percent`: used, 0 to 100,
 * as Claude Code said it at `observedAt`.
 */
export interface UsageWindow {
  kind: string
  model: string | null
  percent: number
  resetsAt: string | null
  severity: string | null
  observedAt: string
}

/** Why the worker's last /usage gave no limits. */
export type UsageProblem = "no_report" | "no_limits" | "not_local" | "failed"

export interface UsageReport {
  windows: UsageWindow[]
  /** When the daemon last asked /usage. */
  checkedAt: string | null
  problem: UsageProblem | string | null
  /** Whether usage beyond the plan is on, when known. */
  extraUsage: boolean | null
  /** When the daemon last sent it. */
  reportedAt: string
}

export interface WorkerUsage {
  workerId: string
  workerName: string
  online: boolean
  /** Null: the worker's daemon has reported none (yet). */
  usage: UsageReport | null
}

export const USAGE_KEY = ["usage"] as const
const USAGE_POLL_MS = 30_000

export function useUsage() {
  return useQuery({
    queryKey: USAGE_KEY,
    queryFn: ({ signal }) =>
      apiFetch<WorkerUsage[]>("/api/workers/usage", { signal }),
    refetchInterval: USAGE_POLL_MS,
  })
}

/** The time, again every half minute: for "updated 3 min ago" and resets that pass. */
export function useNow(intervalMs = 30_000): number {
  const [now, setNow] = useState(() => Date.now())
  useEffect(() => {
    const timer = setInterval(() => setNow(Date.now()), intervalMs)
    return () => clearInterval(timer)
  }, [intervalMs])
  return now
}

/** A reading this old is shown, but marked as stale: the worker checks every 15 minutes. */
export const STALE_AFTER_MS = 30 * 60_000

/**
 * - `current`: as last read, and recent.
 * - `stale`: as last read, but that was a while ago.
 * - `reset`: the window started over since it was read: what is used now is not known.
 */
export type WindowState = "current" | "stale" | "reset"

export function windowState(window: UsageWindow, now: number): WindowState {
  if (window.resetsAt && Date.parse(window.resetsAt) <= now) return "reset"
  if (now - Date.parse(window.observedAt) > STALE_AFTER_MS) return "stale"
  return "current"
}

/** How long a window of each kind lasts; kinds not known here have no pace. */
const WINDOW_MS: Record<string, number> = {
  session: 5 * 60 * 60_000,
  weekly_all: 7 * 24 * 60 * 60_000,
  weekly_scoped: 7 * 24 * 60 * 60_000,
}

/**
 * Where the usage would be now, 0 to 100, had the limit been spent evenly
 * over the window: the share of the window gone by. Null when its length or
 * its reset is not known, or it has started over since it was read.
 */
export function pace(window: UsageWindow, now: number): number | null {
  const length = WINDOW_MS[window.kind]
  if (!length || !window.resetsAt) return null
  const left = Date.parse(window.resetsAt) - now
  if (left <= 0) return null
  return Math.min(100, Math.max(0, (1 - left / length) * 100))
}

export type Level = "normal" | "warning" | "critical"

/** How close to the limit: Claude Code's severity where it gave one, else the percentage. */
export function level(window: UsageWindow): Level {
  if (window.severity === "critical" || window.percent >= 90) return "critical"
  if (window.severity === "warning" || window.percent >= 75) return "warning"
  return "normal"
}

/**
 * The window closest to its limit of one worker, among those still known:
 * what the indicator shows. Never a sum: each limit is its own.
 */
export function tightest(
  report: UsageReport | null,
  now: number
): UsageWindow | null {
  const known = (report?.windows ?? []).filter(
    (w) => windowState(w, now) !== "reset"
  )
  return known.reduce<UsageWindow | null>(
    (top, w) => (top === null || w.percent > top.percent ? w : top),
    null
  )
}

/** When the newest of its windows was read: the report's "last updated". */
export function lastUpdated(report: UsageReport | null): string | null {
  const times = (report?.windows ?? []).map((w) => Date.parse(w.observedAt))
  return times.length ? new Date(Math.max(...times)).toISOString() : null
}

/** Session first, then the week of all models, then the models' own weeks, then kinds not known here. */
export function ordered(windows: UsageWindow[]): UsageWindow[] {
  const kinds = ["session", "weekly_all", "weekly_scoped"]
  const rank = (kind: string) =>
    kinds.includes(kind) ? kinds.indexOf(kind) : kinds.length
  return [...windows].sort(
    (a, b) =>
      rank(a.kind) - rank(b.kind) ||
      (a.model ?? a.kind).localeCompare(b.model ?? b.kind)
  )
}
