/* -------------------------------------------------------------------------- */
/*  What the workspace shows, in the shapes the API sends                     */
/*  (api/Foreman.Api/Workspace/WorkspaceService.cs).                          */
/* -------------------------------------------------------------------------- */

/** A git repository of a project; a session has it in the subfolder `name`. */
export interface Repository {
  id: string
  name: string
  url: string
}

/** Someone in a project: its owner or a member. */
export interface Member {
  id: string
  name: string
  email: string
}

export interface Project {
  id: string
  name: string
  repositories: Repository[]
  owner: Member
  /** Who the owner shared it with: they work in it, but do not manage it. */
  members: Member[]
  /** Whether the user owns it: only the owner renames, deletes or shares it. */
  mine: boolean
  /** Workers lent to it: anyone in it can run sessions on them. */
  lentWorkers: string[]
}

/** A machine that does the work (the daemon). */
export interface Worker {
  id: string
  name: string
  online: boolean
  /** The user's own; otherwise someone's in a shared project, named by `owner`. */
  mine: boolean
  owner?: string
}

/** A session's working folder on a worker: every repository of the project, on the session's own branch. */
export interface Checkout {
  id: string
  projectId: string
  workerId: string
  branch: string
  path: string
}

/**
 * Who acts in Foreman: a person, or an AI that a person connected over MCP
 * (it acts on their behalf). An orchestrator is just such an AI.
 */
export type Actor =
  | { kind: "user"; name: string }
  | { kind: "ai"; client: string; onBehalfOf: string }

/** Queued: no worker has taken it up yet. */
export type SessionStatus = "queued" | "running" | "waiting" | "idle" | "failed"

/** Why a session cannot go on without someone: an action to allow, or a question. */
export interface WaitReason {
  kind: "approval" | "question"
  text: string
}

export type MessageAuthor = Actor | { kind: "agent"; name: string }

export interface Message {
  /** Increasing: the order of the conversation. */
  id: number
  author: MessageAuthor
  text: string
  /** What the agent did along the way, one line each. */
  steps: string[]
  createdAt: string
}

/** A coding agent at work in one checkout. */
export interface Session {
  id: string
  projectId: string
  /** Null while no worker has made its working folder. */
  checkoutId: string | null
  /** The worker it runs on, or must run on; null for whichever comes first. */
  workerId: string | null
  title: string
  status: SessionStatus
  waiting: WaitReason | null
  startedBy: Actor
  createdAt: string
  updatedAt: string
  /** How much of its context the agent's conversation fills; null until a worker reports it. */
  contextTokens: number | null
  /** How many tokens the agent's model holds. */
  contextWindow: number | null
}

export interface Workspace {
  projects: Project[]
  workers: Worker[]
  checkouts: Checkout[]
  /** Most recently changed first. */
  sessions: Session[]
  /** As the workers' daemons last reported them. */
  processes: Process[]
}

/**
 * A long-running process on a worker (an API, a dev server) in a session's
 * folder. The daemon runs it; it keeps running after the agent's turn.
 */
/**
 * A long-running process of a project on a worker: in the project's own
 * folder there (sessionId null), or in a session's folder, on its branch.
 */
export interface Process {
  id: string
  workerId: string
  projectId: string
  sessionId: string | null
  name: string
  command: string
  /** Relative to the folder it runs in; "." for the folder itself. */
  directory: string
  status: "running" | "stopped" | "failed"
  exitCode: number | null
  /** The localhost ports it printed: they open through Foreman. */
  ports: number[]
  /** Its last lines. */
  output: string[]
}

export type ProcessAction = "stop" | "restart" | "remove"
