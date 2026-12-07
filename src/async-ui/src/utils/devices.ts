import type { BrowseAvailability } from '../api'

export const BROWSE_LABELS: Record<BrowseAvailability, string> = {
  Available: 'Online · browsable',
  Offline: 'Offline',
  Wakeable: 'Asleep · wakes to browse',
  TurnedOff: 'Online · browsing off',
  NoAllFilesAccess: 'Online · needs All files access',
  Revoked: 'Removed',
}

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
