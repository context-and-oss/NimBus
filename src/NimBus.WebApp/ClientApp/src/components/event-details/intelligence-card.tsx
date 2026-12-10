import { useEffect, useId, useRef, useState, type ReactNode } from "react";
import moment from "moment";
import { Badge } from "components/ui/badge";
import { PropertyList, PropertyRow, PropertySection } from "components/ui/property-list";
import { causeLabel, guidanceLabel } from "components/insights/insights-labels";
import { formatMoment } from "functions/endpoint.functions";
import {
  AGENT_PROVIDER, FAILURE_CATEGORIES, GUIDANCE_BADGE, assessmentHeadline, changeVerdict, confidenceLabel, faultOriginLabel,
  isFailureGuidance, retryVerdict,
} from "lib/failure-classification";

type IntelligenceCardProps = {
  endpointId: string; eventId: string; messageId: string; resolutionStatus?: string; occurrenceLabel?: string;
  /** The occurrence a link (for example from Insights) asked for: outlined and scrolled into view once. */
  highlighted?: boolean;
};
/** Recordable: agents record over MCP. ReadOnly: saved results only. */
type IntelligenceStatus = { status: string; canRecord?: boolean; contractVersion: number };
type Classification = {
  category: string; categoryConfidence: number; retryLikelihood: number; changeRequiredLikelihood: number;
  externalDependencyLikelihood: number; guidance: string; revision: number; provider?: string; model: string; createdAtUtc: string; requestedBy?: string;
  categoryProbabilities?: Record<string, number>; questionSetVersion?: number;
  /** An agent's answers and provenance. Null on version 1 results (the built-in provider, before NimBus 5.0). */
  faultOrigin?: string | null; faultOriginConfidence?: number | null; clientId?: string | null; rationale?: string | null;
};
const headers = { "api-version": "2" };
const percent = (value: number) => `${Math.round(value * 100)}%`;
/** A rationale longer than this, or with more lines, starts clamped to six lines. */
const LONG_RATIONALE = 1200;
const LONG_RATIONALE_LINES = 8;
/** Detail rows: a narrow label column, as on the event page's side rail, so ids get the width. */
const ROW = "grid-cols-[140px_minmax(0,1fr)] gap-3 px-4 py-2";
/** The badge says what is uncertain; elsewhere (Insights) the guidance keeps its short name. */
const BADGE_LABEL: Record<string, string> = { Uncertain: "Cause uncertain" };
/** The saved UTC time in the reader's local time; the stored text when it can't be parsed. */
const recordedAt = (utc: string) => {
  const at = moment(utc);
  return at.isValid() ? formatMoment(at, true) : utc;
};

/** One signal: what it asks, the answer in words, and the figure behind it, kept level across tiles. */
function Tile({ label, value, children }: { label: string; value: ReactNode; children?: ReactNode }) {
  return (
    <div className="flex min-w-0 flex-col rounded-nb-md bg-muted px-3.5 py-3">
      <div className="text-[13px] text-muted-foreground">{label}</div>
      <strong className="block text-[15px] wrap-break-word">{value}</strong>
      {children && <div className="mt-auto">{children}</div>}
    </div>
  );
}

/** A figure from 0 to 1 as a short bar and a percentage. */
function Meter({ label, value, warn = false }: { label: string; value: number; warn?: boolean }) {
  const now = Math.round(value * 100);
  return (
    <div className="mt-1.5 flex items-center gap-2">
      <div role="meter" aria-label={label} aria-valuemin={0} aria-valuemax={100} aria-valuenow={now}
        className="h-1.5 flex-1 overflow-hidden rounded-full bg-foreground/15">
        <div className={`h-full rounded-full ${warn ? "bg-status-warning-ink dark:bg-yellow-300" : "bg-foreground/70"}`} style={{ width: `${now}%` }} />
      </div>
      <span className="font-mono text-[12.5px] font-semibold">{now}%</span>
    </div>
  );
}

/** A confidence in words over a bar like the likelihoods', so all four bars stay level; low confidence stands out. */
function Confidence({ label, value }: { label: string; value: number }) {
  const { text, low } = confidenceLabel(value);
  return <>
    <div className={`mt-1 text-[13px] font-semibold ${low ? "text-status-warning-ink dark:text-yellow-300" : "text-muted-foreground"}`}>{text}</div>
    <Meter label={label} value={value} warn={low} />
  </>;
}

/** A line that starts with "- " is a bullet; the marker is dropped from its text. */
const BULLET = /^\s*-\s+/;
type RationaleBlock = { kind: "text"; text: string } | { kind: "list"; items: string[] };

/** Splits plain text into paragraphs and runs of "- " bullets. A blank line ends a paragraph or a list. */
function rationaleBlocks(text: string): RationaleBlock[] {
  const blocks: RationaleBlock[] = [];
  let open: RationaleBlock | undefined;
  for (const line of text.replace(/\r\n?/g, "\n").split("\n")) {
    if (!line.trim()) { open = undefined; continue; }
    if (BULLET.test(line)) {
      const item = line.replace(BULLET, "");
      if (open?.kind === "list") open.items.push(item);
      else blocks.push(open = { kind: "list", items: [item] });
    } else if (open?.kind === "text") {
      open.text += `\n${line}`;
    } else {
      blocks.push(open = { kind: "text", text: line });
    }
  }
  return blocks;
}

/**
 * The agent's own explanation: untrusted plain text, shown whole unless it is very long. Agents
 * write it as short "- " bullets, shown as a list; any other text keeps its line breaks.
 * React renders every part as text, so nothing in it is interpreted as markup.
 */
function Rationale({ text }: { text: string }) {
  const [expanded, setExpanded] = useState(false);
  const long = text.length > LONG_RATIONALE || text.split("\n").length > LONG_RATIONALE_LINES;
  const collapsed = long && !expanded;
  const blocks = rationaleBlocks(text);
  return (
    <div className="flex flex-col gap-1.5">
      <div className="text-[13px] font-bold text-muted-foreground">
        The agent's reasoning <span className="font-medium">· not verified by NimBus</span>
      </div>
      {blocks.some(block => block.kind === "list")
        ? <div data-collapsed={collapsed} className={`flex flex-col gap-1.5 text-[15px] ${collapsed ? "max-h-36 overflow-hidden" : ""}`}>
          {blocks.map((block, index) => block.kind === "list"
            ? <ul key={index} className="m-0 flex list-disc flex-col gap-1 pl-5 marker:text-muted-foreground">
              {block.items.map((item, itemIndex) => <li key={itemIndex} className="pl-0.5 break-words">{item}</li>)}
            </ul>
            : <p key={index} className="m-0 whitespace-pre-wrap break-words">{block.text}</p>)}
        </div>
        : <p className={`m-0 text-[15px] whitespace-pre-wrap break-words ${collapsed ? "line-clamp-6" : ""}`}>{text}</p>}
      {long && <button type="button" aria-expanded={expanded} onClick={() => setExpanded(value => !value)}
        className="self-start text-primary underline-offset-2 hover:underline">{expanded ? "Show less" : "Show more"}</button>}
    </div>
  );
}

export default function IntelligenceCard(props: IntelligenceCardProps) {
  // A distinct component instance isolates in-flight responses when navigating between occurrences.
  return <OccurrenceCard key={`${props.endpointId}/${props.eventId}/${props.messageId}`} {...props} />;
}

function OccurrenceCard(props: IntelligenceCardProps) {
  const [status, setStatus] = useState<IntelligenceStatus>();
  const [classification, setClassification] = useState<Classification>();
  const [error, setError] = useState<string>();
  const [pollVersion, setPollVersion] = useState(0);
  const pollAttempt = useRef(0);
  const scrolled = useRef(false);
  const headingId = useId();
  const eligible = ["failed", "deadlettered"].includes((props.resolutionStatus ?? "").toLowerCase());
  const baseUrl = `/api/v1/integration-intelligence/failures/${encodeURIComponent(props.eventId)}/${encodeURIComponent(props.messageId)}/classification`;

  useEffect(() => {
    const controller = new AbortController();
    let timer: ReturnType<typeof setTimeout> | undefined;
    const load = async () => {
      try {
        const response = await fetch(`/api/v1/integration-intelligence/status?endpointId=${encodeURIComponent(props.endpointId)}`, { headers, signal: controller.signal });
        if (!response.ok) return;
        const capability = await response.json() as IntelligenceStatus;
        if (controller.signal.aborted) return;
        // Agents record classifications over MCP; the card shows what they saved and
        // never starts one. Read-only mode: saved results stay readable, so the card
        // appears only when one exists.
        const readOnly = capability.status === "ReadOnly";
        if ((capability.status !== "Recordable" && !readOnly) || capability.contractVersion !== 1) return;
        if (!readOnly) setStatus(capability);
        const latest = await fetch(baseUrl, { headers, signal: controller.signal });
        if (latest.status === 404) return;
        if (readOnly && !latest.ok) return;
        const payload = await latest.json();
        if (controller.signal.aborted) return;
        if (readOnly) setStatus(capability);
        if (latest.ok) { setClassification(payload); setError(undefined); }
        else if (payload.code === "AnalysisInProgress") {
          setError("A classification is being stored.");
          if (pollAttempt.current++ < 20)
            timer = setTimeout(() => setPollVersion(value => value + 1), Math.min(1000 * 2 ** pollAttempt.current, 5000));
          else setError("A classification is still being stored. Refresh to check again.");
        } else if (payload.code === "AnalysisOutcomeUnknown") {
          setError("The outcome of the latest classification is unknown.");
        } else { setError("Classification is temporarily unavailable."); }
      } catch {
        if (!controller.signal.aborted) setError("Classification is temporarily unavailable.");
      }
    };
    void load();
    return () => { controller.abort(); if (timer !== undefined) clearTimeout(timer); };
  }, [props.endpointId, baseUrl, pollVersion]);

  if (!status || (!eligible && !classification)) return null;
  // Nothing saved, nothing in flight and nothing to report: no card.
  if (!classification && !error) return null;
  const probabilities = Object.entries(classification?.categoryProbabilities ?? {})
    .filter(([category]) => category !== classification?.category)
    .sort(([, left], [, right]) => right - left)
    .slice(0, 2);
  const guidance = classification?.guidance;
  const headline = classification ? assessmentHeadline(classification) : undefined;
  const categoryMeaning = FAILURE_CATEGORIES.find(item => item.id === classification?.category)?.meaning;
  const byAgent = classification?.provider === AGENT_PROVIDER;
  const scrollOnce = (node: HTMLDivElement | null) => {
    if (!node || !props.highlighted || scrolled.current) return;
    scrolled.current = true;
    node.scrollIntoView?.({ block: "center" });
  };
  return (
    <div ref={scrollOnce} aria-current={props.highlighted ? "true" : undefined}>
    <section aria-labelledby={headingId}
      className={`@container mb-4 flex flex-col gap-4 rounded-nb-md border bg-card p-5 text-sm ${props.highlighted ? "border-primary ring-2 ring-primary/40" : "border-border"}`}>
      <div className="flex flex-wrap items-center justify-between gap-x-3 gap-y-1.5">
        <h2 id={headingId} className="m-0 font-mono text-[11px] font-semibold uppercase tracking-[0.14em] text-muted-foreground">
          {`Assessment${props.occurrenceLabel ? ` · ${props.occurrenceLabel}` : ""} · advisory`}
        </h2>
        {guidance && <Badge variant={isFailureGuidance(guidance) ? GUIDANCE_BADGE[guidance] : "secondary"}>{BADGE_LABEL[guidance] ?? guidanceLabel(guidance)}</Badge>}
      </div>
      {error && <p role="status" className="m-0 text-status-danger">{error}</p>}
      {status.status === "ReadOnly" &&
        <p className="m-0 text-muted-foreground">Agents can't record new classifications in this deployment; saved results are shown.</p>}
      {classification && <>
        {/* What to do comes first; the signals behind it follow. */}
        {headline && <p className="m-0 text-lg font-bold leading-snug">{headline}</p>}
        {/* One, two or four columns by the card's own width, never three and one. */}
        <div className="grid grid-cols-1 gap-3 @xs:grid-cols-2 @2xl:grid-cols-4">
          <Tile label="Resubmit as it is" value={retryVerdict(classification.retryLikelihood)}>
            <Meter label="Retry likely" value={classification.retryLikelihood} />
          </Tile>
          <Tile label="Change needed first" value={changeVerdict(classification.changeRequiredLikelihood)}>
            <Meter label="Change required" value={classification.changeRequiredLikelihood} />
          </Tile>
          <Tile label="Likely cause" value={causeLabel(classification.category)}>
            <Confidence label="Cause confidence" value={classification.categoryConfidence} />
          </Tile>
          <Tile label="Where the fault is" value={faultOriginLabel(classification.faultOrigin)}>
            {classification.faultOrigin && classification.faultOriginConfidence != null &&
              <Confidence label="Fault location confidence" value={classification.faultOriginConfidence} />}
          </Tile>
        </div>
        {byAgent && classification.rationale && <Rationale text={classification.rationale} />}
        <details className="border-t border-border pt-3">
          <summary className="cursor-pointer py-1 font-semibold text-muted-foreground">How this was assessed</summary>
          {/* Side by side when the card is wide, stacked when it is narrow. */}
          <div className="mt-3 grid grid-cols-1 items-start gap-3 @4xl:grid-cols-2">
            <PropertyList>
              <PropertySection title="Classification">
                <PropertyRow className={ROW} label="Category" value={<>
                  <span className="font-mono text-[12px] break-all">{classification.category}</span>
                  {categoryMeaning && <span className="mt-0.5 block text-muted-foreground">{categoryMeaning}</span>}
                </>} />
                {probabilities.length > 0 && <PropertyRow className={ROW} label="Other candidates" value={
                  probabilities.map(([category, probability]) =>
                    <span key={category} className="block">{causeLabel(category)}: {percent(probability)}</span>)} />}
                <PropertyRow className={ROW} label="External dependency" value={percent(classification.externalDependencyLikelihood)} mono />
              </PropertySection>
            </PropertyList>
            <PropertyList>
              <PropertySection title="Provenance">
                <PropertyRow className={ROW} label="Recorded by" value={byAgent ? "An agent" : "Built-in provider"} />
                {!byAgent && classification.provider && <PropertyRow className={ROW} label="Provider" value={classification.provider} />}
                <PropertyRow className={ROW} label="Model" value={byAgent ? `${classification.model} (as declared)` : classification.model} mono />
                {byAgent && classification.clientId && <PropertyRow className={ROW} label="Client" value={classification.clientId} mono />}
                {classification.requestedBy && <PropertyRow className={ROW} label="Requested by" value={classification.requestedBy} mono />}
                <PropertyRow className={ROW} label="Recorded" value={recordedAt(classification.createdAtUtc)} mono />
                <PropertyRow className={ROW} label="Revision" value={classification.revision} mono />
                <PropertyRow className={ROW} label="Question set" value={`v${classification.questionSetVersion ?? "unknown"}`} mono />
                {/* No saved result records the guidance thresholds it was made with. */}
                <PropertyRow className={ROW} label="Thresholds" value="Not recorded" />
              </PropertySection>
            </PropertyList>
          </div>
          {/* Plain lines, not a list: the reasoning above owns the card's lists. */}
          <div className="mt-3 flex flex-col gap-0.5 text-[13px] text-muted-foreground">
            {status.status === "Recordable" && <p className="m-0">Agents record classifications over MCP.</p>}
            <p className="m-0">{byAgent ? "Assessment recorded by an agent; NimBus composed the guidance." : "AI-assisted assessment by the built-in provider (before NimBus 5.0)."}</p>
            <p className="m-0">Advisory only. It never retries or changes the message.</p>
          </div>
        </details>
      </>}
    </section>
    </div>
  );
}
