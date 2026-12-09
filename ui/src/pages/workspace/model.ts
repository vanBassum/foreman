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
  /** Workers their owners shared in it, each with everyone in it or with members named. */
  sharedWorkers: WorkerShare[]
  /** The workers the user may run its sessions on: their own and those shared with them here. */
  usableWorkers: string[]
}

/**
 * A worker its owner shared in one project, and in that one alone. By
 * default a worker serves only its owner.
 */
export interface WorkerShare {
  workerId: string
  workerName: string
  owner: Member
  /** Everyone in the project, also who joins later; otherwise only `members`. */
  allMembers: boolean
  /** User ids; empty when `allMembers`. */
  members: string[]
  sharedAt: string
}

/** A machine that does the work (the daemon). */
export interface Worker {
  id: string
  name: string
  online: boolean
  /** The user's own; otherwise someone's in a shared project, named by `owner`. */
  mine: boolean
  owner?: string
  /** How many sessions may run on it at once, as its owner set it; null: the worker's own setting (`workerCapacity`). */
  maxSessions: number | null
  /** What the worker's own setting asks for; null until it has polled. */
  workerCapacity: number | null
  /** Sessions running (or waiting) on it now. */
  activeSessions: number
}

/** A session's working folder on a worker: every repository of the project, on the session's own branch. */
export interface Checkout {
  id: string
  projectId: string
  workerId: string
  branch: string
  path: string
}

/** A repository of a personal checkout: the address to clone, or why it cannot be cloned off the worker. */
export interface LocalRepository {
  name: string
  url: string | null
  problem: "worker_path" | "unsupported_address" | null
}

/**
 * The project in a checkout of the person's own, on the computer they use:
 * the foreman-local:// link "foreman-worker local" opens there, and the same as
 * a command. It lies under that computer's root ("C:\Workspace\<folder>"),
 * never in a worker's folders.
 */
export interface LocalCheckout {
  projectName: string
  folder: string
  /** The session's branch on its worker, to mention: the checkout is never switched to it. */
  branch: string | null
  repositories: LocalRepository[]
  link: string
  command: string
}

/**
 * Who acts in Foreman: a person, or an AI that a person connected over MCP
 * (it acts on their behalf). An orchestrator is just such an AI.
 */
export type Actor =
  | { kind: "user"; name: string }
  | { kind: "ai"; client: string; onBehalfOf: string }

/**
 * Queued: no worker has taken it up yet. Idle: the turn is over, nothing is asked;
 * not done. Completed: an orchestrator (an AI over MCP) declared it done.
 */
export type SessionStatus =
  "queued" | "running" | "waiting" | "idle" | "failed" | "completed"

/** Why a session cannot go on without someone: an action to allow, or a question. */
export interface WaitReason {
  kind: "approval" | "question"
  text: string
}

export type MessageAuthor = Actor | { kind: "agent"; name: string }

/** A file that went with a message, or one uploaded and not sent yet. */
export interface Attachment {
  id: string
  name: string
  contentType: string
  /** In bytes. */
  size: number
  /** A PNG, JPEG, GIF or WebP by its bytes: shown inline. Anything else is a download. */
  image: boolean
}

export interface Message {
  /** Increasing: the order of the conversation. */
  id: number
  author: MessageAuthor
  text: string
  /** What the agent did along the way, one line each. */
  steps: string[]
  createdAt: string
  /** The files that went with it; left out when none did. */
  attachments?: Attachment[]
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
  /** How many tokens the agent's context holds: the model's window, or the session's context limit when smaller. */
  contextWindow: number | null
  /** The model the agent runs on, e.g. "claude-opus-5-5". */
  model: string
  /** How many tokens the agent's conversation may grow to before it is compacted. */
  contextLimit: number
  /** How thoroughly the agent works: low, medium, high, xhigh or max. */
  effort: string
  /** What the agent has used so far, over all its turns. */
  usage: SessionUsage | null
  /** When it was put out of the active list; null while it is active. */
  /** Someone stopped it: its worker ends the agent at its next poll. */
  stopping: boolean
  /** The agent reported the work done since people last wrote: a signal, not completion. */
  doneReported: boolean
  /** The goal of the project it works towards; null for none. */
  goalId: string | null
  /** Its last integration into a target branch, apart from its status; null if none was asked for. */
  integration: SessionIntegration | null
}

/** An orchestrator's request to merge a session's branch into a target branch, in brief. */
export interface SessionIntegration {
  id: string
  target: string
  state: "pending" | "integrated" | "conflict" | "failed"
  requestedAt: string
}

/** A session's use of the model, as Claude Code reports it. */
export interface SessionUsage {
  /** Model calls, its subagents' included. */
  calls: number
  /** Input neither read from nor written to the prompt cache. */
  inputTokens: number
  outputTokens: number
  cacheReadTokens: number
  cacheWriteTokens: number
  /** The most the context has held at one call. */
  peakContextTokens: number | null
}

/** Set by people (or their AI), never derived from the sessions. */
export type GoalStatus = "open" | "inProgress" | "done" | "cancelled"

export const GOAL_STATUSES: GoalStatus[] = [
  "open",
  "inProgress",
  "done",
  "cancelled",
]

/** How many sessions work towards a goal, by their status. */
export interface GoalSessions {
  total: number
  queued: number
  running: number
  waiting: number
  idle: number
  failed: number
  completed: number
}

/** Something a project means to reach; sessions may work towards it. */
export interface Goal {
  id: string
  projectId: string
  title: string
  /** Markdown; empty when the title says it all. */
  description: string
  status: GoalStatus
  createdBy: Actor
  createdAt: string
  updatedAt: string
  sessions: GoalSessions
}

export interface Workspace {
  projects: Project[]
  workers: Worker[]
  checkouts: Checkout[]
  /** Most recently changed first. */
  sessions: Session[]
  /** As the workers' daemons last reported them. */
  processes: Process[]
  /** Those still to reach first, then done and cancelled. */
  goals: Goal[]
  /** One for every project. */
  environments: Environment[]
}

/**
 * Where a project's environment stands: no worker set (none), its worker has
 * not taken it up (waiting), switching (applying), running, or the last
 * change failed and it runs what ran before (failed).
 */
export type EnvironmentStatus =
  "none" | "waiting" | "applying" | "running" | "failed"

export interface EnvironmentRepository {
  id: string
  name: string
  /** What it should run: a branch, tag or commit; null for the default branch. */
  ref: string | null
  /** The commit it runs, as its worker reports it. */
  commit: string | null
}

/** A process the environment runs, as set; how it runs is among the workspace's processes. */
export interface EnvironmentProcess {
  id: string
  name: string
  command: string
  /** Relative to the environment's folder; "." for the folder itself. */
  directory: string
}

/**
 * A project's development environment: its own folder on one worker, every
 * repository on a ref, and the apps running there as processes. It runs
 * apart from the sessions; switching to another ref needs no agent.
 */
export interface Environment {
  projectId: string
  workerId: string | null
  /** Goes up with every change; the worker carries out the latest. */
  generation: number
  status: EnvironmentStatus
  /** Why the latest change failed. */
  error: string | null
  repositories: EnvironmentRepository[]
  processes: EnvironmentProcess[]
}

/**
 * A long-running process of a project on a worker: of the project's
 * environment (sessionId null), or a session's own, in its folder on its
 * branch, to try something apart.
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
