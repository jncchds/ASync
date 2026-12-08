import type {
  CollectionCounts, CollectionSelection, DevicePlatform, FolderEncryption, FolderKind, MediaSelection, Retention, SyncMode,
} from '../api'
import { plural } from './format'

const MODE_LABELS: Record<SyncMode, string> = { Backup: 'Backup', TwoWay: 'Two-way sync', Mirror: 'Mirror' }
const KIND_LABELS: Record<FolderKind, string> = { Files: 'Files', Photos: 'Photos & videos', Contacts: 'Contacts', Calendars: 'Calendars' }

/** The folder form's one picker: what a folder is (a mode for files, or what a phone backs up). */
export const FOLDER_TYPES: { mode: SyncMode; kind: FolderKind; label: string; blurb: string }[] = [
  { mode: 'Backup', kind: 'Files', label: 'Backup', blurb: 'Snapshots you can go back to' },
  { mode: 'TwoWay', kind: 'Files', label: 'Two-way sync', blurb: 'Changes flow both ways' },
  { mode: 'Mirror', kind: 'Files', label: 'Mirror', blurb: 'One-way copy' },
  { mode: 'Backup', kind: 'Photos', label: 'Photos & videos', blurb: "A phone's photo library" },
  { mode: 'Backup', kind: 'Contacts', label: 'Contacts', blurb: "A phone's contacts" },
  { mode: 'Backup', kind: 'Calendars', label: 'Calendars', blurb: "A phone's calendars" },
]

/** "Backup", "Two-way sync", "Backup · Photos & videos". */
export const folderTypeLabel = (mode: SyncMode, kind: FolderKind) =>
  kind === 'Files' ? MODE_LABELS[mode] : `${MODE_LABELS[mode]} · ${KIND_LABELS[kind]}`

/** How a folder is encrypted, for its pill and dialog subtitles ('' when it is not). */
export const encryptionLabel = (encryption: FolderEncryption) =>
  encryption === 'EndToEnd' ? '🔒 End-to-end' : encryption === 'Transport' ? '🔒 Encrypted' : ''

/** The encryption choices of a new folder: end-to-end only for Backup folders. */
export const ENCRYPTION_CHOICES: { value: FolderEncryption, label: string, hint: string, backupOnly?: boolean }[] = [
  {
    value: 'None', label: 'None: ordinary files on the storage',
    hint: 'Other apps on the storage (Nextcloud, a file manager) see the folder as it is, and files they add are kept. Backups keep snapshots in .async/.',
  },
  {
    value: 'Transport', label: "Encrypted with the server's key",
    hint: 'Names and contents are encrypted on the storage; this server can still show and restore files. You get a recovery key, shown once: keep it safe.',
  },
  {
    value: 'EndToEnd', label: 'End-to-end: only your devices can read it', backupOnly: true,
    hint: 'Set it up afterwards on one of its devices. Keep the passphrase and recovery key safe: without them nobody can restore these backups.',
  },
]

/** The snapshots a Backup folder keeps: three presets, or Custom (the seven numbers). */
export const RETENTION_PRESETS: { id: string; label: string; retention: Retention }[] = [
  { id: 'default', label: 'Default: all of the last day, 7 daily, 4 weekly, 12 monthly',
    retention: { withinHours: 24, last: 0, hourly: 0, daily: 7, weekly: 4, monthly: 12, yearly: 0 } },
  { id: 'more', label: 'Keep more: all of the last 2 days, 30 daily, 12 weekly, 24 monthly, 5 yearly',
    retention: { withinHours: 48, last: 0, hourly: 0, daily: 30, weekly: 12, monthly: 24, yearly: 5 } },
  { id: 'less', label: 'Keep less: all of the last day, 7 daily, 4 weekly',
    retention: { withinHours: 24, last: 0, hourly: 0, daily: 7, weekly: 4, monthly: 0, yearly: 0 } },
]

/** The preset these rules match, or null (Custom). */
export const retentionPreset = (r: Retention) => RETENTION_PRESETS.find(p =>
  (Object.keys(p.retention) as (keyof Retention)[]).every(k => (r[k] ?? null) === p.retention[k]))?.id ?? null

/** Devices with a photo library ASync can back up (the server refuses the others for Photos folders). */
export const hasPhotoLibrary = (d: { platform: DevicePlatform }) => d.platform === 'Android' || d.platform === 'IOS'

/** "12 photos, 3 videos". */
export function countText(photos: number, videos: number): string {
  const p = plural(photos, 'photo')
  return videos > 0 ? `${p}, ${plural(videos, 'video')}` : p
}

/** The cap for a quiet period, as the server's ChangeDelayDefaults.CapFor: four times it, at least 10 minutes, at most a day. */
export const changeCapFor = (quiet: number) => Math.min(86400, Math.max(600, quiet * 4))

/** 5 → "5 s", 300 → "5 min", 5400 → "1.5 h". */
export const formatWait = (seconds: number) =>
  seconds < 60 ? `${seconds} s` : seconds < 3600 ? `${Math.round(seconds / 60)} min` : `${+(seconds / 3600).toFixed(1)} h`

// ── What a phone backs up (Photos, Contacts and Calendars folders) ──────────

export const EVERYTHING: MediaSelection = { all: true, albums: [], since: null, includeVideos: true, includeScreenshots: true }

export const DEFAULT_PAST_DAYS = 730

export const ALL_COLLECTIONS: CollectionSelection = { all: true, collections: [], pastDays: DEFAULT_PAST_DAYS }

/** "events of the last 2 years" (as the server's DescribePast). */
export function describePast(days: number | null): string {
  if (days === null) return 'all events'
  const unit = (n: number, one: string) => n === 1 ? one : plural(n, one)
  if (days % 365 === 0) return `events of the last ${unit(days / 365, 'year')}`
  if (days % 30 === 0) return `events of the last ${unit(days / 30, 'month')}`
  return `events of the last ${days} days`
}

/** "All contacts", "2 calendars: Work, Family · events of the last 2 years" (as the server's Describe). */
export function describeCollections(kind: FolderKind, s: CollectionSelection): string {
  const list = s.collections ?? []
  const what = s.all ? (kind === 'Contacts' ? 'All contacts' : 'All calendars')
    : `${plural(list.length, kind === 'Contacts' ? 'account' : 'calendar')}: ${list.map(c => c.name).join(', ')}`
  return kind === 'Calendars' ? `${what} · ${describePast(s.pastDays)}` : what
}

/** "312 contacts in 2 accounts", "1,840 events in 3 calendars". */
export const collectionCountText = (kind: FolderKind, c: CollectionCounts) => kind === 'Contacts'
  ? `${plural(c.items, 'contact')} in ${plural(c.collections, 'account')}`
  : `${plural(c.items, 'event')} in ${plural(c.collections, 'calendar')}`

/** "All photos and videos", "2 albums: Camera, Holidays · since 2024-01-01 · no screenshots" (as the server's Describe). */
export function describeMedia(m: MediaSelection): string {
  const albums = m.albums ?? []
  const parts = [m.all ? (m.includeVideos ? 'All photos and videos' : 'All photos')
    : `${plural(albums.length, 'album')}: ${albums.map(a => a.name).join(', ')}`]
  if (!m.all && !m.includeVideos) parts.push('no videos')
  if (m.since) parts.push(`since ${m.since.slice(0, 10)}`)
  if (!m.includeScreenshots) parts.push('no screenshots')
  return parts.join(' · ')
}
