import { useState } from "react"
import { useTranslation } from "react-i18next"
import { useMutation, useQueryClient } from "@tanstack/react-query"
import { toast } from "sonner"

import { ConfirmDialog } from "@/components/ConfirmDialog"
import { DataTable, type Column } from "@/components/DataTable"
import { PageBody, PageHeader } from "@/components/Page"
import { QueryView } from "@/components/QueryView"
import { Badge } from "@/components/ui/badge"
import { Button } from "@/components/ui/button"
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select"
import {
  deleteWorker,
  setWorkerMaxSessions,
  useWorkspaceQuery,
  WORKSPACE_KEY,
} from "@/pages/workspace/api"
import type { Worker } from "@/pages/workspace/model"

import { WorkerDownload } from "./WorkerDownload"

/** The most sessions a worker may run at once (WorkerService.MaxCapacity in the API). */
const MAX_SESSIONS = 8

/** No limit set in Foreman: the worker's own setting holds. */
const OWN = "own"

/**
 * The machines that work for the user: daemons paired with their account.
 * A worker is added from the machine itself; here it is seen and removed.
 */
export default function WorkersPage() {
  const { t } = useTranslation()
  const queryClient = useQueryClient()
  const workspace = useWorkspaceQuery()
  const [removing, setRemoving] = useState<Worker | null>(null)

  const remove = useMutation({
    mutationFn: (id: string) => deleteWorker(id),
    onSettled: () => queryClient.invalidateQueries({ queryKey: WORKSPACE_KEY }),
    onError: () => toast.error(t("common.error")),
  })

  const limit = useMutation({
    mutationFn: ({ id, max }: { id: string; max: number | null }) =>
      setWorkerMaxSessions(id, max),
    onSettled: () => queryClient.invalidateQueries({ queryKey: WORKSPACE_KEY }),
    onError: () => toast.error(t("common.error")),
  })

  const columns: Column<Worker>[] = [
    {
      id: "name",
      header: t("workers.name"),
      cell: (w) => <span className="font-medium">{w.name}</span>,
    },
    {
      id: "status",
      header: t("workers.status"),
      cell: (w) =>
        w.online ? (
          <Badge variant="secondary">{t("workers.online")}</Badge>
        ) : (
          <Badge variant="outline">{t("workers.offline")}</Badge>
        ),
    },
    {
      id: "limit",
      header: t("workers.atOnce"),
      cell: (w) => (
        <div className="flex items-center gap-2">
          <Select
            value={w.maxSessions === null ? OWN : String(w.maxSessions)}
            onValueChange={(v) =>
              limit.mutate({ id: w.id, max: v === OWN ? null : Number(v) })
            }
          >
            <SelectTrigger
              size="sm"
              className="w-36"
              aria-label={t("workers.atOnce")}
            >
              <SelectValue />
            </SelectTrigger>
            <SelectContent>
              <SelectItem value={OWN}>
                {w.workerCapacity === null
                  ? t("workers.ownSetting")
                  : t("workers.ownSettingCount", { count: w.workerCapacity })}
              </SelectItem>
              {Array.from({ length: MAX_SESSIONS }, (_, i) => i + 1).map(
                (n) => (
                  <SelectItem key={n} value={String(n)}>
                    {t("workers.sessionCount", { count: n })}
                  </SelectItem>
                )
              )}
            </SelectContent>
          </Select>
          <span className="text-xs text-muted-foreground tabular-nums">
            {t("workers.running", { count: w.activeSessions })}
          </span>
        </div>
      ),
    },
    {
      id: "actions",
      cellClassName: "py-1 text-right",
      cell: (w) => (
        <Button
          variant="outline"
          size="sm"
          disabled={remove.isPending}
          onClick={() => setRemoving(w)}
        >
          {t("workers.remove")}
        </Button>
      ),
    },
  ]

  return (
    <>
      <PageHeader
        title={t("workers.title")}
        description={t("workers.description")}
      />
      <PageBody>
        <QueryView
          query={{
            // Others' workers, seen through a shared project, are theirs to manage.
            data: workspace.data?.workers.filter((w) => w.mine),
            isError: workspace.isError,
          }}
          empty={t("workers.empty")}
        >
          {(workers) => (
            <DataTable
              framed
              columns={columns}
              rows={workers}
              rowKey={(w) => w.id}
            />
          )}
        </QueryView>

        <WorkerDownload />
      </PageBody>

      {removing && (
        <ConfirmDialog
          open
          title={t("workers.remove")}
          description={t("workers.removeConfirm", { name: removing.name })}
          confirmLabel={t("workers.remove")}
          onCancel={() => setRemoving(null)}
          onConfirm={async () => {
            await remove.mutateAsync(removing.id).catch(() => {})
            setRemoving(null)
          }}
        />
      )}
    </>
  )
}
