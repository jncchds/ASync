import { Fragment, useState, type ReactNode } from 'react'
import {
  getDeviceAlbums, getDeviceCollections, type CollectionRef, type CollectionSelection, type MediaSelection,
} from '../api'
import { useAction } from '../hooks/useAction'
import { useResource } from '../hooks/useResource'
import { wakingText } from '../utils/devices'
import { countText, DEFAULT_PAST_DAYS, describePast } from '../utils/folders'
import { formatDate, plural, relativeTime } from '../utils/format'
import { Dialog } from './ui/Dialog'
import { ErrorMessage, Loading } from './ui/Feedback'
import { InfoTip } from './ui/InfoTip'
import { StatusPill } from './ui/StatusPill'

type Kind = 'Photos' | 'Contacts' | 'Calendars'

interface Props {
  kind: Kind
  deviceId: string
  deviceName: string
  /** The device is asleep but can be woken (asking for its list wakes it). */
  waking: boolean
  media: MediaSelection
  onMedia: (value: MediaSelection) => void
  collections: CollectionSelection
  onCollections: (value: CollectionSelection) => void
}

const PAST: { days: number | null; label: string }[] = [
  { days: 365, label: 'The last year' },
  { days: DEFAULT_PAST_DAYS, label: 'The last 2 years' },
  { days: 1825, label: 'The last 5 years' },
  { days: null, label: 'Everything' },
]

const WORDS: Record<Kind, { all: string; chosen: string; one: string; many: string }> = {
  Photos: { all: 'All photos and videos', chosen: 'Chosen albums', one: 'album', many: 'albums' },
  Contacts: { all: 'All contacts', chosen: 'Chosen accounts', one: 'account', many: 'accounts' },
  Calendars: { all: 'All calendars', chosen: 'Chosen calendars', one: 'calendar', many: 'calendars' },
}

/**
 * What a phone backs up into a Photos, Contacts or Calendars folder (in place of a files folder's local path): everything, or
 * chosen albums, accounts or calendars from the phone's own list (asked live over the server, or the list it reported last
 * while it is offline), plus the kind's filters.
 */
export default function SelectionFields({ kind, deviceId, deviceName, waking, media, onMedia, collections, onCollections }: Props) {
  const photos = kind === 'Photos'
  const words = WORDS[kind]
  const all = photos ? media.all : collections.all
  const chosen = (photos ? media.albums : collections.collections) ?? []
  const setAll = (value: boolean) => photos ? onMedia({ ...media, all: value }) : onCollections({ ...collections, all: value })
  const setChosen = (list: CollectionRef[]) => photos ? onMedia({ ...media, albums: list }) : onCollections({ ...collections, collections: list })
  const pastKnown = PAST.some(p => p.days === collections.pastDays)
  const [picking, setPicking] = useState(false)
  /** Choosing some instead of everything opens the list at once when nothing is chosen yet. */
  const chooseSome = () => { setAll(false); if (chosen.length === 0) setPicking(true) }

  return (
    <fieldset className="fieldset media-fields">
      <legend>
        What {deviceName} backs up
        <InfoTip>
          {photos
            ? 'Originals are kept as they are (no re-encoding), with a small file of their details beside each. A photo in several albums is stored once. Photos deleted on the phone stay in older snapshots for as long as the folder keeps them.'
            : kind === 'Contacts'
              ? 'Each contact is kept as a vCard (.vcf) with its photo, by account; any address book can import them. A restore imports them on the phone and never deletes anything there.'
              : 'Each event is kept as an iCalendar (.ics) file with its repetitions, changes, reminders and guests, by calendar. Events that ended before "since" are left out; repeating ones stay while they repeat. A restore imports them and never deletes anything.'}
        </InfoTip>
      </legend>
      <div className="choice-row" role="radiogroup" aria-label={words.all}>
        <label className="checkbox">
          <input type="radio" name={`all-${deviceId}`} checked={all} onChange={() => setAll(true)} /> {words.all}
        </label>
        <label className="checkbox">
          <input type="radio" name={`all-${deviceId}`} checked={!all} onChange={chooseSome} /> {words.chosen}
        </label>
      </div>

      {!all && (
        <span className="input-with-button">
          <span className="hint grow">
            {chosen.length === 0 ? `No ${words.many} chosen yet.`
              : `${plural(chosen.length, words.one)}: ${chosen.slice(0, 4).map(c => c.name || c.id).join(', ')}${chosen.length > 4 ? ` … ${chosen.length - 4} more` : ''}`}
          </span>
          <button type="button" className="secondary small" onClick={() => setPicking(true)}>Choose {words.many}…</button>
        </span>
      )}
      {picking && (
        <ChosenDialog kind={kind} deviceId={deviceId} deviceName={deviceName} waking={waking} chosen={chosen}
          onDone={list => { setChosen(list); setPicking(false) }} onClose={() => setPicking(false)} />
      )}

      {photos && <>
        <div className="form-row media-filters">
          <label>
            Taken since <span className="muted">(optional)</span>
            <input type="date" value={media.since?.slice(0, 10) ?? ''}
              onChange={e => onMedia({ ...media, since: e.target.value ? `${e.target.value}T00:00:00Z` : null })} />
          </label>
        </div>
        <label className="checkbox">
          <input type="checkbox" checked={media.includeVideos} onChange={e => onMedia({ ...media, includeVideos: e.target.checked })} /> Videos too
        </label>
        <label className="checkbox">
          <input type="checkbox" checked={media.includeScreenshots} onChange={e => onMedia({ ...media, includeScreenshots: e.target.checked })} /> Screenshots too
        </label>
      </>}
      {kind === 'Calendars' && (
        <div className="form-row media-filters">
          <label>
            Events since
            <select value={collections.pastDays === null ? 'all' : String(collections.pastDays)}
              onChange={e => onCollections({ ...collections, pastDays: e.target.value === 'all' ? null : Number(e.target.value) })}>
              {!pastKnown && <option value={String(collections.pastDays)}>{describePast(collections.pastDays)}</option>}
              {PAST.map(p => <option key={p.label} value={p.days === null ? 'all' : String(p.days)}>{p.label}</option>)}
            </select>
          </label>
        </div>
      )}
    </fieldset>
  )
}

interface Item { id: string; name: string; title?: string; color?: string | null; details?: string; side?: ReactNode }

interface Listing { live: boolean; reportedAt: string | null; message: string | null; items: Item[] }

/** The device's list as rows to tick, normalised for every kind. */
async function listFor(kind: Kind, deviceId: string): Promise<Listing> {
  if (kind === 'Photos') {
    const a = await getDeviceAlbums(deviceId)
    return {
      ...a, items: a.albums.map(x => ({
        id: x.id, name: x.name, title: x.path ?? undefined,
        side: countText(x.photos, x.videos).split(', ').map((part, i) => <Fragment key={part}>{i > 0 && ', '}<span>{part}</span></Fragment>),
      })),
    }
  }
  const l = await getDeviceCollections(deviceId, kind)
  const contacts = kind === 'Contacts'
  return {
    ...l, items: l.collections.map(c => ({
      id: c.id, name: c.name, color: c.color,
      title: c.readOnly ? (contacts ? 'Backed up; a restore cannot add to it' : 'Read-only: backed up, not restored into') : undefined,
      details: [c.account, plural(c.count, contacts ? 'contact' : 'event'), c.readOnly ? 'read-only' : null].filter(Boolean).join(' · '),
    })),
  }
}

/** The list in a dialog of its own over the form: ticks change a draft, Done hands it back. */
function ChosenDialog({ kind, deviceId, deviceName, waking, chosen, onDone, onClose }: {
  kind: Kind; deviceId: string; deviceName: string; waking: boolean; chosen: CollectionRef[]
  onDone: (list: CollectionRef[]) => void; onClose: () => void
}) {
  const [draft, setDraft] = useState(chosen)
  return (
    <Dialog title={`Choose ${WORDS[kind].many} on ${deviceName}`} picker onSubmit={() => onDone(draft)} onClose={onClose}
      actions={<button type="submit">Done</button>}>
      <ChosenList kind={kind} deviceId={deviceId} deviceName={deviceName} waking={waking} chosen={draft} onChange={setDraft} />
    </Dialog>
  )
}

/** The albums, accounts or calendars to tick; fetched when shown (a request may wake a phone). */
function ChosenList({ kind, deviceId, deviceName, waking, chosen, onChange }: {
  kind: Kind; deviceId: string; deviceName: string; waking: boolean; chosen: CollectionRef[]; onChange: (list: CollectionRef[]) => void
}) {
  const words = WORDS[kind]
  const list = useResource(() => listFor(kind, deviceId), [], `The ${words.many} could not be listed.`)
  const refresh = useAction()
  const loading = refresh.busy || (list.data === null && !list.error)
  const listed = list.data?.items ?? []
  const missing = chosen.filter(c => !listed.some(l => l.id === c.id))

  const toggle = (id: string, name: string, on: boolean) =>
    onChange(on ? [...chosen.filter(c => c.id !== id), { id, name }] : chosen.filter(c => c.id !== id))

  const row = (item: Item, checked: boolean) => (
    <li key={item.id}>
      <label className="checkbox" title={item.title}>
        <input type="checkbox" checked={checked} onChange={e => toggle(item.id, item.name, e.target.checked)} />
        {item.color && <span className="calendar-dot" style={{ background: item.color }} aria-hidden="true" />}
        <span className="album-name">
          {item.name || item.id}
          {item.details && <span className="collection-details">{item.details}</span>}
        </span>
        {item.side && <span className="hint album-counts">{item.side}</span>}
      </label>
    </li>
  )

  return (
    <div className="picker-body" aria-label={`${words.many} on ${deviceName}`}>
      {loading && <Loading>{waking ? wakingText(deviceName) : `Asking ${deviceName} for its ${words.many}…`}</Loading>}
      <ErrorMessage error={list.error} />
      {list.data && (
        <>
          <div className="album-head">
            {list.data.live
              ? <StatusPill tone="success">Live from {deviceName}</StatusPill>
              : <StatusPill title={list.data.reportedAt ? formatDate(list.data.reportedAt) : undefined}>
                  {list.data.reportedAt ? `Reported ${relativeTime(list.data.reportedAt)}` : 'No list yet'}
                </StatusPill>}
            <button type="button" className="secondary small" onClick={() => void refresh.run(list.reload)} disabled={loading}>Refresh</button>
          </div>
          {list.data.message && <p className="hint">{list.data.message}</p>}
          {listed.length === 0 && missing.length === 0 && (
            <p className="hint">Nothing to show. Back up {words.all.toLowerCase()}, or open ASync on {deviceName} and refresh.</p>
          )}
          <ul className="scroll-list">
            {listed.map(item => row(item, chosen.some(c => c.id === item.id)))}
            {missing.map(c => row({ id: c.id, name: c.name, title: 'Chosen before; the device does not list it now (renamed, emptied or removed)', side: 'not on the list now' }, true))}
          </ul>
          {chosen.length === 0 && <p className="hint">Tick at least one {words.one}.</p>}
        </>
      )}
    </div>
  )
}
