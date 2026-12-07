import { Bot } from "lucide-react"
import { useTranslation } from "react-i18next"

import { PersonAvatar } from "@/components/PersonAvatar"
import {
  Tooltip,
  TooltipContent,
  TooltipTrigger,
} from "@/components/ui/tooltip"
import { cn } from "@/lib/utils"

import type { Actor, Session, SessionStatus } from "./model"

/* -------------------------------------------------------------------------- */
/*  Small parts every session view uses: its status and who started it.      */
/* -------------------------------------------------------------------------- */

const DOT: Record<SessionStatus, string> = {
  // Not started yet: an open ring.
  queued: "border border-muted-foreground/60",
  running: "bg-primary",
  // The one that must catch the eye: a ring around it, and it pulses.
  waiting: "bg-attention ring-2 ring-attention/30 animate-pulse",
  idle: "bg-muted-foreground/40",
  failed: "bg-destructive",
  // Done for good: filled, but quiet.
  completed: "bg-foreground/60",
}

export function StatusDot({
  status,
  className,
}: {
  status: SessionStatus
  className?: string
}) {
  const { t } = useTranslation()
  return (
    <span
      role="img"
      aria-label={t(`workspace.status.${status}`)}
      title={t(`workspace.status.${status}`)}
      className={cn(
        "inline-block size-2 shrink-0 rounded-full",
        DOT[status],
        className
      )}
    />
  )
}

/** "ChatGPT via MCP" for an AI, the name for a person. */
export function useActorName() {
  const { t } = useTranslation()
  return (actor: Actor) =>
    actor.kind === "ai"
      ? t("workspace.viaMcp", { client: actor.client })
      : actor.name
}

/** A person's initials, or a robot for an AI. */
export function ActorIcon({
  actor,
  className,
}: {
  actor: Actor
  className?: string
}) {
  if (actor.kind === "ai")
    return (
      <span
        aria-hidden
        className={cn(
          "inline-flex size-5 shrink-0 items-center justify-center rounded-full bg-muted text-muted-foreground [&_svg]:size-3",
          className
        )}
      >
        <Bot />
      </span>
    )
  return <PersonAvatar name={actor.name} className={className} />
}

/** Who started the session, as a small label. */
export function StartedBy({ actor }: { actor: Actor }) {
  const { t } = useTranslation()
  const label =
    actor.kind === "ai"
      ? t("workspace.startedBy.ai", {
          client: actor.client,
          name: actor.onBehalfOf,
        })
      : t("workspace.startedBy.user", { name: actor.name })
  return (
    <Tooltip>
      <TooltipTrigger asChild>
        <span className="inline-flex items-center gap-1.5 text-xs text-muted-foreground">
          <ActorIcon actor={actor} className="size-4" />
          <span className="hidden truncate sm:inline">
            {actor.kind === "ai"
              ? t("workspace.viaMcp", { client: actor.client })
              : actor.name}
          </span>
        </span>
      </TooltipTrigger>
      <TooltipContent>{label}</TooltipContent>
    </Tooltip>
  )
}

const STATUS_BADGE: Record<SessionStatus, string> = {
  queued: "border-border text-muted-foreground",
  running: "border-primary/30 bg-primary/10 text-primary",
  waiting: "border-attention/40 bg-attention/10 text-attention",
  idle: "border-border text-muted-foreground",
  failed: "border-destructive/30 bg-destructive/10 text-destructive",
  completed: "border-border bg-muted text-foreground",
}

/** The status as a pill: a dot and its name. */
/** Above this share of its context a session is better continued in a new one. */
export const CONTEXT_WARN = 0.5
const CONTEXT_FULL = 0.8

/** "claude-opus-5-5" as "Opus 5.5"; an id it does not know as it is. */
export function modelName(id: string) {
  const m = /^claude-([a-z]+)-(\d+)(?:-(\d+))?$/.exec(id)
  if (!m) return id
  const family = m[1].charAt(0).toUpperCase() + m[1].slice(1)
  return m[3] ? `${family} ${m[2]}.${m[3]}` : `${family} ${m[2]}`
}

export const tokens = (n: number) =>
  n < 1000
    ? `${n}`
    : n >= 1_000_000
      ? `${(n / 1_000_000).toFixed(n % 1_000_000 ? 1 : 0)}M`
      : `${Math.round(n / 1000)}k`

/**
 * How full the agent's context is: a small bar and "52k / 200k". Amber past
 * half, when a new session would serve better; red when it is nearly full.
 */
export function ContextMeter({
  session,
  className,
}: {
  session: Pick<Session, "contextTokens" | "contextWindow">
  className?: string
}) {
  const { t } = useTranslation()
  const { contextTokens: used, contextWindow: window } = session
  if (!used) return null
  const share = window ? Math.min(used / window, 1) : null
  const label = window ? `${tokens(used)} / ${tokens(window)}` : tokens(used)
  return (
    <span
      title={t(
        share !== null && share >= CONTEXT_WARN
          ? "session.contextFull"
          : "session.context",
        { used: used.toLocaleString(), window: window?.toLocaleString() ?? "?" }
      )}
      className={cn(
        "inline-flex h-6 shrink-0 items-center gap-1.5 rounded-md px-1.5 font-mono text-xs text-muted-foreground",
        className
      )}
    >
      {share !== null && (
        <span className="h-1.5 w-10 overflow-hidden rounded-full bg-muted">
          <span
            className={cn(
              "block h-full rounded-full",
              share >= CONTEXT_FULL
                ? "bg-destructive"
                : share >= CONTEXT_WARN
                  ? "bg-amber-500"
                  : "bg-primary"
            )}
            style={{ width: `${Math.max(share * 100, 3)}%` }}
          />
        </span>
      )}
      {label}
    </span>
  )
}

export function StatusBadge({ status }: { status: SessionStatus }) {
  const { t } = useTranslation()
  return (
    <span
      className={cn(
        "inline-flex h-6 shrink-0 items-center gap-1.5 rounded-md border px-2 text-xs font-medium",
        STATUS_BADGE[status]
      )}
    >
      <StatusDot status={status} className="size-1.5" />
      {t(`workspace.status.${status}`)}
    </span>
  )
}

/** "14:17" today, "3 Dec 14:17" before. */
export function useClockTime() {
  const { i18n } = useTranslation()
  return (iso: string) => {
    const date = new Date(iso)
    const today = new Date().toDateString() === date.toDateString()
    return date.toLocaleString(i18n.language, {
      ...(today ? {} : { day: "numeric", month: "short" }),
      hour: "2-digit",
      minute: "2-digit",
    })
  }
}

/** "2 min. ago", "yesterday". */
export function useTimeAgo() {
  const { i18n } = useTranslation()
  const format = new Intl.RelativeTimeFormat(i18n.language, {
    numeric: "auto",
    style: "short",
  })
  return (iso: string) => {
    const seconds = (new Date(iso).getTime() - Date.now()) / 1000
    const units: [Intl.RelativeTimeFormatUnit, number][] = [
      ["day", 86400],
      ["hour", 3600],
      ["minute", 60],
    ]
    for (const [unit, size] of units)
      if (Math.abs(seconds) >= size)
        return format.format(Math.round(seconds / size), unit)
    return format.format(0, "minute")
  }
}
