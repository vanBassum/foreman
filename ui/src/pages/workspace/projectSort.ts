import type { Project, Session } from "./model"

/** How the sidebar orders the projects: by name, or the latest session activity first. */
export type ProjectSort = "name" | "activity"

export const PROJECT_SORTS: readonly ProjectSort[] = ["name", "activity"]

export function isProjectSort(value: unknown): value is ProjectSort {
  return PROJECT_SORTS.includes(value as ProjectSort)
}

/** A–Z, ignoring case and accents; equal names by id, so the order never jumps. */
export function byName(a: Project, b: Project): number {
  return (
    a.name.localeCompare(b.name, undefined, { sensitivity: "base" }) ||
    (a.id < b.id ? -1 : a.id > b.id ? 1 : 0)
  )
}

/**
 * Each project's latest session activity (updatedAt), over all its sessions:
 * not only the ones the sidebar shows unfolded.
 */
export function latestActivity(sessions: Session[]): Map<string, number> {
  const latest = new Map<string, number>()
  for (const s of sessions) {
    const t = Date.parse(s.updatedAt)
    if (Number.isNaN(t)) continue
    if (t > (latest.get(s.projectId) ?? -Infinity)) latest.set(s.projectId, t)
  }
  return latest
}

/** The projects in the chosen order; projects without sessions come last under "activity". */
export function sortProjects(
  projects: Project[],
  sessions: Session[],
  sort: ProjectSort
): Project[] {
  if (sort === "name") return [...projects].sort(byName)
  const latest = latestActivity(sessions)
  return [...projects].sort((a, b) => {
    const ta = latest.get(a.id)
    const tb = latest.get(b.id)
    if (ta !== tb) {
      if (ta === undefined) return 1
      if (tb === undefined) return -1
      return tb - ta
    }
    return byName(a, b)
  })
}
