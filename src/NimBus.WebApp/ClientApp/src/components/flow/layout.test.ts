import { describe, expect, it } from "vitest";
import type {
  FlowEdge,
  TopologyData,
  TopologyNode,
} from "components/topology/types";
import { buildFlowLayout, topEndpointIds } from "./layout";
import { TOP_N_DEFAULT } from "./types";

// Layout engine unit tests. buildFlowLayout is pure (no DOM, no
// clock, no randomness), so every assertion here pins exact geometry / ids;
// any drift in the layout contract should fail loudly rather than render
// subtly wrong.

/* Fixture builders — construct full minimal objects so strict mode stays
   happy without `as` casts. Only the fields layout reads get meaningful
   values; the rest are zeroed defaults. */

function endpoint(
  overrides: Partial<TopologyNode> & Pick<TopologyNode, "id">,
): TopologyNode {
  return {
    name: overrides.id,
    role: "Endpoint",
    publishCount: 0,
    subscribeCount: 0,
    publishedMessages: 0,
    handledMessages: 0,
    failedMessages: 0,
    health: "good",
    ...overrides,
  };
}

function flowEdge(from: string, to: string, eventTypeIds: string[]): FlowEdge {
  return {
    id: `${from}::${to}`,
    from,
    to,
    eventTypeIds,
    messages: 0,
    failures: 0,
    health: "live",
    tooltip: "",
  };
}

function topo(nodes: TopologyNode[], flowEdges: FlowEdge[] = []): TopologyData {
  return {
    nodes,
    edges: [],
    pills: [],
    flowEdges,
    spine: { types: [], links: [] },
    summary: {
      endpoints: nodes.length,
      eventTypes: 0,
      edges: 0,
      edgesWithFailures: 0,
      namespaces: 0,
      producingEndpoints: 0,
      consumingEndpoints: 0,
    },
  };
}

/**
 * Canonical fixture:
 *   erp   — producer only, loudest (900 published)
 *   crm   — both roles (300 published / 500 handled)
 *   audit — consumer only, quiet (200 handled)
 * Routes: erp→crm (OrderPlaced), erp→audit (OrderPlaced, InvoiceRaised),
 *         crm→audit (CustomerRegistered).
 */
function canonical(): TopologyData {
  return topo(
    [
      endpoint({
        id: "erp",
        name: "ERP",
        publishCount: 2,
        publishedMessages: 900,
        health: "good",
      }),
      endpoint({
        id: "crm",
        name: "CRM",
        publishCount: 1,
        subscribeCount: 1,
        publishedMessages: 300,
        handledMessages: 500,
        health: "warn",
      }),
      endpoint({
        id: "audit",
        name: "Audit Log",
        subscribeCount: 2,
        handledMessages: 200,
        health: "bad",
      }),
    ],
    [
      flowEdge("erp", "crm", ["OrderPlaced"]),
      flowEdge("erp", "audit", ["OrderPlaced", "InvoiceRaised"]),
      flowEdge("crm", "audit", ["CustomerRegistered"]),
    ],
  );
}

describe("buildFlowLayout", () => {
  it("is deterministic: repeated and input-order-shuffled calls produce deep-equal layouts", () => {
    const first = buildFlowLayout(canonical());
    expect(buildFlowLayout(canonical())).toEqual(first);

    // Reversing the input arrays must not change anything — ordering comes
    // from traffic + name, never from incidental catalog order.
    const shuffled = canonical();
    shuffled.nodes.reverse();
    shuffled.flowEdges.reverse();
    expect(buildFlowLayout(shuffled)).toEqual(first);
  });

  it("places a both-role endpoint in both producer and consumer columns with distinct node ids", () => {
    const layout = buildFlowLayout(canonical());
    const producer = layout.nodes.find((n) => n.id === "producer::crm");
    const consumer = layout.nodes.find((n) => n.id === "consumer::crm");
    expect(producer).toBeDefined();
    expect(consumer).toBeDefined();
    expect(producer!.id).not.toBe(consumer!.id);
    expect(producer!.x).toBe(20);
    expect(consumer!.x).toBe(660);
    expect(producer!.endpointId).toBe("crm");
    expect(consumer!.endpointId).toBe("crm");
    // Health is copied from the TopologyNode onto both column instances.
    expect(producer!.health).toBe("warn");
    expect(consumer!.health).toBe("warn");
  });

  it("stacks each column top-down by descending traffic with margin 20 / gap 16", () => {
    const layout = buildFlowLayout(canonical());
    const byId = new Map(layout.nodes.map((n) => [n.id, n]));
    // Producers: erp (900) above crm (300).
    expect(byId.get("producer::erp")!.y).toBe(20);
    expect(byId.get("producer::crm")!.y).toBe(100); // 20 + 64 + 16
    // Consumers: crm (500 handled) above audit (200).
    expect(byId.get("consumer::crm")!.y).toBe(20);
    expect(byId.get("consumer::audit")!.y).toBe(100);
    // Topics mirror producer order, shifted down by the Service Bus header
    // band (20 margin + 40 header). No platform chips anymore.
    expect(byId.get("topic::erp")!.y).toBe(60);
    expect(byId.get("topic::crm")!.y).toBe(116); // 60 + 40 + 16
    // The diagram ends at the consumer column — no platform/Resolver node.
    expect(byId.has("platform::resolver")).toBe(false);
    // Canvas: fixed width; height clamps to the 600 minimum for small graphs.
    expect(layout.width).toBe(900);
    expect(layout.height).toBe(600);
  });

  it("breaks equal-traffic ordering ties by name ascending", () => {
    const tied = topo([
      endpoint({ id: "z", name: "Zeta", publishCount: 1, publishedMessages: 100 }),
      endpoint({ id: "a", name: "Alpha", publishCount: 1, publishedMessages: 100 }),
    ]);
    const producers = buildFlowLayout(tied).nodes.filter(
      (n) => n.kind === "producer",
    );
    // Producer titles read as adapters (the sending side); ordering still
    // follows the name tiebreak.
    expect(producers.map((n) => n.title)).toEqual([
      "Alpha Adapter",
      "Zeta Adapter",
    ]);
  });

  it("emits routes that reference existing nodes and follow the kind::from::to id scheme", () => {
    const layout = buildFlowLayout(canonical());
    const nodeIds = new Set(layout.nodes.map((n) => n.id));
    for (const route of layout.routes) {
      expect(nodeIds.has(route.fromNodeId)).toBe(true);
      expect(nodeIds.has(route.toNodeId)).toBe(true);
      expect(route.id).toBe(`${route.kind}::${route.fromNodeId}::${route.toNodeId}`);
    }
    const routeIds = layout.routes.map((r) => r.id);
    expect(routeIds).toContain("publish::producer::erp::topic::erp");
    expect(routeIds).toContain("deliver::topic::erp::consumer::audit");
    // Outcome routes are gone with the Resolver node; only publish and deliver
    // legs remain.
    expect(layout.routes.every((r) => r.kind !== ("outcome" as never))).toBe(true);
  });

  it("unions + sorts publish-route event types from flow edges; deliver routes carry the edge's list verbatim", () => {
    const layout = buildFlowLayout(canonical());
    const publish = layout.routes.find(
      (r) => r.id === "publish::producer::erp::topic::erp",
    );
    expect(publish!.eventTypeIds).toEqual(["InvoiceRaised", "OrderPlaced"]);
    const deliver = layout.routes.find(
      (r) => r.id === "deliver::topic::erp::consumer::audit",
    );
    expect(deliver!.eventTypeIds).toEqual(["OrderPlaced", "InvoiceRaised"]);
  });

  it("renders cubic beziers between right-center and left-center anchors, rounded to one decimal", () => {
    const layout = buildFlowLayout(
      topo([endpoint({ id: "erp", name: "ERP", publishCount: 1, publishedMessages: 10 })]),
    );
    const publish = layout.routes.find((r) => r.kind === "publish");
    // producer::erp anchor (20+220, 20+32) = (240, 52); topic::erp anchor
    // (330, 60+20) = (330, 80) — topics sit below the SB header band;
    // dx = clamp((330−240)/2, 40, 120) = 45.
    expect(publish!.d).toBe("M 240 52 C 285 52, 285 80, 330 80");
  });

  it("produces only finite, non-negative geometry and NaN-free paths", () => {
    const layout = buildFlowLayout(canonical());
    for (const n of layout.nodes) {
      for (const value of [n.x, n.y, n.w, n.h]) {
        expect(Number.isFinite(value)).toBe(true);
        expect(value).toBeGreaterThanOrEqual(0);
      }
    }
    for (const route of layout.routes) {
      expect(route.d).not.toMatch(/NaN/);
    }
    expect(Number.isFinite(layout.width)).toBe(true);
    expect(Number.isFinite(layout.height)).toBe(true);
  });

  it("indexes every consumer in byEndpoint with existing, deliver-sorted journeys", () => {
    const layout = buildFlowLayout(canonical());
    const nodeIds = new Set(layout.nodes.map((n) => n.id));
    const routeIds = new Set(layout.routes.map((r) => r.id));
    expect(Object.keys(layout.byEndpoint).sort()).toEqual(["audit", "crm"]);
    for (const [endpointId, index] of Object.entries(layout.byEndpoint)) {
      expect(index.nodeId).toBe(`consumer::${endpointId}`);
      expect(nodeIds.has(index.nodeId)).toBe(true);
      // Every journey is [publish, deliver] and both segments exist.
      for (const journey of index.journeys) {
        expect(journey).toHaveLength(2);
        for (const id of journey) expect(routeIds.has(id)).toBe(true);
      }
      // Journeys are ordered by their deliver segment id.
      const deliverIds = index.journeys.map((j) => j[j.length - 1]);
      expect([...deliverIds].sort()).toEqual(deliverIds);
    }
    // audit fans in from both producers; each journey pairs the publish leg
    // with its deliver leg, ordered by deliver id (crm before erp).
    expect(layout.byEndpoint["audit"].journeys).toEqual([
      [
        "publish::producer::crm::topic::crm",
        "deliver::topic::crm::consumer::audit",
      ],
      [
        "publish::producer::erp::topic::erp",
        "deliver::topic::erp::consumer::audit",
      ],
    ]);
  });

  it("filters hidden endpoints out of every column", () => {
    const layout = buildFlowLayout(canonical(), {
      visibleEndpointIds: new Set(["erp", "audit"]),
    });
    const nodeIds = new Set(layout.nodes.map((n) => n.id));
    expect(nodeIds.has("producer::crm")).toBe(false);
    expect(nodeIds.has("consumer::crm")).toBe(false);
    expect(nodeIds.has("topic::crm")).toBe(false);
    const routeIds = layout.routes.map((r) => r.id);
    expect(routeIds).toContain("deliver::topic::erp::consumer::audit");
    // crm is hidden → its inbound (erp→crm) and outbound (crm→audit) deliver
    // routes are dropped silently.
    expect(routeIds).not.toContain("deliver::topic::erp::consumer::crm");
    expect(routeIds).not.toContain("deliver::topic::crm::consumer::audit");
    expect(Object.keys(layout.byEndpoint)).toEqual(["audit"]);
  });

  it("drops deliver routes when the consumer end is hidden but keeps the producer's publish route", () => {
    const layout = buildFlowLayout(canonical(), {
      visibleEndpointIds: new Set(["erp"]),
    });
    expect(layout.routes.filter((r) => r.kind === "deliver")).toHaveLength(0);
    expect(
      layout.routes.find((r) => r.id === "publish::producer::erp::topic::erp"),
    ).toBeDefined();
    expect(layout.byEndpoint).toEqual({});
  });

  it("renders an empty layout for empty topology data without throwing", () => {
    const layout = buildFlowLayout(topo([]));
    expect(layout.nodes).toEqual([]);
    expect(layout.routes).toEqual([]);
    expect(layout.byEndpoint).toEqual({});
    expect(layout.width).toBe(900);
    expect(layout.height).toBe(600);
  });

  it("frames the topic column in a Service Bus container with header room", () => {
    const layout = buildFlowLayout(canonical());
    expect(layout.serviceBus).toBeDefined();
    const sb = layout.serviceBus!;
    const topics = layout.nodes.filter((n) => n.kind === "topic");
    // Box brackets the topic column horizontally (padding on both sides)...
    expect(sb.x).toBeLessThan(Math.min(...topics.map((t) => t.x)));
    expect(sb.x + sb.w).toBeGreaterThan(
      Math.max(...topics.map((t) => t.x + t.w)),
    );
    // ...and leaves a header band above the first chip for the title.
    expect(sb.y).toBe(20);
    expect(Math.min(...topics.map((t) => t.y))).toBeGreaterThan(sb.y);
  });

  it("omits the Service Bus box when there are no topics", () => {
    expect(buildFlowLayout(topo([])).serviceBus).toBeUndefined();
  });

  it("narrows the whole diagram to one event type's flow", () => {
    // CustomerRegistered rides only crm -> audit. erp (publisher of the other
    // types) and crm-as-consumer drop out entirely.
    const layout = buildFlowLayout(canonical(), {
      eventType: "CustomerRegistered",
    });
    expect(layout.nodes.map((n) => n.id).sort()).toEqual([
      "consumer::audit",
      "producer::crm",
      "topic::crm",
    ]);
    const routeIds = layout.routes.map((r) => r.id);
    expect(routeIds).toContain("publish::producer::crm::topic::crm");
    expect(routeIds).toContain("deliver::topic::crm::consumer::audit");
    expect(routeIds).not.toContain("deliver::topic::erp::consumer::audit");
    expect(Object.keys(layout.byEndpoint)).toEqual(["audit"]);
  });

  it("keeps the full catalog when the event type filter is empty", () => {
    expect(buildFlowLayout(canonical(), { eventType: "" })).toEqual(
      buildFlowLayout(canonical()),
    );
  });

  it("renders nothing for an event type nobody carries", () => {
    const layout = buildFlowLayout(canonical(), { eventType: "Nope" });
    expect(layout.nodes).toEqual([]);
    expect(layout.serviceBus).toBeUndefined();
    expect(layout.byEndpoint).toEqual({});
  });

  it("describes endpoint roles in subtitles and titles topics by endpoint id", () => {
    const layout = buildFlowLayout(canonical());
    const byId = new Map(layout.nodes.map((n) => [n.id, n]));
    expect(byId.get("producer::erp")!.title).toBe("ERP Adapter");
    expect(byId.get("producer::erp")!.subtitle).toBe("publishes 2 event type(s)");
    expect(byId.get("consumer::audit")!.subtitle).toBe("handles 2 event type(s)");
    // Topic chips carry the endpoint id (one topic per endpoint), not the
    // display name.
    expect(byId.get("topic::erp")!.title).toBe("erp");
  });
});

describe("topEndpointIds", () => {
  it("ranks by published + handled traffic, descending", () => {
    const data = topo([
      endpoint({ id: "low", name: "Low", publishedMessages: 5, handledMessages: 5 }),
      endpoint({ id: "high", name: "High", publishedMessages: 100, handledMessages: 150 }),
      endpoint({ id: "mid", name: "Mid", handledMessages: 60 }),
    ]);
    expect(topEndpointIds(data, 2)).toEqual(["high", "mid"]);
    expect(topEndpointIds(data, 10)).toEqual(["high", "mid", "low"]);
  });

  it("breaks ties by name ascending", () => {
    const data = topo([
      endpoint({ id: "b", name: "Beta", publishedMessages: 50, handledMessages: 50 }),
      endpoint({ id: "a", name: "Alpha", publishedMessages: 100 }),
      endpoint({ id: "g", name: "Gamma", handledMessages: 100 }),
    ]);
    expect(topEndpointIds(data, 3)).toEqual(["a", "b", "g"]);
  });

  it("returns an empty list for n <= 0 and caps at the catalog size", () => {
    const data = topo([endpoint({ id: "only" })]);
    expect(topEndpointIds(data, 0)).toEqual([]);
    expect(topEndpointIds(data, -3)).toEqual([]);
    expect(topEndpointIds(data, TOP_N_DEFAULT)).toEqual(["only"]);
  });
});
