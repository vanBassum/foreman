import assert from "node:assert/strict"
import { test } from "node:test"

import type { Project, Session } from "../src/pages/workspace/model.ts"
import {
  flattenSessions,
  isSessionSort,
  isSidebarView,
} from "../src/pages/workspace/flatSessions.ts"

const project = (id: string, name: string) => ({ id, name }) as Project
const session = (
  id: string,
  projectId: string,
  title: string,
  updatedAt: string
) =>
  ({
    id,
    projectId,
    title,
    updatedAt,
    createdAt: "2026-01-01T00:00:00Z",
  }) as Session

const ids = (rows: { session: Session }[]) => rows.map((r) => r.session.id)

const projects = [
  project("p1", "beta"),
  project("p2", "Alpha"),
  project("p3", "gamma"),
]

const sessions = [
  session("s1", "p1", "zeta", "2026-12-01T00:00:00Z"),
  session("s2", "p1", "Eta", "2026-12-09T00:00:00Z"),
  session("s3", "p2", "theta", "2026-12-05T00:00:00Z"),
  session("s4", "p3", "iota", "2026-12-08T00:00:00Z"),
  session("s5", "p2", "Kappa", "2026-11-01T00:00:00Z"),
]

test("no sessions", () => {
  assert.deepEqual(flattenSessions(projects, [], "project"), [])
  assert.deepEqual(flattenSessions([], sessions, "activity"), [])
})

test("project: projects A–Z, then sessions A–Z within each, ignoring case", () => {
  assert.deepEqual(ids(flattenSessions(projects, sessions, "project")), [
    "s5", // Alpha / Kappa
    "s3", // Alpha / theta
    "s2", // beta / Eta
    "s1", // beta / zeta
    "s4", // gamma / iota
  ])
})

test("project: equal titles by id", () => {
  const twins = [
    session("b", "p1", "same", "2026-12-01T00:00:00Z"),
    session("a", "p1", "Same", "2026-12-02T00:00:00Z"),
  ]
  assert.deepEqual(ids(flattenSessions(projects, twins, "project")), ["a", "b"])
})

test("activity: latest first over all projects, not grouped", () => {
  assert.deepEqual(ids(flattenSessions(projects, sessions, "activity")), [
    "s2",
    "s4",
    "s3",
    "s1",
    "s5",
  ])
})

test("each row carries its project", () => {
  const rows = flattenSessions(projects, sessions, "project")
  for (const { project, session } of rows)
    assert.equal(project.id, session.projectId)
})

test("sessions of an unknown project are left out", () => {
  const orphan = session("s9", "gone", "orphan", "2026-12-10T00:00:00Z")
  assert.deepEqual(
    ids(flattenSessions(projects, [...sessions, orphan], "activity")).includes(
      "s9"
    ),
    false
  )
})

test("input is not mutated", () => {
  const input = [...sessions]
  flattenSessions(projects, input, "project")
  flattenSessions(projects, input, "activity")
  assert.deepEqual(
    input.map((s) => s.id),
    sessions.map((s) => s.id)
  )
})

test("stored preferences are validated", () => {
  assert.equal(isSidebarView("tree"), true)
  assert.equal(isSidebarView("list"), true)
  assert.equal(isSidebarView("grid"), false)
  assert.equal(isSidebarView(null), false)
  assert.equal(isSessionSort("project"), true)
  assert.equal(isSessionSort("activity"), true)
  assert.equal(isSessionSort("name"), false)
  assert.equal(isSessionSort(null), false)
})
