import { useRef, useState, type DragEvent, type ReactNode } from "react"
import {
  Download,
  FileText,
  Paperclip,
  RotateCw,
  TriangleAlert,
  X,
} from "lucide-react"
import { useTranslation } from "react-i18next"
import { toast } from "sonner"

import { Button } from "@/components/ui/button"
import { Dialog, DialogContent, DialogTitle } from "@/components/ui/dialog"
import { Progress } from "@/components/ui/progress"
import { cn } from "@/lib/utils"

import {
  attachmentUrl,
  formatSize,
  MAX_ATTACHMENTS,
  type PendingAttachments,
} from "./attachments"
import type { Attachment } from "./model"

/* -------------------------------------------------------------------------- */
/*  Attachments in the UI: the paperclip, dropping files on the message box,  */
/*  the files waiting to go with a message, and those that went with one.    */
/* -------------------------------------------------------------------------- */

/** Adds files and says so when some did not fit. */
export function useAddFiles(pending: PendingAttachments) {
  const { t } = useTranslation()
  return (files: File[]) => {
    if (files.length === 0) return
    const left = pending.add(files)
    if (left > 0)
      toast.error(t("attachments.error.tooMany", { max: MAX_ATTACHMENTS }))
  }
}

/** Picks files (on a phone: photos, the camera or files). */
export function AttachButton({
  pending,
  disabled,
}: {
  pending: PendingAttachments
  disabled?: boolean
}) {
  const { t } = useTranslation()
  const input = useRef<HTMLInputElement>(null)
  const add = useAddFiles(pending)
  return (
    <>
      <input
        ref={input}
        type="file"
        multiple
        hidden
        onChange={(e) => {
          add(Array.from(e.currentTarget.files ?? []))
          e.currentTarget.value = ""
        }}
      />
      <Button
        type="button"
        variant="ghost"
        size="icon-sm"
        className="max-md:size-8"
        disabled={disabled}
        aria-label={t("attachments.add")}
        title={t("attachments.add")}
        onClick={() => input.current?.click()}
      >
        <Paperclip />
      </Button>
    </>
  )
}

/**
 * Takes files dropped on it, and shows where they would go while they are
 * dragged over. Text dragged in is left to the text box.
 */
export function DropZone({
  pending,
  className,
  children,
}: {
  pending: PendingAttachments
  className?: string
  children: ReactNode
}) {
  const { t } = useTranslation()
  const add = useAddFiles(pending)
  const [over, setOver] = useState(0)
  const carriesFiles = (e: DragEvent) => e.dataTransfer.types.includes("Files")

  return (
    <div
      className={cn("relative", className)}
      onDragEnter={(e) => {
        if (!carriesFiles(e)) return
        e.preventDefault()
        setOver((n) => n + 1)
      }}
      onDragOver={(e) => {
        if (!carriesFiles(e)) return
        e.preventDefault()
        e.dataTransfer.dropEffect = "copy"
      }}
      onDragLeave={(e) => {
        if (carriesFiles(e)) setOver((n) => Math.max(0, n - 1))
      }}
      onDrop={(e) => {
        if (!carriesFiles(e)) return
        e.preventDefault()
        setOver(0)
        add(Array.from(e.dataTransfer.files))
      }}
    >
      {children}
      {over > 0 && (
        <div className="pointer-events-none absolute inset-0 z-10 flex items-center justify-center rounded-lg border-2 border-dashed border-primary bg-primary/10 text-sm font-medium text-primary">
          {t("attachments.drop")}
        </div>
      )}
    </div>
  )
}

/** The files that will go with the message: each with its upload, to remove or try again. */
export function PendingFiles({ pending }: { pending: PendingAttachments }) {
  const { t } = useTranslation()
  if (pending.files.length === 0) return null
  return (
    <ul
      aria-label={t("attachments.pending")}
      className="flex gap-2 overflow-x-auto px-2 pt-2 pb-1"
    >
      {pending.files.map((file) => (
        <li
          key={file.key}
          className={cn(
            "relative flex w-44 shrink-0 items-center gap-2 rounded-md border bg-background p-1.5 pr-7",
            file.status === "failed" && "border-destructive/60"
          )}
        >
          {file.preview ? (
            <img
              src={file.preview}
              alt=""
              className="size-9 shrink-0 rounded object-cover"
            />
          ) : (
            <span className="flex size-9 shrink-0 items-center justify-center rounded bg-muted text-muted-foreground">
              <FileText className="size-4" />
            </span>
          )}
          <div className="flex min-w-0 flex-1 flex-col gap-1">
            <span className="truncate text-xs font-medium" title={file.name}>
              {file.name}
            </span>
            {file.status === "uploading" ? (
              <Progress
                value={Math.round(file.progress * 100)}
                aria-label={t("attachments.uploading", { name: file.name })}
              />
            ) : file.status === "failed" ? (
              <span className="flex items-center gap-1 text-[0.625rem] text-destructive">
                <TriangleAlert className="size-3 shrink-0" />
                <span className="truncate" title={file.error && t(file.error)}>
                  {file.error && t(file.error)}
                </span>
              </span>
            ) : (
              <span className="text-[0.625rem] text-muted-foreground">
                {formatSize(file.size)}
              </span>
            )}
          </div>
          <div className="absolute top-0.5 right-0.5 flex flex-col">
            <Button
              type="button"
              variant="ghost"
              size="icon-xs"
              className="max-md:size-6"
              aria-label={t("attachments.remove", { name: file.name })}
              title={t("attachments.remove", { name: file.name })}
              onClick={() => pending.remove(file.key)}
            >
              <X />
            </Button>
            {file.status === "failed" &&
              file.error !== "attachments.error.tooLarge" && (
                <Button
                  type="button"
                  variant="ghost"
                  size="icon-xs"
                  className="max-md:size-6"
                  aria-label={t("attachments.retry", { name: file.name })}
                  title={t("attachments.retry", { name: file.name })}
                  onClick={() => pending.retry(file.key)}
                >
                  <RotateCw />
                </Button>
              )}
          </div>
        </li>
      ))}
    </ul>
  )
}

/** What went with a message: images as thumbnails that open large, other files to download. */
export function MessageAttachments({
  attachments,
  align = "end",
}: {
  attachments: Attachment[]
  align?: "start" | "end"
}) {
  const { t } = useTranslation()
  const [shown, setShown] = useState<Attachment | null>(null)
  const images = attachments.filter((a) => a.image)
  const files = attachments.filter((a) => !a.image)

  return (
    <div
      className={cn(
        "flex max-w-full flex-col gap-1.5",
        align === "end" ? "items-end" : "items-start"
      )}
    >
      {images.length > 0 && (
        <div
          className={cn(
            "flex flex-wrap gap-1.5",
            align === "end" && "justify-end"
          )}
        >
          {images.map((a) => (
            <button
              key={a.id}
              type="button"
              onClick={() => setShown(a)}
              className="overflow-hidden rounded-md border bg-muted focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none"
              title={a.name}
              aria-label={t("attachments.open", { name: a.name })}
            >
              <img
                src={attachmentUrl(a.id)}
                alt={a.name}
                loading="lazy"
                className="max-h-40 max-w-56 object-contain max-md:max-h-32 max-md:max-w-40"
              />
            </button>
          ))}
        </div>
      )}
      {files.map((a) => (
        <a
          key={a.id}
          href={attachmentUrl(a.id, true)}
          download={a.name}
          className="flex max-w-full items-center gap-2 rounded-md border bg-background px-2 py-1.5 text-xs hover:bg-muted"
          title={t("attachments.download", { name: a.name })}
        >
          <FileText className="size-4 shrink-0 text-muted-foreground" />
          <span className="min-w-0 truncate font-medium">{a.name}</span>
          <span className="shrink-0 text-muted-foreground">
            {formatSize(a.size)}
          </span>
          <Download className="size-3.5 shrink-0 text-muted-foreground" />
        </a>
      ))}

      <Dialog
        open={shown !== null}
        onOpenChange={(open) => !open && setShown(null)}
      >
        {shown && (
          <DialogContent className="max-h-[calc(100dvh-2rem)] sm:max-w-[min(90vw,64rem)]">
            <DialogTitle className="truncate pr-8">{shown.name}</DialogTitle>
            <img
              src={attachmentUrl(shown.id)}
              alt={shown.name}
              className="max-h-[calc(100dvh-9rem)] w-full object-contain"
            />
            <div className="flex items-center justify-between gap-2 text-muted-foreground">
              <span>{formatSize(shown.size)}</span>
              <Button variant="outline" size="sm" asChild>
                <a href={attachmentUrl(shown.id, true)} download={shown.name}>
                  <Download />
                  {t("attachments.downloadShort")}
                </a>
              </Button>
            </div>
          </DialogContent>
        )}
      </Dialog>
    </div>
  )
}
