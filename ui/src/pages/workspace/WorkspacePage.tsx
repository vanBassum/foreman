import { Fragment, useEffect, useState } from "react"
import { PanelRightClose, PanelRightOpen } from "lucide-react"
import { useTranslation } from "react-i18next"

import { Button } from "@/components/ui/button"
import { useIsMobile } from "@/hooks/use-mobile"
import {
  ResizableHandle,
  ResizablePanel,
  ResizablePanelGroup,
} from "@/components/ui/resizable"
import type { TranslationKey } from "@/i18n"
import { cn } from "@/lib/utils"

import { useMessages } from "./api"
import type { Session } from "./model"
import { MobileWorkspace } from "./MobileWorkspace"
import { SessionEnvironment, SessionOverview } from "./SessionDetails"
import { SessionPane } from "./SessionPane"
import { useWorkspace } from "./WorkspaceProvider"

const INSPECTOR_STORAGE = "foreman.workspace.inspector"

/** Below this width the inspector starts closed: the conversation needs the room more. */
const INSPECTOR_WIDE = 1280

/**
 * The session screen: the open sessions in the middle, side by side when
 * split, each with its chat, terminals and processes as views, and the
 * inspector of the session in front on the right, folded away at will.
 * Every boundary can be dragged. A phone gets one session at a time, with
 * tabs instead.
 */
export default function WorkspacePage() {
  return useIsMobile() ? <MobileWorkspace /> : <SplitWorkspace />
}

/** Whether the inspector is open: the user's last choice, else open on a wide screen. */
function useInspectorOpen() {
  const [open, setOpen] = useState(() => {
    const stored = localStorage.getItem(INSPECTOR_STORAGE)
    return stored === null
      ? window.innerWidth >= INSPECTOR_WIDE
      : stored === "open"
  })
  useEffect(() => {
    localStorage.setItem(INSPECTOR_STORAGE, open ? "open" : "closed")
  }, [open])
  return [open, setOpen] as const
}

function SplitWorkspace() {
  const { t } = useTranslation()
  const { panes } = useWorkspace()
  const [inspectorOpen, setInspectorOpen] = useInspectorOpen()

  const openInspector = (
    <Button
      variant="ghost"
      size="icon-sm"
      aria-label={t("inspector.show")}
      title={t("inspector.show")}
      onClick={() => setInspectorOpen(true)}
    >
      <PanelRightOpen />
    </Button>
  )

  return (
    <ResizablePanelGroup orientation="horizontal" className="min-h-0 flex-1">
      <ResizablePanel id="center" minSize={320}>
        <ResizablePanelGroup orientation="horizontal">
          {panes.map((pane, i) => (
            <Fragment key={pane.id}>
              {i > 0 && <ResizableHandle />}
              <ResizablePanel id={pane.id} minSize={280}>
                <SessionPane
                  pane={pane}
                  trailing={
                    !inspectorOpen && i === panes.length - 1
                      ? openInspector
                      : undefined
                  }
                />
              </ResizablePanel>
            </Fragment>
          ))}
        </ResizablePanelGroup>
      </ResizablePanel>
      {inspectorOpen && (
        <>
          <ResizableHandle />
          <ResizablePanel
            id="inspector"
            defaultSize={300}
            minSize={240}
            maxSize={520}
          >
            <Inspector onClose={() => setInspectorOpen(false)} />
          </ResizablePanel>
        </>
      )}
    </ResizablePanelGroup>
  )
}

type InspectorTab = "overview" | "environment"

const INSPECTOR_TABS: { id: InspectorTab; label: TranslationKey }[] = [
  { id: "overview", label: "inspector.overview" },
  { id: "environment", label: "inspector.environment" },
]

/** The session in front, in the inspector's tab. */
function InspectorContent({
  session,
  tab,
}: {
  session: Session
  tab: InspectorTab
}) {
  const messages = useMessages(session.id).data ?? []
  return tab === "overview" ? (
    <SessionOverview session={session} messages={messages} />
  ) : (
    <SessionEnvironment session={session} messages={messages} />
  )
}

/** The session in front (of the focused pane): its details and activity, or where its work runs. */
function Inspector({ onClose }: { onClose: () => void }) {
  const { t } = useTranslation()
  const { sessions, panes, focusedPaneId } = useWorkspace()
  const [tab, setTab] = useState<InspectorTab>("overview")
  const pane = panes.find((p) => p.id === focusedPaneId)
  const front = sessions.find((s) => s.id === pane?.active)

  return (
    <aside
      aria-label={t("inspector.title")}
      className="flex h-full min-h-0 flex-col bg-sidebar/40"
    >
      <div className="flex h-9 shrink-0 items-stretch gap-1 border-b pr-1 pl-2">
        <div role="tablist" className="flex min-w-0 flex-1 items-stretch gap-1">
          {INSPECTOR_TABS.map(({ id, label }) => (
            <button
              key={id}
              type="button"
              role="tab"
              aria-selected={tab === id}
              onClick={() => setTab(id)}
              className={cn(
                "relative px-1.5 text-xs text-muted-foreground transition-colors hover:text-foreground",
                "after:absolute after:inset-x-1 after:-bottom-px after:h-0.5 after:rounded-full after:bg-primary after:opacity-0",
                tab === id && "text-foreground after:opacity-100"
              )}
            >
              {t(label)}
            </button>
          ))}
        </div>
        <Button
          variant="ghost"
          size="icon-sm"
          className="my-auto"
          aria-label={t("inspector.hide")}
          title={t("inspector.hide")}
          onClick={onClose}
        >
          <PanelRightClose />
        </Button>
      </div>
      <div className="min-h-0 flex-1">
        {front ? (
          <InspectorContent key={front.id} session={front} tab={tab} />
        ) : (
          <p className="p-4 text-xs text-muted-foreground">
            {t("tools.noSession")}
          </p>
        )}
      </div>
    </aside>
  )
}
