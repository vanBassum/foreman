import { HardHat } from "lucide-react"

import { cn } from "@/lib/utils"

/** Foreman's mark: its icon on its brand colour. */
export function AppLogo({ className }: { className?: string }) {
  return (
    <span
      className={cn(
        "flex size-6 shrink-0 items-center justify-center rounded-md bg-brand text-white",
        className
      )}
    >
      <HardHat className="size-4" />
    </span>
  )
}
