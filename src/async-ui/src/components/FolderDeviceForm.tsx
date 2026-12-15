import { useEffect, useState } from 'react'
import {
  attachFolderDevice, browseDevice, detachFolderDevice, errorMessage, getFolderPresets, isConflict, type CollectionSelection,
  type Device, type Folder, type FolderDevice, type FolderPreset, type MediaSelection, type MirrorDirection,
} from '../api'
import { useAction } from '../hooks/useAction'
import { BROWSE_HINTS, canBrowse } from '../utils/devices'
import { ALL_COLLECTIONS, EVERYTHING, hasPhotoLibrary } from '../utils/folders'
import { resolvePreset, type ResolvedPreset } from '../utils/presets'
import ConflictNotice from './ConflictNotice'
import DeviceFolderPicker from './DeviceFolderPicker'
import IgnoreDialog from './IgnoreTree'
import SelectionFields from './SelectionFields'
import { Dialog } from './ui/Dialog'
import { Empty, ErrorMessage } from './ui/Feedback'
import { InfoTip } from './ui/InfoTip'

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

/** Adds a device to a folder, or changes where and how it syncs there (a dialog; preset and ignores under Advanced). */
export default function FolderDeviceForm({ folder, devices, existing, movingFrom, onSaved, onCancel, onReload }: Props) {
  const photos = folder.kind === 'Photos'
  const pim = folder.kind === 'Contacts' || folder.kind === 'Calendars' ? folder.kind : null
  const phonesOnly = folder.kind !== 'Files'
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
  const [unmeteredOnly, setUnmeteredOnly] = useState(from?.conditions.unmeteredOnly ?? false)
  const [chargingOnly, setChargingOnly] = useState(from?.conditions.chargingOnly ?? false)
  const [batteryNotLow, setBatteryNotLow] = useState(from?.conditions.batteryNotLow ?? false)
  const action = useAction()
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
  const browse = device?.browse ?? null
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

  const save = async () => {
    if (photos && !media.all && (media.albums ?? []).length === 0) { action.setError('Choose at least one album, or back up all photos and videos.'); return }
    if (pim && !collections.all && (collections.collections ?? []).length === 0) {
      action.setError(pim === 'Contacts' ? 'Choose at least one account, or back up all contacts.' : 'Choose at least one calendar, or back up all calendars.')
      return
    }
    setConflict(false)
    let saved = false as boolean
    await action.run(async () => {
      try {
        await attachFolderDevice(folder.id, {
          deviceId, localPath: phonesOnly ? '' : localPath.trim(), direction: folder.mode === 'Mirror' ? direction : null, paused,
          expectedRevision: startRevision, conditions: { unmeteredOnly, chargingOnly, batteryNotLow },
          ...(photos ? { media: { ...media, albums: media.all ? [] : media.albums } } : {}),
          ...(pim ? { collections: { ...collections, collections: collections.all ? [] : collections.collections, pastDays: pim === 'Calendars' ? collections.pastDays : null } } : {}),
          ...(phonesOnly ? {} : { excludes }),
        })
      } catch (err) {
        if (!isConflict(err)) throw err
        setConflict(true)
        return
      }
      if (movingFrom) {
        try { await detachFolderDevice(folder.id, movingFrom.deviceId) } catch (err) {
          // The new device is in; only the removed one's row is left.
          action.setError(`The device was added, but ${movingFrom.deviceName} could not be taken out of the folder (${errorMessage(err, 'no answer')}). Cancel, then remove it from its row.`)
          return
        }
      }
      saved = true
    }, { fallback: 'Could not save.' })
    if (saved) onSaved()
  }

  const title = existing ? `${existing.deviceName} in ${folder.name}` : movingFrom ? `Move ${movingFrom.deviceName}'s settings` : `Add a device to ${folder.name}`

  if (!existing && available.length === 0)
    return (
      <Dialog title={title} onClose={onCancel}>
        <Empty>
          {phonesOnly
            ? `All your phones are already in this folder (only phones back up their ${photos ? 'photos' : pim === 'Contacts' ? 'contacts' : 'calendars'}). Add a phone on the Devices page.`
            : 'All your devices are already in this folder. Add more devices on the Devices page.'}
        </Empty>
      </Dialog>
    )

  return (
    <Dialog title={title} wide onSubmit={() => void save()} onClose={onCancel}
      actions={<button type="submit" disabled={action.busy}>{existing ? 'Save' : movingFrom ? 'Move here' : 'Add device'}</button>}>
      {movingFrom && (
        <p className="hint">
          {movingFrom.deviceName} was removed from your account. The device you choose gets its settings, and {movingFrom.deviceName} leaves
          the folder. The stored data stays as it is.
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
        {!phonesOnly && <label className="path-field">
          Folder on the device
          <span className="input-with-button">
            <input value={localPath} onChange={e => setLocalPath(e.target.value)} required maxLength={1000} placeholder={placeholder} />
            <button type="button" className="secondary small" onClick={() => setBrowsing(true)} disabled={!deviceId}
              title={browse && browse !== 'Available' ? BROWSE_HINTS[browse] : 'Pick the folder on the device'}>
              Browse…
            </button>
          </span>
          {browse && browse !== 'Available' && !browsing && (
            <span className="hint">{BROWSE_HINTS[browse]}{browse === 'Wakeable' ? '' : ' Type the path instead.'}</span>
          )}
        </label>}
        {folder.mode === 'Mirror' && (
          <label className="full">
            Direction
            <select value={direction} onChange={e => setDirection(e.target.value as MirrorDirection)}>
              <option value="Upload">Upload: this device is the original</option>
              <option value="Download">Download: this device gets a copy</option>
            </select>
          </label>
        )}
      </div>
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
      {phonesOnly && deviceId && (
        <SelectionFields key={deviceId} kind={photos ? 'Photos' : pim!} deviceId={deviceId} deviceName={deviceName} waking={browse === 'Wakeable'}
          media={media} onMedia={setMedia} collections={collections} onCollections={setCollections} />
      )}
      <label className="checkbox">
        <input type="checkbox" checked={paused} onChange={e => setPaused(e.target.checked)} /> Paused
      </label>
      <fieldset className="fieldset">
        <legend>
          Run by itself only
          <InfoTip>Scheduled runs, file changes and wake-ups wait for these; Sync now does not. Computers honour the power rules, and metered networks on Linux.</InfoTip>
        </legend>
        <label className="checkbox">
          <input type="checkbox" checked={unmeteredOnly} onChange={e => setUnmeteredOnly(e.target.checked)} /> On Wi-Fi
        </label>
        <label className="checkbox">
          <input type="checkbox" checked={chargingOnly} onChange={e => setChargingOnly(e.target.checked)} /> While charging
        </label>
        <label className="checkbox">
          <input type="checkbox" checked={batteryNotLow} onChange={e => setBatteryNotLow(e.target.checked)} /> When the battery is not low
        </label>
      </fieldset>
      {!phonesOnly && deviceId && (
        <details className="advanced" open={presetId !== '' || undefined}>
          <summary>Advanced</summary>
          {presets.length > 0 && (
            <div className="form-row">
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
            </div>
          )}
          <div className="ignore-section">
            <span className="input-with-button">
              <span className="hint grow">
                {excludes.length === 0 ? `Nothing is ignored on ${deviceName} besides the folder's excludes.`
                  : `Ignored on ${deviceName}: ${excludes.slice(0, 5).join('  ')}${excludes.length > 5 ? `  … ${excludes.length - 5} more` : ''}`}
              </span>
              <button type="button" className="secondary small" onClick={() => setIgnoring(true)}>Choose what to ignore…</button>
            </span>
            {ignoring && (
              <IgnoreDialog key={deviceId} deviceId={deviceId} deviceName={deviceName} root={canBrowse(browse) ? localPath : ''}
                folderExcludes={folder.excludes} value={excludes} waking={browse === 'Wakeable'}
                note={browse && !canBrowse(browse) ? `${BROWSE_HINTS[browse]} Type patterns instead.` : undefined}
                onDone={p => { setExcludes(p); setIgnoring(false) }} onClose={() => setIgnoring(false)} />
            )}
          </div>
        </details>
      )}
      {conflict && <ConflictNotice onReload={onReload} />}
      <ErrorMessage error={action.error} />
    </Dialog>
  )
}
