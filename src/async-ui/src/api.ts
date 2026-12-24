import axios from 'axios'

const api = axios.create({ baseURL: '/api' })

// ── Session ──────────────────────────────────────────────────────────────────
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

interface Session {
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

// ── Auth ─────────────────────────────────────────────────────────────────────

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

// ── Devices ──────────────────────────────────────────────────────────────────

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
  /** Whether the web UI can browse its folders now, and if not, why. */
  browse: BrowseAvailability
  /** May create folders of yours and add itself to them from its app; switched here. */
  mayAddFolders: boolean
  /** A reinstall folded into the earlier device it reclaimed (that device's id). */
  replacedById: string | null
  /** Its network and battery as it last reported them (with a sync or a wake-up); null from older apps. */
  status: DeviceStatus | null
  /** Its app is too old for this server, which refuses it: the oldest version it takes. */
  requiredVersion: string | null
}

export type NetworkKind = 'Unknown' | 'None' | 'WiFi' | 'Cellular' | 'Ethernet' | 'Other'

/** Null values: the device cannot tell (Windows does not see metered networks, a desktop without a battery has no charge). */
export interface DeviceStatus {
  network: NetworkKind
  metered: boolean | null
  charging: boolean | null
  batteryPercent: number | null
  batteryLow: boolean | null
  lowPowerMode: boolean
  reportedAt: string | null
}

// ── Browsing a device's folders (the folder form's picker) ───────────────────

export type BrowseAvailability = 'Available' | 'Offline' | 'Wakeable' | 'TurnedOff' | 'NoAllFilesAccess' | 'Revoked'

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
  /** A phone's SD card or USB drive. */
  removable: boolean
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

// ── A device's own log ───────────────────────────────────────────────────────

/** Information brings Debug lines along, where a device writes them. */
export type DeviceLogLevel = 'Information' | 'Warning' | 'Error'

export interface DeviceLog {
  text: string
  /** Older lines were left out. */
  truncated: boolean
}

export const fetchDeviceLog = (id: string, levels: DeviceLogLevel[]) =>
  api.get<DeviceLog>(`/devices/${id}/log`, { params: new URLSearchParams(levels.map(l => ['levels', l])) }).then(r => r.data)

// ── Folder presets ───────────────────────────────────────────────────────────

/** Where a preset's folder starts on the device. */
type PresetRoot = 'Home' | 'InternalStorage' | 'RemovableStorage'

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
interface DevicePush {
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

// ── Admin: users ─────────────────────────────────────────────────────────────

export interface AdminUser {
  id: number
  username: string
  displayName: string
  isAdmin: boolean
  hasOidc: boolean
  createdAt: string
  /** What they use (last count + uploads since) against the most they may store over all their folders. */
  quota: QuotaStatus
}

export const getUsers = () => api.get<AdminUser[]>('/users').then(r => r.data)
export const createUser = (username: string, password: string, isAdmin: boolean) =>
  api.post<AdminUser>('/users', { username, password, isAdmin }).then(r => r.data)
export const setUserPassword = (id: number, newPassword: string) => api.put(`/users/${id}/password`, { newPassword })
export const setUserRole = (id: number, isAdmin: boolean) => api.put<AdminUser>(`/users/${id}/role`, { isAdmin }).then(r => r.data)
export const setUserQuota = (id: number, quotaBytes: number | null) => api.put<AdminUser>(`/users/${id}/quota`, { quotaBytes }).then(r => r.data)

/** What deleting a user removes, for the confirmation. */
interface UserDeletionPreview {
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

// ── Own account ──────────────────────────────────────────────────────────────

/** Signs out every other browser session; this one stays (the server sets a new refresh cookie). */
export const changeOwnPassword = (currentPassword: string, newPassword: string) =>
  api.post('/auth/password', { currentPassword, newPassword })

// ── Purges of deleted folders' stored data ───────────────────────────────────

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

// ── Storage back-ends ────────────────────────────────────────────────────────

export type StorageType = 'Local' | 'S3' | 'WebDav' | 'Sftp' | 'Smb'

/** Connection settings; `type` selects the shape. Secrets come back as null (see `secretsSet`). */
type StorageSettings = { type: StorageType } & Record<string, string | number | boolean | null | undefined>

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
  /** Shared: how each user's directory is named for new folders. */
  userFolders: UserFolderLayout
}

/** How shared storage names each user's directory: `UserName` = `<root>/alice`, `UserId` = `<root>/users/5`. */
export type UserFolderLayout = 'UserName' | 'UserId'

/** `userFolders`: the server's default for new shared storage. */
export interface StorageOptions { localRoots: string[]; canCreateLocal: boolean; canCreateShared: boolean; userFolders: UserFolderLayout }

interface StorageTestResult { ok: boolean; error: string | null; latencyMs: number | null; hostKeyFingerprint: string | null }

/** `dataMoved` confirms a new path for storage that holds folders (409 without it): the files are there already. */
interface SaveStorageBackend { name: string; settings: StorageSettings; shared: boolean; userFolders?: UserFolderLayout; dataMoved?: boolean }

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

// ── Folders ──────────────────────────────────────────────────────────────────

export type SyncMode = 'Backup' | 'Mirror' | 'TwoWay'
/** None: readable files on the storage. Transport: encrypted there with a key the server holds. EndToEnd: only devices hold the key. */
export type FolderEncryption = 'None' | 'Transport' | 'EndToEnd'
/** Open: the folder is an ordinary tree on its storage, history in .async/. Repository: Backup folders made before it. */
export type FolderLayout = 'Open' | 'Repository'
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
  /** When the device may run the folder by itself. */
  conditions: RunConditions
  /** Photos folders: which photos and videos the device backs up (its local path is then empty; null = everything). */
  media: MediaSelection | null
  /** Photos folders: what the device's last backup holds. */
  mediaCounts: MediaCounts | null
  /** Contacts and Calendars folders: which accounts or calendars the device backs up (null = all), and what its last backup holds. */
  collections: CollectionSelection | null
  collectionCounts: CollectionCounts | null
  /** Local changes on the device wait for the folder's quiet period: when they will sync (live, while the device is online). */
  changesWaitingUntil: string | null
  /** What this device ignores besides the folder's excludes. */
  excludes: string[]
  /** A sync or backup of the folder runs on the device now, since then (live, while the device is online). */
  runningSince?: string | null
  /** Why the device's runs of the folder wait for its run conditions ("Waiting for Wi-Fi…"; live, while it is online). */
  waiting?: string | null
}

// ── Photos and videos ────────────────────────────────────────────────────────

interface MediaAlbumRef { id: string; name: string }

/** All photos and videos, or chosen albums; plus filters. */
export interface MediaSelection {
  all: boolean
  albums: MediaAlbumRef[] | null
  /** ISO date (UTC): only what was taken on or after it. */
  since: string | null
  includeVideos: boolean
  includeScreenshots: boolean
}

interface MediaCounts { photos: number; videos: number; bytes: number }

type MediaAccess = 'Full' | 'Partial' | 'None' | 'Unsupported'

interface MediaAlbum { id: string; name: string; photos: number; videos: number; path: string | null }

/** A device's albums: live from the device, or the list it reported last (live false, with why). */
interface DeviceAlbums {
  live: boolean
  albums: MediaAlbum[]
  access: MediaAccess | null
  reportedAt: string | null
  message: string | null
  photos: number
  videos: number
}

export const getDeviceAlbums = (id: string) => api.get<DeviceAlbums>(`/devices/${id}/albums`).then(r => r.data)

// ── Contacts and calendars ───────────────────────────────────────────────────

export interface CollectionRef { id: string; name: string }

/** Every account / calendar, or chosen ones; calendars also how far back (pastDays null = all events). */
export interface CollectionSelection {
  all: boolean
  collections: CollectionRef[] | null
  pastDays: number | null
}

export interface CollectionCounts { items: number; collections: number; bytes: number }

/** A contact account (account = its type, "Google") or a calendar (account = its account, color #rrggbb). */
interface Collection { id: string; name: string; count: number; account: string | null; color: string | null; readOnly: boolean }

interface DeviceCollections {
  live: boolean
  collections: Collection[]
  access: MediaAccess | null
  reportedAt: string | null
  message: string | null
  items: number
}

export const getDeviceCollections = (id: string, kind: 'Contacts' | 'Calendars') =>
  api.get<DeviceCollections>(`/devices/${id}/collections`, { params: { kind } }).then(r => r.data)

/** Automatic runs wait for these; "Sync now" ignores those the person chooses (all by default). */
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
  /** How it is kept on its storage. */
  layout: FolderLayout
  devices: FolderDevice[]
  createdAt: string
  /** Backup folders: days between prunes and between integrity checks (0 = never), and how much data a check reads back. */
  pruneIntervalDays: number
  checkIntervalDays: number
  checkReadDataPercent: number
  lastPrune: MaintenanceStatus | null
  lastCheck: MaintenanceStatus | null
  /** The server's check of the stored files against their hashes (folders of every type). */
  lastFileCheck: MaintenanceStatus | null
  /** Folders encrypted with the server's key: when the current recovery key was made (null = none yet). */
  recoveryKeyCreatedAt: string | null
  /** Only in the answer that created the folder: its recovery key, shown once. */
  recoveryKey: string | null
  /** What it takes on its storage, as last counted (null = not counted yet). */
  usage: FolderUsage | null
  /** TwoWay and Mirror (uploading devices): a run starts once no file changed for this long, at most the cap after the first change. */
  changeDelaySeconds: number
  changeMaxDelaySeconds: number
  /** Devices that follow recorded changes still read the whole folder (and list the whole storage) this often. */
  fullRescanHours: number
  /** Photos: where each new photo goes in the folder (null = the default, `{yyyy}/{MM}/{name}`). */
  pathTemplate: string | null
  /** The running or last conversion (to the open layout, or to another encryption); null when there was none. */
  conversion: FolderConversion | null
  /** Where the data is on the storage, with the owner's directory on shared storage. */
  location: string
  /** Where it would be moved to, when the storage names users' directories differently now; else null. */
  moveTo: string | null
}

/**
 * A folder's conversion job. `encryption`: what the folder has afterwards. `runBy`: `server`, or `device` for end-to-end
 * folders (`async-cli convert` on one of its devices). While it runs, the folder's devices pause it.
 */
export interface FolderConversion {
  kind: 'OpenLayout' | 'Encryption' | 'Location'
  encryption: FolderEncryption
  snapshot: string | null
  runBy: 'server' | 'device'
  running: boolean
  step: string
  done: number
  total: number
  error: string | null
  started: string
  finished: string | null
}

/**
 * A folder's size on its storage from the last usage scan, plus uploads accepted since (`pendingBytes`). Plain folders:
 * `historyBytes` of it is versions, trash and unfinished uploads. Standard-encryption Backup folders: `dataBytes` is the
 * deduplicated content, `snapshots` how many there are. Open-layout Backup folders: `files` without `.async/`, `snapshots`,
 * no `dataBytes`.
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

type QuotaState = 'Ok' | 'Warning' | 'Over'

export interface QuotaStatus {
  usedBytes: number
  quotaBytes: number | null
  percent: number | null
  state: QuotaState
}

interface BackendUsage {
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
interface RecoveryKey {
  recoveryKey: string
  createdAt: string
  storagePath: string
}

/** The last prune or check of a Backup folder; `by` is "server" or a device's name. */
interface MaintenanceStatus {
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
  pathTemplate?: string
  expectedRevision?: number
  /** Creating a folder encrypted with the server's key: take over the one already in the directory, with its recovery key. */
  recoveryKey?: string
}

interface AttachDevice {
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
/** Starts a conversion; a folder that gets the server's key answers with its new recovery key (shown once). */
export const convertFolder = (id: number, req: { encryption: FolderEncryption; snapshot?: string }) =>
  api.post<{ conversion: FolderConversion; recoveryKey: string | null }>(`/folders/${id}/convert`, req).then(r => r.data)
/** Moves the folder's data on shared storage to `moveTo`, in the background. */
export const moveFolder = (id: number) => api.post<FolderConversion>(`/folders/${id}/move`).then(r => r.data)
/** With `purge`, `confirm` must be the folder's name: the server answers 202 with the job that removes its stored data. */
export const deleteFolder = (id: number, purge = false, confirm?: string) =>
  api.delete<PurgeJob | ''>(`/folders/${id}`, { params: purge ? { purge: true, confirm } : {} }).then(r => r.data || null)
/** Makes a new recovery key (the previous one stops working). Send the password, or `confirm` for single-sign-on accounts. */
export const issueRecoveryKey = (id: number, req: { password?: string; confirm?: boolean }) =>
  api.post<RecoveryKey>(`/folders/${id}/recovery-key`, req).then(r => r.data)
export const attachFolderDevice = (id: number, req: AttachDevice) => api.put<Folder>(`/folders/${id}/devices`, req).then(r => r.data)
/**
 * Sync now for one device of a folder: the server tells it (or wakes it); resolves with what happened, for people. `ignore`: the
 * run conditions this run ignores (omitted: all); one it keeps that does not hold makes the device wait and say why.
 */
export const syncFolderDeviceNow = (id: number, deviceId: string, ignore?: RunConditions) =>
  api.post<{ message: string }>(`/folders/${id}/devices/${deviceId}/sync`, ignore ? { ignore } : {}).then(r => r.data.message)
/** Stops the folder's run on the device (what was transferred stays; it continues when next due). */
export const cancelFolderDeviceRun = (id: number, deviceId: string) =>
  api.post<{ message: string }>(`/folders/${id}/devices/${deviceId}/cancel`).then(r => r.data.message)
export const detachFolderDevice = (id: number, deviceId: string) => api.delete<Folder>(`/folders/${id}/devices/${deviceId}`).then(r => r.data)

/** True for a 409: someone changed the folder since it was loaded. */
export const isConflict = (err: unknown) => axios.isAxiosError(err) && err.response?.status === 409

// ── Snapshots (Transport-encrypted Backup folders) ───────────────────────────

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

type SnapshotNodeType = 'File' | 'Directory' | 'Symlink'

interface SnapshotNode {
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
export const downloadFromSnapshot = (folderId: number, snapshotId: string, path: string, zip: boolean, merge = false) =>
  startDownload(`/folders/${folderId}/snapshots/${snapshotId}/download-link`, { path, zip, merge })

async function startDownload(linkUrl: string, body: object) {
  const { data } = await api.post<{ url: string; expiresAt: string }>(linkUrl, body)
  const a = document.createElement('a')
  a.href = data.url
  a.rel = 'noopener'
  document.body.appendChild(a)
  a.click()
  a.remove()
}

// ── Files, versions and trash (Mirror/TwoWay folders; Backup folders: files only) ──

interface PlainEntry { name: string; path: string; isDirectory: boolean; size: number; modified: string | null; versions: number }
export interface PlainDirectory { path: string; entries: PlainEntry[] }
interface PlainVersion { stamp: string; replacedAt: string; size: number; modified: string | null }
export interface PlainFileHistory { path: string; exists: boolean; size: number | null; modified: string | null; versions: PlainVersion[] }
export interface PlainVersionedFile { path: string; versions: number; latestReplacedAt: string; versionsSize: number }
interface PlainTrashItem { path: string; stamp: string; deletedAt: string; size: number }
interface PlainTrashGroup { deletedAt: string; items: PlainTrashItem[] }
export interface PlainTrash { groups: PlainTrashGroup[]; files: number; size: number }
export type PlainSource = 'Current' | 'Version' | 'Trash'
export type PlainRestoreConflict = 'Refuse' | 'Rename' | 'Replace'
export interface PlainRestoreItem { source: PlainSource; path: string; stamp: string }
interface PlainRestoreResult { restoredTo: string[]; warning: string | null }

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
export const downloadPlain = (folderId: number, source: PlainSource, path: string, stamp?: string, zip = false) =>
  startDownload(`/folders/${folderId}/files/download-link`, { source, path, stamp, zip })

// ── Alerts ───────────────────────────────────────────────────────────────────

export type AlertKind = 'Overdue' | 'Failing' | 'CheckFailed' | 'PruneFailed' | 'QuotaWarning' | 'OverQuota' | 'StorageFailing'
export type AlertChannelType = 'Webhook' | 'Ntfy' | 'Email'

type AlertChannelSettings = { type: AlertChannelType } & Record<string, string | number | boolean | null | undefined>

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

interface SaveAlertChannel { name: string; settings: AlertChannelSettings; enabled: boolean }

interface AlertTestResult { ok: boolean; error: string | null }

interface AlertDefaults { graceFactor: number; minimumGraceHours: number; failureThreshold: number; reminderHours: number }

/** Null fields use the server's default. */
export interface AlertSettings {
  graceFactor: number | null
  minimumGraceHours: number | null
  failureThreshold: number | null
  reminderHours: number | null
  defaults: AlertDefaults
  emailAvailable: boolean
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

// ── Server log (admins) ──────────────────────────────────────────────────────

export type LogSeverity = 'Debug' | 'Information' | 'Warning' | 'Error'
export type LogSourceKind = 'Folder' | 'Device' | 'Server' | 'User'

export interface LogLine {
  id: number
  at: string
  level: LogSeverity
  sourceKind: LogSourceKind
  /** The folder or device the line is about, else the server's part. */
  source: string
  message: string
  /** The exception, if any (admins only). */
  detail: string | null
  /** Whose folder, device or account it is (admins only). */
  user: string | null
}

export interface LogSource { key: string; kind: LogSourceKind; label: string }

export interface LogPage {
  /** Newest first. */
  lines: LogLine[]
  sources: LogSource[]
  capacity: number
  /** When the server started; ids begin again with it. */
  startedAt: string
}

export interface LogFilter { minLevel: LogSeverity; source?: string; text?: string }

/** Lines before an id (paging back) or after one (following); without either, the newest. */
/** `mine`: the caller's own lines; otherwise the whole server's (admins only). */
export const getLog = (mine: boolean, filter: LogFilter, range: { before?: number; after?: number; limit: number }) =>
  api.get<LogPage>(mine ? '/log/mine' : '/log', { params: { ...filter, ...range } }).then(r => r.data)
