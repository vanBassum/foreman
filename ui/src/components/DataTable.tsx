import type { MouseEvent, ReactNode } from "react"
import { ArrowDown, ArrowUp } from "lucide-react"

import { Button } from "@/components/ui/button"
import { Checkbox } from "@/components/ui/checkbox"
import {
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
} from "@/components/ui/table"
import { cn } from "@/lib/utils"

export type Column<T> = {
  id: string
  header?: ReactNode
  /** The header is a button that asks to sort by this column. */
  sortable?: boolean
  /** On the header and the cells: width, alignment, from which width it shows. */
  className?: string
  /** On the cells only. */
  cellClassName?: string
  cell: (row: T) => ReactNode
}

export type Sort = { key: string; descending: boolean }

/** Checkboxes that select rows; the same shape for a table and for tiles. */
export type Selection = {
  selected: ReadonlySet<string>
  onToggle: (id: string) => void
  /** The checkbox that selects everything. */
  selectAll: ReactNode
}

/** For row actions: shown on hover with a mouse, always there on touch. */
export const REVEAL_ON_HOVER =
  "pointer-fine:opacity-0 pointer-fine:group-hover:opacity-100 pointer-fine:focus-within:opacity-100"

/**
 * The one table of the app (shadcn Table). Inside a ListPane it fills the page
 * edge to edge under a sticky header; `framed` puts a border around it for a
 * table that is one section of a page.
 */
export function DataTable<T>({
  columns,
  rows,
  rowKey,
  rowLabel,
  framed = false,
  sort,
  onSort,
  selection,
  activeKey,
  onRowClick,
  onRowDoubleClick,
  rowClassName,
}: {
  columns: Column<T>[]
  rows: T[]
  rowKey: (row: T) => string
  /** Names a row for its checkbox. */
  rowLabel?: (row: T) => string
  framed?: boolean
  sort?: Sort
  onSort?: (columnId: string) => void
  selection?: Selection
  /** The row whose details are showing. */
  activeKey?: string | null
  onRowClick?: (row: T, event: MouseEvent) => void
  onRowDoubleClick?: (row: T) => void
  rowClassName?: (row: T) => string | undefined
}) {
  // Level with the bars above: PageBar has the same side padding.
  const edges = !framed && "sm:first:pl-4 sm:last:pr-4"
  const hasHeader = columns.some((column) => column.header !== undefined)

  const table = (
    <Table className="text-sm">
      {hasHeader && (
        <TableHeader
          className={cn(
            "text-xs",
            !framed && "sticky top-0 z-10 bg-background"
          )}
        >
          <TableRow className="hover:bg-transparent">
            {selection && (
              <TableHead className="h-8 w-10 pl-3 sm:pl-4">
                {selection.selectAll}
              </TableHead>
            )}
            {columns.map((column) => (
              <TableHead
                key={column.id}
                className={cn(
                  "h-8 px-3 text-muted-foreground",
                  edges,
                  column.className
                )}
              >
                {column.sortable && onSort ? (
                  <Button
                    variant="ghost"
                    size="sm"
                    className="-mx-2 font-medium text-muted-foreground hover:text-foreground"
                    onClick={() => onSort(column.id)}
                  >
                    {column.header}
                    {sort?.key === column.id &&
                      (sort.descending ? <ArrowDown /> : <ArrowUp />)}
                  </Button>
                ) : (
                  column.header
                )}
              </TableHead>
            ))}
          </TableRow>
        </TableHeader>
      )}
      <TableBody className={cn(!framed && "[&_tr:last-child]:border-b")}>
        {rows.map((row) => {
          const key = rowKey(row)
          const isSelected = selection?.selected.has(key) ?? false
          return (
            <TableRow
              key={key}
              data-state={isSelected ? "selected" : undefined}
              className={cn(
                // Compact, and one height for every row.
                "group h-8 data-[state=selected]:bg-brand/10",
                onRowClick && "cursor-default",
                key === activeKey && "bg-muted",
                rowClassName?.(row)
              )}
              onClick={onRowClick && ((event) => onRowClick(row, event))}
              onDoubleClick={onRowDoubleClick && (() => onRowDoubleClick(row))}
            >
              {selection && (
                <TableCell
                  className="pl-3 sm:pl-4"
                  onClick={(event) => event.stopPropagation()}
                >
                  <Checkbox
                    aria-label={rowLabel?.(row)}
                    checked={isSelected}
                    onCheckedChange={() => selection.onToggle(key)}
                  />
                </TableCell>
              )}
              {columns.map((column) => (
                <TableCell
                  key={column.id}
                  className={cn(
                    "px-3 py-0.5",
                    edges,
                    column.className,
                    column.cellClassName
                  )}
                >
                  {column.cell(row)}
                </TableCell>
              ))}
            </TableRow>
          )
        })}
      </TableBody>
    </Table>
  )

  return framed ? (
    <div className="overflow-hidden rounded-lg border">{table}</div>
  ) : (
    table
  )
}
