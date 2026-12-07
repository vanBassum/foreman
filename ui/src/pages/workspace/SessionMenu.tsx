import { useState, type ReactNode } from "react"
import { Columns2, Ellipsis, MessageSquare, Square, Trash2 } from "lucide-react"
import { useQueryClient } from "@tanstack/react-query"
import { useTranslation } from "react-i18next"
import { useLocation, useNavigate } from "react-router-dom"
import { toast } from "sonner"

import { ConfirmDialog } from "@/components/ConfirmDialog"
import { Button } from "@/components/ui/button"
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuSeparator,
  DropdownMenuTrigger,
} from "@/components/ui/dropdown-menu"
import { ApiError } from "@/lib/api"

import { deleteSession, stopSession, WORKSPACE_KEY } from "./api"
import type { Session } from "./model"
import { MAX_PANES, useWorkspace } from "./WorkspaceProvider"

/* -------------------------------------------------------------------------- */
/*  What can be done with a session as a whole, wherever it is listed: open   */
/*  it (beside the others), stop its agent, delete it (after asking).          */
/* -------------------------------------------------------------------------- */

/** Opens a session on the session page; `split` puts it beside the others. */
export function useShowSession() {
  const { openSession } = useWorkspace()
  const navigate = useNavigate()
  const { pathname } = useLocation()
  return (session: Session, options?: { split?: boolean }) => {
    openSession(session.id, options)
    if (pathname !== "/") navigate("/")
  }
}

/** Whether its agent is busy, so that stopping it means something. */
export const isBusy = (session: Session) =>
  session.status === "running" ||
  session.status === "queued" ||
  session.status === "waiting"

export function useStopSession() {
  const { t } = useTranslation()
  const queryClient = useQueryClient()
  return (session: Session) =>
    stopSession(session.id).then(
      () =>
        queryClient.invalidateQueries({ queryKey: WORKSPACE_KEY, exact: true }),
      () => toast.error(t("common.error"))
    )
}

export function SessionMenu({
  session,
  trigger,
  showOpen = true,
}: {
  session: Session
  /** In place of the default "…" button. */
  trigger?: ReactNode
  /** Off where the session is already in front. */
  showOpen?: boolean
}) {
  const { t } = useTranslation()
  const queryClient = useQueryClient()
  const { panes } = useWorkspace()
  const show = useShowSession()
  const stop = useStopSession()
  const [deleting, setDeleting] = useState(false)

  const failDelete = (e: unknown) => {
    const code = e instanceof ApiError ? e.code : null
    toast.error(
      code === "session_running"
        ? t("details.deleteRunning")
        : code === "owner_only"
          ? t("details.deleteOwnerOnly")
          : t("common.error")
    )
  }

  return (
    <>
      <DropdownMenu>
        <DropdownMenuTrigger asChild>
          {trigger ?? (
            <Button
              variant="ghost"
              size="icon-sm"
              aria-label={t("session.actions", { title: session.title })}
              title={t("session.actionsShort")}
            >
              <Ellipsis />
            </Button>
          )}
        </DropdownMenuTrigger>
        <DropdownMenuContent align="end" className="min-w-44">
          {showOpen && (
            <DropdownMenuItem onClick={() => show(session)}>
              <MessageSquare />
              {t("session.open")}
            </DropdownMenuItem>
          )}
          <DropdownMenuItem
            className="max-md:hidden"
            disabled={panes.length >= MAX_PANES}
            onClick={() => show(session, { split: true })}
          >
            <Columns2 />
            {t("workspace.split")}
          </DropdownMenuItem>
          {isBusy(session) && (
            <DropdownMenuItem
              disabled={session.stopping}
              title={t("details.stopHint")}
              onClick={() => void stop(session)}
            >
              <Square />
              {t(session.stopping ? "details.stopping" : "details.stop")}
            </DropdownMenuItem>
          )}
          <DropdownMenuSeparator />
          <DropdownMenuItem
            variant="destructive"
            disabled={session.status === "running"}
            onClick={() => setDeleting(true)}
          >
            <Trash2 />
            {t("details.delete")}
          </DropdownMenuItem>
        </DropdownMenuContent>
      </DropdownMenu>
      {deleting && (
        <ConfirmDialog
          open
          title={t("details.delete")}
          description={t("details.deleteConfirm", { title: session.title })}
          confirmLabel={t("details.delete")}
          onCancel={() => setDeleting(false)}
          onConfirm={async () => {
            await deleteSession(session.id).then(
              () =>
                queryClient.invalidateQueries({
                  queryKey: WORKSPACE_KEY,
                  exact: true,
                }),
              failDelete
            )
            setDeleting(false)
          }}
        />
      )}
    </>
  )
}
