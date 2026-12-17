import { useCallback, useEffect, useState } from 'react';
import { Item, api } from '../api';
import { RefreshIcon } from '../components/shell/icons';
import { Chip, CommandBar, CommandButton, ErrorBar, ViewHeader, grid, inputClass } from '../components/shell/ui';

// Stock on hand. A sales order takes its quantity off an item when ERP reserves it and puts it
// back when the order is cancelled; a goods receipt here adds to it.

/** Below this many on hand an item is shown as low. */
const LOW_STOCK = 10;

export default function ItemsList() {
  const [items, setItems] = useState<Item[] | null>(null);
  const [receipts, setReceipts] = useState<Record<string, number>>({});
  const [busy, setBusy] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);

  const load = useCallback(() => api.listItems().then(setItems).catch(() => { /* keep what is on screen */ }), []);

  // Polled every 3 s, so the stock is seen falling as orders arrive.
  useEffect(() => {
    void load();
    const timer = setInterval(() => void load(), 3000);
    return () => clearInterval(timer);
  }, [load]);

  async function restock(item: Item) {
    setBusy(item.sku);
    setError(null);
    try {
      await api.restockItem(item.sku, receipts[item.sku] ?? 25);
      await load();
    } catch (err) {
      setError(err instanceof Error ? err.message : String(err));
    } finally { setBusy(null); }
  }

  return (
    <>
      <CommandBar>
        <CommandButton icon={<RefreshIcon />} onClick={() => void load()}>Refresh</CommandButton>
      </CommandBar>
      {error && <ErrorBar>The goods receipt failed: {error}</ErrorBar>}
      <ViewHeader title="Items" count={items?.length} />
      <div className={grid.wrap}>
        <table className={grid.table}>
          <thead>
            <tr>
              <th className={grid.th}>Item</th>
              <th className={grid.th}>Name</th>
              <th className={`${grid.th} text-right`}>Unit price</th>
              <th className={`${grid.th} text-right`}>On hand</th>
              <th className={grid.th}>Stock</th>
              <th className={grid.th}>Goods receipt</th>
            </tr>
          </thead>
          <tbody>
            {items === null && <tr><td colSpan={6} className={grid.empty}>Loading…</td></tr>}
            {items?.map(item => (
              <tr key={item.sku} className={grid.row}>
                <td className={`${grid.td} font-semibold`}>{item.sku}</td>
                <td className={grid.td}>{item.name}</td>
                <td className={`${grid.td} text-right`}>{item.unitPrice.toLocaleString(undefined, { minimumFractionDigits: 2, maximumFractionDigits: 2 })}</td>
                <td className={`${grid.td} text-right font-semibold`} data-testid={`on-hand-${item.sku}`}>{item.onHand}</td>
                <td className={grid.td}>
                  {item.onHand === 0 ? <Chip tone="bad">Out of stock</Chip> : item.onHand < LOW_STOCK ? <Chip tone="warn">Low</Chip> : <Chip tone="ok">In stock</Chip>}
                </td>
                <td className={grid.td}>
                  <div className="flex items-center gap-2">
                    <span className="w-24 shrink-0">
                      <input
                        type="number" min={1} max={10000} aria-label={`Quantity to receive for ${item.sku}`}
                        value={receipts[item.sku] ?? 25}
                        onChange={e => setReceipts({ ...receipts, [item.sku]: Number(e.target.value) })}
                        className={inputClass}
                      />
                    </span>
                    <button
                      type="button"
                      onClick={() => void restock(item)}
                      disabled={busy !== null}
                      aria-label={`Restock ${item.sku}`}
                      className="rounded border border-line px-2.5 py-1 text-[13px] font-semibold text-accent hover:bg-nav disabled:opacity-50"
                    >
                      {busy === item.sku ? 'Receiving…' : 'Restock'}
                    </button>
                  </div>
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
    </>
  );
}
