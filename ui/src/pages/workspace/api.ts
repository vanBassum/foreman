import { useQuery } from "@tanstack/react-query"

import { apiFetch } from "@/lib/api"

import type {
  Environment,
  Goal,
  GoalStatus,
  LocalCheckout,
  Message,
  ProcessAction,
  Project,
  Repository,
  Session,
  Worker,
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

/** With whom a worker is shared in a project: everyone in it, or only `members` (user ids). */
export type ShareScope =
  { allMembers: true } | { allMembers: false; members: string[] }

const workerSharePath = (projectId: string, workerId: string) =>
  `/api/projects/${encodeURIComponent(projectId)}/workers/${encodeURIComponent(workerId)}`

/** Shares one of the user's workers in the project, or changes with whom; only its owner may. */
export const shareWorker = (
  projectId: string,
  workerId: string,
  scope: ShareScope
) =>
  apiFetch<Project>(workerSharePath(projectId, workerId), {
    method: "PUT",
    body: scope,
  })

/** Stops sharing the worker in the project: others' sessions there let go of it. */
export const unshareWorker = (projectId: string, workerId: string) =>
  apiFetch<Project>(workerSharePath(projectId, workerId), { method: "DELETE" })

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

/** How many sessions may run on the worker at once; null: the worker's own setting. */
export const setWorkerMaxSessions = (id: string, maxSessions: number | null) =>
  apiFetch<Worker>(`/api/workers/${encodeURIComponent(id)}/max-sessions`, {
    method: "PUT",
    body: { maxSessions },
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
  /** The goal it works towards; null for none. */
  goalId: string | null
  /** Uploads to the project (see attachments.ts) that go with the message. */
  attachmentIds?: string[]
}

export const startSession = (input: NewSession) =>
  apiFetch<Session>("/api/sessions", { method: "POST", body: input })

/** With attachments, the text may be empty. */
export const sendMessage = (
  sessionId: string,
  text: string,
  attachmentIds: string[] = []
) =>
  apiFetch<Message>(`/api/sessions/${encodeURIComponent(sessionId)}/messages`, {
    method: "POST",
    body: { text, attachmentIds },
  })

export const answerSession = (sessionId: string, reply: boolean | string) =>
  apiFetch<Session>(`/api/sessions/${encodeURIComponent(sessionId)}/answer`, {
    method: "POST",
    body: typeof reply === "boolean" ? { approve: reply } : { answer: reply },
  })

/** Links the session to a goal of its project, or with null unlinks it. */
export const setSessionGoal = (sessionId: string, goalId: string | null) =>
  apiFetch<Session>(`/api/sessions/${encodeURIComponent(sessionId)}/goal`, {
    method: "PUT",
    body: { goalId },
  })

export interface GoalInput {
  title: string
  description: string
  status: GoalStatus
}

export const createGoal = (projectId: string, input: GoalInput) =>
  apiFetch<Goal>(`/api/projects/${encodeURIComponent(projectId)}/goals`, {
    method: "POST",
    body: input,
  })

/** What is left out stays as it is. */
export const updateGoal = (id: string, input: Partial<GoalInput>) =>
  apiFetch<Goal>(`/api/goals/${encodeURIComponent(id)}`, {
    method: "PUT",
    body: input,
  })

const sessionAction = (id: string, action: "stop") =>
  apiFetch<Session>(`/api/sessions/${encodeURIComponent(id)}/${action}`, {
    method: "POST",
  })

export const stopSession = (id: string) => sessionAction(id, "stop")

export const deleteSession = (id: string) =>
  apiFetch<void>(`/api/sessions/${encodeURIComponent(id)}`, {
    method: "DELETE",
  })

export const deleteGoal = (id: string) =>
  apiFetch<void>(`/api/goals/${encodeURIComponent(id)}`, { method: "DELETE" })

/* ------------------------- open on the person's computer ------------------------- */

export const sessionLocalCheckout = (sessionId: string) =>
  apiFetch<LocalCheckout>(
    `/api/sessions/${encodeURIComponent(sessionId)}/local-checkout`
  )

export const projectLocalCheckout = (projectId: string) =>
  apiFetch<LocalCheckout>(
    `/api/projects/${encodeURIComponent(projectId)}/local-checkout`
  )

/* ------------------------- the project's environment ------------------------ */

const environmentPath = (projectId: string, rest = "") =>
  `/api/projects/${encodeURIComponent(projectId)}/environment${rest}`

/** Null: the environment runs nowhere. */
export const setEnvironmentWorker = (
  projectId: string,
  workerId: string | null
) =>
  apiFetch<Environment>(environmentPath(projectId, "/worker"), {
    method: "PUT",
    body: { workerId },
  })

/**
 * Has the environment run a ref, or a session's branch; neither: the default
 * branch. Of one repository, or all.
 */
export const runInEnvironment = (
  projectId: string,
  target: { ref?: string | null; sessionId?: string; repositoryId?: string }
) =>
  apiFetch<Environment>(environmentPath(projectId, "/run"), {
    method: "POST",
    body: target,
  })

/** Fetches and runs the latest of what it is set to, its processes started again. */
export const refreshEnvironment = (projectId: string) =>
  apiFetch<Environment>(environmentPath(projectId, "/refresh"), {
    method: "POST",
  })

export interface EnvironmentProcessInput {
  name: string
  command: string
  directory: string
}

export const addEnvironmentProcess = (
  projectId: string,
  input: EnvironmentProcessInput
) =>
  apiFetch<Environment>(environmentPath(projectId, "/processes"), {
    method: "POST",
    body: input,
  })

export const updateEnvironmentProcess = (
  projectId: string,
  processId: string,
  input: EnvironmentProcessInput
) =>
  apiFetch<Environment>(
    environmentPath(projectId, `/processes/${encodeURIComponent(processId)}`),
    { method: "PUT", body: input }
  )

export const removeEnvironmentProcess = (
  projectId: string,
  processId: string
) =>
  apiFetch<Environment>(
    environmentPath(projectId, `/processes/${encodeURIComponent(processId)}`),
    { method: "DELETE" }
  )
