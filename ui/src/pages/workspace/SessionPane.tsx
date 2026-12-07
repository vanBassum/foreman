import type { ReactNode } from "react"
import { Columns2, Plus, X } from "lucide-react"
import { useTranslation } from "react-i18next"

import { Button } from "@/components/ui/button"
import { cn } from "@/lib/utils"

import { StatusDot } from "./SessionBits"
import { SessionView } from "./SessionView"
import { MAX_PANES, useWorkspace, type Pane } from "./WorkspaceProvider"

/* -------------------------------------------------------------------------- */
/*  A pane: a row of session tabs and the session in front. Several panes    */
/*  stand side by side; the focused one is where the sidebar opens sessions. */
/* -------------------------------------------------------------------------- */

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
  const canSplit = panes.length < MAX_PANES && pane.tabs.length > 1 && active

  return (
    <section
      aria-label={active?.title}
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
            if (!session) return null
            const selected = id === pane.active
            return (
              <div
                key={id}
                title={`${projectName(session.projectId)} · ${session.title}`}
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
                  <StatusDot status={session.status} />
                  <span className="max-w-40 truncate">{session.title}</span>
                </button>
                <button
                  type="button"
                  aria-label={t("workspace.closeTab", { title: session.title })}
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
            onClick={() => startNewSession(active?.projectId)}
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
        <SessionView session={active} />
      ) : (
        <p className="m-auto max-w-xs p-6 text-center text-sm text-muted-foreground">
          {t("workspace.noSessionOpen")}
        </p>
      )}
    </section>
  )
}
