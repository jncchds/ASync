import { useEffect, useState } from 'react'
import {
  ALL_COLLECTIONS, attachFolderDevice, BROWSE_HINTS, browseDevice, detachFolderDevice, errorMessage, EVERYTHING, getFolderPresets, isConflict, type CollectionSelection,
  type Device, type Folder, type FolderDevice, type FolderPreset, type MediaSelection, type MirrorDirection,
} from '../api'
import CollectionSelectionFields from './CollectionSelectionFields'
import DeviceFolderPicker from './DeviceFolderPicker'
import IgnoreTree from './IgnoreTree'
import MediaSelectionFields from './MediaSelectionFields'
import { hasPhotoLibrary } from '../utils/folders'
import { resolvePreset, type ResolvedPreset } from '../utils/presets'

interface Props {
  folder: Folder
  /** The user's active devices, for adding one. */
  devices: Device[]
  /** Editing this device's settings; absent = adding a device. */
  existing?: FolderDevice
  /** Adding a device in place of this removed one: its settings are copied, and it leaves the folder once the new one is in. */
  movingFrom?: FolderDevice
  onSaved: () => void
  onCancel: () => void
  onReload: () => void
}

/** Adds a device to a folder, or changes where and how it syncs there. */
export default function FolderDeviceForm({ folder, devices, existing, movingFrom, onSaved, onCancel, onReload }: Props) {
  const photos = folder.kind === 'Photos'
  const pim = folder.kind === 'Contacts' || folder.kind === 'Calendars' ? folder.kind : null
  const phonesOnly = photos || pim !== null
  const available = devices.filter(d => !folder.devices.some(m => m.deviceId === d.id) && (!phonesOnly || hasPhotoLibrary(d)))
  // The settings to start from: the device's own, or the removed device's being moved.
  const from = existing ?? movingFrom
  // Moving: the same computer or phone added again usually has the same name and system.
  const successor = movingFrom && (available.find(d => d.name === movingFrom.deviceName && d.platform === movingFrom.platform)
    ?? available.find(d => d.platform === movingFrom.platform))
  const [media, setMedia] = useState<MediaSelection>(from?.media ?? EVERYTHING)
  const [collections, setCollections] = useState<CollectionSelection>(from?.collections ?? ALL_COLLECTIONS)
  const [startRevision] = useState(folder.revision)
  const [deviceId, setDeviceId] = useState(existing?.deviceId ?? successor?.id ?? available[0]?.id ?? '')
  const [localPath, setLocalPath] = useState(from?.localPath ?? '')
  const [direction, setDirection] = useState<MirrorDirection>(from?.direction ?? 'Upload')
  const [paused, setPaused] = useState(from?.paused ?? false)
  const [unmeteredOnly, setUnmeteredOnly] = useState(from?.conditions?.unmeteredOnly ?? false)
  const [chargingOnly, setChargingOnly] = useState(from?.conditions?.chargingOnly ?? false)
  const [batteryNotLow, setBatteryNotLow] = useState(from?.conditions?.batteryNotLow ?? false)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const [conflict, setConflict] = useState(false)
  const [browsing, setBrowsing] = useState(false)
  const [excludes, setExcludes] = useState<string[]>(from?.excludes ?? [])
  const [ignoring, setIgnoring] = useState(false)
  const [presetList, setPresetList] = useState<{ platform: string; presets: FolderPreset[] } | null>(null)
  const [presetId, setPresetId] = useState('')
  const [presetCards, setPresetCards] = useState<ResolvedPreset[]>([])
  const [presetNote, setPresetNote] = useState('')
  const [presetBusy, setPresetBusy] = useState(false)
  const device = devices.find(d => d.id === deviceId)
  const deviceName = existing?.deviceName ?? device?.name ?? 'the device'
  // Older servers send no availability: let the device's answer say why it cannot be browsed.
  const browse = device?.browse ?? (device ? 'Available' : null)
  const placeholder = device?.platform === 'Windows' ? 'C:\\Users\\me\\Documents'
    : device?.platform === 'Android' ? '/storage/emulated/0/DCIM' : '/home/me/Documents'
  // An existing membership's device: its platform comes with the membership.
  const platform = existing?.platform ?? device?.platform

  // The presets for the device's system (all of them when it is not known).
  useEffect(() => {
    if (phonesOnly || !platform) return
    let cancelled = false
    getFolderPresets(platform)
      .then(p => { if (!cancelled) setPresetList({ platform, presets: p }) })
      .catch(() => { if (!cancelled) setPresetList({ platform, presets: [] }) })
    return () => { cancelled = true }
  }, [platform, phonesOnly])
  const presets = !phonesOnly && presetList && presetList.platform === platform ? presetList.presets : []

  /** A preset fills the device's ignore patterns at once, and its path once the device says where its home or storage is. */
  const applyPreset = async (id: string) => {
    setPresetId(id)
    setPresetCards([])
    setPresetNote('')
    const preset = presets.find(p => p.id === id)
    if (!preset) return
    setExcludes(preset.excludes)
    setPresetBusy(true)
    try {
      const listing = await browseDevice(deviceId)
      const found = resolvePreset(preset, listing.places, listing.separator)
      if (found.length === 0)
        setPresetNote(preset.root === 'RemovableStorage' ? `${deviceName} shows no SD card or USB drive. Type the path instead.`
          : `${deviceName} did not say where its ${preset.root === 'Home' ? 'home folder' : 'internal storage'} is. Type the path instead.`)
      else if (found.length === 1) setLocalPath(found[0].path)
      else setPresetCards(found)
    } catch (err) {
      const where = preset.root === 'Home' ? 'home folder' : preset.root === 'InternalStorage' ? 'internal storage' : 'SD card'
      setPresetNote(`The ignore patterns are filled in, but ${deviceName} could not be asked where its ${where} is (${errorMessage(err, 'no answer')}). Type the path.`)
    } finally {
      setPresetBusy(false)
    }
  }

  const save = async (e: React.FormEvent) => {
    e.preventDefault()
    if (photos && !media.all && (media.albums ?? []).length === 0) { setError('Choose at least one album, or back up all photos and videos.'); return }
    if (pim && !collections.all && (collections.collections ?? []).length === 0) {
      setError(pim === 'Contacts' ? 'Choose at least one account, or back up all contacts.' : 'Choose at least one calendar, or back up all calendars.')
      return
    }
    setBusy(true)
    setError('')
    setConflict(false)
    try {
      await attachFolderDevice(folder.id, {
        deviceId, localPath: phonesOnly ? '' : localPath.trim(), direction: folder.mode === 'Mirror' ? direction : null, paused,
        expectedRevision: startRevision, conditions: { unmeteredOnly, chargingOnly, batteryNotLow },
        ...(photos ? { media: { ...media, albums: media.all ? [] : media.albums } } : {}),
        ...(pim ? { collections: { ...collections, collections: collections.all ? [] : collections.collections, pastDays: pim === 'Calendars' ? collections.pastDays : null } } : {}),
        ...(phonesOnly ? {} : { excludes }),
      })
      if (movingFrom) {
        try { await detachFolderDevice(folder.id, movingFrom.deviceId) } catch (err) {
          // The new device is in; only the removed one's row is left.
          setError(`The device was added, but ${movingFrom.deviceName} could not be taken out of the folder (${errorMessage(err, 'no answer')}). Cancel, then use its Remove.`)
          return
        }
      }
      onSaved()
    } catch (err) {
      if (isConflict(err)) setConflict(true)
      else setError(errorMessage(err, 'Could not save.'))
    } finally {
      setBusy(false)
    }
  }

  if (!existing && available.length === 0)
    return (
      <div className="subform">
        <p className="hint">
          {phonesOnly
            ? `All your phones are already in this folder (only phones back up their ${photos ? 'photos' : pim === 'Contacts' ? 'contacts' : 'calendars'}). Add a phone on the Devices page.`
            : 'All your devices are already in this folder. Add more devices on the Devices page.'}
        </p>
        <button type="button" className="secondary small" onClick={onCancel}>Close</button>
      </div>
    )

  return (
    <form className="subform" onSubmit={save}>
      {movingFrom && (
        <p className="hint">
          Moving the settings of <strong>{movingFrom.deviceName}</strong>, which was removed from your account, to the device you choose.
          Once it is added, {movingFrom.deviceName} leaves the folder. The folder's stored data stays as it is.
        </p>
      )}
      <div className="form-row">
        <label>
          Device
          <select value={deviceId} disabled={existing !== undefined}
            onChange={e => { setDeviceId(e.target.value); setBrowsing(false); setIgnoring(false); setPresetId(''); setPresetCards([]); setPresetNote('') }} required>
            {existing
              ? <option value={existing.deviceId}>{existing.deviceName}</option>
              : available.map(d => <option key={d.id} value={d.id}>{d.name}</option>)}
          </select>
        </label>
        {!phonesOnly && presets.length > 0 && (
          <label className="preset-field">
            Preset
            <select value={presetId} onChange={e => void applyPreset(e.target.value)} disabled={!deviceId || presetBusy}>
              <option value="">None: choose the folder yourself</option>
              {presets.map(p => <option key={p.id} value={p.id}>{p.name}</option>)}
            </select>
            {presetId && <span className="hint">{presets.find(p => p.id === presetId)?.description}</span>}
            {presetBusy && <span className="hint">Asking {deviceName} where that is{browse === 'Wakeable' ? ' (waking it first)' : ''}…</span>}
            {presetCards.length > 0 && (
              <span className="preset-cards">
                <span className="hint">Which one?</span>
                {presetCards.map(c => (
                  <button key={c.path} type="button" className={`secondary small${localPath === c.path ? ' active' : ''}`} onClick={() => setLocalPath(c.path)}>
                    {c.label}
                  </button>
                ))}
              </span>
            )}
            {presetNote && <span className="hint">{presetNote}</span>}
          </label>
        )}
        {!phonesOnly && <label className="path-field">
          Folder on the device
          <span className="input-with-button">
            <input value={localPath} onChange={e => setLocalPath(e.target.value)} required maxLength={1000} placeholder={placeholder} />
            <button type="button" className="secondary small" onClick={() => setBrowsing(b => !b)} disabled={!deviceId}
              title={browse && browse !== 'Available' ? BROWSE_HINTS[browse] : 'Pick the folder on the device'}
              aria-expanded={browsing}>
              Browse…
            </button>
          </span>
          {browse && browse !== 'Available' && !browsing && (
            <span className="hint">{BROWSE_HINTS[browse]}{browse === 'Wakeable' ? '' : ' Type the path instead.'}</span>
          )}
        </label>}
        {folder.mode === 'Mirror' && (
          <label>
            Direction
            <select value={direction} onChange={e => setDirection(e.target.value as MirrorDirection)}>
              <option value="Upload">Upload: this device is the original</option>
              <option value="Download">Download: this device gets a copy</option>
            </select>
          </label>
        )}
      </div>
      {!phonesOnly && deviceId && (
        <div className="ignore-section">
          <span className="input-with-button">
            <span className="hint" style={{ flex: '1 1 auto', alignSelf: 'center' }}>
              {excludes.length === 0 ? `Nothing is ignored on ${deviceName} besides the folder's excludes.`
                : `Ignored on ${deviceName}: ${excludes.slice(0, 5).join('  ')}${excludes.length > 5 ? `  … ${excludes.length - 5} more` : ''}`}
            </span>
            <button type="button" className="secondary small" onClick={() => setIgnoring(i => !i)} aria-expanded={ignoring}>
              {ignoring ? 'Hide' : 'Choose what to ignore…'}
            </button>
          </span>
          {ignoring && (
            <IgnoreTree key={deviceId} deviceId={deviceId} deviceName={deviceName} root={browse === 'Available' || browse === 'Wakeable' ? localPath : ''}
              folderExcludes={folder.excludes} value={excludes} onChange={setExcludes} waking={browse === 'Wakeable'} />
          )}
          {ignoring && browse && browse !== 'Available' && browse !== 'Wakeable' && <span className="hint">{BROWSE_HINTS[browse]} Type patterns instead.</span>}
        </div>
      )}
      {photos && deviceId && (
        <MediaSelectionFields key={deviceId} deviceId={deviceId} deviceName={deviceName} value={media} onChange={setMedia}
          waking={browse === 'Wakeable'} />
      )}
      {pim && deviceId && (
        <CollectionSelectionFields key={`${deviceId}-${pim}`} kind={pim} deviceId={deviceId} deviceName={deviceName} value={collections}
          onChange={setCollections} waking={browse === 'Wakeable'} />
      )}
      {!phonesOnly && browsing && deviceId && (
        <DeviceFolderPicker
          key={deviceId}
          deviceId={deviceId}
          deviceName={deviceName}
          waking={browse === 'Wakeable'}
          initialPath={localPath}
          onPick={p => { setLocalPath(p); setBrowsing(false) }}
          onClose={() => setBrowsing(false)}
        />
      )}
      <label className="checkbox">
        <input type="checkbox" checked={paused} onChange={e => setPaused(e.target.checked)} /> Paused
      </label>
      <fieldset className="fieldset">
        <legend>Run by itself only</legend>
        <label className="checkbox">
          <input type="checkbox" checked={unmeteredOnly} onChange={e => setUnmeteredOnly(e.target.checked)} /> On Wi-Fi (not on mobile data or a metered hotspot)
        </label>
        <label className="checkbox">
          <input type="checkbox" checked={chargingOnly} onChange={e => setChargingOnly(e.target.checked)} /> While charging
        </label>
        <label className="checkbox">
          <input type="checkbox" checked={batteryNotLow} onChange={e => setBatteryNotLow(e.target.checked)} /> When the battery is not low
        </label>
        <p className="hint">
          Scheduled runs, file changes and wake-ups wait for these; Sync now on the device does not. Phones honour all three;
          computers the power rules, and metered networks on Linux (NetworkManager).
        </p>
      </fieldset>
      {conflict && (
        <p className="error-msg">
          The folder was changed meanwhile. <button type="button" className="secondary small" onClick={onReload}>Reload</button> and
          apply your change again.
        </p>
      )}
      {error && <p className="error-msg">{error}</p>}
      <div className="actions">
        <button type="submit" className="small" disabled={busy}>{existing ? 'Save' : movingFrom ? 'Move here' : 'Add device'}</button>
        <button type="button" className="secondary small" onClick={onCancel}>Cancel</button>
      </div>
    </form>
  )
}
