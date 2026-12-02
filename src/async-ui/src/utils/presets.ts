import type { BrowsePlace, FolderPreset } from '../api'

/** A preset on one device: the path it fills in, and on which starting point (an SD card's label). */
export interface ResolvedPreset {
  path: string
  label: string
}

/** A phone's removable volume (older devices do not say: any storage not under /storage/emulated). */
export const isRemovable = (p: BrowsePlace) => p.kind === 'Storage' && (p.removable === true || !p.path.startsWith('/storage/emulated'))

/** A root path with a "/"-separated subfolder below it, in the device's separator. */
export function joinPath(root: string, subPath: string, separator: string) {
  const parts = subPath.split('/').filter(Boolean)
  if (parts.length === 0) return root
  return root.replace(/[\\/]+$/, '') + separator + parts.join(separator)
}

/**
 * Where a preset's folder is on a device with these starting points (ASync.Contracts' FolderPresets.Resolve): none when it has no
 * such root (no SD card), one per SD card for RemovableStorage.
 */
export function resolvePreset(preset: FolderPreset, places: BrowsePlace[], separator = '/'): ResolvedPreset[] {
  const roots = preset.root === 'Home' ? places.filter(p => p.kind === 'Home').slice(0, 1)
    : preset.root === 'InternalStorage' ? places.filter(p => p.kind === 'Storage' && !isRemovable(p)).slice(0, 1)
    : places.filter(isRemovable)
  return roots.map(r => ({ path: joinPath(r.path, preset.subPath, separator), label: r.label }))
}
