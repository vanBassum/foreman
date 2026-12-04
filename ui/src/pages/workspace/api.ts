import { useQuery } from "@tanstack/react-query"

import { apiFetch } from "@/lib/api"

import type {
  Message,
  ProcessAction,
  Project,
  Repository,
  Session,
  Workspace,
} from "./model"

/* -------------------------------------------------------------------------- */
/*  The workspace's calls to the API. Others change it too (an AI over MCP,   */
/*  later the workers), so the UI asks again every few seconds.               */
/* -------------------------------------------------------------------------- */

export const WORKSPACE_KEY = ["workspace"] as const
export const messagesKey = (sessionId: string) =>
  ["workspace", "messages", sessionId] as const

const WORKSPACE_POLL_MS = 5_000
const MESSAGES_POLL_MS = 3_000

export function useWorkspaceQuery() {
  return useQuery({
    queryKey: WORKSPACE_KEY,
    queryFn: ({ signal }) => apiFetch<Workspace>("/api/workspace", { signal }),
    refetchInterval: WORKSPACE_POLL_MS,
  })
}

/** The conversation of one session, while it is shown. */
export function useMessages(sessionId: string) {
  return useQuery({
    queryKey: messagesKey(sessionId),
    queryFn: ({ signal }) =>
      apiFetch<Message[]>(
        `/api/sessions/${encodeURIComponent(sessionId)}/messages`,
        { signal }
      ),
    refetchInterval: MESSAGES_POLL_MS,
  })
}

export const createProject = (name: string) =>
  apiFetch<Project>("/api/projects", { method: "POST", body: { name } })

export const renameProject = (id: string, name: string) =>
  apiFetch<Project>(`/api/projects/${encodeURIComponent(id)}`, {
    method: "PUT",
    body: { name },
  })

export const deleteProject = (id: string) =>
  apiFetch<void>(`/api/projects/${encodeURIComponent(id)}`, {
    method: "DELETE",
  })

/** Shares the project with someone who signs in to Foreman; only its owner may. */
export const addMember = (projectId: string, email: string) =>
  apiFetch<Project>(`/api/projects/${encodeURIComponent(projectId)}/members`, {
    method: "POST",
    body: { email },
  })

/** The owner takes someone out, or a member leaves (their own id). */
export const removeMember = (projectId: string, userId: string) =>
  apiFetch<void>(
    `/api/projects/${encodeURIComponent(projectId)}/members/${encodeURIComponent(userId)}`,
    { method: "DELETE" }
  )

/** Lends one of the user's workers to the project, or takes it back. */
export const lendWorker = (
  projectId: string,
  workerId: string,
  lend: boolean
) =>
  apiFetch<Project>(
    `/api/projects/${encodeURIComponent(projectId)}/workers/${encodeURIComponent(workerId)}`,
    { method: lend ? "PUT" : "DELETE" }
  )

export interface RepositoryInput {
  /** Empty: the API takes the last part of the URL. */
  name: string
  url: string
}

export const addRepository = (projectId: string, input: RepositoryInput) =>
  apiFetch<Repository>(
    `/api/projects/${encodeURIComponent(projectId)}/repositories`,
    { method: "POST", body: input }
  )

export const updateRepository = (id: string, input: RepositoryInput) =>
  apiFetch<Repository>(`/api/repositories/${encodeURIComponent(id)}`, {
    method: "PUT",
    body: input,
  })

export const deleteRepository = (id: string) =>
  apiFetch<void>(`/api/repositories/${encodeURIComponent(id)}`, {
    method: "DELETE",
  })

export const renameWorker = (id: string, name: string) =>
  apiFetch<void>(`/api/workers/${encodeURIComponent(id)}`, {
    method: "PUT",
    body: { name },
  })

export const deleteWorker = (id: string) =>
  apiFetch<void>(`/api/workers/${encodeURIComponent(id)}`, {
    method: "DELETE",
  })

/** The worker's daemon does it at its next poll, within a few seconds. */
export const processAction = (
  workerId: string,
  processId: string,
  action: ProcessAction
) =>
  apiFetch<void>(
    `/api/workers/${encodeURIComponent(workerId)}/processes/${encodeURIComponent(processId)}`,
    { method: "POST", body: { action } }
  )

/** A daemon asking to be paired, as the user sees it on /pair. */
export interface Pairing {
  userCode: string
  workerName: string
}

export const getPairing = (code: string) =>
  apiFetch<Pairing>(`/api/workers/pairing/${encodeURIComponent(code)}`)

export const allowPairing = (code: string, name: string) =>
  apiFetch<void>(`/api/workers/pairing/${encodeURIComponent(code)}/allow`, {
    method: "POST",
    body: { name },
  })

export const denyPairing = (code: string) =>
  apiFetch<void>(`/api/workers/pairing/${encodeURIComponent(code)}/deny`, {
    method: "POST",
  })

export interface NewSession {
  projectId: string
  /** Null: whichever of the user's workers comes first. */
  workerId: string | null
  /** Empty: the API makes one from the message. */
  title: string
  message: string
}

export const startSession = (input: NewSession) =>
  apiFetch<Session>("/api/sessions", { method: "POST", body: input })

export const sendMessage = (sessionId: string, text: string) =>
  apiFetch<Message>(`/api/sessions/${encodeURIComponent(sessionId)}/messages`, {
    method: "POST",
    body: { text },
  })

export const answerSession = (sessionId: string, reply: boolean | string) =>
  apiFetch<Session>(`/api/sessions/${encodeURIComponent(sessionId)}/answer`, {
    method: "POST",
    body: typeof reply === "boolean" ? { approve: reply } : { answer: reply },
  })
