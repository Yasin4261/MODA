import { useMemo, useState, type FormEvent } from 'react'
import { ApiError, money, request } from './catalog'
import { useText } from './language'
import './admin-settlements.css'

type SettlementRun = {
  runId: string
  status: string
  window: { startDate: string; endDate: string; timeZone: string; startsAtInclusive: string; endsAtExclusive: string }
  generatedAt: string
  generatedBy: string
  currency: string
  grossCapturedMinor: number
  unallocatedDeliveryMinor: number
  commission: { rateBasisPoints: number; ratePercent: number; totalMinor: number; policy: string; postFirstYearPolicy: string }
  providerFees: { calculated: boolean; deducted: boolean; allocationStatus: string }
  moneyTransferExecuted: boolean
  orderCount: number
  sellerCount: number
  sellers: Array<{ sellerId: string; grossCapturedMinor: number; commissionMinor: number; grossBeforeUnknownProviderFeesMinor: number; sellerOrderCount: number }>
  orders: Array<{ orderId: string; capturedAt: string; grossCapturedMinor: number; unallocatedDeliveryMinor: number; currency: string; returnReviewRequired: boolean }>
}

function dateInIstanbul(date: Date) {
  const parts = Object.fromEntries(new Intl.DateTimeFormat('en-CA', {
    timeZone: 'Europe/Istanbul', year: 'numeric', month: '2-digit', day: '2-digit',
  }).formatToParts(date).map(part => [part.type, part.value]))
  return new Date(Date.UTC(Number(parts.year), Number(parts.month) - 1, Number(parts.day)))
}

function defaultWeek() {
  const today = dateInIstanbul(new Date())
  const start = new Date(today.getTime() - ((today.getUTCDay() + 6) % 7) * 86_400_000)
  const end = new Date(start.getTime() + 6 * 86_400_000)
  const format = (value: Date) => value.toISOString().slice(0, 10)
  return { startDate: format(start), endDate: format(end) }
}

export function AdminSettlementSimulation() {
  const t = useText()
  const week = useMemo(defaultWeek, [])
  const [startDate, setStartDate] = useState(week.startDate)
  const [endDate, setEndDate] = useState(week.endDate)
  const [run, setRun] = useState<SettlementRun | null>(null)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const [message, setMessage] = useState('')

  async function loadRun() {
    setBusy(true); setError(''); setMessage('')
    try {
      const response = await request(`admin/settlement-simulation/runs/${startDate}/${endDate}`, 'GET')
      setRun(await response.json())
    } catch (value) {
      setRun(null)
      setError(value instanceof ApiError && value.code === 'settlement_simulation_not_found'
        ? 'No simulation exists for this week yet.' : value instanceof Error ? value.message : 'Could not load the report.')
    } finally { setBusy(false) }
  }

  async function simulate(event: FormEvent<HTMLFormElement>) {
    event.preventDefault(); setBusy(true); setError(''); setMessage('')
    try {
      const response = await request('admin/settlement-simulation/runs', 'POST', { startDate, endDate })
      const result: SettlementRun = await response.json()
      setRun(result)
      setMessage('Simulation snapshot saved. No funds moved.')
    } catch (value) {
      setError(value instanceof Error ? value.message : 'Could not simulate this week.')
    } finally { setBusy(false) }
  }

  const validWeek = () => {
    if (!startDate || !endDate) return false
    const start = new Date(startDate + 'T00:00:00Z')
    const end = new Date(endDate + 'T00:00:00Z')
    return start.getUTCDay() === 1 && (end.getTime() - start.getTime()) === 6 * 86_400_000
  }

  return <section className="workspace admin-settlement" aria-labelledby="settlement-title">
    <div className="admin-settlement-heading">
      <div><p className="section-eyebrow">{t('Finance operations')}</p><h2 id="settlement-title">{t('Weekly settlement simulation')}</h2>
        <p>{t('Review captured seller splits for a Monday–Sunday week in Istanbul time.')}</p></div>
      <span className="settlement-simulation-badge">{t('Simulation only')}</span>
    </div>
    <div className="settlement-policy-note" role="note">
      <strong>{t('No money moves.')}</strong>
      <p>{t('The report keeps delivery amounts out of boutique splits, shows them separately as unallocated, does not calculate provider fees, and flags orders with return requests for human review.')}</p>
      <p>{t('MODA commission is 0% for the first 12 months from live launch. The launch date and post-year-one rate are not configured.')}</p>
    </div>
    <form className="settlement-date-form" onSubmit={event => void simulate(event)}>
      <label>{t('Week starts (Monday)')}<input type="date" value={startDate} onChange={event => { setStartDate(event.target.value); setRun(null) }} required /></label>
      <label>{t('Week ends (Sunday)')}<input type="date" value={endDate} onChange={event => { setEndDate(event.target.value); setRun(null) }} required /></label>
      {!validWeek() && <p className="settlement-form-error">{t('Choose exactly seven days from Monday through Sunday.')}</p>}
      <div className="settlement-actions">
        <button type="submit" disabled={busy || !validWeek()}>{t('Run simulation')}</button>
        <button type="button" className="button-secondary" disabled={busy || !validWeek()} onClick={() => void loadRun()}>{t('Load saved report')}</button>
      </div>
    </form>
    {error && <p role="alert" className="settlement-form-error">{t(error)}</p>}
    {message && <p role="status" className="settlement-success">{t(message)}</p>}
    {run && <div className="settlement-report" aria-labelledby="settlement-report-title">
      <div className="settlement-report-title"><div><p className="section-eyebrow">{t('Saved report')}</p><h3 id="settlement-report-title">{run.window.startDate} – {run.window.endDate}</h3>
        <p>{t('Generated at')} <time dateTime={run.generatedAt}>{new Date(run.generatedAt).toLocaleString()}</time> · {run.window.timeZone}</p></div>
        <span className="settlement-simulation-badge">{t('Simulation only')}</span></div>
      <div className="settlement-summary-grid">
        <article><span>{t('Gross captured')}</span><strong>{money.format(run.grossCapturedMinor / 100)}</strong></article>
        <article><span>{t('Unallocated delivery')}</span><strong>{money.format(run.unallocatedDeliveryMinor / 100)}</strong></article>
        <article><span>{t('Seller orders')}</span><strong>{run.sellers.reduce((sum, seller) => sum + seller.sellerOrderCount, 0)}</strong></article>
        <article><span>{t('Orders flagged for review')}</span><strong>{run.orders.filter(order => order.returnReviewRequired).length}</strong></article>
        <article><span>{t('Commission')}</span><strong>{run.commission.ratePercent}% · {money.format(run.commission.totalMinor / 100)}</strong></article>
      </div>
      <div className="settlement-table-wrap"><table className="settlement-table">
        <caption>{t('Captured totals by boutique')}</caption><thead><tr><th>{t('Boutique')}</th><th>{t('Seller orders')}</th><th>{t('Gross captured')}</th><th>{t('Commission')}</th><th>{t('Before unknown fees')}</th></tr></thead>
        <tbody>{run.sellers.map(seller => <tr key={seller.sellerId}><th scope="row">{seller.sellerId}</th>
          <td>{seller.sellerOrderCount}</td><td>{money.format(seller.grossCapturedMinor / 100)}</td>
          <td>{money.format(seller.commissionMinor / 100)}</td><td>{money.format(seller.grossBeforeUnknownProviderFeesMinor / 100)}</td></tr>)}</tbody>
      </table></div>
      <div className="settlement-table-wrap"><table className="settlement-table">
        <caption>{t('Captured orders')}</caption><thead><tr><th>{t('Order')}</th><th>{t('Captured at')}</th><th>{t('Gross captured')}</th><th>{t('Unallocated delivery')}</th><th>{t('Return review')}</th></tr></thead>
        <tbody>{run.orders.map(order => <tr key={order.orderId}><th scope="row"><code>{order.orderId}</code></th>
          <td>{new Date(order.capturedAt).toLocaleString()}</td><td>{money.format(order.grossCapturedMinor / 100)}</td>
          <td>{money.format(order.unallocatedDeliveryMinor / 100)}</td>
          <td><span className={order.returnReviewRequired ? 'settlement-review-flag' : ''}>{t(order.returnReviewRequired ? 'Required' : 'No open request')}</span></td></tr>)}</tbody>
      </table></div>
      <p className="settlement-report-footnote">{t('Provider fee allocation is not configured.')} · {t('Money transfer executed')}: {t(run.moneyTransferExecuted ? 'Yes' : 'No')}</p>
    </div>}
  </section>
}
