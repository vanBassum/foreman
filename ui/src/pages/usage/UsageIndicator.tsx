import { useState } from "react"
import { useTranslation } from "react-i18next"
import { Lock } from "lucide-react"

import {
  Popover,
  PopoverContent,
  PopoverTrigger,
} from "@/components/ui/popover"
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select"
import {
  SidebarMenu,
  SidebarMenuButton,
  SidebarMenuItem,
  useSidebar,
} from "@/components/ui/sidebar"
import type { TranslationKey } from "@/i18n"
import { formatRelative, formatWhen } from "@/lib/format"
import { cn } from "@/lib/utils"

import {
  lastUpdated,
  level,
  ordered,
  pace,
  tightest,
  useNow,
  useUsage,
  windowState,
  type Level,
  type UsageReport,
  type UsageWindow,
  type WorkerUsage,
} from "./usage"

/* -------------------------------------------------------------------------- */
/*  Claude subscription usage at the foot of the menu: the five hours and     */
/*  the week of one worker, always in sight, as bars with the even pace       */
/*  marked; folded to icons, a ring with the limit closest to full. The       */
/*  details of every limit are in a popover. Workers are picked one at a      */
/*  time: each may be signed in with another account, so their percentages   */
/*  are never added up.                                                       */
/* -------------------------------------------------------------------------- */

const WORKER_STORAGE = "foreman.usageWorker"

const PROBLEMS: Record<string, TranslationKey> = {
  no_report: "usage.problem.no_report",
  no_limits: "usage.problem.no_limits",
  not_local: "usage.problem.not_local",
  failed: "usage.problem.failed",
}

const LEVEL_STROKE: Record<Level, string> = {
  normal: "stroke-primary",
  warning: "stroke-amber-500",
  critical: "stroke-destructive",
}

const LEVEL_BAR: Record<Level, string> = {
  normal: "bg-primary",
  warning: "bg-amber-500",
  critical: "bg-destructive",
}

/** A ring filled to the percentage; an empty, dashed ring when nothing is known. */
function Ring({
  window,
  className,
}: {
  window: UsageWindow | null
  className?: string
}) {
  const r = 7
  const c = 2 * Math.PI * r
  return (
    <svg
      viewBox="0 0 18 18"
      className={cn("size-4 shrink-0 -rotate-90", className)}
      aria-hidden
    >
      <circle
        cx="9"
        cy="9"
        r={r}
        fill="none"
        strokeWidth="2.5"
        className="stroke-muted-foreground/25"
        strokeDasharray={window ? undefined : "2 2"}
      />
      {window && (
        <circle
          cx="9"
          cy="9"
          r={r}
          fill="none"
          strokeWidth="2.5"
          strokeLinecap="round"
          className={LEVEL_STROKE[level(window)]}
          strokeDasharray={`${(c * window.percent) / 100} ${c}`}
        />
      )}
    </svg>
  )
}

function useWindowLabel() {
  const { t } = useTranslation()
  return (window: UsageWindow) => {
    switch (window.kind) {
      case "session":
        return t("usage.window.session")
      case "weekly_all":
        return t("usage.window.weeklyAll")
      case "weekly_scoped":
        return window.model
          ? t("usage.window.weeklyModel", { model: window.model })
          : t("usage.window.weeklyScoped")
      default:
        return window.model ? `${window.kind} · ${window.model}` : window.kind
    }
  }
}

/** One limit in the menu itself: a short name, a bar with the even pace marked, the percentage. */
function MiniBar({
  label,
  window,
  now,
}: {
  label: string
  window: UsageWindow | undefined
  now: number
}) {
  const { t } = useTranslation()
  const state = window ? windowState(window, now) : "reset"
  const known = window && state !== "reset" ? window : null
  const even = known ? pace(known, now) : null
  return (
    <span className="flex items-center gap-2 text-xs">
      <span className="w-9 shrink-0 text-muted-foreground">{label}</span>
      <span className="relative h-1.5 min-w-0 flex-1 overflow-hidden rounded-full bg-muted">
        {known && (
          <span
            className={cn(
              "block h-full rounded-full",
              LEVEL_BAR[level(known)],
              state === "stale" && "opacity-50"
            )}
            style={{ width: `${Math.min(100, known.percent)}%` }}
          />
        )}
        {even !== null && (
          <span
            className="absolute inset-y-0 w-0.5 -translate-x-1/2 bg-foreground/70"
            style={{ left: `${even}%` }}
          />
        )}
      </span>
      <span
        className={cn(
          "w-8 shrink-0 text-right tabular-nums",
          known && level(known) !== "normal"
            ? "font-semibold text-foreground"
            : "text-muted-foreground"
        )}
      >
        {known
          ? t("usage.percent", { percent: Math.round(known.percent) })
          : "—"}
      </span>
    </span>
  )
}

function WindowRow({ window, now }: { window: UsageWindow; now: number }) {
  const { t } = useTranslation()
  const label = useWindowLabel()
  const state = windowState(window, now)
  const percent = Math.round(window.percent)
  const even = state === "reset" ? null : pace(window, now)
  const ahead = even === null ? 0 : Math.round(window.percent - even)

  return (
    <li className="flex flex-col gap-1">
      <div className="flex items-baseline justify-between gap-2">
        <span className="font-medium">{label(window)}</span>
        <span
          className={cn(
            "tabular-nums",
            state === "reset" ? "text-muted-foreground" : "font-semibold"
          )}
        >
          {state === "reset" ? "—" : t("usage.percent", { percent })}
        </span>
      </div>
      <div className="relative h-1.5 w-full overflow-hidden rounded-full bg-muted">
        {state !== "reset" && (
          <div
            className={cn(
              "h-full rounded-full",
              LEVEL_BAR[level(window)],
              state === "stale" && "opacity-50"
            )}
            style={{ width: `${Math.min(100, window.percent)}%` }}
          />
        )}
        {/* Where it would be, spent evenly over the window. */}
        {even !== null && (
          <div
            className="absolute inset-y-0 w-0.5 -translate-x-1/2 bg-foreground/70"
            style={{ left: `${even}%` }}
          />
        )}
      </div>
      {even !== null && (
        <div
          className={cn(
            "text-muted-foreground",
            ahead >= 5 && "text-amber-600 dark:text-amber-400"
          )}
        >
          {t(
            ahead > 0
              ? "usage.paceAhead"
              : ahead < 0
                ? "usage.paceBehind"
                : "usage.paceEven",
            { pace: Math.round(even), points: Math.abs(ahead) }
          )}
        </div>
      )}
      <div className="text-muted-foreground">
        {state === "reset"
          ? t("usage.resetSince", {
              when: formatWhen(window.resetsAt!, now),
            })
          : window.resetsAt
            ? t("usage.resets", {
                relative: formatRelative(window.resetsAt, now),
                when: formatWhen(window.resetsAt, now),
              })
            : t("usage.resetUnknown")}
        {state === "stale" && (
          <span className="text-amber-600 dark:text-amber-400">
            {" · "}
            {t("usage.readAt", {
              relative: formatRelative(window.observedAt, now),
            })}
          </span>
        )}
      </div>
    </li>
  )
}

function ReportDetails({ worker, now }: { worker: WorkerUsage; now: number }) {
  const { t } = useTranslation()
  const report: UsageReport | null = worker.usage
  const updated = lastUpdated(report)

  if (!report || (report.windows.length === 0 && !report.problem))
    return (
      <p className="text-muted-foreground">
        {worker.online ? t("usage.noneYet") : t("usage.noneOffline")}
      </p>
    )

  return (
    <div className="flex flex-col gap-3">
      {report.windows.length > 0 && (
        <ul className="flex flex-col gap-3">
          {ordered(report.windows).map((w) => (
            <WindowRow
              key={`${w.kind}:${w.model ?? ""}`}
              window={w}
              now={now}
            />
          ))}
        </ul>
      )}
      {report.problem && (
        <p className="rounded-md bg-muted px-2 py-1.5 text-muted-foreground">
          {t(PROBLEMS[report.problem] ?? "usage.problem.failed")}
        </p>
      )}
      <div className="flex flex-col gap-0.5 text-muted-foreground">
        {updated && (
          <span>
            {t("usage.updated", {
              relative: formatRelative(updated, now),
              when: formatWhen(updated, now),
            })}
          </span>
        )}
        {!worker.online && <span>{t("usage.workerOffline")}</span>}
        {report.extraUsage !== null && (
          <span>
            {report.extraUsage ? t("usage.extraOn") : t("usage.extraOff")}
          </span>
        )}
      </div>
    </div>
  )
}

/** The worker to show: the one picked before, else the one read most lately. */
function useSelectedWorker(workers: WorkerUsage[]) {
  const [picked, setPicked] = useState(
    () => localStorage.getItem(WORKER_STORAGE) ?? ""
  )
  const pick = (id: string) => {
    localStorage.setItem(WORKER_STORAGE, id)
    setPicked(id)
  }
  const newest = [...workers].sort((a, b) =>
    (lastUpdated(b.usage) ?? "").localeCompare(lastUpdated(a.usage) ?? "")
  )[0]
  return [workers.find((w) => w.workerId === picked) ?? newest, pick] as const
}

export function UsageIndicator() {
  const { t } = useTranslation()
  const { isMobile } = useSidebar()
  const now = useNow()
  const { data: workers = [] } = useUsage()
  const [selected, pick] = useSelectedWorker(workers)

  // No worker of their own: nothing of theirs to show.
  if (!selected) return null

  const top = tightest(selected.usage, now)
  const windows = selected.usage?.windows ?? []
  const summary = top
    ? t("usage.summary", {
        percent: Math.round(top.percent),
        worker: selected.workerName,
      })
    : t("usage.summaryUnknown", { worker: selected.workerName })

  return (
    <SidebarMenu>
      <SidebarMenuItem>
        <Popover>
          <PopoverTrigger asChild>
            <SidebarMenuButton
              aria-label={t("usage.title")}
              title={summary}
              className="h-auto py-1.5 data-[state=open]:bg-sidebar-accent"
            >
              {/* Folded to icons: the ring alone. */}
              <Ring
                window={top}
                className="hidden group-data-[collapsible=icon]:block"
              />
              <span className="flex min-w-0 flex-1 flex-col gap-1 group-data-[collapsible=icon]:hidden">
                <MiniBar
                  label={t("usage.short.session")}
                  window={windows.find((w) => w.kind === "session")}
                  now={now}
                />
                <MiniBar
                  label={t("usage.short.week")}
                  window={windows.find((w) => w.kind === "weekly_all")}
                  now={now}
                />
              </span>
            </SidebarMenuButton>
          </PopoverTrigger>
          <PopoverContent
            side={isMobile ? "top" : "right"}
            align="end"
            className="w-80 gap-3"
          >
            <div className="flex flex-col gap-1">
              <span className="text-sm font-semibold">{t("usage.title")}</span>
              <span className="flex items-center gap-1 text-muted-foreground">
                <Lock className="size-3 shrink-0" />
                {t("usage.private")}
              </span>
            </div>
            {workers.length > 1 ? (
              <Select value={selected.workerId} onValueChange={pick}>
                <SelectTrigger
                  size="sm"
                  className="w-full"
                  aria-label={t("usage.worker")}
                >
                  <SelectValue />
                </SelectTrigger>
                <SelectContent>
                  {workers.map((w) => (
                    <SelectItem key={w.workerId} value={w.workerId}>
                      {w.workerName}
                      {!w.online && ` (${t("workspace.workerOffline")})`}
                    </SelectItem>
                  ))}
                </SelectContent>
              </Select>
            ) : (
              <span className="text-muted-foreground">
                {t("usage.onWorker", { worker: selected.workerName })}
              </span>
            )}
            <ReportDetails worker={selected} now={now} />
          </PopoverContent>
        </Popover>
      </SidebarMenuItem>
    </SidebarMenu>
  )
}
