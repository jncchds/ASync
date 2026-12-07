import type {
  CollectionCounts, CollectionSelection, DevicePlatform, FolderKind, MediaSelection, SyncMode,
} from '../api'
import { plural } from './format'

export const MODES: { mode: SyncMode; label: string; blurb: string }[] = [
  { mode: 'Backup', label: 'Backup', blurb: 'Snapshots you can go back to, with retention rules' },
  { mode: 'TwoWay', label: 'Two-way sync', blurb: 'Changes flow both ways; clashing edits keep both copies' },
  { mode: 'Mirror', label: 'Mirror', blurb: 'One-way copy; each device uploads or downloads' },
]

export const modeLabel = (m: SyncMode) => MODES.find(x => x.mode === m)?.label ?? m

export const KINDS: { kind: FolderKind; label: string }[] = [
  { kind: 'Files', label: 'Files' },
  { kind: 'Photos', label: 'Photos & videos' },
  { kind: 'Contacts', label: 'Contacts' },
  { kind: 'Calendars', label: 'Calendars' },
]

export const kindLabel = (k: FolderKind) => KINDS.find(x => x.kind === k)?.label ?? k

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
