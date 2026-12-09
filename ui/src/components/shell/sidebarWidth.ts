/** The sidebar's width, in pixels, as the user drags it: within bounds that keep both sides usable. */

export const DEFAULT_SIDEBAR_WIDTH = 256
export const MIN_SIDEBAR_WIDTH = 208
export const MAX_SIDEBAR_WIDTH = 480
/** What the page beside it keeps at least, on a narrow window. */
export const MIN_CONTENT_WIDTH = 360
/** One arrow key press. */
export const SIDEBAR_WIDTH_STEP = 16

/** The widest the sidebar may be in a window this wide; never below the minimum. */
export function maxSidebarWidth(viewport: number): number {
  return Math.max(
    MIN_SIDEBAR_WIDTH,
    Math.min(MAX_SIDEBAR_WIDTH, viewport - MIN_CONTENT_WIDTH)
  )
}

export function clampSidebarWidth(width: number, viewport: number): number {
  if (!Number.isFinite(width)) return DEFAULT_SIDEBAR_WIDTH
  return Math.round(
    Math.min(Math.max(width, MIN_SIDEBAR_WIDTH), maxSidebarWidth(viewport))
  )
}

/** A stored width, or the default when there is none or it is unreadable. */
export function parseSidebarWidth(stored: string | null): number {
  const width = Number(stored)
  if (stored === null || stored === "" || !Number.isFinite(width))
    return DEFAULT_SIDEBAR_WIDTH
  return Math.min(Math.max(width, MIN_SIDEBAR_WIDTH), MAX_SIDEBAR_WIDTH)
}

/** The width after a key on the resize handle, or null for a key it does not take. */
export function widthForKey(
  key: string,
  width: number,
  viewport: number,
  large = false
): number | null {
  const step = large ? SIDEBAR_WIDTH_STEP * 4 : SIDEBAR_WIDTH_STEP
  switch (key) {
    case "ArrowLeft":
      return clampSidebarWidth(width - step, viewport)
    case "ArrowRight":
      return clampSidebarWidth(width + step, viewport)
    case "Home":
      return MIN_SIDEBAR_WIDTH
    case "End":
      return maxSidebarWidth(viewport)
    default:
      return null
  }
}
