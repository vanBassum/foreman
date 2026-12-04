import type { Message } from "./model"

/* -------------------------------------------------------------------------- */
/*  Apps on a worker (a dev server on its localhost), opened through Foreman: */
/*  /api/forward/open hands the browser on to the app's own host.            */
/* -------------------------------------------------------------------------- */

const LOCAL =
  /\bhttps?:\/\/(?:localhost|127\.0\.0\.1|0\.0\.0\.0|\[::1\]):(\d{2,5})(\/[^\s)`'"<>\]]*)?/gi

export interface LocalApp {
  port: number
  path: string
}

/** The app a localhost address on the worker points at, if it is one. */
export function localApp(href: string): LocalApp | null {
  LOCAL.lastIndex = 0
  const match = LOCAL.exec(href)
  if (!match || match.index !== 0) return null
  const port = Number(match[1])
  return port > 0 && port <= 65535 ? { port, path: match[2] ?? "/" } : null
}

/** Where the browser opens an app of a worker. */
export function appUrl(workerId: string, app: LocalApp) {
  const query = new URLSearchParams({
    worker: workerId,
    port: String(app.port),
    path: app.path,
  })
  return `/api/forward/open?${query}`
}

/** The ports the agent mentioned as localhost addresses, newest first. */
export function mentionedPorts(messages: Message[]): number[] {
  const ports: number[] = []
  for (const m of [...messages].reverse()) {
    if (m.author.kind !== "agent") continue
    for (const match of m.text.matchAll(LOCAL)) {
      const port = Number(match[1])
      if (port > 0 && port <= 65535 && !ports.includes(port)) ports.push(port)
    }
  }
  return ports
}
