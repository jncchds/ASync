import type { StorageType } from '../api'
import type { FieldValue, SettingsField, SettingsType } from '../components/SettingsForm'
import type { Dialogs } from '../hooks/useDialogs'

export const STORAGE_TYPES: SettingsType<StorageType>[] = [
  { type: 'S3', label: 'S3-compatible', blurb: 'AWS S3, MinIO, Backblaze B2, Cloudflare R2, Wasabi…' },
  { type: 'WebDav', label: 'WebDAV / Nextcloud', blurb: 'Nextcloud, ownCloud or any WebDAV server' },
  { type: 'Sftp', label: 'SFTP', blurb: 'Any SSH server' },
  { type: 'Smb', label: 'SMB', blurb: 'Windows or Samba share, NAS' },
  { type: 'Local', label: 'Server disk', blurb: "A directory on the ASync server's own storage" },
]

export const typeLabel = (t: StorageType) => STORAGE_TYPES.find(x => x.type === t)?.label ?? t

export const STORAGE_FIELDS: Record<StorageType, SettingsField[]> = {
  Local: [{ key: 'path', label: 'Path on the server', required: true, placeholder: '/data/users' }],
  S3: [
    { key: 'endpoint', label: 'Endpoint', placeholder: 'https://s3.example.com', hint: 'Leave empty for AWS.' },
    { key: 'region', label: 'Region', required: true, placeholder: 'us-east-1' },
    { key: 'bucket', label: 'Bucket', required: true },
    { key: 'prefix', label: 'Folder in the bucket', placeholder: 'async (optional)' },
    { key: 'accessKeyId', label: 'Access key ID', required: true },
    { key: 'secretAccessKey', label: 'Secret access key', kind: 'password', secret: true, required: true },
    { key: 'forcePathStyle', label: 'Path-style addressing (MinIO and most self-hosted services)', kind: 'checkbox' },
  ],
  WebDav: [
    { key: 'url', label: 'Address', required: true, placeholder: 'https://cloud.example.com/remote.php/dav/files/alice/ASync/' },
    { key: 'username', label: 'User name' },
    { key: 'password', label: 'Password or app password', kind: 'password', secret: true },
  ],
  Sftp: [
    { key: 'host', label: 'Host', required: true },
    { key: 'port', label: 'Port', kind: 'number', required: true },
    { key: 'username', label: 'User name', required: true },
    { key: 'password', label: 'Password', kind: 'password', secret: true, hint: 'A password or a private key.' },
    { key: 'privateKey', label: 'Private key (OpenSSH format)', kind: 'textarea', secret: true, placeholder: '-----BEGIN OPENSSH PRIVATE KEY-----' },
    { key: 'privateKeyPassphrase', label: 'Key passphrase', kind: 'password', secret: true },
    { key: 'path', label: 'Directory', placeholder: 'backups (relative to the login directory, or empty)' },
    { key: 'hostKeyFingerprint', label: 'Server key fingerprint (SHA-256)', hint: 'Filled in by Test. Changes to it make connections fail, which protects against impostor servers.' },
  ],
  Smb: [
    { key: 'host', label: 'Host', required: true, placeholder: 'nas.local' },
    { key: 'share', label: 'Share', required: true },
    { key: 'path', label: 'Directory in the share', placeholder: 'optional' },
    { key: 'domain', label: 'Domain', placeholder: 'optional' },
    { key: 'username', label: 'User name', required: true },
    { key: 'password', label: 'Password', kind: 'password', secret: true },
  ],
}

export const STORAGE_DEFAULTS: Record<StorageType, Record<string, FieldValue>> = {
  Local: { path: '' },
  S3: { endpoint: '', region: 'us-east-1', bucket: '', prefix: '', accessKeyId: '', secretAccessKey: '', forcePathStyle: true },
  WebDav: { url: '', username: '', password: '' },
  Sftp: { host: '', port: 22, username: '', password: '', privateKey: '', privateKeyPassphrase: '', path: '', hostKeyFingerprint: '' },
  Smb: { host: '', share: '', path: '', domain: '', username: '', password: '' },
}

/** Where the storage's root is, as typed: what users' directories are shown below. */
export function rootOf(type: StorageType, v: Record<string, FieldValue>): string {
  const parts = type === 'S3' ? [v.bucket, v.prefix] : type === 'WebDav' ? [v.url] : type === 'Smb' ? [v.share, v.path] : [v.path]
  const root = parts.map(p => String(p ?? '').trim()).filter(Boolean).join('/')
  return root.replace(/\/+$/, '') || (root ? '' : '…')
}

/** A quota typed in GB ("50", "0.5", "1,5"): bytes, null for an empty answer (no limit), undefined when it is not a size. */
export function parseQuota(answer: string): number | null | undefined {
  const text = answer.trim().replace(',', '.').replace(/\s*gb$/i, '')
  if (text === '') return null
  const gb = Number(text)
  return Number.isFinite(gb) && gb >= 0 ? Math.round(gb * 1024 ** 3) : undefined
}

/** Asks for a quota in GB: bytes, null for no limit, undefined when cancelled. */
export async function askQuota(dialogs: Dialogs, title: string, message: string, current: number | null): Promise<number | null | undefined> {
  const answer = await dialogs.prompt({
    title, message, label: 'Quota in GB (empty: no limit)', placeholder: 'No limit',
    initial: current === null ? '' : String(+(current / 1024 ** 3).toFixed(2)),
    validate: v => parseQuota(v) === undefined ? 'Enter a size in GB, or leave it empty for no limit.' : null,
  })
  return answer === null ? undefined : parseQuota(answer)
}
