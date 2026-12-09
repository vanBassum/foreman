import type { Project, Session } from "./model"
// With their extension, so Node runs this in the tests (tests/flatSessions.test.ts).
import { byName } from "./projectSort.ts"
import { byRecentActivity } from "./sessionList.ts"

/** How the sidebar shows the sessions: folded under their projects, or one flat list. */
export type SidebarView = "tree" | "list"

export const SIDEBAR_VIEWS: readonly SidebarView[] = ["tree", "list"]

export function isSidebarView(value: unknown): value is SidebarView {
  return SIDEBAR_VIEWS.includes(value as SidebarView)
}

/** How the flat list orders the sessions: by project then title, or the latest activity first. */
export type SessionSort = "project" | "activity"

export const SESSION_SORTS: readonly SessionSort[] = ["project", "activity"]

export function isSessionSort(value: unknown): value is SessionSort {
  return SESSION_SORTS.includes(value as SessionSort)
}

/** A row of the flat list: a session with the project it belongs to. */
export interface FlatSession {
  project: Project
  session: Session
}

/** A–Z by title, ignoring case and accents; equal titles by id, so the order never jumps. */
function byTitle(a: Session, b: Session): number {
  return (
    a.title.localeCompare(b.title, undefined, { sensitivity: "base" }) ||
    (a.id < b.id ? -1 : a.id > b.id ? 1 : 0)
  )
}

/**
 * Every session the tree could show, as one list in the chosen order.
 * Sessions of a project not (or no longer) in the list are left out, as in the tree.
 */
export function flattenSessions(
  projects: Project[],
  sessions: Session[],
  sort: SessionSort
): FlatSession[] {
  const byId = new Map(projects.map((p) => [p.id, p]))
  const rows: FlatSession[] = []
  for (const session of sessions) {
    const project = byId.get(session.projectId)
    if (project) rows.push({ project, session })
  }
  return rows.sort(
    sort === "project"
      ? (a, b) => byName(a.project, b.project) || byTitle(a.session, b.session)
      : (a, b) => byRecentActivity(a.session, b.session)
  )
}
