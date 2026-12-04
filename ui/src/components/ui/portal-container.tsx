"use client"

import * as React from "react"

/* -------------------------------------------------------------------------- */
/*  Where a portalled popup should render, when the default (document.body)   */
/*  is the wrong answer.                                                      */
/* -------------------------------------------------------------------------- */

/**
 * This project runs TWO component families side by side: the newer shadcn
 * components are built on Base UI (combobox, field, …) and the older ones on
 * Radix (dialog, popover, select, …). Each has its own portal and its own
 * dismissal logic, and they do not cooperate across a portal boundary.
 *
 * The seam shows up as a popup you can see but cannot click. A Radix Dialog is
 * modal by default: it puts `pointer-events: none` on the body and re-enables
 * them only inside its own content element. A Base UI popup portals itself to
 * document.body — OUTSIDE that element — so it inherits the dead pointer
 * events. The list renders, the keyboard still moves the highlight, and every
 * click lands on nothing.
 *
 * Re-enabling pointer events on the popup would fix the clicking and break
 * something worse: to Radix the click is still outside its content, so its
 * dismiss layer would close the whole dialog.
 *
 * So the popup has to render INSIDE the overlay that owns the pointer events.
 * A Radix overlay publishes its content element here, and a Base UI popup
 * passes it to its Portal as `container`. Both stay independent — they only
 * agree on where the DOM node is.
 *
 * Null (no provider) means "no overlay above me", and the popup keeps Base UI's
 * default of document.body — which is correct for a popup on a plain page.
 */
const PortalContainerContext = React.createContext<HTMLElement | null>(null)

export function PortalContainerProvider({
  container,
  children,
}: {
  container: HTMLElement | null
  children: React.ReactNode
}) {
  return (
    <PortalContainerContext.Provider value={container}>
      {children}
    </PortalContainerContext.Provider>
  )
}

/** The element a portalled popup should mount into, or null for the default. */
export function usePortalContainer(): HTMLElement | null {
  return React.useContext(PortalContainerContext)
}

/**
 * Track a DOM node as STATE rather than a ref, so the consumers below re-render
 * once it exists. A plain ref would hand them null on the first pass and never
 * tell them it had been filled in — the popup would portal to the body on the
 * render that matters and stay there.
 */
export function useContainerElement() {
  return React.useState<HTMLElement | null>(null)
}
