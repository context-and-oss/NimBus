import { FormEvent, useEffect, useState } from 'react';
import { Link, useNavigate, useParams } from 'react-router-dom';
import { Account, Order, Product, api } from '../api';
import AuditLog from '../components/AuditLog';
import { OrderStatusChip, formatMoney, isRunning, orderNumber, orderSteps } from '../components/OrderStatus';
import { BackIcon, BoxIcon, PlusIcon } from '../components/shell/icons';
import { CommandBar, CommandButton, CommandLink, ErrorBar, FieldRow, Panel, RecordHeader, formatDate, inputClass } from '../components/shell/ui';

export default function OrderForm() {
  const { id } = useParams();
  return id ? <OrderView id={id} /> : <NewOrder />;
}

// ---------- New order ----------

function NewOrder() {
  const nav = useNavigate();
  const [accounts, setAccounts] = useState<Account[]>([]);
  const [products, setProducts] = useState<Product[]>([]);
  const [accountId, setAccountId] = useState('');
  const [sku, setSku] = useState('');
  const [quantity, setQuantity] = useState(1);
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    let cancelled = false;
    Promise.all([api.listAccounts({ deleted: false }), api.listProducts()])
      .then(([recent, catalog]) => {
        if (cancelled) return;
        setAccounts(recent.items);
        setProducts(catalog);
        setSku(current => current || catalog[0]?.sku || '');
      })
      .catch(err => { if (!cancelled) setError(err instanceof Error ? err.message : String(err)); });
    return () => {
      cancelled = true;
    };
  }, []);

  async function submit(e: FormEvent<HTMLFormElement>) {
    e.preventDefault();
    setSaving(true);
    setError(null);
    try {
      const order = await api.placeOrder({ accountId, sku, quantity });
      nav(`/orders/${order.id}`);
    } catch (err) {
      setError(err instanceof Error ? err.message : String(err));
    } finally { setSaving(false); }
  }

  const account = accounts.find(a => a.id === accountId);
  const product = products.find(p => p.sku === sku);

  return (
    <>
      <CommandBar>
        <CommandButton icon={<BackIcon />} onClick={() => nav('/orders')} aria-label="Back to orders" />
        <CommandButton type="submit" form="order-form" icon={<BoxIcon />} primary disabled={saving || !accountId || !sku}>
          {saving ? 'Placing…' : 'Place order'}
        </CommandButton>
      </CommandBar>
      {error && <ErrorBar>The order was not placed: {error}</ErrorBar>}
      <RecordHeader title="New order" entity="Order" avatarClass="bg-[#0b6a0b]" />
      <div className="grid max-w-3xl gap-4 p-5">
        <Panel title="Order" className="min-w-0 self-start">
          <form id="order-form" onSubmit={submit} className="flex flex-col gap-3">
            <FieldRow label="Account" required>
              <select required value={accountId} onChange={e => setAccountId(e.target.value)} className={inputClass}>
                <option value="">—</option>
                {accounts.map(a => (
                  <option key={a.id} value={a.id}>{a.legalName}{a.erpCustomerNumber ? ` (${a.erpCustomerNumber})` : ' (not in ERP yet)'}</option>
                ))}
              </select>
            </FieldRow>
            <FieldRow label="Product" required>
              <select required value={sku} onChange={e => setSku(e.target.value)} className={inputClass}>
                {products.map(p => <option key={p.sku} value={p.sku}>{p.sku} · {p.name} · {formatMoney(p.unitPrice)}</option>)}
              </select>
            </FieldRow>
            <FieldRow label="Quantity" required>
              <input
                type="number" required min={1} max={10000} value={quantity}
                onChange={e => setQuantity(Number(e.target.value))} className={inputClass}
              />
            </FieldRow>
            <FieldRow label="Total">
              <span className="text-[14px] font-semibold tabular-nums">{product ? formatMoney(product.unitPrice * quantity) : '—'}</span>
            </FieldRow>
          </form>
        </Panel>
        <p className="text-[13px] leading-relaxed text-ink-muted">
          Placing the order publishes <strong>CrmOrderPlaced</strong>. The order process manager then asks ERP to reserve
          the stock and to issue the invoice, and reports each step back here.
          {account && !account.erpCustomerNumber && (
            <> <strong>{account.legalName}</strong> is not an ERP customer yet, so ERP will refuse the invoice and the order
            will be cancelled.</>
          )}
        </p>
      </div>
    </>
  );
}

// ---------- An order ----------

function OrderView({ id }: { id: string }) {
  const nav = useNavigate();
  const [order, setOrder] = useState<Order | null>(null);
  const [account, setAccount] = useState<Account | null>(null);
  const [error, setError] = useState<string | null>(null);
  const status = order?.status;

  // The order changes on its own as the process runs: read it every second until it is done.
  useEffect(() => {
    let cancelled = false;
    const load = () => api.getOrder(id)
      .then(o => { if (!cancelled) { setOrder(o); setError(null); } })
      .catch(err => { if (!cancelled) setError(err instanceof Error ? err.message : String(err)); });
    void load();
    if (status !== undefined && !isRunning(status)) return () => { cancelled = true; };
    const timer = setInterval(() => void load(), 1000);
    return () => {
      cancelled = true;
      clearInterval(timer);
    };
  }, [id, status]);

  const accountId = order?.accountId;
  useEffect(() => {
    if (!accountId) return;
    let cancelled = false;
    api.getAccount(accountId).then(a => { if (!cancelled) setAccount(a); }).catch(() => { /* the id is shown instead */ });
    return () => {
      cancelled = true;
    };
  }, [accountId]);

  return (
    <>
      <CommandBar>
        <CommandButton icon={<BackIcon />} onClick={() => nav('/orders')} aria-label="Back to orders" />
        <CommandLink to="/orders/new" icon={<PlusIcon />}>New</CommandLink>
      </CommandBar>
      {error && <ErrorBar>The order could not be read: {error}</ErrorBar>}
      <RecordHeader
        title={orderNumber(id)}
        entity="Order"
        avatarClass="bg-[#0b6a0b]"
        fields={order ? [
          { label: 'Account', value: <Link to={`/accounts/${order.accountId}`} className="text-accent hover:underline">{account?.legalName ?? '…'}</Link> },
          { label: 'Total', value: formatMoney(order.quantity * order.unitPrice) },
          { label: 'Invoice', value: order.invoiceNumber ?? '—' },
          { label: 'Status', value: <OrderStatusChip status={order.status} /> },
        ] : []}
      />
      {order && (
        <div className="grid gap-4 p-5 xl:grid-cols-[minmax(0,1.4fr)_minmax(0,1fr)]">
          <div className="flex min-w-0 flex-col gap-4">
            <Panel title="Order process">
              <ol className="flex flex-col gap-3">
                {orderSteps(order.status).map(step => (
                  <li key={step.label} className="flex items-start gap-3">
                    <span
                      aria-hidden="true"
                      className={`mt-1 h-2.5 w-2.5 shrink-0 rounded-full ${
                        step.state === 'done' ? 'bg-[#107c10]'
                          : step.state === 'failed' ? 'bg-[#c50f1f]'
                            : step.state === 'now' ? 'animate-pulse bg-accent'
                              : 'border border-[#8a8886] bg-white'
                      }`}
                    />
                    <div className="min-w-0">
                      <div className={`text-[14px] ${step.state === 'todo' ? 'text-ink-muted' : 'font-semibold'}`}>{step.label}</div>
                      <div className="text-xs text-ink-muted">{step.detail}</div>
                    </div>
                  </li>
                ))}
              </ol>
              {order.statusReason && (
                <p className="mt-3 rounded border border-[#f1bbbc] bg-[#fde7e9] px-3 py-2 text-[13px] text-[#a4262c]">{order.statusReason}</p>
              )}
              <p className="mt-3 text-xs leading-relaxed text-ink-muted">
                Every message of this order travels on one session, keyed by the order id, so NimBus shows them as one
                ordered conversation. Order id: <span className="select-all font-mono">{order.id}</span>
              </p>
            </Panel>
            <Panel title="Order">
              <div className="flex flex-col gap-3">
                <FieldRow label="Product"><input readOnly disabled value={order.sku} className={inputClass} /></FieldRow>
                <FieldRow label="Quantity"><input readOnly disabled value={order.quantity} className={inputClass} /></FieldRow>
                <FieldRow label="Unit price"><input readOnly disabled value={formatMoney(order.unitPrice)} className={inputClass} /></FieldRow>
                <FieldRow label="Placed on"><input readOnly disabled value={formatDate(order.createdAt)} className={inputClass} /></FieldRow>
              </div>
            </Panel>
          </div>
          <div className="min-w-0"><AuditLog key={order.status} entityType="Order" entityId={id} /></div>
        </div>
      )}
    </>
  );
}
