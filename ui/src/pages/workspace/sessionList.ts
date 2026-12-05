import type { Session } from "./model"

/** How many of a project's sessions the sidebar shows before folding the rest. */
export const RECENT_SESSIONS = 5

function activityOf(session: Session): number {
  const t = Date.parse(session.updatedAt)
  return Number.isNaN(t) ? 0 : t
}

/** Most recent activity first; equal times by creation, then id, so the order never jumps. */
export function byRecentActivity(a: Session, b: Session): number {
  return (
    activityOf(b) - activityOf(a) ||
    Date.parse(b.createdAt) - Date.parse(a.createdAt) ||
    (a.id < b.id ? -1 : a.id > b.id ? 1 : 0)
  )
}

/** The sessions sorted by recent activity, split into the ones always shown and the folded rest. */
export function splitRecent(
  sessions: Session[],
  limit: number = RECENT_SESSIONS
): { recent: Session[]; older: Session[] } {
  const sorted = [...sessions].sort(byRecentActivity)
  return { recent: sorted.slice(0, limit), older: sorted.slice(limit) }
}
