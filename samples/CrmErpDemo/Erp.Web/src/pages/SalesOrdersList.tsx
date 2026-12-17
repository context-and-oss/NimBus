import { Link } from 'react-router-dom';
import { SalesOrder, api } from '../api';
import { RefreshIcon } from '../components/shell/icons';
import { Chip, CommandBar, CommandButton, FilterBox, Pager, ViewHeader, formatDate, grid, type Tone } from '../components/shell/ui';
import { PAGE_SIZE, usePagedList } from '../usePagedList';

// ERP's side of the order process. ERP never starts an order: each row was created by a
// ReserveOrderStock command, and moves when the order process manager sends the next one.

const STATUS: Record<string, { label: string; tone: Tone }> = {
  Reserved: { label: 'Stock reserved', tone: 'info' },
  Rejected: { label: 'Out of stock', tone: 'bad' },
  Invoiced: { label: 'Invoiced', tone: 'ok' },
  InvoiceRefused: { label: 'Invoice refused', tone: 'warn' },
  Released: { label: 'Stock released', tone: 'neutral' },
};

export default function SalesOrdersList() {
  const list = usePagedList<SalesOrder>((page, q) => api.listSalesOrders({ page, q }), '', 3000);
  const { rows, total, loading, q } = list;

  return (
    <>
      <CommandBar>
        <CommandButton icon={<RefreshIcon />} onClick={list.refresh}>Refresh</CommandButton>
      </CommandBar>
      <ViewHeader title="Sales orders" count={loading ? undefined : total}>
        <FilterBox value={list.filter} onChange={list.setFilter} placeholder="Search item, status or invoice" />
      </ViewHeader>
      <div className={grid.wrap}>
        <table className={grid.table}>
          <thead>
            <tr>
              <th className={grid.th}>Order</th>
              <th className={grid.th}>Customer</th>
              <th className={grid.th}>Item</th>
              <th className={`${grid.th} text-right`}>Quantity</th>
              <th className={`${grid.th} text-right`}>Amount</th>
              <th className={grid.th}>Status</th>
              <th className={grid.th}>Invoice</th>
              <th className={grid.th}>Reason</th>
              <th className={grid.th}>Created</th>
            </tr>
          </thead>
          <tbody>
            {loading && <tr><td colSpan={9} className={grid.empty}>Loading…</td></tr>}
            {!loading && rows.length === 0 && (
              <tr><td colSpan={9} className={grid.empty}>{q ? 'No sales orders match the search.' : 'No sales orders yet. They arrive when an order is placed in CRM.'}</td></tr>
            )}
            {rows.map(r => {
              const status = STATUS[r.status] ?? { label: r.status, tone: 'neutral' as Tone };
              return (
                <tr key={r.id} className={grid.row}>
                  <td className={`${grid.td} font-mono text-xs`} title={r.id}>SO-{r.id.slice(0, 8).toUpperCase()}</td>
                  <td className={grid.td}>
                    {r.customerId
                      ? <Link to={`/customers/${r.customerId}`} className={grid.link}>{r.customerLegalName ?? r.customerId}{r.customerNumber ? ` (${r.customerNumber})` : ''}</Link>
                      : <span className="text-ink-muted">—</span>}
                  </td>
                  <td className={grid.td}>{r.sku}</td>
                  <td className={`${grid.td} text-right`}>{r.quantity}</td>
                  <td className={`${grid.td} text-right`}>{r.amount != null ? r.amount.toLocaleString(undefined, { minimumFractionDigits: 2, maximumFractionDigits: 2 }) : '—'}</td>
                  <td className={grid.td}><Chip tone={status.tone}>{status.label}</Chip></td>
                  <td className={`${grid.td} text-ink-muted`}>{r.invoiceNumber ?? '—'}</td>
                  <td className={`${grid.td} max-w-[22rem] truncate text-ink-muted`} title={r.statusReason ?? undefined}>{r.statusReason ?? '—'}</td>
                  <td className={`${grid.td} text-ink-muted`}>{formatDate(r.createdAt)}</td>
                </tr>
              );
            })}
          </tbody>
        </table>
        <Pager page={list.page} pageSize={PAGE_SIZE} total={total} onPage={list.setPage} />
      </div>
    </>
  );
}
