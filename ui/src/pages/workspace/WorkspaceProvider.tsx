import {
  createContext,
  useCallback,
  useContext,
  useEffect,
  useMemo,
  useState,
  type ReactNode,
} from "react"
import { useQueryClient } from "@tanstack/react-query"
import { useTranslation } from "react-i18next"
import { useLocation, useNavigate } from "react-router-dom"
import { toast } from "sonner"

import type { TranslationKey } from "@/i18n"
import { ApiError } from "@/lib/api"

import {
  answerSession,
  messagesKey,
  processAction,
  sendMessage,
  startSession,
  useWorkspaceQuery,
  WORKSPACE_KEY,
  type NewSession,
} from "./api"
import type {
  Environment,
  Checkout,
  Goal,
  Process,
  ProcessAction,
  Project,
  Session,
  Worker,
  Workspace,
} from "./model"

/* -------------------------------------------------------------------------- */
/*  The workspace: which sessions are open, in which pane, side by side.      */
/*  The sidebar opens sessions here and the workspace page shows them, so    */
/*  both sit under this provider (in AppShell).                              */
/*                                                                            */
/*  The data comes from the API (./api.ts); which sessions are open where is */
/*  this browser's own and kept in localStorage.                              */
/* -------------------------------------------------------------------------- */

/** A column of tabs. Several panes show sessions side by side. */
export interface Pane {
  id: string
  tabs: string[]
  active: string | null
}

/**
 * A new session before its first message: a tab with an empty chat. It
 * becomes a session when that message is sent, and is gone after a reload.
 */
export interface Draft {
  id: string
  projectId: string
  goalId: string | null
}

/** At most this many sessions side by side; more do not fit. */
export const MAX_PANES = 3

const PANES_STORAGE = "foreman.workspace.panes"

interface WorkspaceValue {
  /** False until the first answer of the API. */
  loaded: boolean
  failed: boolean

  projects: Project[]
  workers: Worker[]
  checkouts: Checkout[]
  /** The long-running processes on the workers (dev servers), as their daemons report them. */
  processes: Process[]
  /** Asks the process's daemon to stop, restart or remove it. */
  actOnProcess: (process: Process, action: ProcessAction) => Promise<void>
  files: Record<string, string[]>
  sessions: Session[]
  /** The projects' goals: those still to reach first. */
  goals: Goal[]
  /** The projects' development environments: one for every project. */
  environments: Environment[]

  panes: Pane[]
  focusedPaneId: string
  focusPane: (paneId: string) => void
  /** Shows the session: where it is open already, else in the focused pane, or in a new pane beside it. */
  openSession: (sessionId: string, options?: { split?: boolean }) => void
  closeTab: (paneId: string, sessionId: string) => void

  /** The new sessions open as tabs that have no first message yet. */
  drafts: Draft[]
  /** The project the new-session dialog is open for ("" for no choice yet), or null when it is closed. */
  newSessionFor: string | null
  /** The goal the new session is to work towards, if it was started from one. */
  newSessionGoal: string | null
  /** With the project known, opens an empty chat for it; without, the dialog to choose one. */
  startNewSession: (projectId?: string, goalId?: string) => void
  closeNewSession: () => void
  /**
   * Resolves when the session is started and open, in the place of the draft
   * it was written in, if any; rejects (after a toast) when the API refuses.
   */
  createSession: (input: NewSession, draftId?: string) => Promise<void>

  /** Whether the new-project dialog is open. */
  newProjectOpen: boolean
  startNewProject: () => void
  closeNewProject: () => void

  /** With attachments (ids of uploads to the session's project), the text may be empty. */
  send: (
    sessionId: string,
    text: string,
    attachmentIds?: string[]
  ) => Promise<void>
  /** Answers what the session waits for: an approval (true/false) or a question (the answer). */
  answer: (sessionId: string, reply: boolean | string) => Promise<void>
}

const WorkspaceContext = createContext<WorkspaceValue | null>(null)

const newId = () => crypto.randomUUID()

const EMPTY: Workspace = {
  projects: [],
  workers: [],
  checkouts: [],
  sessions: [],
  processes: [],
  goals: [],
  environments: [],
}
const NO_FILES: Record<string, string[]> = {}

function loadPanes(): Pane[] {
  try {
    const stored = JSON.parse(localStorage.getItem(PANES_STORAGE) ?? "null")
    if (Array.isArray(stored) && stored.length > 0) return stored as Pane[]
  } catch {
    // Unreadable: start over.
  }
  return [{ id: "main", tabs: [], active: null }]
}

/** Without the tabs of sessions that no longer exist (deleted with their project). */
function withoutGone(panes: Pane[], known: Set<string>): Pane[] {
  const kept = panes.flatMap((p) => {
    const tabs = p.tabs.filter((id) => known.has(id))
    if (tabs.length === 0 && p.tabs.length > 0 && panes.length > 1) return []
    const active =
      p.active && known.has(p.active) ? p.active : (tabs[0] ?? null)
    return [{ ...p, tabs, active }]
  })
  return kept.length > 0 ? kept : [{ id: "main", tabs: [], active: null }]
}

export function WorkspaceProvider({ children }: { children: ReactNode }) {
  const { t } = useTranslation()
  const queryClient = useQueryClient()
  const navigate = useNavigate()
  const { pathname } = useLocation()
  const query = useWorkspaceQuery()
  const data = query.data ?? EMPTY

  const [storedPanes, setPanes] = useState<Pane[]>(loadPanes)
  const [focusedPaneId, setFocusedPaneId] = useState(storedPanes[0].id)
  const [newSessionFor, setNewSessionFor] = useState<string | null>(null)
  const [newSessionGoal, setNewSessionGoal] = useState<string | null>(null)
  const [newProjectOpen, setNewProjectOpen] = useState(false)
  const [drafts, setDrafts] = useState<Draft[]>([])

  // Until the API has answered, nothing is known to be gone.
  const panes = useMemo(
    () =>
      query.data
        ? withoutGone(
            storedPanes,
            new Set([
              ...query.data.sessions.map((s) => s.id),
              ...drafts.map((d) => d.id),
            ])
          )
        : storedPanes,
    [storedPanes, query.data, drafts]
  )

  useEffect(() => {
    localStorage.setItem(PANES_STORAGE, JSON.stringify(panes))
  }, [panes])

  const focused = panes.find((p) => p.id === focusedPaneId) ?? panes[0]

  const openSession = useCallback(
    (sessionId: string, options?: { split?: boolean }) => {
      const holder = panes.find((p) => p.tabs.includes(sessionId))

      if (
        options?.split &&
        panes.length < MAX_PANES &&
        !(holder && holder.tabs.length === 1)
      ) {
        // Out of the pane it was in, into a new pane beside that one.
        const without = panes.map((p) => {
          if (p !== holder) return p
          const tabs = p.tabs.filter((tab) => tab !== sessionId)
          return {
            ...p,
            tabs,
            active: p.active === sessionId ? tabs[0] : p.active,
          }
        })
        const pane: Pane = { id: newId(), tabs: [sessionId], active: sessionId }
        const at = holder ? panes.indexOf(holder) + 1 : panes.length
        setPanes([...without.slice(0, at), pane, ...without.slice(at)])
        setFocusedPaneId(pane.id)
        return
      }

      if (holder) {
        setPanes(
          panes.map((p) => (p === holder ? { ...p, active: sessionId } : p))
        )
        setFocusedPaneId(holder.id)
        return
      }

      setPanes(
        panes.map((p) =>
          p === focused
            ? { ...p, tabs: [...p.tabs, sessionId], active: sessionId }
            : p
        )
      )
      setFocusedPaneId(focused.id)
    },
    [panes, focused]
  )

  const closeTab = useCallback(
    (paneId: string, sessionId: string) => {
      const next = panes.flatMap((p) => {
        if (p.id !== paneId) return [p]
        const index = p.tabs.indexOf(sessionId)
        const tabs = p.tabs.filter((tab) => tab !== sessionId)
        // An empty pane goes, unless it is the last one.
        if (tabs.length === 0 && panes.length > 1) return []
        const active =
          p.active === sessionId
            ? (tabs[Math.min(index, tabs.length - 1)] ?? null)
            : p.active
        return [{ ...p, tabs, active }]
      })
      setPanes(next)
      setDrafts((current) => current.filter((d) => d.id !== sessionId))
      if (!next.some((p) => p.id === focusedPaneId))
        setFocusedPaneId(next[0].id)
    },
    [panes, focusedPaneId]
  )

  const projects = data.projects
  const startNewSession = useCallback(
    (projectId?: string, goalId?: string) => {
      const known = projectId ?? (projects.length === 1 ? projects[0].id : "")
      if (!known) {
        setNewSessionFor("")
        setNewSessionGoal(null)
        return
      }
      // One empty chat per project and goal is enough: show that one again.
      const draft = drafts.find(
        (d) => d.projectId === known && d.goalId === (goalId ?? null)
      ) ?? { id: `draft-${newId()}`, projectId: known, goalId: goalId ?? null }
      if (!drafts.includes(draft)) setDrafts([...drafts, draft])
      openSession(draft.id)
      if (pathname !== "/") navigate("/")
    },
    [projects, drafts, openSession, pathname, navigate]
  )

  /** Tells the user what went wrong, then passes the failure on. */
  const reportError = useCallback(
    (error: unknown): never => {
      const known =
        error instanceof ApiError && error.code
          ? ERROR_TEXT[error.code]
          : undefined
      toast.error(t(known ?? "common.error"))
      throw error
    },
    [t]
  )

  const refresh = useCallback(
    (sessionId?: string) => {
      void queryClient.invalidateQueries({
        queryKey: WORKSPACE_KEY,
        exact: true,
      })
      if (sessionId)
        void queryClient.invalidateQueries({ queryKey: messagesKey(sessionId) })
    },
    [queryClient]
  )

  const createSession = useCallback(
    async (input: NewSession, draftId?: string) => {
      const session = await startSession(input).catch(reportError)
      // Known at once, so the tab does not wait for the next poll.
      queryClient.setQueryData<Workspace>(WORKSPACE_KEY, (current) =>
        current
          ? { ...current, sessions: [session, ...current.sessions] }
          : current
      )
      setNewSessionFor(null)
      if (draftId) {
        // The panes as they are now: they may have changed while it started.
        const swap = (id: string) => (id === draftId ? session.id : id)
        setPanes((current) =>
          current.map((p) => ({
            ...p,
            tabs: p.tabs.map(swap),
            active: p.active && swap(p.active),
          }))
        )
        setDrafts((current) => current.filter((d) => d.id !== draftId))
      } else {
        openSession(session.id)
      }
      refresh(session.id)
    },
    [queryClient, openSession, refresh, reportError]
  )

  const send = useCallback(
    async (sessionId: string, text: string, attachmentIds?: string[]) => {
      await sendMessage(sessionId, text, attachmentIds).catch(reportError)
      refresh(sessionId)
    },
    [refresh, reportError]
  )

  const answer = useCallback(
    async (sessionId: string, reply: boolean | string) => {
      await answerSession(sessionId, reply).catch(reportError)
      refresh(sessionId)
    },
    [refresh, reportError]
  )

  const actOnProcess = useCallback(
    async (process: Process, action: ProcessAction) => {
      await processAction(process.workerId, process.id, action).catch(
        reportError
      )
      refresh()
    },
    [refresh, reportError]
  )

  const value = useMemo<WorkspaceValue>(
    () => ({
      loaded: query.data !== undefined,
      failed: query.isError && query.data === undefined,
      projects: data.projects,
      workers: data.workers,
      checkouts: data.checkouts,
      processes: data.processes ?? [],
      actOnProcess,
      files: NO_FILES,
      sessions: data.sessions,
      goals: data.goals ?? [],
      environments: data.environments ?? [],
      panes,
      focusedPaneId: focused.id,
      focusPane: setFocusedPaneId,
      openSession,
      closeTab,
      drafts,
      newSessionFor,
      newSessionGoal,
      startNewSession,
      closeNewSession: () => setNewSessionFor(null),
      createSession,
      newProjectOpen,
      startNewProject: () => setNewProjectOpen(true),
      closeNewProject: () => setNewProjectOpen(false),
      send,
      answer,
    }),
    [
      query.data,
      query.isError,
      data,
      panes,
      focused,
      openSession,
      closeTab,
      drafts,
      newSessionFor,
      newSessionGoal,
      startNewSession,
      createSession,
      newProjectOpen,
      send,
      answer,
      actOnProcess,
    ]
  )

  return <WorkspaceContext value={value}>{children}</WorkspaceContext>
}

/** The API's refusals that the user can do something about, by their code. */
const ERROR_TEXT: Partial<Record<string, TranslationKey>> = {
  session_not_found: "workspace.error.sessionGone",
  project_not_found: "workspace.error.projectGone",
  not_waiting: "workspace.error.notWaiting",
  message_too_long: "workspace.error.tooLong",
  goal_not_found: "workspace.error.goalGone",
  attachment_not_found: "attachments.error.gone",
  attachment_too_large: "attachments.error.tooLarge",
  too_many_attachments: "attachments.error.tooMany",
  attachment_quota_exceeded: "attachments.error.quota",
}

export function useWorkspace(): WorkspaceValue {
  const value = useContext(WorkspaceContext)
  if (!value) throw new Error("useWorkspace needs a WorkspaceProvider.")
  return value
}
