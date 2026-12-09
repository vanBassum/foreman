import assert from "node:assert/strict"
import { test } from "node:test"

import {
  clampSidebarWidth,
  DEFAULT_SIDEBAR_WIDTH,
  MAX_SIDEBAR_WIDTH,
  maxSidebarWidth,
  MIN_SIDEBAR_WIDTH,
  parseSidebarWidth,
  SIDEBAR_WIDTH_STEP,
  widthForKey,
} from "../src/components/shell/sidebarWidth.ts"

test("stored width: missing or unreadable gives the default", () => {
  assert.equal(parseSidebarWidth(null), DEFAULT_SIDEBAR_WIDTH)
  assert.equal(parseSidebarWidth(""), DEFAULT_SIDEBAR_WIDTH)
  assert.equal(parseSidebarWidth("wide"), DEFAULT_SIDEBAR_WIDTH)
  assert.equal(parseSidebarWidth("300"), 300)
})

test("stored width: kept within the bounds", () => {
  assert.equal(parseSidebarWidth("10"), MIN_SIDEBAR_WIDTH)
  assert.equal(parseSidebarWidth("5000"), MAX_SIDEBAR_WIDTH)
})

test("clamp: within min and max on a wide window", () => {
  assert.equal(clampSidebarWidth(100, 1920), MIN_SIDEBAR_WIDTH)
  assert.equal(clampSidebarWidth(300.4, 1920), 300)
  assert.equal(clampSidebarWidth(9999, 1920), MAX_SIDEBAR_WIDTH)
  assert.equal(clampSidebarWidth(Number.NaN, 1920), DEFAULT_SIDEBAR_WIDTH)
})

test("clamp: a narrow window leaves room for the page", () => {
  assert.equal(maxSidebarWidth(800), 440)
  assert.equal(clampSidebarWidth(480, 800), 440)
  // Narrower still: never below the minimum.
  assert.equal(maxSidebarWidth(400), MIN_SIDEBAR_WIDTH)
  assert.equal(clampSidebarWidth(480, 400), MIN_SIDEBAR_WIDTH)
})

test("keys: arrows step, Shift steps further, Home and End go to the bounds", () => {
  assert.equal(widthForKey("ArrowRight", 256, 1920), 256 + SIDEBAR_WIDTH_STEP)
  assert.equal(widthForKey("ArrowLeft", 256, 1920), 256 - SIDEBAR_WIDTH_STEP)
  assert.equal(
    widthForKey("ArrowRight", 256, 1920, true),
    256 + 4 * SIDEBAR_WIDTH_STEP
  )
  assert.equal(
    widthForKey("ArrowLeft", MIN_SIDEBAR_WIDTH, 1920),
    MIN_SIDEBAR_WIDTH
  )
  assert.equal(widthForKey("Home", 300, 1920), MIN_SIDEBAR_WIDTH)
  assert.equal(widthForKey("End", 300, 1920), MAX_SIDEBAR_WIDTH)
  assert.equal(widthForKey("End", 300, 800), 440)
  assert.equal(widthForKey("a", 300, 1920), null)
})
