import {
  useCallback,
  useEffect,
  useMemo,
  useRef,
  useState,
} from "react";
import * as api from "api-client";
import { Button } from "components/ui/button";
import { Badge } from "components/ui/badge";
import { Spinner } from "components/ui/spinner";
import { Checkbox } from "components/ui/checkbox";
import { Select } from "components/ui/select";
import { Tooltip } from "components/ui/tooltip";
import ConfirmDestructiveAction from "./confirm-destructive-action";
import ResolverDeadLetterDialog, {
  type ResolverReplayOutcome,
} from "./resolver-dead-letter-dialog";
import {
  Inspector,
  InspectorBlock,
  InspectorPortal,
  InspectorTiles,
  WorkspaceSection,
} from "components/workspace/workspace";
import {
  RowActions,
  RowActionsCell,
  RowActionsHeader,
  RowSelect,
  selectableRowClass,
  WorkspaceTableFrame,
  type RowAction,
} from "components/workspace/selectable-row";
import { cn } from "lib/utils";
import { ruleRoutingLabel } from "lib/routing-keys";

const AUTO_REFRESH_MS = 10_000;

/**
 * Purging drains message by message over a single HTTP request. Past this many
 * messages that is the wrong tool — recreate discards the backlog in one
 * management call — so the UI says so rather than letting an operator start a
 * drain that will time out mid-incident.
 */
const PURGE_ADVISORY_THRESHOLD = 5_000;

// Inline SVGs rather than an icon package: the app carries no icon dependency.
function Icon({ path, className }: { path: string; className?: string }) {
  return (
    <svg
      className={className}
      fill="none"
      viewBox="0 0 24 24"
      stroke="currentColor"
      aria-hidden="true"
    >
      <path
        strokeLinecap="round"
        strokeLinejoin="round"
        strokeWidth={2}
        d={path}
      />
    </svg>
  );
}

const CHEVRON_LEFT = "M15 19l-7-7 7-7";
const CHEVRON_UP = "M5 15l7-7 7 7";
const CHEVRON_DOWN = "M19 9l-7 7-7-7";
const REFRESH = "M4 4v5h.582m15.356 2A8.001 8.001 0 004.582 9m0 0H9m11 11v-5h-.581m0 0a8.003 8.003 0 01-15.357-2m15.357 2H15";

type PendingAction =
  | { kind: "delete"; subscription: api.ServiceBusSubscriptionInfo }
  | { kind: "recreate"; subscription: api.ServiceBusSubscriptionInfo }
  | { kind: "purge"; subscription: api.ServiceBusSubscriptionInfo }
  | { kind: "purge-dead-letters"; subscription: api.ServiceBusSubscriptionInfo }
  | {
      kind: "detach-rule";
      subscription: api.ServiceBusSubscriptionInfo;
      ruleName: string;
    };

type RowFeedback = {
  topic: string;
  subscription: string | null;
  tone: "ok" | "error";
  message: string;
};
type TopicPlatformFilter = "all" | "platform" | "external";

function actionKey(topicName: string, subscriptionName: string): string {
  return `${topicName}\0${subscriptionName}`;
}

function findBusySubForTopic(
  busyActions: ReadonlySet<string>,
  topicName: string,
): string | null {
  const prefix = `${topicName}\0`;
  for (const key of busyActions) {
    if (key.startsWith(prefix)) return key.slice(prefix.length);
  }
  return null;
}

const nf = new Intl.NumberFormat();

function formatBytes(bytes: number): string {
  if (bytes < 1024) return `${bytes} B`;
  const units = ["KB", "MB", "GB", "TB"];
  let value = bytes / 1024;
  let unit = 0;
  while (value >= 1024 && unit < units.length - 1) {
    value /= 1024;
    unit++;
  }
  return `${value.toFixed(value < 10 ? 1 : 0)} ${units[unit]}`;
}

/** Non-zero counts get weight; zeros stay quiet so a backlog stands out. */
function Count({ value }: { value: number }) {
  if (!value) return <span className="text-muted-foreground/50">0</span>;
  return (
    <span className="font-semibold text-foreground">{nf.format(value)}</span>
  );
}

/**
 * Dead letters, both queues. Service Bus reports messages it could not
 * auto-forward in the *transfer* DLQ, not the regular one — showing only the
 * latter would read as "zero dead letters" in exactly the failed-forwarding
 * incident this page exists for.
 */
function DeadLetterCount({
  deadLetter,
  transferDeadLetter,
}: {
  deadLetter: number;
  transferDeadLetter: number;
}) {
  const total = deadLetter + transferDeadLetter;
  if (!total) return <span className="text-muted-foreground/50">0</span>;
  return (
    <span
      className="font-semibold text-status-danger"
      title={
        transferDeadLetter
          ? `${nf.format(deadLetter)} dead-lettered, ${nf.format(transferDeadLetter)} could not be auto-forwarded`
          : `${nf.format(deadLetter)} dead-lettered`
      }
    >
      {nf.format(total)}
      {transferDeadLetter > 0 && (
        <span className="font-normal text-muted-foreground">
          {" "}
          ({nf.format(transferDeadLetter)} fwd)
        </span>
      )}
    </span>
  );
}

function StatusBadge({ status }: { status: string }) {
  if (status === "Active")
    return (
      <Badge variant="success" size="sm">
        Active
      </Badge>
    );
  if (status === "ReceiveDisabled")
    return (
      <Badge variant="warning" size="sm">
        Paused
      </Badge>
    );
  if (status === "Disabled")
    return (
      <Badge variant="error" size="sm">
        Disabled
      </Badge>
    );
  if (status === "SendDisabled")
    return (
      <Badge variant="warning" size="sm">
        Send blocked
      </Badge>
    );
  return <Badge size="sm">{status}</Badge>;
}

export interface SubscriptionManagerProps {
  /**
   * The open topic, when the page chooses it: a name opens that topic, null
   * shows every topic. Left undefined, the component keeps its own choice.
   */
  topic?: string | null;
  /** Asked to open a topic (or all topics, with null) when `topic` is controlled. */
  onTopicChange?: (topic: string | null) => void;
  /** Receives every topics load, so a list beside this one stays in step. */
  onTopicsLoaded?: (topics: api.ServiceBusTopicOverview[]) => void;
}

export default function SubscriptionManager({
  topic,
  onTopicChange,
  onTopicsLoaded,
}: SubscriptionManagerProps = {}) {
  const client = useMemo(() => new api.Client(api.CookieAuth()), []);
  const controlled = topic !== undefined;
  // A ref, so an inline callback doesn't make every render reload the topics.
  const topicsLoaded = useRef(onTopicsLoaded);
  topicsLoaded.current = onTopicsLoaded;

  const [topics, setTopics] = useState<api.ServiceBusTopicOverview[]>([]);
  const [selectedTopic, setSelectedTopic] = useState<string | null>(null);
  const [subscriptions, setSubscriptions] = useState<
    api.ServiceBusSubscriptionInfo[]
  >([]);
  const [loadingTopics, setLoadingTopics] = useState(true);
  const [loadingSubs, setLoadingSubs] = useState(false);
  // Per-target busy tracking survives topic switches so returning to topic A
  // while an action on A is still running cannot launch a duplicate mutation.
  const [busyActions, setBusyActions] = useState<Set<string>>(() => new Set());
  const busyActionsRef = useRef<Set<string>>(new Set());
  const [busyTopics, setBusyTopics] = useState<Set<string>>(() => new Set());
  const busyTopicsRef = useRef<Set<string>>(new Set());
  // The latest action's outcome. Shown in the inspector when it matches the
  // selected subscription on the open topic, and as a status line otherwise.
  const [feedback, setFeedback] = useState<RowFeedback | null>(null);
  // The rows shown in the inspector: a subscription of the open topic, or a
  // topic of the all-topics table.
  const [selectedSub, setSelectedSub] = useState<string | null>(null);
  const [inspectedTopic, setInspectedTopic] = useState<string | null>(null);
  // Kept separate so a successful topics refresh never clears a subscription
  // load error (which would falsely display "No subscriptions on this topic.").
  const [topicsError, setTopicsError] = useState<string | null>(null);
  const [subsError, setSubsError] = useState<string | null>(null);
  const [autoRefresh, setAutoRefresh] = useState(false);
  const [topicFilter, setTopicFilter] = useState<TopicPlatformFilter>("all");
  const [pending, setPending] = useState<{
    topic: string;
    action: PendingAction;
  } | null>(null);
  const [acknowledgeUnknown, setAcknowledgeUnknown] = useState(false);
  const [replaySubscription, setReplaySubscription] = useState<string | null>(null);
  const [pendingTopic, setPendingTopic] = useState<string | null>(null);

  // Live mirrors of mount and topic identity so async callbacks (a slow refresh
  // or action) never write state or issue follow-up requests for a previous
  // topic or an unmounted instance.
  const mountedRef = useRef(true);
  const selectedTopicRef = useRef<string | null>(null);

  // Separate request sequences for topics (StrictMode-safe) and subscriptions.
  // Every fetch is stamped and only the newest one is allowed to land. Without
  // this, opening topic A then B before A responds — or two refreshes
  // completing out of order — paints A's rows while selectedTopic is B.
  const topicsRequestId = useRef(0);
  const subsRequestId = useRef(0);

  useEffect(() => {
    mountedRef.current = true;
    return () => {
      mountedRef.current = false;
    };
  }, []);

  const markActionBusy = useCallback((topicName: string, subName: string) => {
    const key = actionKey(topicName, subName);
    busyActionsRef.current.add(key);
    setBusyActions(new Set(busyActionsRef.current));
  }, []);

  const clearActionBusy = useCallback((topicName: string, subName: string) => {
    const key = actionKey(topicName, subName);
    busyActionsRef.current.delete(key);
    if (mountedRef.current) setBusyActions(new Set(busyActionsRef.current));
  }, []);

  const markTopicBusy = useCallback((topicName: string) => {
    busyTopicsRef.current.add(topicName);
    setBusyTopics(new Set(busyTopicsRef.current));
  }, []);

  const clearTopicBusy = useCallback((topicName: string) => {
    busyTopicsRef.current.delete(topicName);
    if (mountedRef.current) setBusyTopics(new Set(busyTopicsRef.current));
  }, []);

  const loadTopics = useCallback(async () => {
    const requestId = ++topicsRequestId.current;
    try {
      const next = await client.getAdminServicebusTopics();
      if (!mountedRef.current || requestId !== topicsRequestId.current) return;
      setTopics(next);
      topicsLoaded.current?.(next);
      setTopicsError(null);
    } catch (err: any) {
      if (!mountedRef.current || requestId !== topicsRequestId.current) return;
      setTopicsError(err?.message ?? "Failed to load Service Bus topics");
    } finally {
      if (mountedRef.current && requestId === topicsRequestId.current) {
        setLoadingTopics(false);
      }
    }
  }, [client]);

  const loadSubscriptions = useCallback(
    async (topicName: string) => {
      const requestId = ++subsRequestId.current;
      setLoadingSubs(true);
      try {
        const next = await client.getAdminServicebusSubscriptions(topicName);
        if (
          !mountedRef.current ||
          requestId !== subsRequestId.current ||
          selectedTopicRef.current !== topicName
        ) {
          return;
        }
        setSubscriptions(next);
        setSubsError(null);
      } catch (err: any) {
        if (
          !mountedRef.current ||
          requestId !== subsRequestId.current ||
          selectedTopicRef.current !== topicName
        ) {
          return;
        }
        setSubsError(err?.message ?? `Failed to load subscriptions on ${topicName}`);
      } finally {
        if (
          mountedRef.current &&
          requestId === subsRequestId.current &&
          selectedTopicRef.current === topicName
        ) {
          setLoadingSubs(false);
        }
      }
    },
    [client],
  );

  useEffect(() => {
    loadTopics();
  }, [loadTopics]);

  useEffect(() => {
    if (!autoRefresh) return;
    const id = setInterval(() => {
      loadTopics();
      if (selectedTopicRef.current) loadSubscriptions(selectedTopicRef.current);
    }, AUTO_REFRESH_MS);
    return () => clearInterval(id);
  }, [autoRefresh, selectedTopic, loadTopics, loadSubscriptions]);

  async function refresh() {
    const topicAtStart = selectedTopicRef.current;
    await loadTopics();
    if (
      mountedRef.current &&
      topicAtStart !== null &&
      selectedTopicRef.current === topicAtStart
    ) {
      await loadSubscriptions(topicAtStart);
    }
  }

  async function deleteExternalTopic() {
    if (!pendingTopic) return;
    const targetTopic = pendingTopic;
    if (busyTopicsRef.current.has(targetTopic)) return;
    setPendingTopic(null);
    markTopicBusy(targetTopic);
    try {
      const result = await client.deleteAdminServicebusTopic(targetTopic);
      if (result.succeeded === false) {
        throw new Error(result.message ?? "Delete topic failed.");
      }
      if (!mountedRef.current) return;
      if (selectedTopicRef.current === targetTopic) {
        closeTopic();
      }
      setFeedback({
        topic: targetTopic,
        subscription: null,
        tone: "ok",
        message: result.message || `Deleted topic ${targetTopic}.`,
      });
      await loadTopics();
    } catch (err: any) {
      if (!mountedRef.current) return;
      setFeedback({
        topic: targetTopic,
        subscription: null,
        tone: "error",
        message: err?.message ?? "Delete topic failed.",
      });
    } finally {
      clearTopicBusy(targetTopic);
    }
  }

  const showTopic = useCallback(
    (topicName: string) => {
      selectedTopicRef.current = topicName;
      setSelectedTopic(topicName);
      setSubscriptions([]);
      setSubsError(null);
      setFeedback(null);
      setSelectedSub(null);
      setPending(null);
      setAcknowledgeUnknown(false);
      setReplaySubscription(null);
      setPendingTopic(null);
      loadSubscriptions(topicName);
    },
    [loadSubscriptions],
  );

  const showAllTopics = useCallback(() => {
    // Invalidate anything in flight so a late response can't repopulate the
    // table under the next topic the operator opens.
    subsRequestId.current++;
    selectedTopicRef.current = null;
    setSelectedTopic(null);
    setSubscriptions([]);
    setLoadingSubs(false);
    setSubsError(null);
    setSelectedSub(null);
    setFeedback(null);
    setPending(null);
    setAcknowledgeUnknown(false);
    setReplaySubscription(null);
    setPendingTopic(null);
  }, []);

  // Controlled: follow the page's choice. Only a change of topic reloads.
  useEffect(() => {
    if (!controlled) return;
    if (topic) showTopic(topic);
    else showAllTopics();
  }, [controlled, topic, showTopic, showAllTopics]);

  function openTopic(topicName: string) {
    if (controlled) onTopicChange?.(topicName);
    else showTopic(topicName);
  }

  function closeTopic() {
    if (controlled) onTopicChange?.(null);
    else showAllTopics();
  }

  /**
   * Runs one per-subscription action, records its outcome against its target
   * topic (even if the operator switched topics while it was running), and
   * refreshes that topic's subscriptions only if it is still shown.
   */
  async function runAction(
    targetTopic: string,
    subscriptionName: string,
    label: string,
    action: () => Promise<{
      succeeded?: boolean;
      message?: string;
      errors?: string[];
    }>,
  ) {
    if (busyActionsRef.current.has(actionKey(targetTopic, subscriptionName))) {
      return;
    }
    markActionBusy(targetTopic, subscriptionName);
    try {
      const result = await action();
      if (!mountedRef.current) return;
      const errors = result.errors ?? [];
      const failed = result.succeeded === false || errors.length > 0;
      setFeedback({
        topic: targetTopic,
        subscription: subscriptionName,
        tone: failed ? "error" : "ok",
        // Errors are never dropped in favour of the summary: a partly-failed
        // purge still reports "Purged N message(s)", and the warning it hides
        // can be "the subscription was left Active".
        message: errors.length
          ? [result.message, ...errors].filter(Boolean).join(" — ")
          : result.message || `${label} completed.`,
      });
      await loadTopics();
      if (mountedRef.current && selectedTopicRef.current === targetTopic) {
        await loadSubscriptions(targetTopic);
      }
    } catch (err: any) {
      if (!mountedRef.current) return;
      setFeedback({
        topic: targetTopic,
        subscription: subscriptionName,
        tone: "error",
        message: err?.message ?? `${label} failed.`,
      });
    } finally {
      clearActionBusy(targetTopic, subscriptionName);
    }
  }

  async function replayResolverDeadLetters(
    targetTopic: string,
    subscriptionName: string,
    body: api.DeadLetterResubmitRequest,
    selectedCount: number,
  ): Promise<ResolverReplayOutcome> {
    if (busyActionsRef.current.has(actionKey(targetTopic, subscriptionName))) {
      return { tone: "error", message: "A replay is already running." };
    }
    markActionBusy(targetTopic, subscriptionName);
    try {
      const result = await client.postAdminServicebusResolverDeadlettersResubmit(
        body,
        subscriptionName,
      );
      const succeeded = result.succeeded ?? 0;
      const failed = result.failed ?? 0;
      const message =
        failed > 0
          ? `Resubmitted ${nf.format(succeeded)} of ${nf.format(selectedCount)} messages; ${nf.format(failed)} remain dead-lettered.`
          : `Resubmitted ${nf.format(succeeded)} of ${nf.format(selectedCount)} message(s).`;
      const tone: "ok" | "error" = failed > 0 ? "error" : "ok";
      if (mountedRef.current) {
        setFeedback({
          topic: targetTopic,
          subscription: subscriptionName,
          tone,
          message,
        });
      }

      const refreshes: Promise<void>[] = [loadTopics()];
      if (mountedRef.current && selectedTopicRef.current === targetTopic) {
        refreshes.push(loadSubscriptions(targetTopic));
      }
      const settled = await Promise.allSettled(refreshes);
      return {
        tone,
        message,
        refreshFailed: settled.some((item) => item.status === "rejected"),
      };
    } catch (err: any) {
      const message = err?.message ?? "Resolver dead-letter replay failed.";
      if (mountedRef.current) {
        setFeedback({
          topic: targetTopic,
          subscription: subscriptionName,
          tone: "error",
          message,
        });
      }
      return { tone: "error", message };
    } finally {
      clearActionBusy(targetTopic, subscriptionName);
    }
  }

  function togglePause(sub: api.ServiceBusSubscriptionInfo) {
    if (!selectedTopic) return;
    const targetTopic = selectedTopic;
    const name = sub.name ?? "";
    const enable = sub.status !== "Active";
    runAction(targetTopic, name, enable ? "Resume" : "Pause", () =>
      client.postAdminServicebusSubscriptionStatus(targetTopic, name, {
        action: enable
          ? api.SubscriptionStatusRequestAction.Enable
          : api.SubscriptionStatusRequestAction.Disable,
      } as api.SubscriptionStatusRequest),
    );
  }

  function restoreRules(sub: api.ServiceBusSubscriptionInfo) {
    if (!selectedTopic) return;
    const targetTopic = selectedTopic;
    const name = sub.name ?? "";
    runAction(targetTopic, name, "Restore rules", () =>
      client.postAdminServicebusSubscriptionRestoreRules(targetTopic, name),
    );
  }

  async function confirmPending() {
    if (!pending || !selectedTopic || pending.topic !== selectedTopicRef.current) {
      setPending(null);
      setAcknowledgeUnknown(false);
      return;
    }
    const targetTopic = pending.topic;
    const target = pending.action;
    const name = target.subscription.name ?? "";
    setPending(null);
    setAcknowledgeUnknown(false);

    switch (target.kind) {
      case "delete":
        await runAction(targetTopic, name, "Delete", () =>
          client.deleteAdminServicebusSubscription(targetTopic, name),
        );
        break;
      case "recreate":
        await runAction(targetTopic, name, "Recreate", () =>
          client.postAdminServicebusSubscriptionRecreate(targetTopic, name),
        );
        break;
      case "purge":
        await runAction(targetTopic, name, "Purge", async () => {
          const result = await client.postAdminServicebusSubscriptionPurge(
            targetTopic,
            name,
          );
          return {
            succeeded: (result.failed ?? 0) === 0,
            message: `Purged ${nf.format(result.succeeded ?? 0)} message(s).`,
            errors: result.errors,
          };
        });
        break;
      case "purge-dead-letters":
        await runAction(targetTopic, name, "Purge dead letters", async () => {
          const result = await client.postAdminServicebusSubscriptionDeadlettersPurge(
            targetTopic,
            name,
          );
          return {
            succeeded: (result.failed ?? 0) === 0,
            message: `Purged ${nf.format(result.succeeded ?? 0)} dead-lettered message(s).`,
            errors: result.errors,
          };
        });
        break;
      case "detach-rule":
        await runAction(targetTopic, name, "Detach rule", () =>
          client.deleteAdminServicebusSubscriptionRule(
            targetTopic,
            name,
            target.ruleName,
          ),
        );
        break;
    }
  }

  const activeTopic = topics.find((t) => t.name === selectedTopic);
  const visibleTopics = useMemo(
    () =>
      topics.filter((topic) => {
        if (topicFilter === "all") return true;
        const isInPlatform = topic.isKnownToPlatform === true;
        return topicFilter === "platform" ? isInPlatform : !isInPlatform;
      }),
    [topics, topicFilter],
  );

  const selectedSubscription = subscriptions.find((s) => s.name === selectedSub);
  const topicInInspector = topics.find((t) => t.name === inspectedTopic);
  const isExternalTopic = activeTopic?.isKnownToPlatform === false;
  const ownershipPending =
    selectedTopic !== null && loadingTopics && activeTopic === undefined;
  const readOnly = isExternalTopic || ownershipPending;

  const currentTopicBusySub = selectedTopic
    ? findBusySubForTopic(busyActions, selectedTopic)
    : null;
  const currentTopicDeleting =
    selectedTopic !== null && busyTopics.has(selectedTopic);
  const busyRow =
    currentTopicBusySub ?? (currentTopicDeleting ? selectedTopic : null);
  const anyTopicBusy = busyTopics.size > 0;
  const pendingActionBusy = pending
    ? busyActions.has(
        actionKey(pending.topic, pending.action.subscription.name ?? ""),
      )
    : false;
  const pendingTopicBusy = pendingTopic ? busyTopics.has(pendingTopic) : false;

  const request = (action: PendingAction) => {
    if (!selectedTopic) return;
    setAcknowledgeUnknown(false);
    setPending({ topic: selectedTopic, action });
  };
  const topicActions = (t: api.ServiceBusTopicOverview): RowAction[] => {
    const name = t.name ?? "";
    const busy =
      busyTopics.has(name) || findBusySubForTopic(busyActions, name) !== null;
    return topicRowActions(t, {
      busy,
      onOpen: openTopic,
      onDelete: setPendingTopic,
    });
  };
  const handlers: SubscriptionHandlers = {
    busyRow,
    readOnly,
    onTogglePause: togglePause,
    onRestoreRules: restoreRules,
    onInspectDeadLetters: (sub) => setReplaySubscription(sub.name ?? null),
    onRequest: request,
  };
  const subsLoading = loadingSubs && subscriptions.length === 0;
  const activeError =
    selectedTopic === null ? topicsError : (subsError ?? topicsError);
  const feedbackMatchesInspector =
    feedback !== null &&
    feedback.topic === selectedTopic &&
    feedback.subscription !== null &&
    feedback.subscription === selectedSubscription?.name;
  const bannerFeedback =
    feedback !== null && !feedbackMatchesInspector ? feedback : null;
  const bannerLabel = bannerFeedback
    ? bannerFeedback.topic !== selectedTopic
      ? bannerFeedback.subscription
        ? `${bannerFeedback.topic} / ${bannerFeedback.subscription}`
        : bannerFeedback.topic
      : (bannerFeedback.subscription ?? bannerFeedback.topic)
    : "";

  return (
    <div className="w-full space-y-4">
      <WorkspaceSection
        title={selectedTopic === null ? "Topics" : "Subscriptions"}
        count={
          selectedTopic === null
            ? loadingTopics
              ? undefined
              : visibleTopics.length
            : subsLoading
              ? undefined
              : subscriptions.length
        }
        intro={
          <>
            Live message counts straight from Service Bus. Select a row to act on it. An
            auto-forwarding subscription (such as each endpoint&apos;s{" "}
            <span className="font-mono">Resolver</span> fan-out) cannot be drained while it forwards
            — &ldquo;Delete &amp; recreate&rdquo; discards its backlog in one call, or Pause first
            (which detaches forwarding) and then Purge if you want the subscription itself left alone.
          </>
        }
        action={
          <>
            {selectedTopic === null && (
              <Select
                value={topicFilter}
                onChange={(event) =>
                  setTopicFilter(event.target.value as TopicPlatformFilter)
                }
                aria-label="Filter topics by platform membership"
                className="h-8 w-[170px] py-1 text-xs"
              >
                <option value="all">All topics</option>
                <option value="platform">In platform</option>
                <option value="external">Not in platform</option>
              </Select>
            )}
            <Checkbox
              checked={autoRefresh}
              onChange={(e) => setAutoRefresh(e.target.checked)}
              label="Auto-refresh"
              aria-label="Auto-refresh counts every 10 seconds"
            />
            <Button
              variant="outline"
              size="sm"
              onClick={refresh}
              leftIcon={<Icon path={REFRESH} className="w-4 h-4" />}
              isLoading={loadingTopics || loadingSubs}
            >
              Refresh
            </Button>
          </>
        }
        foot={autoRefresh ? "Counts refresh every 10 seconds." : undefined}
      >
        {activeError && (
          <div className="bg-status-danger-50 border border-status-danger/30 dark:bg-red-950/30 dark:border-red-900/60 rounded-nb-md p-4 text-status-danger-ink dark:text-red-200">
            {activeError}
          </div>
        )}

        {bannerFeedback && (
          <p
            role="status"
            className={cn(
              "m-0 text-[12.5px]",
              bannerFeedback.tone === "error"
                ? "text-status-danger"
                : "text-status-success",
            )}
          >
            <span className="font-mono">{bannerLabel}</span>:{" "}
            {bannerFeedback.message}
          </p>
        )}

        {selectedTopic === null ? (
          <TopicTable
            topics={visibleTopics}
            loading={loadingTopics}
            emptyMessage={
              topics.length === 0
                ? "No topics found in the namespace."
                : "No topics match this filter."
            }
            selected={inspectedTopic}
            onSelect={setInspectedTopic}
            actions={topicActions}
          />
        ) : (
          <div className="space-y-3">
            {/* Controlled, the page's topic chips and heading already say this. */}
            {!controlled && (
              <div className="flex items-center gap-3 flex-wrap">
                <Button
                  variant="ghost"
                  size="sm"
                  onClick={closeTopic}
                  leftIcon={<Icon path={CHEVRON_LEFT} className="w-4 h-4" />}
                >
                  All topics
                </Button>
                <h3 className="text-lg font-semibold m-0 font-mono">
                  {selectedTopic}
                </h3>
                {activeTopic?.isSystemTopic && (
                  <Badge variant="info" size="sm">
                    system topic
                  </Badge>
                )}
                {activeTopic && <StatusBadge status={activeTopic.status ?? ""} />}
              </div>
            )}

            {isExternalTopic && (
              // The API refuses mutations on a topic outside the platform
              // topology, so don't offer buttons that are guaranteed to 404.
              <div className="bg-status-warning-50 border border-status-warning/30 dark:bg-yellow-950/30 dark:border-yellow-900/60 rounded-nb-md p-3 text-sm text-status-warning-ink dark:text-yellow-200">
                <span className="font-mono">{selectedTopic}</span> is not part of
                the platform topology. You can delete this topic and all of its
                subscriptions and messages.
                <Button
                  className="ml-3"
                  colorScheme="red"
                  size="sm"
                  onClick={() => setPendingTopic(selectedTopic)}
                  disabled={currentTopicDeleting}
                >
                  Delete topic
                </Button>
              </div>
            )}

            {subsLoading ? (
              <div className="flex justify-center py-10">
                <Spinner />
              </div>
            ) : (
              <SubscriptionTable
                subscriptions={subscriptions}
                selected={selectedSub}
                onSelect={setSelectedSub}
                actions={(sub) => subscriptionActions(sub, selectedTopic ?? "", handlers)}
              />
            )}
          </div>
        )}
      </WorkspaceSection>

      <InspectorPortal>
        {selectedTopic === null ? (
          <TopicInspector
            topic={topicInInspector}
            busy={
              topicInInspector
                ? busyTopics.has(topicInInspector.name ?? "") ||
                  findBusySubForTopic(busyActions, topicInInspector.name ?? "") !==
                    null
                : anyTopicBusy
            }
            actions={topicInInspector ? topicActions(topicInInspector) : []}
            onOpen={openTopic}
            onDelete={setPendingTopic}
            onClose={() => setInspectedTopic(null)}
          />
        ) : (
          <SubscriptionInspector
            sub={selectedSubscription}
            topicName={selectedTopic}
            feedback={feedbackMatchesInspector ? feedback : null}
            {...handlers}
            onClose={() => setSelectedSub(null)}
          />
        )}
      </InspectorPortal>

      <ConfirmDestructiveAction
        key={
          pending
            ? `${pending.topic}:${pending.action.kind}:${pending.action.subscription.name ?? ""}`
            : "pending-closed"
        }
        isOpen={pending !== null && !needsAcknowledgement(pending.action)}
        onClose={() => setPending(null)}
        onConfirm={confirmPending}
        title={pendingTitle(pending?.action ?? null)}
        description={pendingDescription(pending?.action ?? null)}
        confirmText={pending?.action.subscription.name ?? ""}
        confirmLabel={pendingConfirmLabel(pending?.action ?? null)}
        isLoading={pendingActionBusy}
      />

      <ConfirmDestructiveAction
        key={pendingTopic ? `topic:${pendingTopic}` : "topic-closed"}
        isOpen={pendingTopic !== null}
        onClose={() => setPendingTopic(null)}
        onConfirm={deleteExternalTopic}
        title="Delete topic"
        description={`Deletes topic "${pendingTopic ?? ""}" with all subscriptions and messages. This cannot be undone.`}
        confirmText={pendingTopic ?? ""}
        confirmLabel="Delete topic permanently"
        isLoading={pendingTopicBusy}
      />

      {replaySubscription && selectedTopic && (
        <ResolverDeadLetterDialog
          key={`${selectedTopic}:${replaySubscription}`}
          client={client}
          subscriptionName={replaySubscription}
          onClose={() => setReplaySubscription(null)}
          onReplayed={refresh}
          busy={busyActions.has(actionKey(selectedTopic, replaySubscription))}
          onSubmitReplay={(body, selectedCount) =>
            replayResolverDeadLetters(
              selectedTopic,
              replaySubscription,
              body,
              selectedCount,
            )
          }
        />
      )}

      {/* A subscription the platform can't describe has no safe rebuild path, so
          deleting it needs a deliberate second acknowledgement on top of the
          typed-name confirm. */}
      {pending !== null && needsAcknowledgement(pending.action) && (
        <div className="fixed inset-0 z-50 flex items-center justify-center bg-black/50 p-4">
          <div className="bg-card border border-border rounded-nb-md max-w-lg w-full p-5 space-y-4">
            <h4 className="text-base font-bold m-0">
              Delete an unrecognised subscription
            </h4>
            <p className="text-sm text-muted-foreground m-0">
              <span className="font-mono">{pending.action.subscription.name}</span> is
              not part of the platform topology, so NimBus cannot recreate it.
              Once deleted it must be re-created by hand, and any consumer bound
              to it stops receiving.
            </p>
            <Checkbox
              checked={acknowledgeUnknown}
              onChange={(e) => setAcknowledgeUnknown(e.target.checked)}
              label="I understand this subscription cannot be restored automatically."
            />
            <div className="flex justify-end gap-2">
              <Button
                variant="ghost"
                colorScheme="gray"
                onClick={() => {
                  setPending(null);
                  setAcknowledgeUnknown(false);
                }}
              >
                Cancel
              </Button>
              <Button
                colorScheme="red"
                disabled={!acknowledgeUnknown}
                onClick={confirmPending}
                isLoading={pendingActionBusy}
              >
                Delete subscription
              </Button>
            </div>
          </div>
        </div>
      )}
    </div>
  );
}

function needsAcknowledgement(action: PendingAction | null): boolean {
  return action?.kind === "delete" && !action.subscription.canRecreate;
}

function pendingTitle(action: PendingAction | null): string {
  switch (action?.kind) {
    case "delete":
      return "Delete subscription";
    case "recreate":
      return "Delete & recreate subscription";
    case "purge":
      return "Purge subscription";
    case "purge-dead-letters":
      return "Purge dead letters";
    case "detach-rule":
      return "Detach rule";
    default:
      return "";
  }
}

// Deliberately distinct from the row buttons that open the dialog, so it is
// always unambiguous which control is the point of no return.
function pendingConfirmLabel(action: PendingAction | null): string {
  switch (action?.kind) {
    case "delete":
      return "Delete permanently";
    case "recreate":
      return "Delete & recreate now";
    case "purge":
      return "Purge messages";
    case "purge-dead-letters":
      return "Purge dead letters now";
    case "detach-rule":
      return "Detach rule now";
    default:
      return "Confirm";
  }
}

/** Messages a purge can reach: the drain settles active and deferred only. */
function drainableCount(sub: api.ServiceBusSubscriptionInfo): number {
  return (sub.activeMessageCount ?? 0) + (sub.transferMessageCount ?? 0);
}

/** Messages in both dead-letter queues: what Purge dead letters removes. */
function deadLetteredCount(sub: api.ServiceBusSubscriptionInfo): number {
  return (sub.deadLetterMessageCount ?? 0) + (sub.transferDeadLetterMessageCount ?? 0);
}

/**
 * Everything a delete takes with it, dead-letter queues included — a drain
 * leaves those behind, a delete does not. Understating this on the confirmation
 * would be the worst place to be imprecise.
 */
function discardedCount(sub: api.ServiceBusSubscriptionInfo): number {
  return drainableCount(sub) + deadLetteredCount(sub);
}

function pendingDescription(action: PendingAction | null): string {
  if (!action) return "";
  const sub = action.subscription;
  const name = sub.name ?? "";
  const discarded = nf.format(discardedCount(sub));
  const drainable = nf.format(drainableCount(sub));

  switch (action.kind) {
    case "delete":
      return `Deletes the subscription "${name}" and all ${discarded} message(s) it holds, dead-lettered ones included. Nothing is put back — new messages matching its rules are dropped until it is re-created.`;
    case "recreate":
      return `Deletes "${name}" with all ${discarded} message(s) it holds, dead-lettered ones included, and immediately re-provisions it from the platform topology (same rules, same forwarding, same session settings). Messages published during the few seconds it is missing are not captured.`;
    case "purge":
      return `Drains ${drainable} active and deferred message(s) out of "${name}" one batch at a time, leaving the subscription and its dead-letter queues in place.`;
    case "purge-dead-letters":
      return `Removes all ${nf.format(deadLetteredCount(sub))} dead-lettered message(s) from "${name}": its dead-letter queue and its transfer dead-letter queue. Service Bus never empties these on its own. The subscription and its active messages stay as they are, paused or not.`;
    case "detach-rule":
      return `Removes the rule "${action.ruleName}" from "${name}". No new messages enter through it; the ${drainable} already queued still drain. Restore it later with "Restore rules".`;
  }
}

// ───────────────────────── Topic overview ─────────────────────────

/**
 * Sort keys are column-level, not field-level: "Dead-letter" sorts on the same
 * combined figure the cell prints, so the order always matches what is on screen.
 */
const TOPIC_COLUMNS: {
  key: string;
  label: string;
  numeric: boolean;
  value: (topic: api.ServiceBusTopicOverview) => string | number;
}[] = [
  { key: "name", label: "Topic", numeric: false, value: (t) => t.name ?? "" },
  {
    key: "status",
    label: "Status",
    numeric: false,
    value: (t) => t.status ?? "",
  },
  {
    key: "subs",
    label: "Subs",
    numeric: true,
    value: (t) => t.subscriptionCount ?? 0,
  },
  {
    key: "active",
    label: "Active",
    numeric: true,
    value: (t) => t.activeMessageCount ?? 0,
  },
  {
    key: "deadLetter",
    label: "Dead-letter",
    numeric: true,
    value: (t) =>
      (t.deadLetterMessageCount ?? 0) + (t.transferDeadLetterMessageCount ?? 0),
  },
  {
    key: "inTransit",
    label: "In transit",
    numeric: true,
    value: (t) => t.transferMessageCount ?? 0,
  },
  {
    key: "scheduled",
    label: "Scheduled",
    numeric: true,
    value: (t) => t.scheduledMessageCount ?? 0,
  },
  {
    key: "size",
    label: "Size",
    numeric: true,
    value: (t) => t.sizeInBytes ?? 0,
  },
];

function TopicTable({
  topics,
  loading,
  emptyMessage,
  selected,
  onSelect,
  actions,
}: {
  topics: api.ServiceBusTopicOverview[];
  loading: boolean;
  emptyMessage: string;
  /** The topic shown in the inspector. */
  selected: string | null;
  onSelect: (topicName: string) => void;
  /** The topic's ⋯ menu. */
  actions: (topic: api.ServiceBusTopicOverview) => RowAction[];
}) {
  // Alphabetical by default: the namespace has dozens of topics and an operator
  // arrives knowing the name they are looking for. Backlog-first orders are one
  // click away on the count columns.
  const [sortKey, setSortKey] = useState("name");
  const [sortDir, setSortDir] = useState<"asc" | "desc">("asc");

  const sorted = useMemo(() => {
    const column =
      TOPIC_COLUMNS.find((c) => c.key === sortKey) ?? TOPIC_COLUMNS[0];
    const factor = sortDir === "asc" ? 1 : -1;
    return [...topics].sort((a, b) => {
      const av = column.value(a);
      const bv = column.value(b);
      const cmp =
        typeof av === "number" && typeof bv === "number"
          ? av - bv
          : String(av).localeCompare(String(bv), undefined, {
              numeric: true,
              sensitivity: "base",
            });
      // Ties fall back to the name so the order is stable across refreshes —
      // rows must not shuffle under the pointer while auto-refresh runs.
      if (cmp !== 0) return cmp * factor;
      return (a.name ?? "").localeCompare(b.name ?? "", undefined, {
        sensitivity: "base",
      });
    });
  }, [topics, sortKey, sortDir]);

  function toggleSort(column: (typeof TOPIC_COLUMNS)[number]) {
    if (column.key === sortKey) {
      setSortDir((d) => (d === "asc" ? "desc" : "asc"));
      return;
    }
    setSortKey(column.key);
    // A count column is asked about biggest-first; a name column A–Z.
    setSortDir(column.numeric ? "desc" : "asc");
  }

  if (loading && topics.length === 0) {
    return (
      <div className="flex justify-center py-10">
        <Spinner />
      </div>
    );
  }

  return (
    <WorkspaceTableFrame>
      <table className="min-w-full text-sm" aria-label="Topics">
        <thead className="border-b border-border text-[12.5px] text-muted-foreground">
          <tr>
            {TOPIC_COLUMNS.map((column) => {
              const active = column.key === sortKey;
              return (
                <th
                  key={column.key}
                  aria-sort={
                    active
                      ? sortDir === "asc"
                        ? "ascending"
                        : "descending"
                      : "none"
                  }
                  className={cn(
                    "font-medium px-3 py-2 select-none",
                    column.numeric ? "text-right" : "text-left",
                  )}
                >
                  <button
                    type="button"
                    onClick={() => toggleSort(column)}
                    className={cn(
                      "inline-flex items-center gap-1 hover:text-primary focus:outline-hidden",
                      active && "text-foreground",
                    )}
                  >
                    {column.label}
                    {active ? (
                      sortDir === "desc" ? (
                        <Icon path={CHEVRON_DOWN} className="w-3 h-3" />
                      ) : (
                        <Icon path={CHEVRON_UP} className="w-3 h-3" />
                      )
                    ) : (
                      <span className="w-3 h-3" />
                    )}
                  </button>
                </th>
              );
            })}
            <RowActionsHeader />
          </tr>
        </thead>
        <tbody>
          {sorted.map((topic) => (
            <tr key={topic.name} className={selectableRowClass(topic.name === selected)}>
              <td className="px-3">
                <RowSelect
                  mono
                  selected={topic.name === selected}
                  onSelect={() => onSelect(topic.name ?? "")}
                  after={
                    <>
                      {topic.isSystemTopic && (
                        <Badge variant="info" size="sm">
                          system
                        </Badge>
                      )}
                      {!topic.isKnownToPlatform && (
                        <Badge variant="warning" size="sm">
                          not in platform
                        </Badge>
                      )}
                    </>
                  }
                >
                  {topic.name}
                </RowSelect>
              </td>
              <td className="px-3 py-2">
                <StatusBadge status={topic.status ?? ""} />
              </td>
              <td className="px-3 py-2 text-right tabular-nums">
                {topic.subscriptionCount}
              </td>
              <td className="px-3 py-2 text-right tabular-nums">
                <Count value={topic.activeMessageCount ?? 0} />
              </td>
              <td className="px-3 py-2 text-right tabular-nums">
                <DeadLetterCount
                  deadLetter={topic.deadLetterMessageCount ?? 0}
                  transferDeadLetter={topic.transferDeadLetterMessageCount ?? 0}
                />
              </td>
              <td className="px-3 py-2 text-right tabular-nums">
                <Count value={topic.transferMessageCount ?? 0} />
              </td>
              <td className="px-3 py-2 text-right tabular-nums">
                <Count value={topic.scheduledMessageCount ?? 0} />
              </td>
              <td className="px-3 py-2 text-right tabular-nums text-muted-foreground">
                {formatBytes(topic.sizeInBytes ?? 0)}
              </td>
              <RowActionsCell label={`Actions for ${topic.name ?? "topic"}`} actions={actions(topic)} />
            </tr>
          ))}
          {topics.length === 0 && (
            <tr>
              <td
                colSpan={9}
                className="px-3 py-6 text-center text-muted-foreground"
              >
                {emptyMessage}
              </td>
            </tr>
          )}
        </tbody>
      </table>
    </WorkspaceTableFrame>
  );
}

// ───────────────────────── Topic in the inspector ─────────────────────────

function TopicInspector({
  topic,
  busy,
  actions,
  onOpen,
  onDelete,
  onClose,
}: {
  topic?: api.ServiceBusTopicOverview;
  busy: boolean;
  actions: readonly RowAction[];
  onOpen: (topicName: string) => void;
  onDelete: (topicName: string) => void;
  onClose: () => void;
}) {
  if (!topic) return <Inspector empty="Select a topic to see its counts and open its subscriptions." />;
  const name = topic.name ?? "";
  const deadLetter = (topic.deadLetterMessageCount ?? 0) + (topic.transferDeadLetterMessageCount ?? 0);
  return (
    <Inspector
      eyebrow="Topic"
      title={<span className="font-mono text-[16px]">{name}</span>}
      badge={
        topic.isSystemTopic ? (
          <Badge variant="info" size="sm">
            system
          </Badge>
        ) : undefined
      }
      state={<StatusBadge status={topic.status ?? ""} />}
      menu={<RowActions label={`Actions for ${name}`} actions={actions} />}
      onClose={onClose}
    >
      <InspectorTiles
        tiles={[
          { label: "Subscriptions", value: nf.format(topic.subscriptionCount ?? 0) },
          { label: "Active", value: nf.format(topic.activeMessageCount ?? 0) },
          { label: "Dead-letter", value: nf.format(deadLetter), tone: deadLetter ? "danger" : "default" },
          { label: "In transit", value: nf.format(topic.transferMessageCount ?? 0) },
          { label: "Scheduled", value: nf.format(topic.scheduledMessageCount ?? 0) },
          { label: "Size", value: formatBytes(topic.sizeInBytes ?? 0) },
        ]}
      />
      <Button size="sm" onClick={() => onOpen(name)}>
        Open subscriptions
      </Button>
      {topic.isKnownToPlatform === false && (
        <div className="space-y-2 rounded-nb-md bg-status-warning-50 p-3 text-[13px] text-status-warning-ink dark:bg-yellow-950/30 dark:text-yellow-200">
          <p className="m-0">
            Not part of the platform topology. You can delete this topic with all of its subscriptions and messages.
          </p>
          <Button colorScheme="red" size="sm" disabled={busy} onClick={() => onDelete(name)}>
            Delete topic
          </Button>
        </div>
      )}
    </Inspector>
  );
}

// ───────────────────────── Subscription drill-down ─────────────────────────

function forwardText(sub: api.ServiceBusSubscriptionInfo) {
  if (sub.forwardTo) return `→ ${sub.forwardTo}`;
  if (sub.expectedForwardTo) return `→ ${sub.expectedForwardTo} (detached)`;
  return "—";
}

function SubscriptionTable({
  subscriptions,
  selected,
  onSelect,
  actions,
}: {
  subscriptions: api.ServiceBusSubscriptionInfo[];
  /** The subscription shown in the inspector. */
  selected: string | null;
  onSelect: (name: string) => void;
  /** The subscription's ⋯ menu. */
  actions: (sub: api.ServiceBusSubscriptionInfo) => RowAction[];
}) {
  return (
    <WorkspaceTableFrame>
      <table className="min-w-full text-sm" aria-label="Subscriptions">
        <thead className="border-b border-border text-[12.5px] text-muted-foreground">
          <tr>
            <th className="text-left font-medium px-3 py-2">Subscription</th>
            <th className="text-right font-medium px-3 py-2">Rules</th>
            <th className="text-left font-medium px-3 py-2">Forwards to</th>
            <th className="text-left font-medium px-3 py-2">Status</th>
            <th className="text-right font-medium px-3 py-2">Active</th>
            <th className="text-right font-medium px-3 py-2">Dead-letter</th>
            <th className="text-right font-medium px-3 py-2">In transit</th>
            <RowActionsHeader />
          </tr>
        </thead>
        <tbody>
          {subscriptions.map((sub) => {
            const name = sub.name ?? "";
            const detached = !sub.forwardTo && !!sub.expectedForwardTo;
            const missing = sub.missingRuleNames ?? [];
            return (
              <tr key={name} className={selectableRowClass(name === selected)}>
                <td className="px-3">
                  <RowSelect
                    mono
                    selected={name === selected}
                    onSelect={() => onSelect(name)}
                    after={
                      !sub.canRecreate && (
                        <Badge variant="warning" size="sm">
                          not in platform
                        </Badge>
                      )
                    }
                  >
                    {name}
                  </RowSelect>
                </td>
                <td className="px-3 py-2 text-right tabular-nums">
                  {(sub.ruleNames ?? []).length}
                  {missing.length > 0 && (
                    <span className="ml-1.5 text-xs text-status-warning-ink dark:text-yellow-300">
                      {missing.length} missing
                    </span>
                  )}
                </td>
                <td
                  className={cn(
                    "px-3 py-2 font-mono text-xs",
                    // Pausing a forwarding subscription detaches its
                    // destination; say so, so a pause nobody resumed is
                    // visible rather than looking like a terminal sub.
                    detached && "text-status-warning-ink dark:text-yellow-300",
                  )}
                >
                  {forwardText(sub)}
                </td>
                <td className="px-3 py-2">
                  <StatusBadge status={sub.status ?? ""} />
                </td>
                <td className="px-3 py-2 text-right tabular-nums">
                  <Count value={sub.activeMessageCount ?? 0} />
                </td>
                <td className="px-3 py-2 text-right tabular-nums">
                  <DeadLetterCount
                    deadLetter={sub.deadLetterMessageCount ?? 0}
                    transferDeadLetter={sub.transferDeadLetterMessageCount ?? 0}
                  />
                </td>
                <td className="px-3 py-2 text-right tabular-nums">
                  <Count value={sub.transferMessageCount ?? 0} />
                </td>
                <RowActionsCell label={`Actions for ${name}`} actions={actions(sub)} />
              </tr>
            );
          })}
          {subscriptions.length === 0 && (
            <tr>
              <td colSpan={8} className="px-3 py-6 text-center text-muted-foreground">
                No subscriptions on this topic.
              </td>
            </tr>
          )}
        </tbody>
      </table>
    </WorkspaceTableFrame>
  );
}

/** What can be done to a subscription, and the handlers that do it. */
interface SubscriptionHandlers {
  readOnly: boolean;
  busyRow: string | null;
  onTogglePause: (sub: api.ServiceBusSubscriptionInfo) => void;
  onRestoreRules: (sub: api.ServiceBusSubscriptionInfo) => void;
  onInspectDeadLetters: (sub: api.ServiceBusSubscriptionInfo) => void;
  onRequest: (action: PendingAction) => void;
}

/** The facts the inspector's buttons and the row's ⋯ menu both decide on. */
function subscriptionFacts(sub: api.ServiceBusSubscriptionInfo, topicName: string, h: SubscriptionHandlers) {
  const name = sub.name ?? "";
  return {
    name,
    busy: h.busyRow === name || h.readOnly,
    forwarding: !!sub.forwardTo,
    detached: !sub.forwardTo && !!sub.expectedForwardTo,
    backlog: drainableCount(sub),
    deadLettered: deadLetteredCount(sub),
    missing: sub.missingRuleNames ?? [],
    canInspectDeadLetters:
      topicName.toLowerCase() === "resolver" &&
      sub.requiresSession === true &&
      !sub.forwardTo &&
      (sub.deadLetterMessageCount ?? 0) > 0,
  };
}

const FORWARDING_PURGE =
  "Service Bus rejects receive on an auto-forwarding subscription. Use Delete & recreate to empty it.";

/** A subscription's ⋯ menu: the inspector's actions, with the same confirmations. */
function subscriptionActions(
  sub: api.ServiceBusSubscriptionInfo,
  topicName: string,
  h: SubscriptionHandlers,
): RowAction[] {
  const f = subscriptionFacts(sub, topicName, h);
  const actions: RowAction[] = [
    { label: sub.status === "Active" ? "Pause" : "Resume", disabled: f.busy, onSelect: () => h.onTogglePause(sub) },
  ];
  if (f.missing.length > 0)
    actions.push({ label: "Restore rules", disabled: f.busy, onSelect: () => h.onRestoreRules(sub) });
  if (f.canInspectDeadLetters)
    actions.push({
      label: "Inspect dead letters",
      disabled: h.busyRow !== null || h.readOnly,
      onSelect: () => h.onInspectDeadLetters(sub),
    });
  actions.push(
    f.forwarding
      ? { label: "Purge", destructive: true, disabled: true, title: FORWARDING_PURGE, onSelect: () => undefined }
      : {
          label: "Purge…",
          destructive: true,
          disabled: f.busy || f.backlog === 0,
          onSelect: () => h.onRequest({ kind: "purge", subscription: sub }),
        },
  );
  if (f.deadLettered > 0)
    actions.push({
      label: "Purge dead letters…",
      destructive: true,
      disabled: f.busy,
      onSelect: () => h.onRequest({ kind: "purge-dead-letters", subscription: sub }),
    });
  if (sub.canRecreate)
    actions.push({
      label: "Delete & recreate…",
      destructive: true,
      disabled: f.busy,
      onSelect: () => h.onRequest({ kind: "recreate", subscription: sub }),
    });
  actions.push({
    label: "Delete…",
    destructive: true,
    disabled: f.busy,
    onSelect: () => h.onRequest({ kind: "delete", subscription: sub }),
  });
  return actions;
}

/** A topic's ⋯ menu. */
function topicRowActions(
  topic: api.ServiceBusTopicOverview,
  h: { busy: boolean; onOpen: (name: string) => void; onDelete: (name: string) => void },
): RowAction[] {
  const name = topic.name ?? "";
  const actions: RowAction[] = [{ label: "Open subscriptions", onSelect: () => h.onOpen(name) }];
  if (topic.isKnownToPlatform === false)
    actions.push({ label: "Delete topic…", destructive: true, disabled: h.busy, onSelect: () => h.onDelete(name) });
  return actions;
}

/** The selected subscription: its rules, and every action on it. */
function SubscriptionInspector({
  sub,
  topicName,
  feedback,
  onClose,
  ...handlers
}: SubscriptionHandlers & {
  sub?: api.ServiceBusSubscriptionInfo;
  topicName: string;
  feedback: RowFeedback | null;
  onClose: () => void;
}) {
  if (!sub) return <Inspector empty="Select a subscription to see its rules and act on it." />;

  const { busyRow, readOnly, onTogglePause, onRestoreRules, onInspectDeadLetters, onRequest } = handlers;
  const { name, busy, forwarding, detached, backlog, deadLettered, missing, canInspectDeadLetters } =
    subscriptionFacts(sub, topicName, handlers);
  const rules = sub.ruleNames ?? [];

  // Detach is only offered where Restore rules can put it back. A $Default
  // that is a subscription's whole routing, or any rule on a hand-made
  // subscription, would be a one-way removal — show it, don't arm it.
  const renderRuleChip = (rule: string) =>
    (sub.detachableRuleNames ?? []).includes(rule) ? (
      <button
        type="button"
        disabled={busy}
        onClick={() => onRequest({ kind: "detach-rule", subscription: sub, ruleName: rule })}
        title={`Detach rule "${rule}" so no new messages enter through it. Reversible with Restore rules.`}
        className="font-mono text-xs px-1.5 py-0.5 rounded-sm bg-surface-2 whitespace-nowrap hover:bg-status-danger-50 hover:text-status-danger-ink disabled:opacity-50"
      >
        {rule} ✕
      </button>
    ) : (
      <span
        title="Not part of the platform topology, so NimBus can't restore it — remove it from Topology → Catalog drift if it really is deprecated."
        className="font-mono text-xs px-1.5 py-0.5 rounded-sm bg-surface-2 whitespace-nowrap text-muted-foreground"
      >
        {rule}
      </span>
    );

  return (
    <Inspector
      eyebrow="Subscription"
      title={<span className="font-mono text-[16px]">{name}</span>}
      state={<StatusBadge status={sub.status ?? ""} />}
      description={
        <>
          {sub.requiresSession ? "Sessions on" : "Sessions off"}
          {!sub.canRecreate && " · not in platform topology"}
          {detached && " · forwarding detached while paused"}
        </>
      }
      menu={<RowActions label={`Actions for ${name}`} actions={subscriptionActions(sub, topicName, handlers)} />}
      onClose={onClose}
    >
      <InspectorTiles
        tiles={[
          { label: "Topic", value: topicName },
          { label: "Forwards to", value: sub.forwardTo ?? (detached ? `${sub.expectedForwardTo}, detached` : "nothing") },
          { label: "Active", value: nf.format(sub.activeMessageCount ?? 0) },
          { label: "Dead-letter", value: nf.format(deadLettered), tone: deadLettered ? "danger" : "default" },
          { label: "In transit", value: nf.format(sub.transferMessageCount ?? 0) },
        ]}
      />

      <InspectorBlock label={`Rules · ${rules.length}`}>
        <div className="flex flex-wrap gap-1.5">
          {rules.map((rule) => {
            // A keyed forward rule is named after its event type
            // like any other, so its keys sit beside it.
            const routing = sub.ruleRouting?.find((entry) => entry.ruleName === rule);
            return (
              <span key={rule} className="inline-flex min-w-0 items-baseline gap-1">
                {renderRuleChip(rule)}
                {routing && (
                  <span title={routing.filter} className="font-mono text-xs text-muted-foreground cursor-help">
                    {ruleRoutingLabel(routing)}
                  </span>
                )}
              </span>
            );
          })}
          {rules.length === 0 && <span className="text-xs text-muted-foreground">none — receives nothing</span>}
        </div>
        {missing.length > 0 && (
          <div className="text-xs text-status-warning-ink dark:text-yellow-300">missing: {missing.join(", ")}</div>
        )}
      </InspectorBlock>

      <InspectorBlock label="Delivery">
        <div className="flex flex-wrap items-center gap-1.5">
          <Button
            variant="outline"
            size="sm"
            disabled={busy}
            onClick={() => onTogglePause(sub)}
            title={
              sub.status === "Active"
                ? forwarding
                  ? `Stop delivery and detach forwarding to ${sub.forwardTo} — messages collect here instead of moving on. Reversible.`
                  : "Stop delivery — messages keep arriving but are not handed to consumers. Reversible."
                : detached
                  ? `Resume delivery and restore forwarding to ${sub.expectedForwardTo}`
                  : "Resume delivery"
            }
          >
            {sub.status === "Active" ? "Pause" : "Resume"}
          </Button>
          {missing.length > 0 && (
            <Button
              variant="outline"
              size="sm"
              disabled={busy}
              onClick={() => onRestoreRules(sub)}
              title="Re-attach the expected rules missing from this subscription"
            >
              Restore rules
            </Button>
          )}
          {canInspectDeadLetters && (
            <Button
              variant="outline"
              size="sm"
              disabled={busyRow !== null || readOnly}
              onClick={() => onInspectDeadLetters(sub)}
            >
              Inspect dead letters
            </Button>
          )}
        </div>
      </InspectorBlock>

      <InspectorBlock label="Messages">
        <div className="flex flex-wrap items-center gap-1.5">
          {forwarding ? (
            <Tooltip content="Service Bus rejects receive on an auto-forwarding subscription. Use Delete & recreate to empty it.">
              <Button variant="outline" size="sm" disabled>
                Purge
              </Button>
            </Tooltip>
          ) : (
            <Button
              variant="outline"
              size="sm"
              disabled={busy || backlog === 0}
              onClick={() => onRequest({ kind: "purge", subscription: sub })}
              title={
                backlog > PURGE_ADVISORY_THRESHOLD
                  ? `${nf.format(backlog)} messages — draining that many one batch at a time is slow; Delete & recreate is faster`
                  : "Drain every message, leaving the subscription in place"
              }
            >
              Purge
            </Button>
          )}
          {deadLettered > 0 && (
            <Button
              variant="outline"
              size="sm"
              disabled={busy}
              onClick={() => onRequest({ kind: "purge-dead-letters", subscription: sub })}
              title="Remove every message from both dead-letter queues, leaving the subscription and its active messages alone"
            >
              Purge dead letters
            </Button>
          )}
        </div>
        {backlog > PURGE_ADVISORY_THRESHOLD && !forwarding && (
          <p className="m-0 text-[12px] text-muted-foreground">
            {nf.format(backlog)} messages: Delete &amp; recreate is faster than draining them.
          </p>
        )}
      </InspectorBlock>

      <InspectorBlock label="Subscription">
        <div className="flex flex-wrap items-center gap-1.5">
          {sub.canRecreate && (
            <Button
              variant="outline"
              colorScheme="red"
              size="sm"
              disabled={busy}
              onClick={() => onRequest({ kind: "recreate", subscription: sub })}
              title="Delete and immediately re-provision — the fastest way to discard a large backlog"
            >
              Delete &amp; recreate
            </Button>
          )}
          <Button
            variant="ghost"
            colorScheme="red"
            size="sm"
            disabled={busy}
            onClick={() => onRequest({ kind: "delete", subscription: sub })}
            title="Delete without putting it back"
          >
            Delete
          </Button>
        </div>
      </InspectorBlock>

      {feedback && (
        <p
          role="status"
          className={cn("m-0 text-[12.5px]", feedback.tone === "error" ? "text-status-danger" : "text-status-success")}
        >
          {feedback.message}
        </p>
      )}
    </Inspector>
  );
}
