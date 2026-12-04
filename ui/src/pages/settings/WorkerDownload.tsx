import { useQuery } from "@tanstack/react-query"
import { Download } from "lucide-react"
import { useTranslation } from "react-i18next"

import { Section } from "@/components/Page"
import { Button } from "@/components/ui/button"
import { apiFetch } from "@/lib/api"
import { cn } from "@/lib/utils"

/* -------------------------------------------------------------------------- */
/*  The worker for download: one file per platform, from this Foreman. It     */
/*  updates itself to the version Foreman serves.                             */
/* -------------------------------------------------------------------------- */

interface ReleaseFile {
  rid: string
  url: string
  sha256: string
  size: number
}

interface Release {
  /** Null when this Foreman has no builds (a local API). */
  version: string | null
  files: ReleaseFile[]
}

const PLATFORMS: Record<string, string> = {
  "win-x64": "Windows",
  "linux-x64": "Linux x64",
  "linux-arm64": "Linux ARM64",
  "osx-arm64": "macOS (Apple silicon)",
}

/** The visitor's platform, as well as a browser can tell (not the CPU on Linux). */
function visitorRid() {
  const agent = navigator.userAgent
  if (/Windows/i.test(agent)) return "win-x64"
  if (/Mac OS X|Macintosh/i.test(agent)) return "osx-arm64"
  if (/Linux/i.test(agent)) return "linux-x64"
  return null
}

function megabytes(bytes: number) {
  return `${Math.round(bytes / 1_000_000)} MB`
}

export function WorkerDownload() {
  const { t } = useTranslation()
  const release = useQuery({
    queryKey: ["worker-release"],
    queryFn: ({ signal }) =>
      apiFetch<Release>("/api/worker/release", { signal }),
    staleTime: 5 * 60_000,
  })
  const origin = window.location.origin
  const files = release.data?.files ?? []
  const mine = visitorRid()
  const shown = files.find((f) => f.rid === mine) ?? files[0]
  const windows = shown?.rid.startsWith("win")

  return (
    <Section
      title={t("workers.addTitle")}
      description={t("workers.addDescription")}
    >
      {release.data && files.length > 0 ? (
        <>
          <div className="flex flex-wrap items-center gap-2">
            {files.map((f) => (
              <Button
                key={f.rid}
                asChild
                size="sm"
                variant={f.rid === shown?.rid ? "default" : "outline"}
              >
                <a href={f.url} download>
                  <Download />
                  {PLATFORMS[f.rid] ?? f.rid}
                  <span
                    className={cn(
                      "text-xs",
                      f.rid === shown?.rid
                        ? "text-primary-foreground/70"
                        : "text-muted-foreground"
                    )}
                  >
                    {megabytes(f.size)}
                  </span>
                </a>
              </Button>
            ))}
            <span className="font-mono text-xs text-muted-foreground">
              {release.data.version}
            </span>
          </div>
          <pre className="overflow-x-auto rounded-lg border bg-muted p-3 font-mono text-xs">
            {windows
              ? `.\\foreman-worker.exe --Foreman:ApiUrl=${origin}`
              : `chmod +x foreman-worker\n./foreman-worker --Foreman:ApiUrl=${origin}`}
          </pre>
          <p className="max-w-3xl text-xs text-muted-foreground">
            {t("workers.addSteps")} {t("workers.autoUpdate")}
          </p>
        </>
      ) : (
        <>
          <p className="max-w-3xl text-xs text-muted-foreground">
            {release.isPending ? t("common.loading") : t("workers.noRelease")}
          </p>
          <pre className="overflow-x-auto rounded-lg border bg-muted p-3 font-mono text-xs">
            {`cd daemon/Foreman.Daemon\ndotnet run -- --Foreman:ApiUrl=${origin}`}
          </pre>
          <p className="max-w-3xl text-xs text-muted-foreground">
            {t("workers.addSteps")}
          </p>
        </>
      )}
      <p className="max-w-3xl text-xs text-attention">
        {t("workers.permissions")}
      </p>
    </Section>
  )
}
