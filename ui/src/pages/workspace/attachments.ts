import { useCallback, useEffect, useRef, useState } from "react"

import type { TranslationKey } from "@/i18n"
import { ApiError, apiFetch, CSRF_HEADER, reportUnauthorized } from "@/lib/api"

import type { Attachment } from "./model"

/* -------------------------------------------------------------------------- */
/*  Files that go with a message. Each is uploaded to the project as soon as  */
/*  it is added (pasted, dropped or picked), with its progress, and the       */
/*  message is sent with their ids. Until then an upload is the user's alone; */
/*  one removed before sending is deleted, one never sent goes after a day.   */
/*  The limits are the API's (api/Foreman.Api/Workspace/Attachments.cs).      */
/* -------------------------------------------------------------------------- */

export const MAX_ATTACHMENT_SIZE = 20 * 1024 * 1024
export const MAX_ATTACHMENTS = 10

/** Where the browser reads a file: an image inline, or anything as a download. */
export const attachmentUrl = (id: string, download = false) =>
  `/api/attachments/${encodeURIComponent(id)}${download ? "?download=true" : ""}`

/** "1.2 MB", "340 KB", "12 bytes". */
export function formatSize(bytes: number): string {
  if (bytes < 1024) return `${bytes} B`
  if (bytes < 1024 * 1024) return `${Math.round(bytes / 1024)} KB`
  return `${(bytes / (1024 * 1024)).toFixed(1)} MB`
}

/**
 * Uploads one file to the project, telling how far it got (0 to 1). With
 * XMLHttpRequest: fetch cannot report an upload's progress.
 */
export function uploadAttachment(
  projectId: string,
  file: File,
  name: string,
  onProgress: (fraction: number) => void,
  signal: AbortSignal
): Promise<Attachment> {
  return new Promise((resolve, reject) => {
    const xhr = new XMLHttpRequest()
    xhr.open(
      "POST",
      `/api/projects/${encodeURIComponent(projectId)}/attachments?name=${encodeURIComponent(name)}`
    )
    xhr.setRequestHeader(CSRF_HEADER, "1")
    xhr.setRequestHeader("Accept", "application/json")
    xhr.setRequestHeader(
      "Content-Type",
      file.type || "application/octet-stream"
    )
    xhr.withCredentials = true
    xhr.responseType = "json"
    xhr.upload.onprogress = (e) => {
      if (e.lengthComputable) onProgress(e.loaded / e.total)
    }
    xhr.onload = () => {
      if (xhr.status >= 200 && xhr.status < 300) {
        resolve(xhr.response as Attachment)
        return
      }
      if (xhr.status === 401) reportUnauthorized()
      const body = xhr.response as { title?: unknown } | null
      reject(
        new ApiError(
          xhr.status,
          typeof body?.title === "string" ? body.title : null
        )
      )
    }
    xhr.onerror = () => reject(new ApiError(0, null))
    xhr.onabort = () => reject(new DOMException("Aborted", "AbortError"))
    signal.addEventListener("abort", () => xhr.abort(), { once: true })
    xhr.send(file)
  })
}

/** Takes back an upload that was not sent. */
export const deleteAttachment = (id: string) =>
  apiFetch<void>(`/api/attachments/${encodeURIComponent(id)}`, {
    method: "DELETE",
  })

/** A file being added to a message. */
export interface PendingFile {
  key: string
  name: string
  size: number
  /** An object URL to show a picked image before it is uploaded. */
  preview: string | null
  /** 0 to 1 while uploading. */
  progress: number
  status: "uploading" | "done" | "failed"
  error?: TranslationKey
  attachment?: Attachment
}

interface Entry extends PendingFile {
  file: File
  abort: AbortController
}

/** Stops its upload and frees its preview. */
function forget(entry: Entry) {
  entry.abort.abort()
  if (entry.preview) URL.revokeObjectURL(entry.preview)
}

const UPLOAD_ERRORS: Partial<Record<string, TranslationKey>> = {
  attachment_too_large: "attachments.error.tooLarge",
  attachment_quota_exceeded: "attachments.error.quota",
  attachment_empty: "attachments.error.empty",
  project_not_found: "workspace.error.projectGone",
}

/** A pasted screenshot is "image.png" in every browser: give it a name that says when. */
function nameFor(file: File): string {
  if (!/^image\.(png|jpe?g|gif|webp)$/i.test(file.name) && file.name)
    return file.name
  const extension = file.type.split("/")[1]?.replace("jpeg", "jpg") ?? "png"
  const stamp = new Date()
    .toISOString()
    .slice(0, 19)
    .replace(/[-:]/g, "")
    .replace("T", "-")
  return `pasted-${stamp}.${extension}`
}

/**
 * The files of the message being written, for one project: added files
 * upload at once, can be removed (and are then deleted) or retried, and
 * `ids` are those ready to send. A new project starts over.
 */
export function usePendingAttachments(projectId: string | null) {
  const [entries, setEntries] = useState<Entry[]>([])
  // What the callbacks see; kept in step after each render.
  const current = useRef(entries)
  useEffect(() => {
    current.current = entries
  }, [entries])

  const update = useCallback((key: string, change: Partial<Entry>) => {
    setEntries((list) =>
      list.map((e) => (e.key === key ? { ...e, ...change } : e))
    )
  }, [])

  const start = useCallback(
    (entry: Entry) => {
      if (!projectId) return
      uploadAttachment(
        projectId,
        entry.file,
        entry.name,
        (progress) => update(entry.key, { progress }),
        entry.abort.signal
      ).then(
        (attachment) =>
          update(entry.key, { status: "done", progress: 1, attachment }),
        (error: unknown) => {
          if (entry.abort.signal.aborted) return
          const code = error instanceof ApiError ? error.code : null
          update(entry.key, {
            status: "failed",
            error: (code && UPLOAD_ERRORS[code]) || "attachments.error.upload",
          })
        }
      )
    },
    [projectId, update]
  )

  /** Adds files; returns how many did not fit (more than MAX_ATTACHMENTS). */
  const add = useCallback(
    (files: File[]): number => {
      const room = Math.max(0, MAX_ATTACHMENTS - current.current.length)
      const taken = files.slice(0, room).map((file): Entry => {
        const tooLarge = file.size > MAX_ATTACHMENT_SIZE
        return {
          key: crypto.randomUUID(),
          file,
          name: nameFor(file),
          size: file.size,
          preview: file.type.startsWith("image/")
            ? URL.createObjectURL(file)
            : null,
          progress: 0,
          status: tooLarge ? "failed" : "uploading",
          error: tooLarge ? "attachments.error.tooLarge" : undefined,
          abort: new AbortController(),
        }
      })
      current.current = [...current.current, ...taken]
      setEntries((list) => [...list, ...taken])
      taken.filter((e) => e.status === "uploading").forEach(start)
      return files.length - taken.length
    },
    [start]
  )

  /** Takes a file off the message; an upload that went through is deleted. */
  const remove = useCallback((key: string) => {
    const entry = current.current.find((e) => e.key === key)
    if (!entry) return
    forget(entry)
    if (entry.attachment)
      void deleteAttachment(entry.attachment.id).catch(() => {})
    current.current = current.current.filter((e) => e.key !== key)
    setEntries((list) => list.filter((e) => e.key !== key))
  }, [])

  const retry = useCallback(
    (key: string) => {
      const entry = current.current.find((e) => e.key === key)
      if (!entry || entry.file.size > MAX_ATTACHMENT_SIZE) return
      const again: Entry = {
        ...entry,
        status: "uploading",
        progress: 0,
        error: undefined,
        abort: new AbortController(),
      }
      setEntries((list) => list.map((e) => (e.key === key ? again : e)))
      start(again)
    },
    [start]
  )

  /**
   * Empties the list. Sent: the uploads now belong to the message. Not sent
   * (the dialog closed, another project chosen): they are deleted.
   */
  const clear = useCallback((sent: boolean) => {
    for (const entry of current.current) {
      forget(entry)
      if (!sent && entry.attachment)
        void deleteAttachment(entry.attachment.id).catch(() => {})
    }
    current.current = []
    setEntries([])
  }, [])

  // Another project, or gone from the page without sending: what was
  // uploaded is not needed any more.
  useEffect(() => () => clear(false), [projectId, clear])

  const files: PendingFile[] = entries
  return {
    files,
    add,
    remove,
    retry,
    clear,
    /** The uploads ready to go with the message. */
    ids: entries.flatMap((e) => (e.attachment ? [e.attachment.id] : [])),
    /** Whether the message must wait: something still uploads, or failed and is still on it. */
    blocked: entries.some((e) => e.status !== "done"),
  }
}

export type PendingAttachments = ReturnType<typeof usePendingAttachments>

/**
 * The files of a paste: only when it carries no text, so copying from a
 * document that has both pastes the text, as it always did.
 */
export function pastedFiles(data: DataTransfer | null): File[] {
  if (!data || data.types.includes("text/plain")) return []
  return Array.from(data.files)
}
