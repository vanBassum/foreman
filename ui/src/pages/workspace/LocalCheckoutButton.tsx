import { useState } from "react"
import { Check, Code, Copy, GitBranch, Info } from "lucide-react"
import { useQuery } from "@tanstack/react-query"
import { useTranslation } from "react-i18next"
import { toast } from "sonner"

import { Button } from "@/components/ui/button"
import {
  Popover,
  PopoverContent,
  PopoverTrigger,
} from "@/components/ui/popover"
import type { TranslationKey } from "@/i18n"
import { ApiError } from "@/lib/api"

import type { LocalCheckout } from "./model"

/* -------------------------------------------------------------------------- */
/*  Opens the project in VS Code on the computer the person uses, from a      */
/*  checkout of their own: never the folders of a worker, which belong to the */
/*  agents and the environment. A browser can neither run git nor write      */
/*  files, so the foreman-local:// link goes to "foreman-worker local" on     */
/*  that computer (set up once), which clones what is missing, leaves what is */
/*  there as it is, and opens VS Code. The same as a command, for a computer  */
/*  without the link handler.                                                */
/* -------------------------------------------------------------------------- */

const ERROR_TEXT: Record<string, TranslationKey> = {
  project_has_no_repositories:
    "localCheckout.error.project_has_no_repositories",
}

export function LocalCheckoutButton({
  queryKey,
  load,
}: {
  /** Tells apart what is opened: a session's id, or "project" and the project's. */
  queryKey: readonly string[]
  load: () => Promise<LocalCheckout>
}) {
  const { t } = useTranslation()
  const [open, setOpen] = useState(false)
  const query = useQuery({
    queryKey: ["localCheckout", ...queryKey],
    queryFn: load,
    enabled: open,
    retry: false,
    // Fresh every time it opens: repositories may have been added.
    staleTime: 0,
  })

  return (
    <Popover open={open} onOpenChange={setOpen}>
      <PopoverTrigger asChild>
        <Button variant="outline" size="sm">
          <Code />
          {t("localCheckout.button")}
        </Button>
      </PopoverTrigger>
      <PopoverContent align="end" className="w-[28rem] gap-3">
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
          <LocalCheckoutDetails checkout={query.data} />
        )}
      </PopoverContent>
    </Popover>
  )
}

function LocalCheckoutDetails({ checkout }: { checkout: LocalCheckout }) {
  const { t } = useTranslation()
  const cloneable = checkout.repositories.some((r) => r.url)
  return (
    <>
      <p className="text-muted-foreground">
        {t("localCheckout.intro", { folder: checkout.folder })}
      </p>
      <div className="flex flex-col gap-1">
        <span className="text-muted-foreground">
          {t("localCheckout.repositories")}
        </span>
        <ul className="flex flex-col gap-0.5">
          {checkout.repositories.map((r) => (
            <li key={r.name} className="flex min-w-0 gap-2">
              <span className="shrink-0 font-mono">{r.name}</span>
              {r.url ? (
                <span
                  className="truncate font-mono text-muted-foreground"
                  title={r.url}
                >
                  {r.url}
                </span>
              ) : (
                <span className="text-amber-600 dark:text-amber-400">
                  {t(`localCheckout.problem.${r.problem ?? "worker_path"}`)}
                </span>
              )}
            </li>
          ))}
        </ul>
      </div>
      {checkout.branch && (
        <p className="flex gap-1.5 text-muted-foreground">
          <GitBranch className="mt-0.5 size-3.5 shrink-0" />
          <span>{t("localCheckout.branch", { branch: checkout.branch })}</span>
        </p>
      )}
      <Button size="sm" asChild disabled={!cloneable}>
        <a href={checkout.link}>
          <Code />
          {t("localCheckout.open")}
        </a>
      </Button>
      <div className="flex flex-col gap-1">
        <span className="text-muted-foreground">
          {t("localCheckout.orRun")}
        </span>
        <div className="flex items-start gap-2">
          <code className="line-clamp-2 min-w-0 flex-1 rounded bg-muted px-2 py-1 font-mono text-xs break-all">
            {checkout.command}
          </code>
          <CopyButton value={checkout.command} />
        </div>
      </div>
      <p className="flex gap-1.5 text-muted-foreground">
        <Info className="mt-0.5 size-3.5 shrink-0" />
        <span>{t("localCheckout.setup")}</span>
      </p>
    </>
  )
}

/** Copies the command; the button says it did. */
function CopyButton({ value }: { value: string }) {
  const { t } = useTranslation()
  const [copied, setCopied] = useState(false)
  return (
    <Button
      variant="outline"
      size="icon"
      aria-label={t("localCheckout.copy")}
      title={t("localCheckout.copy")}
      onClick={() =>
        void navigator.clipboard.writeText(value).then(
          () => {
            setCopied(true)
            setTimeout(() => setCopied(false), 1500)
          },
          () => toast.error(t("common.error"))
        )
      }
    >
      {copied ? <Check /> : <Copy />}
    </Button>
  )
}
