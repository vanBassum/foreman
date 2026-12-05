import assert from "node:assert/strict"
import { test } from "node:test"

import type { Session } from "../src/pages/workspace/model.ts"
import { splitRecent } from "../src/pages/workspace/sessionList.ts"

const make = (id: string, updatedAt: string, createdAt = updatedAt) =>
  ({ id, updatedAt, createdAt }) as Session

const ids = (list: Session[]) => list.map((s) => s.id)

test("no sessions", () => {
  assert.deepEqual(splitRecent([]), { recent: [], older: [] })
})

test("five or fewer: nothing folded", () => {
  const five = ["a", "b", "c", "d", "e"].map((id, i) =>
    make(id, `2026-01-0${i + 1}T00:00:00Z`)
  )
  const { recent, older } = splitRecent(five)
  assert.deepEqual(ids(recent), ["e", "d", "c", "b", "a"])
  assert.equal(older.length, 0)
})

test("six: the oldest is folded", () => {
  const six = ["a", "b", "c", "d", "e", "f"].map((id, i) =>
    make(id, `2026-01-0${i + 1}T00:00:00Z`)
  )
  const { recent, older } = splitRecent(six)
  assert.deepEqual(ids(recent), ["f", "e", "d", "c", "b"])
  assert.deepEqual(ids(older), ["a"])
})

test("equal activity: stable order by creation, then id", () => {
  const t = "2026-01-01T00:00:00Z"
  const input = [
    make("b", t, "2026-01-01T00:00:00Z"),
    make("a", t, "2026-01-01T00:00:00Z"),
    make("c", t, "2026-01-02T00:00:00Z"),
  ]
  const expected = ["c", "a", "b"]
  assert.deepEqual(ids(splitRecent(input).recent), expected)
  assert.deepEqual(ids(splitRecent([...input].reverse()).recent), expected)
})

test("invalid dates sort last and do not throw", () => {
  const input = [make("x", "nonsense"), make("y", "2026-01-01T00:00:00Z")]
  assert.deepEqual(ids(splitRecent(input).recent), ["y", "x"])
})

test("input is not mutated", () => {
  const input = [make("a", "2026-01-01T00:00:00Z"), make("b", "2026-01-02T00:00:00Z")]
  splitRecent(input)
  assert.deepEqual(ids(input), ["a", "b"])
})
