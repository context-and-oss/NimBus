import type { OrderStatus } from '../api';
import { Chip, type Tone } from './shell/ui';

// How an order's status reads in CRM. CRM does not decide the status: the order process
// manager reports it after each step ERP has taken.

const STATUS: Record<OrderStatus, { label: string; tone: Tone; running?: boolean }> = {
  Placed: { label: 'Placed', tone: 'info', running: true },
  Reserved: { label: 'Stock reserved', tone: 'info', running: true },
  Invoiced: { label: 'Invoiced', tone: 'ok' },
  Rejected: { label: 'Rejected', tone: 'bad' },
  Cancelling: { label: 'Cancelling', tone: 'warn', running: true },
  Cancelled: { label: 'Cancelled', tone: 'bad' },
};

/** True while the order process still has a step to take. */
export function isRunning(status: string): boolean {
  return STATUS[status as OrderStatus]?.running ?? false;
}

export function OrderStatusChip({ status }: { status: string }) {
  const known = STATUS[status as OrderStatus];
  if (!known) return <Chip tone="neutral">{status}</Chip>;
  return <Chip tone={known.tone} dot={known.running} pulse={known.running} data-testid="order-status">{known.label}</Chip>;
}

/** A short, readable form of the order id; the full id is what the messages carry. */
export function orderNumber(id: string): string {
  return `SO-${id.slice(0, 8).toUpperCase()}`;
}

export function formatMoney(amount: number): string {
  return amount.toLocaleString(undefined, { minimumFractionDigits: 2, maximumFractionDigits: 2 });
}

/** The steps of the order process an order has been through, in order, for the order's page. */
export function orderSteps(status: string): { label: string; detail: string; state: 'done' | 'now' | 'failed' | 'todo' }[] {
  const placed = { label: 'Order placed', detail: 'CRM publishes CrmOrderPlaced', state: 'done' as const };
  const reserve = (state: 'done' | 'now' | 'failed') => ({
    label: state === 'failed' ? 'Stock not available' : 'Reserve stock',
    detail: state === 'failed' ? 'ERP answers ErpStockRejected' : 'ReserveOrderStock, answered by ErpStockReserved',
    state,
  });
  const invoice = (state: 'done' | 'now' | 'failed' | 'todo') => ({
    label: state === 'failed' ? 'Invoice refused' : 'Issue invoice',
    detail: state === 'failed' ? 'ERP answers ErpInvoiceRefused' : 'IssueOrderInvoice, answered by ErpInvoiceIssued',
    state,
  });
  const release = (state: 'done' | 'now') => ({
    label: 'Release stock',
    detail: 'ReleaseOrderStock, answered by ErpStockReleased',
    state,
  });

  switch (status as OrderStatus) {
    case 'Placed': return [placed, reserve('now'), invoice('todo')];
    case 'Reserved': return [placed, reserve('done'), invoice('now')];
    case 'Invoiced': return [placed, reserve('done'), invoice('done')];
    case 'Rejected': return [placed, reserve('failed')];
    case 'Cancelling': return [placed, reserve('done'), invoice('failed'), release('now')];
    case 'Cancelled': return [placed, reserve('done'), invoice('failed'), release('done')];
    default: return [placed];
  }
}
