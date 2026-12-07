import { Fragment, useEffect, useRef, useState } from "react"
import { PanelRightClose, PanelRightOpen } from "lucide-react"
import { useTranslation } from "react-i18next"
import { usePanelRef } from "react-resizable-panels"

import { Button } from "@/components/ui/button"
import { useIsMobile } from "@/hooks/use-mobile"
import {
  ResizableHandle,
  ResizablePanel,
  ResizablePanelGroup,
} from "@/components/ui/resizable"

import { MobileWorkspace } from "./MobileWorkspace"
import { SessionPane } from "./SessionPane"
import { OfSession, ToolPanel } from "./ToolPanel"
import { useWorkspace } from "./WorkspaceProvider"

/** Height of the drawer's bar: what is left of it when it is folded away. */
const TOOL_BAR = 33

/** The size the drawer opens to the first time; after that, the size it last had. */
const TOOLS_OPEN = "40%"

const INSPECTOR_STORAGE = "foreman.workspace.inspector"

/** Below this width the inspector starts closed: the conversation needs the room more. */
const INSPECTOR_WIDE = 1280

/**
 * The start screen: the open sessions in the middle, side by side when
 * split, with a folded drawer of terminals and processes below them, and
 * the inspector of the session in front on the right. Every boundary can
 * be dragged. A phone gets one session at a time, with tabs instead.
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
  const tools = usePanelRef()
  const [toolsCollapsed, setToolsCollapsed] = useState(true)
  const toolsOpenedBefore = useRef(false)

  const setToolsOpen = (open: boolean) => {
    if (!open) return tools.current?.collapse()
    // It starts folded, so it has no size of its own to go back to yet.
    if (toolsOpenedBefore.current) tools.current?.expand()
    else tools.current?.resize(TOOLS_OPEN)
    toolsOpenedBefore.current = true
  }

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
        <ResizablePanelGroup orientation="vertical">
          <ResizablePanel id="sessions" minSize={160}>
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
          <ResizableHandle />
          <ResizablePanel
            id="tools"
            panelRef={tools}
            defaultSize={TOOL_BAR}
            minSize={140}
            collapsible
            collapsedSize={TOOL_BAR}
            onResize={(size) => {
              const collapsed = size.inPixels <= TOOL_BAR + 1
              if (!collapsed) toolsOpenedBefore.current = true
              setToolsCollapsed(collapsed)
            }}
          >
            <ToolPanel
              collapsed={toolsCollapsed}
              onCollapsedChange={(collapse) => setToolsOpen(!collapse)}
            />
          </ResizablePanel>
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

/** The session in front (of the focused pane): its details, goals, apps and activity. */
function Inspector({ onClose }: { onClose: () => void }) {
  const { t } = useTranslation()
  const { sessions, panes, focusedPaneId } = useWorkspace()
  const pane = panes.find((p) => p.id === focusedPaneId)
  const front = sessions.find((s) => s.id === pane?.active)

  return (
    <aside
      aria-label={t("inspector.title")}
      className="flex h-full min-h-0 flex-col bg-sidebar/40"
    >
      <div className="flex h-9 shrink-0 items-center gap-2 border-b pr-1 pl-3">
        <h2 className="min-w-0 flex-1 truncate text-xs font-medium">
          {front?.title ?? t("inspector.title")}
        </h2>
        <Button
          variant="ghost"
          size="icon-sm"
          aria-label={t("inspector.hide")}
          title={t("inspector.hide")}
          onClick={onClose}
        >
          <PanelRightClose />
        </Button>
      </div>
      <div className="min-h-0 flex-1">
        {front ? (
          <OfSession key={front.id} session={front} />
        ) : (
          <p className="p-4 text-xs text-muted-foreground">
            {t("tools.noSession")}
          </p>
        )}
      </div>
    </aside>
  )
}
