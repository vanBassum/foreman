import i18n from "@/i18n"

/** A date and time in the UI's language, e.g. "4 Dec 2026, 13:45". */
export function formatDate(iso: string): string {
  return new Intl.DateTimeFormat(i18n.language, {
    dateStyle: "medium",
    timeStyle: "short",
  }).format(new Date(iso))
}
