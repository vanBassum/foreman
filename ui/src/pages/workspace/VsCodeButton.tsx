import { useState } from "react"
import { AlertTriangle, Code } from "lucide-react"
import { useQuery } from "@tanstack/react-query"
import { useTranslation } from "react-i18next"

import { Button } from "@/components/ui/button"
import {
  Popover,
  PopoverContent,
  PopoverTrigger,
} from "@/components/ui/popover"
import type { TranslationKey } from "@/i18n"
import { ApiError } from "@/lib/api"

import type { VsCode } from "./model"

/* -------------------------------------------------------------------------- */
/*  Opens a checkout in VS Code on its worker: the very folders the agent or  */
/*  the environment uses, through the workspace file the worker keeps beside  */
/*  them. The vscode:// link only opens on that worker's own machine, so the  */
/*  popover says which machine and which path before it is followed.         */
/* -------------------------------------------------------------------------- */

const ERROR_TEXT: Record<string, TranslationKey> = {
  session_has_no_checkout: "vscode.error.session_has_no_checkout",
  environment_has_no_worker: "vscode.error.environment_has_no_worker",
  environment_folder_unknown: "vscode.error.environment_folder_unknown",
  folder_not_local: "vscode.error.folder_not_local",
  worker_owner_only: "vscode.error.worker_owner_only",
}

export function VsCodeButton({
  queryKey,
  load,
}: {
  /** Tells apart what is opened: a session's id, or "environment" and the project's. */
  queryKey: readonly string[]
  load: () => Promise<VsCode>
}) {
  const { t } = useTranslation()
  const [open, setOpen] = useState(false)
  const query = useQuery({
    queryKey: ["vscode", ...queryKey],
    queryFn: load,
    enabled: open,
    retry: false,
    // Fresh every time it opens: the agent may have started or stopped.
    staleTime: 0,
  })

  return (
    <Popover open={open} onOpenChange={setOpen}>
      <PopoverTrigger asChild>
        <Button variant="outline" size="sm">
          <Code />
          {t("vscode.button")}
        </Button>
      </PopoverTrigger>
      <PopoverContent align="end" className="w-96 gap-3">
        {query.isPending ? (
          <p className="text-muted-foreground">{t("common.loading")}</p>
        ) : query.isError ? (
          <p className="text-destructive">
            {t(
              (query.error instanceof ApiError &&
                ERROR_TEXT[query.error.code ?? ""]) ||
                "common.error"
            )}
          </p>
        ) : (
          <VsCodeDetails vsCode={query.data} />
        )}
      </PopoverContent>
    </Popover>
  )
}

function VsCodeDetails({ vsCode }: { vsCode: VsCode }) {
  const { t } = useTranslation()
  return (
    <>
      <div className="flex flex-col gap-1">
        <span className="text-muted-foreground">{t("vscode.worker")}</span>
        <span>
          {vsCode.workerName}
          {!vsCode.workerOnline && (
            <span className="text-muted-foreground">
              {" "}
              ({t("vscode.offline")})
            </span>
          )}
        </span>
      </div>
      <div className="flex flex-col gap-1">
        <span className="text-muted-foreground">{t("vscode.path")}</span>
        <span className="font-mono break-all select-all">
          {vsCode.workspaceFile}
        </span>
      </div>
      <p className="text-muted-foreground">
        {t("vscode.onlyThere", { worker: vsCode.workerName })}
      </p>
      {vsCode.warning && (
        <p className="flex gap-1.5 text-amber-600 dark:text-amber-400">
          <AlertTriangle className="size-3.5 shrink-0" />
          {t(`vscode.warning.${vsCode.warning}`)}
        </p>
      )}
      <Button size="sm" asChild>
        <a href={vsCode.uri}>
          <Code />
          {t("vscode.open")}
        </a>
      </Button>
    </>
  )
}
