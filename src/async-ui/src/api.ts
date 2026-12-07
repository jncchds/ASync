import axios from 'axios'

const api = axios.create({ baseURL: '/api' })

// ── Session ───────────────────────────────────────────────────────────────────
// Sign-in uses a short-lived JWT access token kept only in memory (never in storage), sent as
// `Authorization: Bearer`. It is renewed with POST /auth/refresh, which reads an httpOnly cookie the
// browser sends only to /api/auth — so a reload or a new tab signs in silently while that cookie lives.

export interface AppUser {
  id: number
  username: string
  displayName: string
  isAdmin: boolean
  /** False for accounts that only sign in with single sign-on. */
  hasPassword: boolean
}

export interface Session {
  user: AppUser
  accessToken: string
  accessTokenExpiresAt: string
  /** Deployment problems only an admin can fix (empty for everyone else). */
  serverWarnings: string[]
}

let accessToken: string | null = null
let accessTokenExpiresAt = 0
let refreshInFlight: Promise<Session | null> | null = null
const sessionListeners = new Set<(session: Session | null) => void>()

function applySession(session: Session | null) {
  accessToken = session?.accessToken ?? null
  accessTokenExpiresAt = session ? Date.parse(session.accessTokenExpiresAt) : 0
  sessionListeners.forEach(l => l(session))
}

/** Notified on every sign-in, refresh and sign-out (null = signed out). Returns an unsubscribe. */
export function onSessionChange(listener: (session: Session | null) => void): () => void {
  sessionListeners.add(listener)
  return () => { sessionListeners.delete(listener) }
}

/** Renews the access token from the refresh cookie; concurrent callers share one request. */
export function refreshSession(): Promise<Session | null> {
  refreshInFlight ??= axios.post<Session>('/api/auth/refresh')
    .then(r => { applySession(r.data); return r.data })
    .catch(err => {
      // Only a rejected cookie ends the session; a network error leaves it for the next attempt.
      if (axios.isAxiosError(err) && err.response?.status === 401) applySession(null)
      return null
    })
    .finally(() => { refreshInFlight = null })
  return refreshInFlight
}

/** A usable access token (refreshed first when it expires within a minute), or null when signed out. */
export async function getAccessToken(): Promise<string | null> {
  if (accessToken && accessTokenExpiresAt - Date.now() > 60_000) return accessToken
  return (await refreshSession())?.accessToken ?? null
}

/** Endpoints that work without an access token; a 401 there means "wrong password", not "session expired". */
const PUBLIC_AUTH_ENDPOINTS = new Set(['/auth/setup', '/auth/login', '/auth/register', '/auth/logout', '/auth/refresh'])

api.interceptors.request.use(async config => {
  if (!PUBLIC_AUTH_ENDPOINTS.has(config.url ?? '')) {
    const token = await getAccessToken()
    if (token) config.headers.Authorization = `Bearer ${token}`
  }
  return config
})

// A 401 outside the auth endpoints means the access token was rejected (e.g. the server's signing key
// changed): refresh once and retry; if that fails too, the session is over and listeners see null.
api.interceptors.response.use(undefined, async error => {
  const config = axios.isAxiosError(error) ? error.config as (typeof error.config & { _retried?: boolean }) : undefined
  if (axios.isAxiosError(error) && error.response?.status === 401 && config && !config._retried && !PUBLIC_AUTH_ENDPOINTS.has(config.url ?? '')) {
    config._retried = true
    accessToken = null
    if (await refreshSession()) return api.request(config)
  }
  return Promise.reject(error)
})

/** The server's `{ message }` for a failed request, or a fallback. */
export function errorMessage(err: unknown, fallback = 'Something went wrong.'): string {
  if (axios.isAxiosError(err)) {
    const msg = (err.response?.data as { message?: string } | undefined)?.message
    if (msg) return msg
    if (err.response?.status === 429) return 'Too many attempts. Wait a minute and try again.'
  }
  return fallback
}

// ── Auth ──────────────────────────────────────────────────────────────────────

export interface AuthSetup {
  needsSetup: boolean
  oidc: { enabled: boolean; displayName: string }
}

export const authSetup = () => api.get<AuthSetup>('/auth/setup').then(r => r.data)

export const authLogin = (username: string, password: string) =>
  api.post<Session>('/auth/login', { username, password }).then(r => { applySession(r.data); return r.data })

export const authRegister = (username: string, password: string) =>
  api.post<Session>('/auth/register', { username, password }).then(r => { applySession(r.data); return r.data })

export async function authLogout() {
  try { await api.post('/auth/logout') } finally { applySession(null) }
}

/** Full-page navigation: the identity provider's sign-in page cannot be reached with XHR. */
export const OIDC_LOGIN_URL = '/api/auth/oidc/login'

// ── Devices ───────────────────────────────────────────────────────────────────

export type DevicePlatform = 'Unknown' | 'Windows' | 'Linux' | 'MacOS' | 'IOS' | 'Android' | 'Cli'

export interface Device {
  id: string
  name: string
  platform: DevicePlatform
  appVersion: string | null
  createdAt: string
  lastSeenAt: string | null
  revokedAt: string | null
  /** Where the server can wake it (UnifiedPush, APNs); null = it relies on its own schedule. */
  push: DevicePush | null
  /** Whether the web UI can browse its folders now, and if not, why (null: an older server). */
  browse?: BrowseAvailability | null
  /** May create folders of yours and add itself to them from its app (task 18); switched here. */
  mayAddFolders?: boolean
  /** A reinstall folded into the earlier device it reclaimed (that device's id). */
  replacedById?: string | null
}

// ── Browsing a device's folders (the folder form's picker) ──────────────────

export type BrowseAvailability = 'Available' | 'Offline' | 'Wakeable' | 'TurnedOff' | 'NoAllFilesAccess' | 'Unsupported' | 'Revoked'

export const BROWSE_LABELS: Record<BrowseAvailability, string> = {
  Available: 'Online · browsable',
  Offline: 'Offline',
  Wakeable: 'Asleep · wakes to browse',
  TurnedOff: 'Online · browsing off',
  NoAllFilesAccess: 'Online · needs All files access',
  Unsupported: 'Online · update to browse',
  Revoked: 'Removed',
}

export const BROWSE_HINTS: Record<BrowseAvailability, string> = {
  Available: 'Its folders can be browsed when you attach it to a folder.',
  Offline: 'Browsing needs the device online, with its app or agent running.',
  Wakeable: 'Offline for now: Browse… wakes it through UnifiedPush and waits up to 30 seconds for it.',
  TurnedOff: 'Allow browsing folders from the web in the device\'s settings (async-cli browsing --on).',
  NoAllFilesAccess: 'Choose the folder in the app, or turn on All files access on the phone.',
  Unsupported: 'Its app or agent is too old to be browsed: update it.',
  Revoked: 'Removed from your account.',
}

export interface BrowseEntry {
  name: string
  kind: 'Directory' | 'File' | 'Symlink'
  /** Directories: the full path on the device. */
  path: string | null
  size: number | null
  linkTarget: string | null
  unreadable: boolean
  hidden: boolean
}

export interface BrowsePlace {
  label: string
  path: string
  kind: 'Home' | 'Desktop' | 'Documents' | 'Downloads' | 'Pictures' | 'Music' | 'Videos' | 'Drive' | 'Volume' | 'Storage' | 'Root'
  /** A phone's SD card or USB drive (absent from older devices). */
  removable?: boolean
}

export interface BrowseListing {
  path: string
  parent: string | null
  crumbs: { label: string; path: string }[]
  entries: BrowseEntry[]
  /** Entries left out after the limit. */
  more: number
  places: BrowsePlace[]
  separator: string
}

/** Lists a directory of an online device (its home without a path); the device answers within 10 seconds. */
export const browseDevice = (id: string, path?: string, files = true) =>
  api.get<BrowseListing>(`/devices/${id}/browse`, { params: { path: path || undefined, files } }).then(r => r.data)

// ── Folder presets (task 27) ──────────────────────────────────────────────────

/** Where a preset's folder starts on the device. */
export type PresetRoot = 'Home' | 'InternalStorage' | 'RemovableStorage'

/** A ready-made device folder: where it starts (a root plus a "/"-separated subfolder) and what the device ignores there. */
export interface FolderPreset {
  id: string
  name: string
  description: string
  platforms: DevicePlatform[]
  root: PresetRoot
  subPath: string
  excludes: string[]
}

/** The presets for a device's system (all of them for Unknown and Cli: the system is not known). */
export const getFolderPresets = (platform?: DevicePlatform) =>
  api.get<FolderPreset[]>('/devices/presets', { params: { platform } }).then(r => r.data)

/** Creates a folder on the device and lists it. */
export const browseDeviceMkdir = (id: string, path: string, name: string) =>
  api.post<BrowseListing>(`/devices/${id}/browse/mkdir`, { path, name }).then(r => r.data)

/** A device's push registration: only the endpoint's host (the full address can wake the device); for APNs "APNs" or "APNs sandbox". */
export interface DevicePush {
  type: 'UnifiedPush' | 'Apns'
  host: string
  registeredAt: string
  lastWakeAt: string | null
  lastWakeOk: boolean | null
  lastWakeError: string | null
  /** The server sends wake-ups of this type (UnifiedPush: Push__Mode is not None; APNs: Push__Mode=Direct with an APNs key). */
  enabled: boolean
}

/** Sends a test wake-up to the device now; it syncs when it gets it. */
export const testDevicePush = (id: string) => api.post<Device>(`/devices/${id}/push/test`).then(r => r.data)

export interface Enrollment {
  id: number
  label: string | null
  reusable: boolean
  usedCount: number
  createdAt: string
  expiresAt: string
}

export interface EnrollmentCreated {
  id: number
  code: string
  pairUri: string
  expiresAt: string
  reusable: boolean
}

export interface PendingDevice {
  userCode: string
  name: string
  platform: DevicePlatform
  expiresAt: string
}

export const getDevices = () => api.get<Device[]>('/devices').then(r => r.data)
export const renameDevice = (id: string, name: string) => api.patch<Device>(`/devices/${id}`, { name }).then(r => r.data)
export const setDeviceMayAddFolders = (id: string, mayAddFolders: boolean) =>
  api.patch<Device>(`/devices/${id}`, { mayAddFolders }).then(r => r.data)
export const revokeDevice = (id: string) => api.delete(`/devices/${id}`)
/** Device {id}, a reinstall of the app, takes the place of an earlier device (same system): its folders, snapshots and settings. */
export const reclaimDevice = (id: string, earlierId: string) =>
  api.post<Device>(`/devices/${id}/reclaim`, { deviceId: earlierId }).then(r => r.data)

export const getEnrollments = () => api.get<Enrollment[]>('/devices/enrollments').then(r => r.data)
export const createEnrollment = (req: { reusable: boolean; validMinutes?: number; label?: string }) =>
  api.post<EnrollmentCreated>('/devices/enrollments', req).then(r => r.data)
export const revokeEnrollment = (id: number) => api.delete(`/devices/enrollments/${id}`)

export const getPendingDevice = (userCode: string) =>
  api.get<PendingDevice>(`/devices/approvals/${encodeURIComponent(userCode)}`).then(r => r.data)
export const decideDevice = (userCode: string, approve: boolean) => api.post('/devices/approvals', { userCode, approve })

// ── Admin: users ──────────────────────────────────────────────────────────────

export interface AdminUser {
  id: number
  username: string
  displayName: string
  isAdmin: boolean
  hasPassword: boolean
  hasOidc: boolean
  createdAt: string
  /** The most they may store over all their folders (null = no limit), and what they use (last count + uploads since). */
  quotaBytes: number | null
  usedBytes: number
}

export const getUsers = () => api.get<AdminUser[]>('/users').then(r => r.data)
export const createUser = (username: string, password: string, isAdmin: boolean) =>
  api.post<AdminUser>('/users', { username, password, isAdmin }).then(r => r.data)
export const setUserPassword = (id: number, newPassword: string) => api.put(`/users/${id}/password`, { newPassword })
export const setUserRole = (id: number, isAdmin: boolean) => api.put<AdminUser>(`/users/${id}/role`, { isAdmin }).then(r => r.data)
export const setUserQuota = (id: number, quotaBytes: number | null) => api.put<AdminUser>(`/users/${id}/quota`, { quotaBytes }).then(r => r.data)

/** What deleting a user removes, for the confirmation. */
export interface UserDeletionPreview {
  id: number
  username: string
  devices: number
  sessions: number
  enrollmentCodes: number
  alertChannels: number
  openIncidents: number
  folders: string[]
  storageBackends: string[]
  foldersOnSharedStorage: number
}

export const getUserDeletionPreview = (id: number) => api.get<UserDeletionPreview>(`/users/${id}/deletion`).then(r => r.data)
/** With `purge`, `confirm` must be the username; the answer lists the purges started for their folders. */
export const deleteUser = (id: number, purge: boolean, confirm?: string) =>
  api.delete<{ purges: PurgeJob[] }>(`/users/${id}`, { params: purge ? { purge: true, confirm } : {} }).then(r => r.data)

// ── Own account ───────────────────────────────────────────────────────────────

/** Signs out every other browser session; this one stays (the server sets a new refresh cookie). */
export const changeOwnPassword = (currentPassword: string, newPassword: string) =>
  api.post('/auth/password', { currentPassword, newPassword })

// ── Purges of deleted folders' stored data ────────────────────────────────────

export type PurgeStatus = 'Pending' | 'Waiting' | 'Running' | 'Done' | 'Failed'

export interface PurgeJob {
  id: string
  folderId: number
  folderName: string
  ownerName: string | null
  status: PurgeStatus
  filesDeleted: number
  bytesDeleted: number
  filesLeft: number
  message: string | null
  createdAt: string
  startedAt: string | null
  finishedAt: string | null
}

export const getPurges = () => api.get<PurgeJob[]>('/purges').then(r => r.data)
export const isPurgeFinished = (j: PurgeJob) => j.status === 'Done' || j.status === 'Failed'

// ── Storage back-ends ─────────────────────────────────────────────────────────

export type StorageType = 'Local' | 'S3' | 'WebDav' | 'Sftp' | 'Smb'

/** Connection settings; `type` selects the shape. Secrets come back as null (see `secretsSet`). */
export type StorageSettings = { type: StorageType } & Record<string, string | number | boolean | null | undefined>

export interface StorageBackend {
  id: number
  name: string
  type: StorageType
  settings: StorageSettings
  secretsSet: string[]
  description: string
  shared: boolean
  canEdit: boolean
  createdAt: string
  lastCheckedAt: string | null
  lastCheckOk: boolean | null
  lastCheckError: string | null
  /** Failed connection tests in a row (the server tests every back-end hourly, and sooner after a failure). */
  checkFailures: number
  /** Shared back-ends: how much each user may keep there (null = no limit of its own). */
  userQuotaBytes: number | null
  /** What your folders use on it; `totalUsedBytes`: everyone's (admins only). */
  usedBytes: number
  totalUsedBytes: number | null
}

export interface StorageOptions { localRoots: string[]; canCreateLocal: boolean; canCreateShared: boolean }

export interface StorageTestResult { ok: boolean; error: string | null; latencyMs: number | null; hostKeyFingerprint: string | null }

export interface SaveStorageBackend { name: string; settings: StorageSettings; shared: boolean }

export const getStorageBackends = () => api.get<StorageBackend[]>('/storage-backends').then(r => r.data)
export const getStorageOptions = () => api.get<StorageOptions>('/storage-backends/options').then(r => r.data)
export const createStorageBackend = (req: SaveStorageBackend) => api.post<StorageBackend>('/storage-backends', req).then(r => r.data)
export const updateStorageBackend = (id: number, req: SaveStorageBackend) => api.put<StorageBackend>(`/storage-backends/${id}`, req).then(r => r.data)
export const deleteStorageBackend = (id: number) => api.delete(`/storage-backends/${id}`)
export const testStorageSettings = (settings: StorageSettings, backendId?: number) =>
  api.post<StorageTestResult>('/storage-backends/test', { settings, backendId }).then(r => r.data)
export const testStorageBackend = (id: number) => api.post<StorageTestResult>(`/storage-backends/${id}/test`).then(r => r.data)
export const setStorageQuota = (id: number, quotaBytes: number | null) =>
  api.put<StorageBackend>(`/storage-backends/${id}/quota`, { quotaBytes }).then(r => r.data)

// ── Folders ───────────────────────────────────────────────────────────────────

export type SyncMode = 'Backup' | 'Mirror' | 'TwoWay'
export type FolderEncryption = 'Transport' | 'EndToEnd'
export type FolderKind = 'Files' | 'Photos' | 'Contacts' | 'Calendars'
export type MirrorDirection = 'Upload' | 'Download'

/** Which snapshots a Backup folder keeps. All zero/null = keep everything. */
export interface Retention {
  last: number
  hourly: number
  daily: number
  weekly: number
  monthly: number
  yearly: number
  withinHours: number | null
}

export interface FolderDevice {
  deviceId: string
  deviceName: string
  platform: DevicePlatform
  localPath: string
  direction: MirrorDirection | null
  paused: boolean
  lastSyncAt: string | null
  lastSyncOk: boolean | null
  lastSyncMessage: string | null
  /** When the device may run the folder by itself (null from an older server = none). */
  conditions: RunConditions | null
  /** Photos folders: which photos and videos the device backs up (its local path is then empty). */
  media?: MediaSelection | null
  /** Photos folders: what the device's last backup holds. */
  mediaCounts?: MediaCounts | null
  /** Contacts and Calendars folders: which accounts or calendars the device backs up, and what its last backup holds. */
  collections?: CollectionSelection | null
  collectionCounts?: CollectionCounts | null
  /** Local changes on the device wait for the folder's quiet period: when they will sync (live, while the device is online). */
  changesWaitingUntil?: string | null
  /** What this device ignores besides the folder's excludes (null from an older server). */
  excludes?: string[] | null
}

// ── Photos and videos (task 19) ───────────────────────────────────────────────

export interface MediaAlbumRef { id: string; name: string }

/** All photos and videos, or chosen albums; plus filters. */
export interface MediaSelection {
  all: boolean
  albums: MediaAlbumRef[] | null
  /** ISO date (UTC): only what was taken on or after it. */
  since: string | null
  includeVideos: boolean
  includeScreenshots: boolean
}

export const EVERYTHING: MediaSelection = { all: true, albums: [], since: null, includeVideos: true, includeScreenshots: true }

export interface MediaCounts { photos: number; videos: number; bytes: number }

export type MediaAccess = 'Full' | 'Partial' | 'None' | 'Unsupported'

export interface MediaAlbum { id: string; name: string; photos: number; videos: number; path: string | null }

/** A device's albums: live from the device, or the list it reported last (live false, with why). */
export interface DeviceAlbums {
  live: boolean
  albums: MediaAlbum[]
  access: MediaAccess | null
  reportedAt: string | null
  message: string | null
  photos: number
  videos: number
}

export const getDeviceAlbums = (id: string) => api.get<DeviceAlbums>(`/devices/${id}/albums`).then(r => r.data)

// ── Contacts and calendars (task 20) ──────────────────────────────────────────

export interface CollectionRef { id: string; name: string }

/** Every account / calendar, or chosen ones; calendars also how far back (pastDays null = all events). */
export interface CollectionSelection {
  all: boolean
  collections: CollectionRef[] | null
  pastDays: number | null
}

export const DEFAULT_PAST_DAYS = 730

export const ALL_COLLECTIONS: CollectionSelection = { all: true, collections: [], pastDays: DEFAULT_PAST_DAYS }

export interface CollectionCounts { items: number; collections: number; bytes: number }

/** A contact account (account = its type, "Google") or a calendar (account = its account, color #rrggbb). */
export interface Collection { id: string; name: string; count: number; account: string | null; color: string | null; readOnly: boolean }

export interface DeviceCollections {
  live: boolean
  collections: Collection[]
  access: MediaAccess | null
  reportedAt: string | null
  message: string | null
  items: number
}

export const getDeviceCollections = (id: string, kind: 'Contacts' | 'Calendars') =>
  api.get<DeviceCollections>(`/devices/${id}/collections`, { params: { kind } }).then(r => r.data)

/** "events of the last 2 years" (as the server's DescribePast). */
export function describePast(days: number | null): string {
  if (days === null) return 'all events'
  const unit = (n: number, one: string) => n === 1 ? one : `${n} ${one}s`
  if (days % 365 === 0) return `events of the last ${unit(days / 365, 'year')}`
  if (days % 30 === 0) return `events of the last ${unit(days / 30, 'month')}`
  return `events of the last ${days} days`
}

/** "All contacts", "2 calendars: Work, Family · events of the last 2 years" (as the server's Describe). */
export function describeCollections(kind: FolderKind, s: CollectionSelection): string {
  const list = s.collections ?? []
  const noun = kind === 'Contacts' ? 'account' : 'calendar'
  const what = s.all ? (kind === 'Contacts' ? 'All contacts' : 'All calendars')
    : `${list.length} ${noun}${list.length === 1 ? '' : 's'}: ${list.map(c => c.name).join(', ')}`
  return kind === 'Calendars' ? `${what} · ${describePast(s.pastDays)}` : what
}

/** "312 contacts in 2 accounts", "1,840 events in 3 calendars". */
export function collectionCountText(kind: FolderKind, c: CollectionCounts): string {
  const n = (v: number, one: string) => `${v.toLocaleString()} ${one}${v === 1 ? '' : 's'}`
  return kind === 'Contacts' ? `${n(c.items, 'contact')} in ${n(c.collections, 'account')}` : `${n(c.items, 'event')} in ${n(c.collections, 'calendar')}`
}

/** "All photos and videos", "2 albums: Camera, Holidays · since 2024-01-01 · no screenshots" (as the server's Describe). */
export function describeMedia(m: MediaSelection): string {
  const albums = m.albums ?? []
  const parts = [m.all ? (m.includeVideos ? 'All photos and videos' : 'All photos')
    : `${albums.length} album${albums.length === 1 ? '' : 's'}: ${albums.map(a => a.name).join(', ')}`]
  if (!m.all && !m.includeVideos) parts.push('no videos')
  if (m.since) parts.push(`since ${m.since.slice(0, 10)}`)
  if (!m.includeScreenshots) parts.push('no screenshots')
  return parts.join(' · ')
}

/** Automatic runs wait for these; "Sync now" on the device ignores them. */
export interface RunConditions {
  unmeteredOnly: boolean
  chargingOnly: boolean
  batteryNotLow: boolean
}

export interface Folder {
  id: number
  name: string
  mode: SyncMode
  encryption: FolderEncryption
  kind: FolderKind
  storageBackendId: number
  storageBackendName: string
  rootPath: string
  intervalMinutes: number
  excludes: string[]
  retention: Retention
  versionsKeepDays: number
  trashKeepDays: number
  /** Grows with every change; edits send it back so concurrent edits are detected (409). */
  revision: number
  /** False for an end-to-end folder until a device has set up its repository. */
  repositoryReady: boolean
  devices: FolderDevice[]
  createdAt: string
  /** Backup folders: days between prunes and between integrity checks (0 = never), and how much data a check reads back. */
  pruneIntervalDays: number
  checkIntervalDays: number
  checkReadDataPercent: number
  lastPrune: MaintenanceStatus | null
  lastCheck: MaintenanceStatus | null
  /** Standard-encryption Backup folders: when the current recovery key was made (null = none yet). */
  recoveryKeyCreatedAt: string | null
  /** Only in the answer that created the folder: its recovery key, shown once. */
  recoveryKey?: string | null
  /** What it takes on its storage, as last counted (null = not counted yet). */
  usage: FolderUsage | null
  /** Set when a device created it from its app: that device's name then (null = made here). */
  addedFromDevice?: string | null
  /** TwoWay and Mirror (uploading devices): a run starts once no file changed for this long, at most the cap after the first change. */
  changeDelaySeconds: number
  changeMaxDelaySeconds: number
  /** Devices that follow recorded changes still read the whole folder (and list the whole storage) this often. */
  fullRescanHours: number
}

/**
 * A folder's size on its storage from the last usage scan, plus uploads accepted since (`pendingBytes`). Plain folders:
 * `historyBytes` of it is versions, trash and unfinished uploads. Standard-encryption Backup folders: `dataBytes` is the
 * deduplicated content, `snapshots` how many there are.
 */
export interface FolderUsage {
  folderId: number
  bytes: number
  files: number
  historyBytes: number | null
  dataBytes: number | null
  snapshots: number | null
  pendingBytes: number
  scannedAt: string | null
  scanError: string | null
}

export type QuotaState = 'Ok' | 'Warning' | 'Over'

export interface QuotaStatus {
  usedBytes: number
  quotaBytes: number | null
  percent: number | null
  state: QuotaState
}

export interface BackendUsage {
  storageBackendId: number
  name: string
  shared: boolean
  folders: number
  quota: QuotaStatus
  totalUsedBytes: number | null
}

export interface Usage {
  total: QuotaStatus
  backends: BackendUsage[]
  folders: FolderUsage[]
  /** The oldest folder count (null when a folder was never counted). */
  lastScanAt: string | null
  nextScanAt: string | null
  scanQueued: boolean
  warnPercent: number
  scanIntervalHours: number
}

export const getUsage = () => api.get<Usage>('/usage').then(r => r.data)
/** Counts your folders again now (admins: everyone's with `all`); `usage.changed` follows when done. */
export const requestUsageScan = (all = false) => api.post(`/usage/scan${all ? '?all=true' : ''}`)

/** A new recovery key, shown once, and where the repository is on the folder's storage (for an offline restore). */
export interface RecoveryKey {
  recoveryKey: string
  createdAt: string
  storagePath: string
}

/** The last prune or check of a Backup folder; `by` is "server" or a device's name. */
export interface MaintenanceStatus {
  at: string
  ok: boolean
  message: string | null
  by: string | null
}

export interface SaveFolder {
  name: string
  mode: SyncMode
  encryption: FolderEncryption
  kind: FolderKind
  storageBackendId: number
  rootPath: string
  intervalMinutes: number
  excludes: string[]
  retention: Retention
  versionsKeepDays: number
  trashKeepDays: number
  pruneIntervalDays: number
  checkIntervalDays: number
  checkReadDataPercent: number
  changeDelaySeconds?: number
  changeMaxDelaySeconds?: number
  fullRescanHours?: number
  expectedRevision?: number
  /** Creating a standard-encryption Backup folder: take over the repository already in the directory. */
  recoveryKey?: string
}

export interface AttachDevice {
  deviceId: string
  localPath: string
  direction: MirrorDirection | null
  paused: boolean
  expectedRevision?: number
  /** Omitted = keep the device's current ones. */
  conditions?: RunConditions
  /** Photos folders: the selection instead of a local path. */
  media?: MediaSelection
  /** Contacts and Calendars folders: the selection instead of a local path. */
  collections?: CollectionSelection
  /** What this device ignores besides the folder's excludes; omitted = keep them. */
  excludes?: string[]
}

export const getFolders = () => api.get<Folder[]>('/folders').then(r => r.data)
export const createFolder = (req: SaveFolder) => api.post<Folder>('/folders', req).then(r => r.data)
export const updateFolder = (id: number, req: SaveFolder) => api.put<Folder>(`/folders/${id}`, req).then(r => r.data)
/** With `purge`, `confirm` must be the folder's name: the server answers 202 with the job that removes its stored data. */
export const deleteFolder = (id: number, purge = false, confirm?: string) =>
  api.delete<PurgeJob | ''>(`/folders/${id}`, { params: purge ? { purge: true, confirm } : {} }).then(r => r.data || null)
/** Makes a new recovery key (the previous one stops working). Send the password, or `confirm` for single-sign-on accounts. */
export const issueRecoveryKey = (id: number, req: { password?: string; confirm?: boolean }) =>
  api.post<RecoveryKey>(`/folders/${id}/recovery-key`, req).then(r => r.data)
export const attachFolderDevice = (id: number, req: AttachDevice) => api.put<Folder>(`/folders/${id}/devices`, req).then(r => r.data)
/** Sync now for one device of a folder: the server tells it (or wakes it); resolves with what happened, for people. */
export const syncFolderDeviceNow = (id: number, deviceId: string) =>
  api.post<{ message: string }>(`/folders/${id}/devices/${deviceId}/sync`).then(r => r.data.message)
export const detachFolderDevice =(id: number, deviceId: string) => api.delete<Folder>(`/folders/${id}/devices/${deviceId}`).then(r => r.data)

/** True for a 409: someone changed the folder since it was loaded. */
export const isConflict = (err: unknown) => axios.isAxiosError(err) && err.response?.status === 409

// ── Snapshots (Transport-encrypted Backup folders) ────────────────────────────

export interface Snapshot {
  id: string
  time: string
  source: string
  deviceId: string | null
  deviceName: string
  hostname: string | null
  tags: string[]
  filesNew: number
  filesChanged: number
  filesUnmodified: number
  bytesProcessed: number
  bytesAdded: number
  errors: number
}

export type SnapshotNodeType = 'File' | 'Directory' | 'Symlink'

export interface SnapshotNode {
  name: string
  path: string
  type: SnapshotNodeType
  size: number
  modified: string
  linkTarget: string | null
}

export interface SnapshotTree { snapshotId: string; path: string; nodes: SnapshotNode[] }

export const getSnapshots = (folderId: number) => api.get<Snapshot[]>(`/folders/${folderId}/snapshots`).then(r => r.data)
export const getSnapshotTree = (folderId: number, snapshotId: string, path: string) =>
  api.get<SnapshotTree>(`/folders/${folderId}/snapshots/${snapshotId}/tree`, { params: { path } }).then(r => r.data)

/**
 * Starts a browser download of a file (or a directory as a ZIP). The server hands out a link valid for a few
 * minutes, so the browser streams the download to disk instead of it being buffered here.
 */
export async function downloadFromSnapshot(folderId: number, snapshotId: string, path: string, zip: boolean, merge = false) {
  const { data } = await api.post<{ url: string; expiresAt: string }>(`/folders/${folderId}/snapshots/${snapshotId}/download-link`, { path, zip, merge })
  const a = document.createElement('a')
  a.href = data.url
  a.rel = 'noopener'
  document.body.appendChild(a)
  a.click()
  a.remove()
}

// ── Files, versions and trash (Mirror/TwoWay folders, plain layout) ───────────

export interface PlainEntry { name: string; path: string; isDirectory: boolean; size: number; modified: string | null; versions: number }
export interface PlainDirectory { path: string; entries: PlainEntry[] }
export interface PlainVersion { stamp: string; replacedAt: string; size: number; modified: string | null }
export interface PlainFileHistory { path: string; exists: boolean; size: number | null; modified: string | null; versions: PlainVersion[] }
export interface PlainVersionedFile { path: string; versions: number; latestReplacedAt: string; versionsSize: number }
export interface PlainTrashItem { path: string; stamp: string; deletedAt: string; size: number }
export interface PlainTrashGroup { deletedAt: string; items: PlainTrashItem[] }
export interface PlainTrash { groups: PlainTrashGroup[]; files: number; size: number }
export type PlainSource = 'Current' | 'Version' | 'Trash'
export type PlainRestoreConflict = 'Refuse' | 'Rename' | 'Replace'
export interface PlainRestoreItem { source: PlainSource; path: string; stamp: string }
export interface PlainRestoreResult { restoredTo: string[]; warning: string | null }

export const getPlainDirectory = (folderId: number, path: string) =>
  api.get<PlainDirectory>(`/folders/${folderId}/files`, { params: { path } }).then(r => r.data)
export const getPlainHistory = (folderId: number, path: string) =>
  api.get<PlainFileHistory>(`/folders/${folderId}/files/history`, { params: { path } }).then(r => r.data)
export const getPlainVersionedFiles = (folderId: number) =>
  api.get<PlainVersionedFile[]>(`/folders/${folderId}/files/versions`).then(r => r.data)
export const getPlainTrash = (folderId: number) => api.get<PlainTrash>(`/folders/${folderId}/files/trash`).then(r => r.data)
export const emptyPlainTrash = (folderId: number) =>
  api.delete<{ deleted: number }>(`/folders/${folderId}/files/trash`, { params: { confirm: true } }).then(r => r.data)
/** 409 with `conflicts` when a trashed file's path is taken (and `onConflict` is Refuse), or while a device syncs the folder. */
export const restorePlain = (folderId: number, items: PlainRestoreItem[], onConflict: PlainRestoreConflict = 'Refuse') =>
  api.post<PlainRestoreResult>(`/folders/${folderId}/files/restore`, { items, onConflict }).then(r => r.data)
/** The paths in the way when a restore answered 409 because files exist (not when the folder was busy). */
export function restoreConflicts(err: unknown): string[] | null {
  if (!axios.isAxiosError(err) || err.response?.status !== 409) return null
  const conflicts = (err.response.data as { conflicts?: string[] } | undefined)?.conflicts
  return conflicts?.length ? conflicts : null
}

/** Starts a browser download of a current file, a version or a trashed file, or a current directory as a ZIP. */
export async function downloadPlain(folderId: number, source: PlainSource, path: string, stamp?: string, zip = false) {
  const { data } = await api.post<{ url: string; expiresAt: string }>(`/folders/${folderId}/files/download-link`, { source, path, stamp, zip })
  const a = document.createElement('a')
  a.href = data.url
  a.rel = 'noopener'
  document.body.appendChild(a)
  a.click()
  a.remove()
}

// ── Alerts ────────────────────────────────────────────────────────────────────

export type AlertKind = 'Overdue' | 'Failing' | 'CheckFailed' | 'PruneFailed' | 'QuotaWarning' | 'OverQuota' | 'StorageFailing'
export type AlertChannelType = 'Webhook' | 'Ntfy' | 'Email'

export type AlertChannelSettings = { type: AlertChannelType } & Record<string, string | null | undefined>

export interface AlertChannel {
  id: number
  name: string
  type: AlertChannelType
  enabled: boolean
  /** Secrets come back as null; `secretsSet` names the ones that are stored. */
  settings: AlertChannelSettings
  secretsSet: string[]
  description: string
  createdAt: string
  lastSentAt: string | null
  lastOk: boolean | null
  lastError: string | null
}

export interface SaveAlertChannel { name: string; settings: AlertChannelSettings; enabled: boolean }

export interface AlertTestResult { ok: boolean; error: string | null }

export interface AlertDefaults { graceFactor: number; minimumGraceHours: number; failureThreshold: number; reminderHours: number }

/** Null fields use the server's default. */
export interface AlertSettings {
  graceFactor: number | null
  minimumGraceHours: number | null
  failureThreshold: number | null
  reminderHours: number | null
  defaults: AlertDefaults
  emailAvailable: boolean
  pushMode: string
}

export type SaveAlertSettings = Pick<AlertSettings, 'graceFactor' | 'minimumGraceHours' | 'failureThreshold' | 'reminderHours'>

export interface AlertIncident {
  id: number
  kind: AlertKind
  /** Null (and `folderName` empty) for quota and storage problems. */
  folderId: number | null
  folderName: string
  storageBackendId: number | null
  storageBackendName: string | null
  deviceId: string | null
  deviceName: string | null
  detail: string
  openedAt: string
  resolvedAt: string | null
  notifiedAt: string | null
}

export const getAlertSettings = () => api.get<AlertSettings>('/alerts/settings').then(r => r.data)
export const saveAlertSettings = (req: SaveAlertSettings) => api.put<AlertSettings>('/alerts/settings', req).then(r => r.data)
export const getAlertIncidents = (days = 7) => api.get<AlertIncident[]>('/alerts/incidents', { params: { days } }).then(r => r.data)
export const getAlertChannels = () => api.get<AlertChannel[]>('/alerts/channels').then(r => r.data)
export const createAlertChannel = (req: SaveAlertChannel) => api.post<AlertChannel>('/alerts/channels', req).then(r => r.data)
export const updateAlertChannel = (id: number, req: SaveAlertChannel) => api.put<AlertChannel>(`/alerts/channels/${id}`, req).then(r => r.data)
export const deleteAlertChannel = (id: number) => api.delete(`/alerts/channels/${id}`)
export const testAlertSettings = (settings: AlertChannelSettings, channelId?: number) =>
  api.post<AlertTestResult>('/alerts/channels/test', { settings, channelId }).then(r => r.data)
export const testAlertChannel = (id: number) => api.post<AlertTestResult>(`/alerts/channels/${id}/test`).then(r => r.data)
