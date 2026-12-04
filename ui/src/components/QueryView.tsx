import type { ReactNode } from "react"
import { useTranslation } from "react-i18next"

import { cn } from "@/lib/utils"

/** A line in place of content: loading, failed, or nothing there. */
export function Notice({
  tone = "muted",
  className,
  children,
}: {
  tone?: "muted" | "error"
  className?: string
  children: ReactNode
}) {
  return (
    <p
      role={tone === "error" ? "alert" : undefined}
      className={cn(
        "p-6 text-center text-sm",
        tone === "error" ? "text-destructive" : "text-muted-foreground",
        className
      )}
    >
      {children}
    </p>
  )
}

/**
 * What a query has to show: its data, or a notice while it loads, when it
 * failed, or (with `empty`) when it returned an empty list.
 */
export function QueryView<T>({
  query,
  empty,
  children,
}: {
  query: { data: T | undefined; isError: boolean }
  empty?: ReactNode
  children: (data: T) => ReactNode
}) {
  const { t } = useTranslation()
  if (query.isError) return <Notice tone="error">{t("common.error")}</Notice>
  if (query.data === undefined) return <Notice>{t("common.loading")}</Notice>
  if (empty && Array.isArray(query.data) && query.data.length === 0)
    return <Notice>{empty}</Notice>
  return children(query.data)
}
