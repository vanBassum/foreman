import {
  useEffect,
  useRef,
  useState,
  type FormEvent,
  type KeyboardEvent,
  type ReactNode,
} from "react"
import {
  CircleCheck,
  GitBranch,
  LoaderCircle,
  MessageCircleQuestion,
  Monitor,
  SendHorizontal,
  ShieldAlert,
  Sparkles,
} from "lucide-react"
import { useTranslation } from "react-i18next"

import { Markdown } from "@/components/Markdown"
import { Button } from "@/components/ui/button"
import { Input } from "@/components/ui/input"
import { Textarea } from "@/components/ui/textarea"
import { cn } from "@/lib/utils"

import {
  AttachButton,
  DropZone,
  MessageAttachments,
  PendingFiles,
  useAddFiles,
} from "./AttachmentBits"
import { pastedFiles, usePendingAttachments } from "./attachments"
import { useMessages } from "./api"
import { appUrl, localApp } from "./apps"
import type { Message, Session } from "./model"
import {
  ActorIcon,
  ContextMeter,
  StatusBadge,
  useActorName,
  useClockTime,
} from "./SessionBits"
import {
  ANY_WORKER,
  GoalChoice,
  NO_GOAL,
  WorkerChoice,
} from "./NewSessionDialog"
import { useWorkspace, type Draft } from "./WorkspaceProvider"

/* -------------------------------------------------------------------------- */
/*  One session: where it runs, who started it, the conversation, and — when */
/*  it waits — what it waits for, right above the message box.               */
/* -------------------------------------------------------------------------- */

function AgentIcon() {
  return (
    <span
      aria-hidden
      className="inline-flex size-7 shrink-0 items-center justify-center rounded-full bg-primary/10 text-primary [&_svg]:size-4"
    >
      <Sparkles />
    </span>
  )
}

/** What the agent did: small and muted, under what it said. */
function Steps({ steps }: { steps: string[] }) {
  return (
    <ul className="flex flex-col gap-1 text-xs text-muted-foreground">
      {steps.map((step, i) => (
        <li key={i} className="flex items-center gap-2">
          <CircleCheck className="size-3.5 shrink-0" />
          <span className="min-w-0 truncate" title={step}>
            {step}
          </span>
        </li>
      ))}
    </ul>
  )
}

/**
 * One message. `first` is false for a message that follows one of the same
 * author: it goes without the name and time again.
 */
function MessageItem({
  message,
  first,
  workerId,
}: {
  message: Message
  first: boolean
  /** The worker the session runs on: its localhost links open through Foreman. */
  workerId: string | null
}) {
  const actorName = useActorName()
  const clock = useClockTime()
  const author = message.author

  const header = first && (
    <span className="flex items-baseline gap-2 text-xs">
      <span className="font-medium">
        {author.kind === "agent" ? author.name : actorName(author)}
      </span>
      <span className="text-muted-foreground">{clock(message.createdAt)}</span>
    </span>
  )

  if (author.kind === "agent")
    return (
      <div className="flex gap-3">
        <div className="w-7 shrink-0">{first && <AgentIcon />}</div>
        <div className="flex max-w-[85%] min-w-0 flex-col gap-2">
          {header}
          {message.text && (
            <div className="pt-0.5">
              <Markdown
                href={(href) => {
                  const app = workerId ? localApp(href) : null
                  return app && workerId ? appUrl(workerId, app) : href
                }}
              >
                {message.text}
              </Markdown>
            </div>
          )}
          {message.steps.length > 0 && <Steps steps={message.steps} />}
        </div>
      </div>
    )

  // What a person or an AI on their behalf asked: on the right, with who it is.
  return (
    <div className="flex flex-row-reverse gap-3">
      <div className="w-7 shrink-0">
        {first && <ActorIcon actor={author} className="size-7" />}
      </div>
      <div className="flex max-w-[85%] min-w-0 flex-col items-end gap-1.5">
        {header}
        {message.text && (
          <p className="rounded-lg bg-muted px-3 py-2 text-sm break-words whitespace-pre-wrap">
            {message.text}
          </p>
        )}
        {message.attachments && message.attachments.length > 0 && (
          <MessageAttachments attachments={message.attachments} />
        )}
      </div>
    </div>
  )
}

/** While the agent works: the one sign that something happens. */
function Working() {
  const { t } = useTranslation()
  return (
    <div className="flex items-center gap-3 text-sm text-muted-foreground">
      <span className="w-7 shrink-0" />
      <LoaderCircle className="size-4 animate-spin text-primary" />
      {t("workspace.working", { agent: "Claude Code" })}
    </div>
  )
}

/** What the session waits for, and the way to answer it. */
function WaitingCard({ session }: { session: Session }) {
  const { t } = useTranslation()
  const { answer } = useWorkspace()
  const [reply, setReply] = useState("")
  const [busy, setBusy] = useState(false)
  const waiting = session.waiting
  if (!waiting) return null

  const Icon = waiting.kind === "approval" ? ShieldAlert : MessageCircleQuestion
  const respond = async (value: boolean | string) => {
    setBusy(true)
    try {
      await answer(session.id, value)
    } catch {
      // Reported already.
    } finally {
      setBusy(false)
    }
  }
  return (
    <div
      role="alert"
      className="flex flex-col gap-2 rounded-lg border border-attention/50 bg-attention/10 p-3 text-sm"
    >
      <p className="flex items-center gap-2 font-medium">
        <Icon className="size-4 text-attention" />
        {t(
          waiting.kind === "approval"
            ? "workspace.waiting.approval"
            : "workspace.waiting.question"
        )}
      </p>
      <p className="whitespace-pre-wrap">{waiting.text}</p>
      {waiting.kind === "approval" ? (
        <div className="flex gap-2">
          <Button size="sm" disabled={busy} onClick={() => respond(true)}>
            {t("workspace.approve")}
          </Button>
          <Button
            size="sm"
            variant="outline"
            disabled={busy}
            onClick={() => respond(false)}
          >
            {t("workspace.deny")}
          </Button>
        </div>
      ) : (
        <form
          className="flex gap-2"
          onSubmit={(e) => {
            e.preventDefault()
            if (reply.trim()) void respond(reply.trim())
          }}
        >
          <Input
            value={reply}
            onChange={(e) => setReply(e.target.value)}
            placeholder={t("workspace.answerPlaceholder")}
            className="h-7 bg-background"
          />
          <Button size="sm" type="submit" disabled={!reply.trim() || busy}>
            {t("workspace.reply")}
          </Button>
        </form>
      )}
    </div>
  )
}

function Composer({
  projectId,
  onSend,
  footer,
  autoFocus,
}: {
  /** Where attached files are uploaded to. */
  projectId: string
  /** Rejects (after a toast) when the message did not go. */
  onSend: (text: string, attachmentIds: string[]) => Promise<void>
  /** Beside the attach button: who answers. */
  footer: ReactNode
  autoFocus?: boolean
}) {
  const { t } = useTranslation()
  const [text, setText] = useState("")
  const [busy, setBusy] = useState(false)
  const pending = usePendingAttachments(projectId)
  const addFiles = useAddFiles(pending)
  // Text, files or both; files only once all of them are uploaded.
  const ready =
    (text.trim() !== "" || pending.ids.length > 0) && !pending.blocked && !busy

  const submit = async (e?: FormEvent) => {
    e?.preventDefault()
    if (!ready) return
    setBusy(true)
    try {
      await onSend(text.trim(), pending.ids)
      setText("")
      pending.clear(true)
    } catch {
      // Reported already; the text and files stay to send again.
    } finally {
      setBusy(false)
    }
  }
  // Enter sends; Shift+Enter is a new line.
  const onKeyDown = (e: KeyboardEvent) => {
    if (e.key === "Enter" && !e.shiftKey && !e.nativeEvent.isComposing) {
      e.preventDefault()
      void submit()
    }
  }

  return (
    <DropZone pending={pending}>
      <form
        onSubmit={submit}
        className="rounded-lg border bg-card shadow-xs focus-within:border-ring"
      >
        <PendingFiles pending={pending} />
        <Textarea
          value={text}
          onChange={(e) => setText(e.target.value)}
          onKeyDown={onKeyDown}
          onPaste={(e) => {
            const files = pastedFiles(e.clipboardData)
            if (files.length === 0) return
            e.preventDefault()
            addFiles(files)
          }}
          rows={2}
          autoFocus={autoFocus}
          placeholder={t("workspace.messagePlaceholder")}
          className="min-h-0 resize-none border-0 bg-transparent shadow-none focus-visible:ring-0 dark:bg-transparent"
        />
        <div className="flex items-center justify-between gap-2 px-2 pb-1.5">
          <AttachButton pending={pending} disabled={busy} />
          <span className="min-w-0 flex-1 truncate text-xs text-muted-foreground">
            {footer}
          </span>
          <Button
            type="submit"
            size="icon-sm"
            disabled={!ready}
            aria-label={t("workspace.send")}
            title={
              pending.blocked ? t("attachments.waitForUploads") : undefined
            }
          >
            <SendHorizontal />
          </Button>
        </div>
      </form>
    </DropZone>
  )
}

export function SessionView({
  session,
  header = true,
}: {
  session: Session
  /** Without its own heading: on a phone the page's bar names the session, and Info has the rest. */
  header?: boolean
}) {
  const { t } = useTranslation()
  const { projects, checkouts, workers, send } = useWorkspace()
  const project = projects.find((p) => p.id === session.projectId)
  const checkout = checkouts.find((c) => c.id === session.checkoutId)
  const worker = workers.find(
    (w) => w.id === (checkout?.workerId ?? session.workerId)
  )
  const messages = useMessages(session.id)
  const count = messages.data?.length ?? 0

  // New messages come in at the bottom: keep them in view.
  const list = useRef<HTMLDivElement>(null)
  useEffect(() => {
    list.current?.scrollTo({ top: list.current.scrollHeight })
  }, [count, session.status])

  // When the list gets shorter (a phone's keyboard comes up), the newest
  // message stays in view, unless the user had scrolled up to read.
  const atBottom = useRef(true)
  useEffect(() => {
    const el = list.current
    if (!el) return
    const observer = new ResizeObserver(() => {
      if (atBottom.current) el.scrollTop = el.scrollHeight
    })
    observer.observe(el)
    return () => observer.disconnect()
  }, [])

  return (
    <div className="flex min-h-0 flex-1">
      <div className="flex min-w-0 flex-1 flex-col">
        {header && (
          <div className="flex min-h-11 shrink-0 flex-wrap items-center gap-x-2 gap-y-1 border-b px-4 py-2">
            <h2 className="mr-auto flex min-w-0 items-baseline gap-1.5">
              <span className="truncate font-semibold">{project?.name}</span>
              <span className="truncate text-sm text-muted-foreground">
                / {session.title}
              </span>
            </h2>
            {checkout && (
              <Chip icon={<GitBranch />} mono>
                {checkout.branch}
              </Chip>
            )}
            {worker && (
              <Chip
                icon={<Monitor />}
                title={worker.online ? undefined : t("workspace.workerOffline")}
              >
                <span className={cn(!worker.online && "text-muted-foreground")}>
                  {worker.name}
                </span>
              </Chip>
            )}
            <ContextMeter session={session} />
            <StatusBadge status={session.status} />
          </div>
        )}

        <div
          ref={list}
          onScroll={(e) => {
            const el = e.currentTarget
            atBottom.current =
              el.scrollHeight - el.scrollTop - el.clientHeight < 48
          }}
          className="flex min-h-0 flex-1 flex-col gap-4 overflow-y-auto overscroll-contain p-4 max-md:px-3"
        >
          {messages.data ? (
            <>
              {messages.data.map((m, i) => (
                <MessageItem
                  key={m.id}
                  message={m}
                  first={!sameAuthor(messages.data[i - 1], m)}
                  workerId={worker?.id ?? null}
                />
              ))}
              {session.status === "running" && <Working />}
            </>
          ) : (
            <p className="m-auto text-sm text-muted-foreground">
              {t(messages.isError ? "common.error" : "common.loading")}
            </p>
          )}
        </div>

        {/* Clear of a phone's home indicator. */}
        <div className="flex shrink-0 flex-col gap-2 p-3 pt-0 pb-[max(--spacing(3),env(safe-area-inset-bottom))]">
          <WaitingCard key={`wait-${session.id}`} session={session} />
          <Composer
            key={`compose-${session.id}`}
            projectId={session.projectId}
            onSend={(text, attachmentIds) =>
              send(session.id, text, attachmentIds)
            }
            footer={
              worker
                ? t("workspace.agentOn", {
                    agent: "Claude Code",
                    worker: worker.name,
                  })
                : t("workspace.noWorkerYet")
            }
          />
        </div>
      </div>
    </div>
  )
}

/**
 * A new session before its first message: an empty chat to type that
 * message in. Sending it starts the session, which then takes this tab.
 */
export function DraftView({
  draft,
  header = true,
}: {
  draft: Draft
  header?: boolean
}) {
  const { t } = useTranslation()
  const { projects, createSession } = useWorkspace()
  const project = projects.find((p) => p.id === draft.projectId)
  const [workerId, setWorkerId] = useState(ANY_WORKER)
  const [goalId, setGoalId] = useState(draft.goalId ?? NO_GOAL)

  return (
    <div className="flex min-h-0 min-w-0 flex-1 flex-col">
      {header && (
        <div className="flex min-h-11 shrink-0 items-center border-b px-4 py-2">
          <h2 className="flex min-w-0 items-baseline gap-1.5">
            <span className="truncate font-semibold">{project?.name}</span>
            <span className="truncate text-sm text-muted-foreground">
              / {t("newSession.title")}
            </span>
          </h2>
        </div>
      )}

      <p className="m-auto max-w-xs p-6 text-center text-sm text-muted-foreground">
        {t("newSession.messagePlaceholder")}
      </p>

      <div className="flex shrink-0 flex-col gap-2 p-3 pt-0 pb-[max(--spacing(3),env(safe-area-inset-bottom))]">
        <div className="flex flex-wrap gap-2">
          <WorkerChoice
            projectId={draft.projectId}
            value={workerId}
            onValueChange={setWorkerId}
            className="max-w-56"
          />
          <GoalChoice
            projectId={draft.projectId}
            value={goalId}
            onValueChange={setGoalId}
            className="max-w-56"
          />
        </div>
        <Composer
          key={`compose-${draft.id}`}
          projectId={draft.projectId}
          autoFocus
          onSend={(text, attachmentIds) =>
            createSession(
              {
                projectId: draft.projectId,
                workerId: workerId === ANY_WORKER ? null : workerId,
                title: "",
                message: text,
                goalId: goalId === NO_GOAL ? null : goalId,
                attachmentIds,
              },
              draft.id
            )
          }
          footer={t("newSession.firstMessageStarts")}
        />
      </div>
    </div>
  )
}

function sameAuthor(a: Message | undefined, b: Message) {
  if (!a || a.author.kind !== b.author.kind) return false
  if (a.author.kind === "ai" && b.author.kind === "ai")
    return a.author.client === b.author.client
  if (a.author.kind === "ai" || b.author.kind === "ai") return false
  return a.author.name === b.author.name
}

function Chip({
  icon,
  mono,
  title,
  className,
  children,
}: {
  icon: ReactNode
  mono?: boolean
  title?: string
  className?: string
  children: ReactNode
}) {
  return (
    <span
      title={title}
      className={cn(
        "inline-flex h-6 max-w-48 shrink-0 items-center gap-1.5 rounded-md px-1.5 text-xs text-muted-foreground [&_svg]:size-3.5 [&_svg]:shrink-0 [&_svg]:text-muted-foreground",
        mono && "font-mono",
        className
      )}
    >
      {icon}
      <span className="truncate">{children}</span>
    </span>
  )
}
