import { Bot } from "lucide-react"
import { useTranslation } from "react-i18next"

import { DataTable, type Column } from "@/components/DataTable"
import { formatDate, formatRelative } from "@/lib/format"
import { cn } from "@/lib/utils"
import type { Session } from "@/pages/workspace/model"
import { StatusBadge, StatusDot } from "@/pages/workspace/SessionBits"
import { SessionMenu, useShowSession } from "@/pages/workspace/SessionMenu"
import { useWorkspace } from "@/pages/workspace/WorkspaceProvider"

/* -------------------------------------------------------------------------- */
/*  A project's sessions as a table: what each one is, how it stands, where  */
/*  it runs and when it last did something. Click opens it; Ctrl/⌘-click     */
/*  opens it beside the others.                                               */
/* -------------------------------------------------------------------------- */

export function SessionTable({ sessions }: { sessions: Session[] }) {
  const { t } = useTranslation()
  const { goals, checkouts, workers } = useWorkspace()
  const show = useShowSession()

  const workerName = (s: Session) => {
    const checkout = checkouts.find((c) => c.id === s.checkoutId)
    return workers.find((w) => w.id === (checkout?.workerId ?? s.workerId))
      ?.name
  }

  const columns: Column<Session>[] = [
    {
      id: "title",
      header: t("project.table.session"),
      cellClassName: "max-w-0 w-full",
      cell: (s) => (
        <span className="flex min-w-0 items-center gap-2">
          <StatusDot status={s.status} className="sm:hidden" />
          <button
            type="button"
            onClick={(e) => {
              e.stopPropagation()
              show(s, { split: e.ctrlKey || e.metaKey })
            }}
            className={cn(
              "min-w-0 truncate text-left hover:underline",
              s.status === "waiting" && "font-medium"
            )}
          >
            {s.title}
          </button>
          {s.startedBy.kind === "ai" && (
            <Bot
              aria-label={t("workspace.viaMcp", { client: s.startedBy.client })}
              className="size-3.5 shrink-0 text-muted-foreground"
            />
          )}
        </span>
      ),
    },
    {
      id: "status",
      header: t("project.table.status"),
      className: "hidden sm:table-cell",
      cell: (s) => <StatusBadge status={s.status} />,
    },
    {
      id: "goal",
      header: t("project.table.goal"),
      className: "hidden xl:table-cell",
      cellClassName: "max-w-48 truncate text-muted-foreground",
      cell: (s) => goals.find((g) => g.id === s.goalId)?.title ?? "—",
    },
    {
      id: "worker",
      header: t("project.table.worker"),
      className: "hidden md:table-cell",
      cellClassName: "max-w-40 truncate text-muted-foreground",
      cell: (s) => workerName(s) ?? "—",
    },
    {
      id: "activity",
      header: t("project.table.activity"),
      className: "hidden md:table-cell",
      cellClassName: "text-muted-foreground tabular-nums",
      cell: (s) => (
        <span title={formatDate(s.updatedAt)}>
          {formatRelative(s.updatedAt)}
        </span>
      ),
    },
    {
      id: "actions",
      className: "w-px",
      cellClassName: "text-right",
      cell: (s) => (
        <span onClick={(e) => e.stopPropagation()}>
          <SessionMenu session={s} />
        </span>
      ),
    },
  ]

  return (
    <DataTable
      framed
      columns={columns}
      rows={sessions}
      rowKey={(s) => s.id}
      onRowClick={(s, e) => show(s, { split: e.ctrlKey || e.metaKey })}
    />
  )
}
