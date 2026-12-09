import assert from "node:assert/strict"
import { test } from "node:test"

import type { Project, Session } from "../src/pages/workspace/model.ts"
import {
  isProjectSort,
  latestActivity,
  sortProjects,
} from "../src/pages/workspace/projectSort.ts"

const project = (id: string, name: string) => ({ id, name }) as Project
const session = (projectId: string, updatedAt: string) =>
  ({ id: `${projectId}-${updatedAt}`, projectId, updatedAt }) as Session

const ids = (list: Project[]) => list.map((p) => p.id)

const projects = [
  project("p1", "beta"),
  project("p2", "Alpha"),
  project("p3", "gamma"),
  project("p4", "alpha"),
  project("p5", "Delta"),
]

test("no projects", () => {
  assert.deepEqual(sortProjects([], [], "name"), [])
  assert.deepEqual(sortProjects([], [], "activity"), [])
})

test("name: A–Z, ignoring case; equal names by id", () => {
  assert.deepEqual(ids(sortProjects(projects, [], "name")), [
    "p2",
    "p4",
    "p1",
    "p5",
    "p3",
  ])
})

test("name: ignores sessions", () => {
  const sessions = [session("p3", "2026-12-01T00:00:00Z")]
  assert.deepEqual(ids(sortProjects(projects, sessions, "name"))[0], "p2")
})

test("activity: latest session first, over all of a project's sessions", () => {
  const sessions = [
    // p1 has many old sessions and one recent: the recent one counts.
    session("p1", "2026-01-01T00:00:00Z"),
    session("p1", "2026-01-02T00:00:00Z"),
    session("p1", "2026-01-03T00:00:00Z"),
    session("p1", "2026-01-04T00:00:00Z"),
    session("p1", "2026-01-05T00:00:00Z"),
    session("p1", "2026-01-06T00:00:00Z"),
    session("p1", "2026-12-08T00:00:00Z"),
    session("p3", "2026-12-07T00:00:00Z"),
    session("p5", "2026-12-09T00:00:00Z"),
  ]
  assert.deepEqual(ids(sortProjects(projects, sessions, "activity")), [
    "p5",
    "p1",
    "p3",
    // Without sessions: last, A–Z.
    "p2",
    "p4",
  ])
})

test("activity: projects without sessions last, alphabetically", () => {
  assert.deepEqual(
    ids(sortProjects(projects, [], "activity")),
    ids(sortProjects(projects, [], "name"))
  )
})

test("activity: equal times by name", () => {
  const t = "2026-12-01T00:00:00Z"
  const sessions = [session("p3", t), session("p1", t), session("p5", t)]
  assert.deepEqual(ids(sortProjects(projects, sessions, "activity")), [
    "p1",
    "p5",
    "p3",
    "p2",
    "p4",
  ])
})

test("activity: invalid dates count as no activity", () => {
  const sessions = [
    session("p3", "nonsense"),
    session("p1", "2026-01-01T00:00:00Z"),
  ]
  assert.deepEqual(latestActivity(sessions).has("p3"), false)
  assert.deepEqual(ids(sortProjects(projects, sessions, "activity"))[0], "p1")
})

test("input is not mutated", () => {
  const input = [...projects]
  sortProjects(input, [], "name")
  sortProjects(input, [session("p3", "2026-01-01T00:00:00Z")], "activity")
  assert.deepEqual(ids(input), ids(projects))
})

test("stored preference is validated", () => {
  assert.equal(isProjectSort("name"), true)
  assert.equal(isProjectSort("activity"), true)
  assert.equal(isProjectSort(null), false)
  assert.equal(isProjectSort("bogus"), false)
})
