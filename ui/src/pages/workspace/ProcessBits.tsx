import { cn } from "@/lib/utils"

import type { Process } from "./model"

const PROCESS_DOT: Record<Process["status"], string> = {
  running: "bg-primary",
  stopped: "bg-muted-foreground/40",
  failed: "bg-destructive",
}

/** A process's status as a coloured dot. */
export function ProcessDot({ status }: { status: Process["status"] }) {
  return (
    <span
      className={cn("size-1.5 shrink-0 rounded-full", PROCESS_DOT[status])}
    />
  )
}
