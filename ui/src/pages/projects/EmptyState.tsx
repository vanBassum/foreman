import type { ReactNode } from "react"

import { cn } from "@/lib/utils"

/** In place of a list with nothing in it yet: what would be there, and how to start. */
export function EmptyState({
  icon,
  title,
  description,
  className,
  children,
}: {
  icon?: ReactNode
  title: ReactNode
  description?: ReactNode
  className?: string
  /** The actions that fill it. */
  children?: ReactNode
}) {
  return (
    <div
      className={cn(
        "flex flex-col items-center gap-2 rounded-lg border border-dashed px-4 py-6 text-center",
        className
      )}
    >
      {icon && (
        <span className="flex size-9 items-center justify-center rounded-full bg-muted text-muted-foreground [&_svg]:size-4">
          {icon}
        </span>
      )}
      <p className="text-sm font-medium">{title}</p>
      {description && (
        <p className="max-w-md text-xs text-muted-foreground">{description}</p>
      )}
      {children && (
        <div className="mt-2 flex flex-wrap justify-center gap-2">
          {children}
        </div>
      )}
    </div>
  )
}
