import { useTranslation } from "react-i18next"
import { Link } from "react-router-dom"

import { PageBody, Section } from "@/components/Page"
import { Badge } from "@/components/ui/badge"
import { useWorkspace } from "@/pages/workspace/WorkspaceProvider"
import { shareSummary, WorkerShareRow } from "@/pages/workspace/WorkerSharing"
import { useAuth } from "@/providers/AuthProvider"

import { useProject } from "./ProjectLayout"

/**
 * The runners of this project: which of the user's own they share here and
 * with whom, and which others shared here. Who shares a runner is its owner,
 * here or on the Runners page; both change the same share.
 */
export default function ProjectRunners() {
  const { t } = useTranslation()
  const project = useProject()
  const { user } = useAuth()
  const { workers } = useWorkspace()
  const own = workers.filter((w) => w.mine)
  const others = project.sharedWorkers.filter((s) => s.owner.id !== user?.id)

  return (
    <PageBody>
      <Section
        title={t("runners.yoursHere")}
        description={t("runners.yoursHereHint")}
      >
        {own.length === 0 ? (
          <p className="text-sm text-muted-foreground">
            {t("runners.noneOwn")}{" "}
            <Link to="/settings/workers" className="underline">
              {t("runners.addOne")}
            </Link>
          </p>
        ) : (
          <ul className="flex max-w-2xl flex-col divide-y rounded-lg border">
            {own.map((w) => (
              <WorkerShareRow key={w.id} project={project} workerId={w.id}>
                {w.name}
              </WorkerShareRow>
            ))}
          </ul>
        )}
      </Section>

      <Section
        title={t("runners.othersHere")}
        description={t("runners.othersHereHint")}
      >
        {others.length === 0 ? (
          <p className="text-sm text-muted-foreground">
            {t("runners.noneShared")}
          </p>
        ) : (
          <ul className="flex max-w-2xl flex-col divide-y rounded-lg border">
            {others.map((s) => (
              <li
                key={s.workerId}
                className="flex items-center gap-3 px-3 py-2 text-sm"
              >
                <span className="min-w-0 flex-1 truncate">
                  {s.workerName}
                  <span className="block truncate text-xs text-muted-foreground">
                    {t("runners.ownedBy", { name: s.owner.name })} ·{" "}
                    {shareSummary(t, project, s)}
                  </span>
                </span>
                {project.usableWorkers.includes(s.workerId) ? (
                  <Badge variant="secondary">{t("runners.youMayUse")}</Badge>
                ) : (
                  <Badge variant="outline">{t("runners.notForYou")}</Badge>
                )}
              </li>
            ))}
          </ul>
        )}
      </Section>
    </PageBody>
  )
}
