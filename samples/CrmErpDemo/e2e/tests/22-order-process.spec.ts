import { test, expect } from "@playwright/test";
import { CrmApiClient, type CrmAccount, type CrmOrder } from "../helpers/crm-api-client.js";
import { ErpApiClient } from "../helpers/erp-api-client.js";
import { NimBusApiClient } from "../helpers/nimbus-api-client.js";
import { Timeouts } from "../helpers/service-urls.js";
import { waitFor } from "../helpers/wait-for.js";

/**
 * Order process showcase: an order placed in CRM is driven by the order process manager
 * (OrderProcessEndpoint), which sends ERP one command per step and tells CRM how the order
 * stands. CRM and ERP never react to each other's order events.
 *
 *   CrmOrderPlaced → ReserveOrderStock → ErpStockReserved → IssueOrderInvoice → ErpInvoiceIssued
 *
 * Two business outcomes end the order early (too little stock; the invoice refused, which
 * releases the stock again), and a step that fails technically waits as Failed until an
 * operator resubmits it. Every message of an order is on the session keyed by the order id.
 *
 * Each scenario orders a different product, so the stock one leaves does not matter to the next.
 */
test.describe("Order process", () => {
  let crm: CrmApiClient;
  let erp: ErpApiClient;
  let nimbus: NimBusApiClient;

  test.beforeAll(async () => {
    crm = await CrmApiClient.create();
    erp = await ErpApiClient.create();
    nimbus = await NimBusApiClient.create();
    await erp.resetFailureModes();
  });

  test.afterAll(async () => {
    await erp.resetFailureModes();
    await crm.dispose();
    await erp.dispose();
    await nimbus.dispose();
  });

  /** A CRM account that ERP has as a customer: ERP invoices its own customers only. */
  async function syncedAccount(name: string): Promise<CrmAccount> {
    const account = await crm.createAccount({ legalName: `${name} ${Date.now()}`, countryCode: "DK" });
    await waitFor(
      async () => await erp.findCustomerByCrmAccountId(account.id),
      { timeoutMs: Timeouts.propagationMs, description: `ERP customer for account ${account.id}` },
    );
    return account;
  }

  function orderIn(status: string, orderId: string): Promise<CrmOrder> {
    return waitFor(
      async () => {
        const order = await crm.getOrder(orderId);
        return order?.status === status ? order : null;
      },
      { timeoutMs: Timeouts.propagationMs, description: `CRM order ${orderId} to be ${status}` },
    );
  }

  /** The event types an endpoint has completed on the order's session. */
  async function completedOn(endpoint: string, orderId: string): Promise<string[]> {
    const events = await nimbus.searchEvents(endpoint, { sessionId: orderId, resolutionStatus: ["Completed"] });
    return events.map((event) => event.eventTypeId).sort();
  }

  test("an order is reserved, invoiced and reported back to CRM on one session", async () => {
    const account = await syncedAccount("Order Buyer");
    const before = await erp.onHand("CHAIR-01");

    const order = await crm.placeOrder({ accountId: account.id, sku: "CHAIR-01", quantity: 2 });
    expect(order.status).toBe("Placed");

    const invoiced = await orderIn("Invoiced", order.id);
    expect(invoiced.invoiceNumber).toMatch(/^INV-\d+$/);

    const salesOrder = await erp.getSalesOrder(order.id);
    expect(salesOrder?.status).toBe("Invoiced");
    expect(salesOrder?.invoiceNumber).toBe(invoiced.invoiceNumber);
    expect(salesOrder?.amount).toBe(2 * order.unitPrice);
    expect(await erp.onHand("CHAIR-01")).toBe(before - 2);

    // The whole conversation is on the order's session, each endpoint seeing its own part.
    await waitFor(
      async () => (await completedOn("CrmEndpoint", order.id)).length === 2,
      { timeoutMs: Timeouts.propagationMs, description: `both status reports for order ${order.id} completed on CrmEndpoint` },
    );
    expect(await completedOn("OrderProcessEndpoint", order.id)).toEqual(["CrmOrderPlaced", "ErpInvoiceIssued", "ErpStockReserved"]);
    expect(await completedOn("ErpEndpoint", order.id)).toEqual(["IssueOrderInvoice", "ReserveOrderStock"]);
    expect(await completedOn("CrmEndpoint", order.id)).toEqual(["OrderStatusChanged", "OrderStatusChanged"]);
  });

  test("an order for an account that began in ERP is invoiced to that customer", async () => {
    // ERP was never told the CRM account id of a customer it created itself, so the order has
    // to name the ERP customer for ERP to find it.
    const customer = await erp.createCustomer({ legalName: `Order From Erp ${Date.now()}`, countryCode: "DE" });
    const account = await waitFor(
      async () => (await crm.listAccounts()).find((a) => a.erpCustomerId === customer.id) ?? null,
      { timeoutMs: Timeouts.propagationMs, description: `CRM account for ERP customer ${customer.id}` },
    );

    const order = await crm.placeOrder({ accountId: account.id, sku: "SHELF-04", quantity: 1 });

    const invoiced = await orderIn("Invoiced", order.id);
    expect(invoiced.invoiceNumber).toMatch(/^INV-\d+$/);
    expect((await erp.getSalesOrder(order.id))?.customerId).toBe(customer.id);
  });

  test("an order for more than is on hand is rejected and takes no stock", async () => {
    const account = await syncedAccount("Order Too Many");
    const before = await erp.onHand("BOARD-05");

    const order = await crm.placeOrder({ accountId: account.id, sku: "BOARD-05", quantity: before + 1 });

    const rejected = await orderIn("Rejected", order.id);
    expect(rejected.statusReason).toContain("BOARD-05");
    expect(rejected.invoiceNumber ?? null).toBeNull();
    expect((await erp.getSalesOrder(order.id))?.status).toBe("Rejected");
    expect(await erp.onHand("BOARD-05")).toBe(before);

    // Too little stock is an outcome of the order, not a failure of the message: the command
    // completed, and the process manager never asked for an invoice.
    expect(await completedOn("ErpEndpoint", order.id)).toEqual(["ReserveOrderStock"]);
    expect(await nimbus.searchEvents("ErpEndpoint", { sessionId: order.id, resolutionStatus: ["Failed", "DeadLettered"] })).toHaveLength(0);
  });

  test("a refused invoice releases the reserved stock before the order is cancelled", async () => {
    const account = await syncedAccount("Order On Hold");
    await crm.placeCreditHold(account.id, "e2e order process");
    await waitFor(
      async () => (await erp.findCustomerByCrmAccountId(account.id))?.creditHold,
      { timeoutMs: Timeouts.propagationMs, description: `credit hold applied for account ${account.id}` },
    );
    const before = await erp.onHand("DESK-02");

    const order = await crm.placeOrder({ accountId: account.id, sku: "DESK-02", quantity: 3 });

    const cancelled = await orderIn("Cancelled", order.id);
    expect(cancelled.statusReason).toMatch(/credit hold/i);
    expect(cancelled.invoiceNumber ?? null).toBeNull();

    // The compensation ran: ERP released what it had reserved.
    expect((await erp.getSalesOrder(order.id))?.status).toBe("Released");
    expect(await erp.onHand("DESK-02")).toBe(before);
    expect(await completedOn("ErpEndpoint", order.id)).toEqual(["IssueOrderInvoice", "ReleaseOrderStock", "ReserveOrderStock"]);
    expect(await completedOn("OrderProcessEndpoint", order.id)).toEqual(
      ["CrmOrderPlaced", "ErpInvoiceRefused", "ErpStockReleased", "ErpStockReserved"]);
  });

  test("a step that fails waits as Failed and the order completes after a resubmit", async () => {
    const account = await syncedAccount("Order Retry");
    const before = await erp.onHand("LAMP-03");
    await erp.setErrorMode(true, "handler_exception", 1);

    const order = await crm.placeOrder({ accountId: account.id, sku: "LAMP-03", quantity: 1 });

    const failed = await waitFor(
      async () => (await nimbus.searchEvents("ErpEndpoint", {
        sessionId: order.id, eventTypeId: ["ReserveOrderStock"], resolutionStatus: ["Failed"],
      }))[0] ?? null,
      { timeoutMs: Timeouts.failedMessageMs, description: `ReserveOrderStock for order ${order.id} to fail on ErpEndpoint` },
    );

    // The process is parked, not lost: CRM still shows the order as placed and no stock moved.
    expect((await crm.getOrder(order.id))?.status).toBe("Placed");
    expect(await erp.getSalesOrder(order.id)).toBeNull();
    expect(await erp.onHand("LAMP-03")).toBe(before);

    await erp.setErrorMode(false);
    await nimbus.resubmit(failed.eventId, failed.lastMessageId);

    const invoiced = await orderIn("Invoiced", order.id);
    expect(invoiced.invoiceNumber).toMatch(/^INV-\d+$/);
    expect(await erp.onHand("LAMP-03")).toBe(before - 1);
  });
});
