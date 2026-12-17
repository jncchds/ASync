import type { BrowseAvailability, DeviceStatus } from '../api'

export const BROWSE_HINTS: Record<BrowseAvailability, string> = {
  Available: 'Its folders can be browsed when you attach it to a folder.',
  Offline: 'Browsing needs the device online, with its app or agent running.',
  Wakeable: 'Offline for now: Browse… wakes it through UnifiedPush and waits up to 30 seconds for it.',
  TurnedOff: 'Allow browsing folders from the web in the device\'s settings (async-cli browsing --on).',
  NoAllFilesAccess: 'Choose the folder in the app, or turn on All files access on the phone.',
  Revoked: 'Removed from your account.',
}

/** Its folders can be listed now, or after waking it. */
export const canBrowse = (b: BrowseAvailability | null | undefined) => b === 'Available' || b === 'Wakeable'

/** What a request to an asleep device shows while it waits. */
export const wakingText = (deviceName: string) => `Waking ${deviceName}… it is asleep; this can take up to 30 seconds.`

const NETWORK_LABELS: Record<DeviceStatus['network'], string | null> = {
  WiFi: 'Wi-Fi', Cellular: 'Mobile data', Ethernet: 'Ethernet', None: 'No network', Other: 'Network', Unknown: null,
}

/** "Wi-Fi", "Mobile data", "Metered network" …; null when the device could not tell. */
export function networkText(s: DeviceStatus): string | null {
  const label = NETWORK_LABELS[s.network]
  if (label && s.metered && s.network === 'WiFi') return 'Wi-Fi (metered)'
  if (label && s.metered && s.network === 'Other') return 'Metered network'
  if (label) return label
  return s.metered === true ? 'Metered network' : s.metered === false ? 'Unmetered network' : null
}

/** "Charging, 82 %", "On battery, 14 % (low)", "Low Power Mode"…; null when the device has no battery it reports. */
export function powerText(s: DeviceStatus): string | null {
  const parts: string[] = []
  if (s.charging === true) parts.push(s.batteryPercent == null ? 'On power' : 'Charging')
  else if (s.charging === false) parts.push('On battery')
  if (s.batteryPercent != null) parts.push(`${s.batteryPercent} %${s.batteryLow ? ' (low)' : ''}`)
  else if (s.batteryLow) parts.push('battery low')
  if (s.lowPowerMode) parts.push('Low Power Mode')
  return parts.length ? parts.join(', ') : null
}
