import { type ReactNode } from "react";
import { cn } from "lib/utils";

export interface FilterSearchProps {
  value: string;
  onChange: (next: string) => void;
  placeholder?: string;
  className?: string;
}

/**
 * Filter search input — magnifier on the left, cream surface.
 */
export const FilterSearch = ({
  value,
  onChange,
  placeholder = "Filter…",
  className,
}: FilterSearchProps) => (
  <div className={cn("relative", className)}>
    <span
      aria-hidden="true"
      className="absolute left-3 top-1/2 -translate-y-1/2 text-muted-foreground"
    >
      <svg width="14" height="14" viewBox="0 0 16 16" fill="none">
        <circle cx="7" cy="7" r="4.5" stroke="currentColor" strokeWidth="1.5" />
        <path
          d="M10.5 10.5L13 13"
          stroke="currentColor"
          strokeWidth="1.5"
          strokeLinecap="round"
        />
      </svg>
    </span>
    <input
      type="text"
      value={value}
      onChange={(e) => onChange(e.target.value)}
      placeholder={placeholder}
      className={cn(
        "w-full text-[13px] text-foreground bg-background dark:bg-muted",
        "border border-border rounded-nb-md pl-9 pr-3 py-2",
        "placeholder:text-muted-foreground",
        "focus:outline-hidden focus:border-primary focus:ring-2 focus:ring-primary/30",
      )}
    />
  </div>
);
