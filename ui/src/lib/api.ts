/* -------------------------------------------------------------------------- */
/*  The one way the UI talks to the Foreman API.                                */
/*                                                                            */
/*  - Same origin: every path starts with /api; the dev server and the        */
/*    production reverse proxy forward it to the API.                         */
/*  - The session is an HttpOnly cookie the browser sends by itself. The UI   */
/*    never sees a token and stores nothing about the session.                */
/*  - Every state-changing request carries the CSRF header the API demands.   */
/* -------------------------------------------------------------------------- */

export const CSRF_HEADER = "X-Foreman-Csrf"

export class ApiError extends Error {
  readonly status: number
  /** The `title` of a ProblemDetails body, used by the API as a machine code (e.g. "cannot_disable_self"). */
  readonly code: string | null

  constructor(status: number, code: string | null) {
    super(`API responded ${status}${code ? ` (${code})` : ""}`)
    this.status = status
    this.code = code
  }
}

type UnauthorizedListener = () => void
const unauthorizedListeners = new Set<UnauthorizedListener>()

/** Called when any call gets a 401: the session is gone. AuthProvider listens. */
export function onUnauthorized(listener: UnauthorizedListener): () => void {
  unauthorizedListeners.add(listener)
  return () => unauthorizedListeners.delete(listener)
}

/** Tells the listeners the session is gone: for calls made without apiFetch too (an upload). */
export function reportUnauthorized() {
  unauthorizedListeners.forEach((listener) => listener())
}

const SAFE_METHODS = new Set(["GET", "HEAD", "OPTIONS"])

export async function apiFetch<T>(
  path: string,
  init: {
    method?: string
    /** Sent as JSON. */
    body?: unknown
    /** Sent as is (a file upload), instead of `body`. Has no timeout: large files take long. */
    file?: Blob
    signal?: AbortSignal
  } = {}
): Promise<T> {
  if (!path.startsWith("/api/")) throw new Error(`Not an API path: ${path}`)

  const method = (init.method ?? "GET").toUpperCase()
  const headers: Record<string, string> = { Accept: "application/json" }
  if (!SAFE_METHODS.has(method)) headers[CSRF_HEADER] = "1"
  if (init.file !== undefined)
    headers["Content-Type"] = init.file.type || "application/octet-stream"
  else if (init.body !== undefined) headers["Content-Type"] = "application/json"

  const response = await fetch(path, {
    method,
    headers,
    body:
      init.file ??
      (init.body === undefined ? undefined : JSON.stringify(init.body)),
    credentials: "same-origin",
    cache: "no-store",
    redirect: "error",
    signal:
      init.signal ?? (init.file ? undefined : AbortSignal.timeout(15_000)),
  })

  if (response.status === 401) reportUnauthorized()

  if (!response.ok) {
    let code: string | null = null
    try {
      const body = (await response.json()) as { title?: unknown }
      if (typeof body.title === "string") code = body.title
    } catch {
      // No JSON body: the status says enough.
    }
    throw new ApiError(response.status, code)
  }

  if (response.status === 204) return undefined as T
  return (await response.json()) as T
}

/* ------------------------------- API types -------------------------------- */

export interface Me {
  id: string
  email: string
  displayName: string
  isAdmin: boolean
}

export interface User {
  id: string
  email: string
  displayName: string | null
  isAdmin: boolean
  createdAt: string
  lastLoginAt: string | null
  disabled: boolean
}

/**
 * Starts signing in: a full-page navigation to the API, which redirects
 * to Authentik and, after the round trip, back to `returnUrl`.
 */
export function startLogin(returnUrl: string) {
  window.location.assign(
    `/api/auth/login?returnUrl=${encodeURIComponent(safeReturnUrl(returnUrl))}`
  )
}

/** Only a path on this site; the API checks the same rules again. */
export function safeReturnUrl(raw: string | null | undefined): string {
  if (
    !raw ||
    !raw.startsWith("/") ||
    raw.startsWith("//") ||
    raw.includes("\\")
  )
    return "/"
  if (/^\/api(\/|\?|$)/i.test(raw) || raw.startsWith("/login")) return "/"
  return raw
}
