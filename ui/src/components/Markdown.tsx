import ReactMarkdown from "react-markdown"
import remarkGfm from "remark-gfm"

import { cn } from "@/lib/utils"

/**
 * Markdown as agents write it: paragraphs, lists, code, tables. No raw HTML
 * (react-markdown leaves it out), and links open in a new tab.
 */
export function Markdown({
  children,
  className,
  href,
}: {
  children: string
  className?: string
  /** Changes where a link goes, e.g. a worker's localhost to its app address. */
  href?: (href: string) => string
}) {
  return (
    <div
      className={cn(
        "min-w-0 text-sm leading-relaxed break-words",
        "[&>*:first-child]:mt-0 [&>*:last-child]:mb-0",
        "[&_li]:my-0.5 [&_ol]:my-2 [&_ol]:list-decimal [&_ol]:pl-5 [&_p]:my-2 [&_ul]:my-2 [&_ul]:list-disc [&_ul]:pl-5",
        "[&_h1]:mt-3 [&_h1]:mb-1.5 [&_h1]:text-base [&_h1]:font-semibold [&_h2]:mt-3 [&_h2]:mb-1.5 [&_h2]:font-semibold [&_h3]:mt-3 [&_h3]:mb-1 [&_h3]:font-medium",
        "[&_a]:text-primary [&_a]:underline [&_a]:underline-offset-2",
        "[&_code]:rounded [&_code]:bg-muted [&_code]:px-1 [&_code]:py-0.5 [&_code]:font-mono [&_code]:text-xs",
        "[&_pre]:my-2 [&_pre]:overflow-x-auto [&_pre]:rounded-md [&_pre]:border [&_pre]:bg-muted [&_pre]:p-3 [&_pre_code]:bg-transparent [&_pre_code]:p-0",
        "[&_blockquote]:border-l-2 [&_blockquote]:pl-3 [&_blockquote]:text-muted-foreground",
        "[&_table]:my-2 [&_table]:text-xs [&_td]:border [&_td]:px-2 [&_td]:py-1 [&_th]:border [&_th]:px-2 [&_th]:py-1 [&_th]:text-left",
        className
      )}
    >
      <ReactMarkdown
        remarkPlugins={[remarkGfm]}
        components={{
          a: ({ href: target, children: text }) => (
            <a
              href={target && href ? href(target) : target}
              target="_blank"
              rel="noreferrer"
            >
              {text}
            </a>
          ),
          // An address in backticks ("`http://localhost:5173`") is a link as well.
          code: ({ children: text, className: language }) => {
            const target =
              typeof text === "string" && /^https?:\/\/\S+$/.test(text)
                ? text
                : null
            return target ? (
              <a
                href={href ? href(target) : target}
                target="_blank"
                rel="noreferrer"
              >
                <code className={language}>{text}</code>
              </a>
            ) : (
              <code className={language}>{text}</code>
            )
          },
        }}
      >
        {children}
      </ReactMarkdown>
    </div>
  )
}
