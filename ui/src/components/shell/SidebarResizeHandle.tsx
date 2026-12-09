import {
  useEffect,
  useRef,
  useState,
  useSyncExternalStore,
  type KeyboardEvent,
  type PointerEvent,
} from "react"
import { useTranslation } from "react-i18next"

import { SidebarRail, useSidebar } from "@/components/ui/sidebar"
import { cn } from "@/lib/utils"

import {
  clampSidebarWidth,
  maxSidebarWidth,
  MIN_SIDEBAR_WIDTH,
  parseSidebarWidth,
  widthForKey,
} from "./sidebarWidth"

const WIDTH_STORAGE = "foreman.sidebar.width"

function subscribeResize(onChange: () => void) {
  window.addEventListener("resize", onChange)
  return () => window.removeEventListener("resize", onChange)
}

/** The window's width, kept up to date. */
function useViewportWidth() {
  return useSyncExternalStore(
    subscribeResize,
    () => window.innerWidth,
    () => 1280
  )
}

/**
 * The sidebar's width: the user's choice, remembered in this browser, and
 * narrowed (not stored narrower) while the window leaves too little room.
 */
export function useSidebarWidth() {
  const [stored, setStored] = useState(() =>
    parseSidebarWidth(localStorage.getItem(WIDTH_STORAGE))
  )
  const [resizing, setResizing] = useState(false)
  const viewport = useViewportWidth()
  useEffect(() => {
    localStorage.setItem(WIDTH_STORAGE, String(stored))
  }, [stored])
  return {
    width: clampSidebarWidth(stored, viewport),
    viewport,
    setWidth: (width: number) => setStored(clampSidebarWidth(width, viewport)),
    resizing,
    setResizing,
  }
}

export type SidebarWidth = ReturnType<typeof useSidebarWidth>

/** Moving less than this is a click on the edge, which folds the sidebar, not a drag. */
const DRAG_THRESHOLD = 3

/**
 * The sidebar's edge: drag it (or focus it and use the arrow keys) to make
 * the sidebar wider or narrower; click it, or press Enter, to fold it to
 * icons. Folded, it is the plain rail again that unfolds it.
 */
export function SidebarResizeHandle({ sidebar }: { sidebar: SidebarWidth }) {
  const { t } = useTranslation()
  const { state, isMobile, toggleSidebar } = useSidebar()
  const drag = useRef<{ x: number; width: number; moved: boolean } | null>(null)
  const { width, viewport, setWidth, setResizing } = sidebar

  // On a phone the sidebar is a drawer of its own width.
  if (isMobile) return null
  if (state === "collapsed") return <SidebarRail />

  const onPointerDown = (event: PointerEvent<HTMLDivElement>) => {
    if (event.button !== 0) return
    event.preventDefault()
    event.currentTarget.setPointerCapture(event.pointerId)
    drag.current = { x: event.clientX, width, moved: false }
  }
  const onPointerMove = (event: PointerEvent<HTMLDivElement>) => {
    const start = drag.current
    if (!start) return
    const dx = event.clientX - start.x
    if (!start.moved && Math.abs(dx) < DRAG_THRESHOLD) return
    if (!start.moved) {
      start.moved = true
      setResizing(true)
    }
    setWidth(start.width + dx)
  }
  const onPointerUp = (event: PointerEvent<HTMLDivElement>) => {
    const start = drag.current
    drag.current = null
    if (event.currentTarget.hasPointerCapture(event.pointerId))
      event.currentTarget.releasePointerCapture(event.pointerId)
    setResizing(false)
    if (start && !start.moved && event.type === "pointerup") toggleSidebar()
  }
  const onKeyDown = (event: KeyboardEvent<HTMLDivElement>) => {
    if (event.key === "Enter" || event.key === " ") {
      event.preventDefault()
      toggleSidebar()
      return
    }
    const next = widthForKey(event.key, width, viewport, event.shiftKey)
    if (next === null) return
    event.preventDefault()
    setWidth(next)
  }

  const label = t("rail.resize")
  return (
    <div
      role="separator"
      aria-orientation="vertical"
      aria-label={label}
      aria-valuenow={width}
      aria-valuemin={MIN_SIDEBAR_WIDTH}
      aria-valuemax={maxSidebarWidth(viewport)}
      tabIndex={0}
      title={t("rail.resizeHint")}
      data-sidebar="rail"
      onPointerDown={onPointerDown}
      onPointerMove={onPointerMove}
      onPointerUp={onPointerUp}
      onPointerCancel={onPointerUp}
      onKeyDown={onKeyDown}
      className={cn(
        "absolute inset-y-0 -right-2 z-20 hidden w-4 cursor-col-resize touch-none outline-none select-none md:flex",
        "after:absolute after:inset-y-0 after:left-1/2 after:w-[2px] after:-translate-x-1/2 after:transition-colors",
        "hover:after:bg-sidebar-border focus-visible:after:bg-sidebar-ring"
      )}
    />
  )
}
