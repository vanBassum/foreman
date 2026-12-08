import { useState } from "react"
import { useTranslation } from "react-i18next"
import { useMutation, useQueryClient } from "@tanstack/react-query"
import { toast } from "sonner"

import { ConfirmDialog } from "@/components/ConfirmDialog"
import { DataTable, type Column } from "@/components/DataTable"
import { PageBody, PageHeader, Section } from "@/components/Page"
import { QueryView } from "@/components/QueryView"
import { Badge } from "@/components/ui/badge"
import { Button } from "@/components/ui/button"
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogHeader,
  DialogTitle,
} from "@/components/ui/dialog"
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
import { shareSummary, WorkerShareRow } from "@/pages/workspace/WorkerSharing"
import { useAuth } from "@/providers/AuthProvider"

import { WorkerDownload } from "./WorkerDownload"

/** The most sessions a worker may run at once (WorkerService.MaxCapacity in the API). */
const MAX_SESSIONS = 8

/** No limit set in Foreman: the worker's own setting holds. */
const OWN = "own"

/**
 * The runners: the machines that work for the user, daemons paired with their
 * account, and those others shared with them. A runner is added from the
 * machine itself; here it is seen, limited, shared per project and removed.
 * By default a runner serves only its owner.
 */
export default function WorkersPage() {
  const { t } = useTranslation()
  const queryClient = useQueryClient()
  const workspace = useWorkspaceQuery()
  const { user } = useAuth()
  const [removing, setRemoving] = useState<Worker | null>(null)
  const [sharing, setSharing] = useState<Worker | null>(null)
  const projects = workspace.data?.projects ?? []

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
      id: "projects",
      header: t("runners.sharedIn"),
      cell: (w) => {
        const shares = projects.flatMap((p) =>
          p.sharedWorkers
            .filter((s) => s.workerId === w.id)
            .map((s) => ({ project: p, share: s }))
        )
        return shares.length === 0 ? (
          <span className="text-xs text-muted-foreground">
            {t("runners.onlyYou")}
          </span>
        ) : (
          <div className="flex flex-wrap gap-1">
            {shares.map(({ project, share }) => (
              <Badge
                key={project.id}
                variant="outline"
                title={shareSummary(t, project, share)}
              >
                {project.name} ·{" "}
                {share.allMembers
                  ? t("runners.everyone")
                  : t("runners.memberCount", { count: share.members.length })}
              </Badge>
            ))}
          </div>
        )
      },
    },
    {
      id: "actions",
      cellClassName: "py-1 text-right",
      cell: (w) => (
        <div className="flex justify-end gap-2">
          <Button variant="outline" size="sm" onClick={() => setSharing(w)}>
            {t("runners.manageSharing")}
          </Button>
          <Button
            variant="outline"
            size="sm"
            disabled={remove.isPending}
            onClick={() => setRemoving(w)}
          >
            {t("workers.remove")}
          </Button>
        </div>
      ),
    },
  ]

  // Others' runners shared with the user, and in which projects.
  const sharedWithMe = projects.flatMap((p) =>
    p.sharedWorkers
      .filter(
        (s) => s.owner.id !== user?.id && p.usableWorkers.includes(s.workerId)
      )
      .map((s) => ({ project: p, share: s }))
  )
  const othersWorkers = (workspace.data?.workers ?? []).filter((w) =>
    sharedWithMe.some((x) => x.share.workerId === w.id)
  )
  const sharingProjects = projects.filter(
    (p) => p.members.length > 0 || !p.mine
  )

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

        {othersWorkers.length > 0 && (
          <Section
            title={t("runners.sharedWithYou")}
            description={t("runners.sharedWithYouHint")}
          >
            <ul className="flex flex-col divide-y rounded-lg border">
              {othersWorkers.map((w) => (
                <li
                  key={w.id}
                  className="flex flex-wrap items-center gap-3 px-3 py-2 text-sm"
                >
                  <span className="min-w-0 flex-1 truncate">
                    <span className="font-medium">{w.name}</span>
                    <span className="block truncate text-xs text-muted-foreground">
                      {t("runners.ownedBy", { name: w.owner ?? "?" })}
                    </span>
                  </span>
                  {w.online ? (
                    <Badge variant="secondary">{t("workers.online")}</Badge>
                  ) : (
                    <Badge variant="outline">{t("workers.offline")}</Badge>
                  )}
                  <div className="flex flex-wrap gap-1">
                    {sharedWithMe
                      .filter((x) => x.share.workerId === w.id)
                      .map(({ project }) => (
                        <Badge key={project.id} variant="outline">
                          {project.name}
                        </Badge>
                      ))}
                  </div>
                </li>
              ))}
            </ul>
          </Section>
        )}

        <WorkerDownload />
      </PageBody>

      <Dialog
        open={sharing !== null}
        onOpenChange={(open) => !open && setSharing(null)}
      >
        {sharing && (
          <DialogContent className="sm:max-w-lg">
            <DialogHeader>
              <DialogTitle>
                {t("runners.sharingTitle", { name: sharing.name })}
              </DialogTitle>
              <DialogDescription>{t("runners.sharingHint")}</DialogDescription>
            </DialogHeader>
            {sharingProjects.length === 0 ? (
              <p className="text-sm text-muted-foreground">
                {t("runners.noSharedProjects")}
              </p>
            ) : (
              <ul className="flex max-h-[60vh] flex-col divide-y overflow-y-auto rounded-lg border">
                {sharingProjects.map((p) => (
                  <WorkerShareRow key={p.id} project={p} workerId={sharing.id}>
                    {p.name}
                  </WorkerShareRow>
                ))}
              </ul>
            )}
          </DialogContent>
        )}
      </Dialog>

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
