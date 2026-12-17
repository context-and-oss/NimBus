import { Link } from 'react-router-dom';
import { Order, api } from '../api';
import { OrderStatusChip, formatMoney, orderNumber } from '../components/OrderStatus';
import { PlusIcon, RefreshIcon } from '../components/shell/icons';
import { CommandBar, CommandButton, CommandLink, FilterBox, Pager, ViewHeader, formatDate, grid } from '../components/shell/ui';
import { PAGE_SIZE, usePagedList } from '../usePagedList';

export default function OrdersList() {
  // Polled every 3 s: an order's status changes on its own, as the order process manager
  // reports each step ERP has taken.
  const list = usePagedList<Order>((page, q) => api.listOrders({ page, q }), '', 3000);
  const { rows, total, loading, q } = list;

  return (
    <>
      <CommandBar>
        <CommandLink to="/orders/new" icon={<PlusIcon />} primary>New order</CommandLink>
        <CommandButton icon={<RefreshIcon />} onClick={list.refresh}>Refresh</CommandButton>
      </CommandBar>
      <ViewHeader title="Orders" count={loading ? undefined : total}>
        <FilterBox value={list.filter} onChange={list.setFilter} placeholder="Filter by product, status or invoice" />
      </ViewHeader>
      <div className={grid.wrap}>
        <table className={grid.table}>
          <thead>
            <tr>
              <th className={grid.th}>Order</th>
              <th className={grid.th}>Account</th>
              <th className={grid.th}>Product</th>
              <th className={`${grid.th} text-right`}>Quantity</th>
              <th className={`${grid.th} text-right`}>Total</th>
              <th className={grid.th}>Status</th>
              <th className={grid.th}>Invoice</th>
              <th className={grid.th}>Reason</th>
              <th className={grid.th}>Placed on</th>
            </tr>
          </thead>
          <tbody>
            {loading && <tr><td colSpan={9} className={grid.empty}>Loading…</td></tr>}
            {!loading && rows.length === 0 && (
              <tr><td colSpan={9} className={grid.empty}>{q ? 'No orders match the filter.' : 'No orders yet. Place one with New order.'}</td></tr>
            )}
            {rows.map(r => (
              <tr key={r.id} className={grid.row}>
                <td className={grid.td}><Link to={`/orders/${r.id}`} className={grid.link}>{orderNumber(r.id)}</Link></td>
                <td className={grid.td}>
                  <Link to={`/accounts/${r.accountId}`} className={grid.link}>{r.accountLegalName ?? r.accountId}</Link>
                </td>
                <td className={grid.td}>{r.sku}</td>
                <td className={`${grid.td} text-right`}>{r.quantity}</td>
                <td className={`${grid.td} text-right`}>{formatMoney(r.quantity * r.unitPrice)}</td>
                <td className={grid.td}><OrderStatusChip status={r.status} /></td>
                <td className={`${grid.td} text-ink-muted`}>{r.invoiceNumber ?? '—'}</td>
                <td className={`${grid.td} max-w-[22rem] truncate text-ink-muted`} title={r.statusReason ?? undefined}>{r.statusReason ?? '—'}</td>
                <td className={`${grid.td} text-ink-muted`}>{formatDate(r.createdAt)}</td>
              </tr>
            ))}
          </tbody>
        </table>
        <Pager page={list.page} pageSize={PAGE_SIZE} total={total} onPage={list.setPage} />
      </div>
    </>
  );
}
