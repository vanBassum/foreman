import { useTranslation } from "react-i18next"

import { cn } from "@/lib/utils"

import type { Environment, Process } from "./model"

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

/**
 * How an environment is doing at a glance: off (no worker), busy (its worker
 * has not taken it up yet, or switches), failed (the last change, or one of
 * its processes), up (its processes run) or idle (none runs).
 */
export type EnvironmentHealth = "off" | "busy" | "failed" | "up" | "idle"

/** The processes the environment runs now, as its worker reports them. */
export function environmentProcesses(
  environment: Environment | undefined,
  processes: Process[]
) {
  if (!environment?.workerId) return []
  return processes.filter(
    (p) =>
      p.projectId === environment.projectId &&
      p.sessionId === null &&
      p.workerId === environment.workerId
  )
}

export function environmentHealth(
  environment: Environment | undefined,
  running: Process[]
): EnvironmentHealth {
  switch (environment?.status ?? "none") {
    case "none":
      return "off"
    case "waiting":
    case "applying":
      return "busy"
    case "failed":
      return "failed"
  }
  if (running.some((p) => p.status === "failed")) return "failed"
  return running.some((p) => p.status === "running") ? "up" : "idle"
}

const ENVIRONMENT_DOT: Record<EnvironmentHealth, string> = {
  off: "border border-muted-foreground/60",
  busy: "bg-attention animate-pulse",
  failed: "bg-destructive",
  up: "bg-primary",
  idle: "bg-muted-foreground/40",
}

export function EnvironmentDot({
  health,
  className,
}: {
  health: EnvironmentHealth
  className?: string
}) {
  const { t } = useTranslation()
  return (
    <span
      role="img"
      aria-label={t(`environment.health.${health}`)}
      title={t(`environment.health.${health}`)}
      className={cn(
        "inline-block size-2 shrink-0 rounded-full",
        ENVIRONMENT_DOT[health],
        className
      )}
    />
  )
}
