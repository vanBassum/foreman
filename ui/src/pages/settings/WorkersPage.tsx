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
  deleteWorker,
  useWorkspaceQuery,
  WORKSPACE_KEY,
} from "@/pages/workspace/api"
import type { Worker } from "@/pages/workspace/model"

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
          query={{ data: workspace.data?.workers, isError: workspace.isError }}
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

        <Section
          title={t("workers.addTitle")}
          description={t("workers.addDescription")}
        >
          <pre className="overflow-x-auto rounded-lg border bg-muted p-3 font-mono text-xs">
            {`cd daemon/Foreman.Daemon\ndotnet run -- --Foreman:ApiUrl=${window.location.origin} --Foreman:WorkDirectory=~/foreman-work`}
          </pre>
          <p className="max-w-3xl text-xs text-muted-foreground">
            {t("workers.addSteps")}
          </p>
          <p className="max-w-3xl text-xs text-attention">
            {t("workers.permissions")}
          </p>
        </Section>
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
