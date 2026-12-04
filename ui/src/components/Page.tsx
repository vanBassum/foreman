import type { ComponentProps, ReactNode } from "react"

import { cn } from "@/lib/utils"

/**
 * Every screen is built from the same parts: bars across the top (a header,
 * a toolbar), then either a list that fills the rest (ListPane) or a body of
 * sections that scrolls (PageBody).
 */

/** A bar across the page: the header, a toolbar, the breadcrumb. */
export function PageBar({ className, ...props }: ComponentProps<"div">) {
  return (
    <div
      className={cn(
        "flex min-h-12 shrink-0 flex-wrap items-center gap-2 border-b px-3 py-2 sm:px-4",
        className
      )}
      {...props}
    />
  )
}

/** What the screen is, with its actions on the right. */
export function PageHeader({
  icon,
  title,
  description,
  children,
}: {
  icon?: ReactNode
  title: ReactNode
  description?: ReactNode
  /** The page's actions. */
  children?: ReactNode
}) {
  return (
    <PageBar>
      <div className="flex min-w-0 flex-1 flex-col">
        <h1 className="flex items-center gap-2 text-sm font-semibold [&_svg]:size-4">
          {icon}
          {title}
        </h1>
        {description && (
          <p className="max-w-3xl text-xs text-muted-foreground">
            {description}
          </p>
        )}
      </div>
      {children && <div className="flex items-center gap-2">{children}</div>}
    </PageBar>
  )
}

/** The scrolling rest of a page made of sections. */
export function PageBody({ className, ...props }: ComponentProps<"div">) {
  return (
    <div
      className={cn(
        "flex min-h-0 flex-1 flex-col gap-8 overflow-y-auto p-3 sm:p-6",
        className
      )}
      {...props}
    />
  )
}

/** One subject on a page: a heading, what it is about, and its content. */
export function Section({
  title,
  description,
  actions,
  className,
  children,
}: {
  title: ReactNode
  description?: ReactNode
  actions?: ReactNode
  className?: string
  children: ReactNode
}) {
  return (
    <section className={cn("flex min-w-0 flex-col gap-3", className)}>
      <header className="flex flex-wrap items-start justify-between gap-3">
        <div className="flex min-w-0 flex-col gap-0.5">
          <h2 className="text-sm font-semibold">{title}</h2>
          {description && (
            <p className="max-w-3xl text-xs text-muted-foreground">
              {description}
            </p>
          )}
        </div>
        {actions}
      </header>
      {children}
    </section>
  )
}

/**
 * The part of a page that scrolls under its bars: a table or a grid of tiles.
 * A table directly inside must not scroll by itself, or its sticky header
 * stops sticking.
 */
export function ListPane({ className, ...props }: ComponentProps<"div">) {
  return (
    <div
      className={cn(
        "min-h-0 flex-1 overflow-auto [&>[data-slot=table-container]]:overflow-visible",
        className
      )}
      {...props}
    />
  )
}
