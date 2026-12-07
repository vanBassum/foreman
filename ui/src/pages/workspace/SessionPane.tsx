import { useState, type ReactNode } from "react"
import { ChevronRight, Columns2, Plus, Square, X } from "lucide-react"
import { useTranslation } from "react-i18next"
import { Link } from "react-router-dom"

import { Button } from "@/components/ui/button"
import type { TranslationKey } from "@/i18n"
import { cn } from "@/lib/utils"

import type { Session } from "./model"
import { StatusBadge, StatusDot } from "./SessionBits"
import { isBusy, SessionMenu, useStopSession } from "./SessionMenu"
import { DraftView, SessionView } from "./SessionView"
import {
  ProcessList,
  SessionTerminals,
  useProjectProcesses,
  useSessionTerminals,
} from "./ToolPanel"
import { MAX_PANES, useWorkspace, type Pane } from "./WorkspaceProvider"

/* -------------------------------------------------------------------------- */
/*  A pane: a row of session tabs and the session in front, with its own     */
/*  header: where it belongs, how it stands, and its views (the chat, its    */
/*  terminals, the project's processes). Several panes stand side by side;   */
/*  the focused one is where the sidebar opens sessions.                     */
/* -------------------------------------------------------------------------- */

type View = "chat" | "terminals" | "processes"

const VIEWS: { id: View; label: TranslationKey }[] = [
  { id: "chat", label: "tools.chat" },
  { id: "terminals", label: "tools.terminals" },
  { id: "processes", label: "tools.processes" },
]

/** The session in front: its header, and the chosen view below it. */
function ActiveSession({ session }: { session: Session }) {
  const { t } = useTranslation()
  const { projects } = useWorkspace()
  const stop = useStopSession()
  const [view, setView] = useState<View>("chat")
  const project = projects.find((p) => p.id === session.projectId)
  const counts: Record<View, number> = {
    chat: 0,
    terminals: useSessionTerminals(session).length,
    processes: useProjectProcesses(session).length,
  }

  return (
    <>
      <header className="flex shrink-0 flex-col gap-1 border-b px-3 pt-2">
        <div className="flex min-h-8 items-center gap-2">
          <div className="flex min-w-0 flex-1 items-center gap-1 text-sm">
            {project && (
              <>
                <Link
                  to={`/projects/${encodeURIComponent(project.id)}`}
                  className="max-w-[40%] shrink-0 truncate text-muted-foreground hover:text-foreground"
                >
                  {project.name}
                </Link>
                <ChevronRight className="size-3.5 shrink-0 text-muted-foreground" />
              </>
            )}
            <h2 className="min-w-0 truncate font-medium" title={session.title}>
              {session.title}
            </h2>
          </div>
          <StatusBadge status={session.status} />
          {isBusy(session) && (
            <Button
              variant="ghost"
              size="sm"
              className="max-lg:hidden"
              disabled={session.stopping}
              title={t("details.stopHint")}
              onClick={() => void stop(session)}
            >
              <Square />
              {t(session.stopping ? "details.stopping" : "details.stop")}
            </Button>
          )}
          <SessionMenu session={session} showOpen={false} />
        </div>
        <div role="tablist" className="-mx-1 flex gap-1">
          {VIEWS.map(({ id, label }) => (
            <button
              key={id}
              type="button"
              role="tab"
              aria-selected={view === id}
              onClick={() => setView(id)}
              className={cn(
                "relative inline-flex h-8 items-center gap-1.5 px-1.5 text-xs text-muted-foreground transition-colors hover:text-foreground",
                "after:absolute after:inset-x-1 after:bottom-0 after:h-0.5 after:rounded-full after:bg-primary after:opacity-0",
                view === id && "text-foreground after:opacity-100"
              )}
            >
              {t(label)}
              {counts[id] > 0 && (
                <span className="rounded-full bg-muted px-1.5 text-[10px] text-muted-foreground tabular-nums">
                  {counts[id]}
                </span>
              )}
            </button>
          ))}
        </div>
      </header>

      {/* The chat stays mounted, so its draft and scroll survive a look at the terminals. */}
      <div className="relative min-h-0 flex-1">
        <div
          className={cn(
            "absolute inset-0 flex flex-col",
            view !== "chat" && "invisible"
          )}
        >
          <SessionView session={session} />
        </div>
        {view === "terminals" && (
          <div className="absolute inset-0">
            <SessionTerminals session={session} />
          </div>
        )}
        {view === "processes" && (
          <div className="absolute inset-0">
            <ProcessList session={session} />
          </div>
        )}
      </div>
    </>
  )
}

export function SessionPane({
  pane,
  trailing,
}: {
  pane: Pane
  /** At the tab bar's right end, after its own buttons. */
  trailing?: ReactNode
}) {
  const { t } = useTranslation()
  const {
    sessions,
    projects,
    drafts,
    panes,
    focusedPaneId,
    focusPane,
    openSession,
    closeTab,
    startNewSession,
  } = useWorkspace()
  const focused = pane.id === focusedPaneId && panes.length > 1
  const active = sessions.find((s) => s.id === pane.active)
  const projectName = (projectId: string) =>
    projects.find((p) => p.id === projectId)?.name ?? ""
  const activeDraft = drafts.find((d) => d.id === pane.active)
  const canSplit = panes.length < MAX_PANES && pane.tabs.length > 1 && active
  const draftTitle = t("newSession.title")

  return (
    <section
      aria-label={active?.title ?? (activeDraft && draftTitle)}
      className="flex h-full min-w-0 flex-col"
      onMouseDownCapture={() => focusPane(pane.id)}
    >
      <div className="flex h-9 shrink-0 items-stretch border-b bg-sidebar/50">
        <div
          role="tablist"
          className="flex min-w-0 flex-1 items-stretch overflow-x-auto"
        >
          {pane.tabs.map((id) => {
            const session = sessions.find((s) => s.id === id)
            const projectId =
              session?.projectId ?? drafts.find((d) => d.id === id)?.projectId
            if (!projectId) return null
            const title = session?.title ?? draftTitle
            const selected = id === pane.active
            return (
              <div
                key={id}
                title={`${projectName(projectId)} · ${title}`}
                className={cn(
                  "group/tab relative -mb-px flex shrink-0 items-center border-r text-xs",
                  // The tab in front sits on the session: no rule between them.
                  selected && "bg-background",
                  selected &&
                    focused &&
                    "before:absolute before:inset-x-0 before:top-0 before:h-0.5 before:bg-primary"
                )}
              >
                <button
                  type="button"
                  role="tab"
                  aria-selected={selected}
                  onClick={() => openSession(id)}
                  className={cn(
                    "flex h-full items-center gap-1.5 pr-1 pl-3",
                    selected
                      ? "font-medium text-foreground"
                      : "text-muted-foreground hover:text-foreground"
                  )}
                >
                  {session ? (
                    <StatusDot status={session.status} />
                  ) : (
                    <Plus className="size-3" />
                  )}
                  <span className="max-w-40 truncate">{title}</span>
                </button>
                <button
                  type="button"
                  aria-label={t("workspace.closeTab", { title })}
                  onClick={() => closeTab(pane.id, id)}
                  className={cn(
                    "mr-1 rounded-sm p-0.5 text-muted-foreground hover:bg-muted hover:text-foreground",
                    !selected &&
                      "opacity-0 group-hover/tab:opacity-100 focus-visible:opacity-100"
                  )}
                >
                  <X className="size-3" />
                </button>
              </div>
            )
          })}
          <Button
            variant="ghost"
            size="icon-sm"
            className="my-auto ml-1 shrink-0"
            aria-label={t("workspace.newSession")}
            title={t("workspace.newSession")}
            onClick={() =>
              startNewSession(active?.projectId ?? activeDraft?.projectId)
            }
          >
            <Plus />
          </Button>
        </div>
        {canSplit && (
          <Button
            variant="ghost"
            size="icon-sm"
            className="my-auto mr-1 hidden shrink-0 md:inline-flex"
            aria-label={t("workspace.split")}
            title={t("workspace.split")}
            onClick={() => openSession(active.id, { split: true })}
          >
            <Columns2 />
          </Button>
        )}
        {trailing && <div className="my-auto mr-1 shrink-0">{trailing}</div>}
      </div>

      {active ? (
        <ActiveSession key={active.id} session={active} />
      ) : activeDraft ? (
        <>
          <header className="flex min-h-11 shrink-0 items-center gap-1 border-b px-3 text-sm">
            <span className="max-w-[40%] shrink-0 truncate text-muted-foreground">
              {projectName(activeDraft.projectId)}
            </span>
            <ChevronRight className="size-3.5 shrink-0 text-muted-foreground" />
            <h2 className="min-w-0 truncate font-medium">{draftTitle}</h2>
          </header>
          <DraftView key={activeDraft.id} draft={activeDraft} />
        </>
      ) : (
        <p className="m-auto max-w-xs p-6 text-center text-sm text-muted-foreground">
          {t("workspace.noSessionOpen")}
        </p>
      )}
    </section>
  )
}
