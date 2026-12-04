import { Avatar, AvatarFallback } from "@/components/ui/avatar"
import { cn } from "@/lib/utils"

// A few soft tones, picked by name, so each person keeps the same colour.
const AVATAR_TONES = [
  "bg-sky-100 text-sky-800 dark:bg-sky-900 dark:text-sky-100",
  "bg-violet-100 text-violet-800 dark:bg-violet-900 dark:text-violet-100",
  "bg-emerald-100 text-emerald-800 dark:bg-emerald-900 dark:text-emerald-100",
  "bg-amber-100 text-amber-800 dark:bg-amber-900 dark:text-amber-100",
  "bg-rose-100 text-rose-800 dark:bg-rose-900 dark:text-rose-100",
  "bg-slate-200 text-slate-800 dark:bg-slate-800 dark:text-slate-100",
]

/** Two letters for a name or an e-mail address. */
export function initials(name: string): string {
  const words = name
    .replace(/@.*/, "")
    .split(/[\s._-]+/)
    .filter(Boolean)
  const letters =
    words.length >= 2
      ? words[0][0] + words[words.length - 1][0]
      : (words[0] ?? "?").slice(0, 2)
  return letters.toUpperCase()
}

/** A person's initials in their own colour. */
export function PersonAvatar({
  name,
  className,
}: {
  name: string
  className?: string
}) {
  const tone =
    AVATAR_TONES[
      [...name].reduce((sum, c) => sum + c.charCodeAt(0), 0) %
        AVATAR_TONES.length
    ]
  return (
    <Avatar aria-hidden className={cn("size-5", className)}>
      <AvatarFallback className={cn("text-[9px] font-semibold", tone)}>
        {initials(name)}
      </AvatarFallback>
    </Avatar>
  )
}
