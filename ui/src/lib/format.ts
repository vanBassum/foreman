import i18n from "@/i18n"

/** A date and time in the UI's language, e.g. "4 Dec 2026, 13:45". */
export function formatDate(iso: string): string {
  return new Intl.DateTimeFormat(i18n.language, {
    dateStyle: "medium",
    timeStyle: "short",
  }).format(new Date(iso))
}

/** A time of day, with the weekday when it is not today: "15:00", "Mon 15:00". */
export function formatWhen(iso: string, now = Date.now()): string {
  const date = new Date(iso)
  const today = new Date(now).toDateString() === date.toDateString()
  return new Intl.DateTimeFormat(i18n.language, {
    weekday: today ? undefined : "short",
    hour: "2-digit",
    minute: "2-digit",
  }).format(date)
}

/** How far a time is from now, in words: "in 3 hours", "12 minutes ago". */
export function formatRelative(iso: string, now = Date.now()): string {
  const seconds = (Date.parse(iso) - now) / 1000
  const format = new Intl.RelativeTimeFormat(i18n.language, {
    numeric: "auto",
  })
  const abs = Math.abs(seconds)
  if (abs < 60) return format.format(Math.round(seconds), "second")
  if (abs < 3600) return format.format(Math.round(seconds / 60), "minute")
  if (abs < 36 * 3600) return format.format(Math.round(seconds / 3600), "hour")
  return format.format(Math.round(seconds / 86400), "day")
}
