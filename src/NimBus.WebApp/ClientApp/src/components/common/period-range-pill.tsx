import * as React from "react";
import moment from "moment";
import CustomRangeForm from "components/common/custom-range-form";
import { ChevronDown, PillPopover } from "components/ui/filter-pills";
import { periodLabel } from "functions/filter-pills.functions";
import {
  PERIOD_OPTIONS,
  periodOption,
} from "functions/failed-messages.functions";
import type { TimeRange } from "functions/time-range.functions";
import { cn } from "lib/utils";

const CUSTOM = "custom";

/** The time pill's label: the preset ("Last 24 hours"), or the custom start–end in local time. */
export function periodRangeLabel(period: string, range?: TimeRange): string {
  if (!range) return periodLabel(periodOption(period).label);
  const fmt = (d: Date) => moment(d).format("DD/MM/YYYY HH:mm");
  return `${fmt(range.from)} – ${fmt(range.to)}`;
}

export interface PeriodRangePillProps {
  /** The applied period preset (an `api.Period` value). */
  period: string;
  /** The applied custom range, if any; it replaces the preset. */
  range?: TimeRange;
  /** The range on screen, to start the custom fields from when no custom range is applied. */
  shown: TimeRange;
  /** Called when a preset is picked; the caller drops any custom range. */
  onPeriod: (period: string) => void;
  /** Called with a valid custom range on Apply. */
  onRange: (range: TimeRange) => void;
}

function PeriodRangeContent({
  period,
  range,
  shown,
  onPeriod,
  onRange,
  close,
}: PeriodRangePillProps & { close: () => void }) {
  const current = range ? CUSTOM : periodOption(period).value;
  const [editing, setEditing] = React.useState(!!range);
  const option = (selected: boolean) =>
    cn(
      "rounded-nb-sm px-2.5 py-1.5 text-left hover:bg-muted",
      selected && "font-bold text-primary-700",
    );

  return (
    <div className="flex w-[330px] flex-col gap-2">
      <div className="px-2.5 text-xs font-medium text-muted-foreground">
        Time range
      </div>
      <div className="grid grid-flow-col grid-cols-2 grid-rows-4 gap-x-2">
        {PERIOD_OPTIONS.map((p) => (
          <button
            key={p.value}
            type="button"
            aria-pressed={current === p.value}
            onClick={() => {
              onPeriod(p.value);
              close();
            }}
            className={option(current === p.value)}
          >
            {periodLabel(p.label)}
          </button>
        ))}
        <button
          type="button"
          aria-pressed={current === CUSTOM}
          aria-expanded={editing}
          onClick={() => setEditing((on) => !on)}
          className={option(current === CUSTOM || editing)}
        >
          Custom…
        </button>
      </div>
      {editing && (
        <CustomRangeForm
          label="Custom range"
          initial={range ?? shown}
          onApply={(next) => {
            onRange(next);
            close();
          }}
          onCancel={close}
          className="border-t border-border px-1 pt-3"
        />
      )}
    </div>
  );
}

/**
 * The chart time range pill, after Application Insights' time range picker: a preset applies
 * on click; Custom… opens local start and end fields, applied together and starting from the
 * range on screen. Shared by the Failed and Metrics pages.
 */
export default function PeriodRangePill(props: PeriodRangePillProps) {
  return (
    <PillPopover
      label="Time range"
      active={!!props.range}
      content={(close) => <PeriodRangeContent {...props} close={close} />}
    >
      Local time:{" "}
      <b className="font-bold">{periodRangeLabel(props.period, props.range)}</b>
      <ChevronDown />
    </PillPopover>
  );
}
