# Release notes

## v1.14.0 — 2026-12-25

- **iPhone: ASync no longer ends its background slots itself:** it stopped its syncs after five minutes at most, although iOS had not ended the slot.
  Now they go on until iOS says so.
- **iPhone: no sync starts right after iOS stopped one:** the next one started at once with no time left, was frozen half way, and iOS probably closed the app for
  it. It now waits until ASync is opened or woken again.
- **iPhone: only real changes of the photo library start a backup:** iOS also reports a change when a photo is merely fetched from iCloud, so a backup kept
  calling for the next one.
- **iPhone: uploads are prepared faster:** up to four photos are read at a time, and one that iCloud has to send first no longer holds up the others.
- **iPhone: large videos no longer use up a background slot:** with iOS's queue nearly full, ASync asked the server about every video over 64 MB and counted it
  as handed to iOS. They now wait without a request, and the numbers in the log are right.
- **iPhone, activity log:** it says how long each background slot was, how much iOS still has to upload and how much space is free. The
  time of the next slot is in the iPhone's time, not UTC.
- **All apps: a lost live connection is no longer noted as a crash** when it broke while ASync was reporting what it was doing.

## v1.13.0 — 2026-12-25

- **iPhone: large backups need far fewer wake-ups:** up to 500 files or 2 GB can now wait for iOS in the background too (it was 100 files or 500 MB),
  and a long video uses all of that when nothing comes after it. The queue is filled up again as soon as a quarter is free, not only once it is
  empty. As before, 1 GB of the iPhone always stays free.
- **iPhone: ASync always answers iOS in time:** when iOS ends a background slot or a wake-up, a sync that is slow to stop (a photo still being
  read, say) no longer delays the answer, for which iOS may close the app. The next slot is asked for before the syncs start, so none is lost.
- **iPhone: the uploads iOS already has are safer:** when iOS starts ASync before the iPhone was first unlocked, the list of uploads could look empty and
  they were all taken back. A long time without the server no longer turns iOS's uploads off for an hour.
- **Why the app ended, in the log:** iPhones pass on Apple's daily report (crashes, too much memory, too long in the background, or simply closed to
  make room) and crashes of native code; Android phones (Android 11 and later) say it at the next start. What ASync did wrong is also a line in
  the web UI's Log.
- **Uploads by iOS are readable in the log:** one line per folder, such as *Photos: iOS uploaded 43 files, 1.2 GB, within 2 h 5 min; 57 waiting*, also in
  the web UI's Log. A failed upload names the file, its size and the reason with its code.
- **Problems count as warnings:** what went wrong in the iPhone's background work was logged as regular lines, so it was missing when only
  errors and warnings were looked at or shared.
- **The Activity log in the apps goes further back:** it also shows what happened before the app last started, on phones and for the agent on Windows and
  macOS. On phones it now has the background jobs, wake-ups and uploads too, and on Android *Share log…* as well.
- **Fewer repeated lines in the web UI's Log:** a wake-up's line says which folders synced or stopped and how long it took; the details are in each
  folder's own line. Lines sent later say how long ago it happened instead of a time in UTC.

## v1.12.0 — 2026-12-24

- **Look into a backup's files in the web UI:** Backup folders have *Files* beside *Snapshots*: what is on the storage now, also while the first
  backup is still running. View folders, download files or a folder as a ZIP; it is read-only.
- **iPhone: one slow file no longer holds up a backup in the background:** a photo or video that took longer to read than the half minute iOS gives (one that
  iCloud has to send first, say) could stop every run at the same place. It now goes to the end of the list, and the others go first.
- **iPhone: the activity log says why the blank screen did not keep a sync going:** that the app left the screen (the iPhone was locked, or another app
  opened), or that the app had ended while it was open, with how long it ran and whether iOS had warned about memory.
- **iPhone: the blank screen keeps the iPhone awake more firmly:** it tells iOS so again every 20 seconds and whenever ASync comes back to the front.
- **Share log… in the app's activity log:** makes a text file for a bug report, with the errors, warnings and regular lines you choose (all at first; it
  warns that regular lines may contain names of files and folders). Phones open the share sheet, computers ask where to save it. It also has what was
  written before the app last ended, and on an iPhone the crash report.
- **A device's log in the web UI:** *Devices → ⋯ → Log…* gets it from the device to read or download. The server keeps nothing; *Allow browsing folders from
  the web* on the device turns it off too.
- **Phones keep a fuller log:** Android writes one to a file, and the iPhone's has its background tasks, uploads and Files app messages as well.
- **Web UI:** *In your log* on a device's Details shows that device's lines again, and two texts that had lost a name or date have it back.
- **A stopped sync also says how many files it handed to the system,** which "0 files done" left out.

## v1.11.0 — 2026-12-23

- **Shared storage names each user's directory after their user name:** `<root>/alice` instead of `<root>/users/5`. You choose it per storage in its
  form, which shows the resulting path. `Storage__UserFolders` (`UserName` or `UserId`) sets the default for new storage. Storage and folders you
  have already stay at `users/<id>`: the update moves nothing.
- **Move on the storage…** (*Folders → ⋯*) moves an existing folder to the new place after you changed its storage's setting. It waits for running
  syncs, closes the folder until every file is moved, and goes on after a restart. Devices upload nothing again; end-to-end folders move too. The location
  for a restore without the server changes with it.
- **Changing the path of storage that holds folders asks first:** ASync does not move the files with it, and two-way folders would have taken the
  missing files for deleted ones.
- **The form advises against using all of `/data` as one storage:** use a directory in it, such as `/data/users`.
- **Backups start uploading much sooner:** new files no longer wait until the folder's snapshots are read (a minute on a phone with a long
  history). The history is read beside the uploads, several files at a time, and a run with new photos lists the storage once instead of twice. A run
  that is stopped early has sent something.
- **iPhone: the next uploads are always ready:** a backup keeps a list of the next 1,000 new files. Whenever ASync runs, even for seconds, it gives the first of
  them to iOS at once, before it looks at the server's file list. Nothing is ever overwritten that way.
- **iPhone: a sync is no longer stopped while ASync is open:** when iOS ended the permission to go on in the background, or a wake-up's time was over, ASync
  stopped its syncs even on the screen. iOS is also told about progress while there is no file to count yet.
- **A stopped sync says what stopped it,** in the message and in the activity log. The advice to ignore a run condition only appears when a condition was
  the reason.

## v1.10.0 — 2026-12-22

- **iPhone: files of any size upload with the app closed:** files over 64 MB are handed to iOS in parts of 32 MB. The phone needs temporary
  space for the parts that are waiting only, never for the whole file, and a broken-off upload loses one part at most. Until now files
  over 256 MB were uploaded only while ASync itself ran. Needs 1.10 on both the server and the iPhone.
- **iPhone: more is handed over while ASync is open:** up to 2 GB and 300 uploads can wait then (500 MB and 100 in the background), and the
  queue is topped up during a sync, because iOS holds back what is queued in the background. 1 GB of the phone always stays free.
- **iPhone: two-way folders and mirrors upload new files that way too**, not only backups.
- **iPhone: large downloads go on with the app closed:** when you leave ASync while it downloads a file over 4 MB, iOS fetches the rest in ranges of
  32 MB, and ASync puts the file together when iOS wakes it. Smaller files are downloaded while ASync runs, as before.
- **iPhone: a server restart no longer stops the uploads for an hour:** when the server or the network is away, iOS tries the same files
  again by itself after 1 minute, then less often. Only refusals make ASync upload by itself for a while.
- **iPhone (iOS 26): a sync you start goes on after you leave the app**, with its progress in iOS's own display, where you can stop it. iOS may
  still end it early; the rest then continues later, as before. (Not tried on an iPhone yet.)
- **Sync now from the web UI reaches a phone that was just put away:** for about half a minute the server took it for connected, and the request
  was lost. Now it asks the phone first and sends a push when there is no answer.
- **iPhones are woken when a folder is due**, not only once it is overdue: silently, at most once an hour (`Push__DueMinutes`; needs
  `Push__Mode=Direct`). Apple decides how many of these arrive.
- **"Transferring" instead of "Up to date"** in the apps while files are still on their way, with when the folder was last complete.
- **Apps that are too old for the server are told to update:** the server knows the oldest app version it works with (1.0.0 now) and you can raise
  it with `Clients__MinimumVersion`. An older app cannot sync until it is updated: it says so in a banner with the way to update, and once in a
  notification; the Devices page marks it *Update needed*. Released apps before 1.10 show the reason as the error of their syncs.
- **Every stored file is kept with its hash:** the server records a SHA-256 of each file it stores and compares it in three places. An upload that
  arrives damaged, or changed while it was being sent, is not stored but sent again. A download that is not what was stored is refused, and the
  file on the device stays. And the scheduled verification now reads the real files, in folders of every type, Two-way and Mirror
  included (*Edit → Advanced*: every 30 days, 10% each time, the files not read for longest first). Before, it compared the files of a Backup folder
  only by size and date, so *Verified* did not notice content that had gone bad. Damaged files are named on the folder's pill and in an alert.
  Files that are already there are read once to record their hash (up to an hour a day per folder); in Backup folders they are compared with
  the newest snapshot first. Changes made outside ASync, in Nextcloud for example, are not taken for damage.
- **Clearer stop lines and folder sizes:** a run stopped for its Wi-Fi-only condition now says what the device saw at that moment (mobile
  data, a Wi-Fi that counts as metered, or a metered network), so it no longer seems to contradict the device's status at the end of the
  line, and the log no longer reads "stopped: Stopped: …". Open-layout Backup folders (photos) show their files and snapshots ("no
  snapshot yet" until the first one) instead of a deduplicated data figure, which is always about 0 B for them.
- **No stop for a moment off Wi-Fi:** a Wi-Fi-only run that sees a metered network pauses and checks again for 5 seconds before it
  stops; nothing goes over mobile data meanwhile. A phone switching networks, or a reading iOS has not updated yet, no longer stops it.
- **iPhone: the photo library is read apart from the uploads:** reading a large library (minutes) no longer holds the uploads back or
  takes a run's few seconds. The app reads it by itself whenever it runs, even while a Wi-Fi-only folder waits for Wi-Fi, and the
  Photos folder uploads what is known so far straight away, again every 20 s as more is read; the first snapshot is made once the
  whole library is known. Nothing is deleted from the storage while it is being read.

## v1.9.0 — 2026-12-20

- **iPhone uploads go on while the app is closed or the phone is locked:** new files of Backup folders, photos above all, are now handed
  to iOS, which uploads them by itself, the way other photo backup apps do it. Whenever ASync is open or woken it hands over the next
  files. This needs 1.9 on both the server and the iPhone, and a folder in the current layout; files over 256 MB are still uploaded by
  the app itself. The temporary files are limited to 500 MB, are not made when less than 1 GB is free, and are deleted as soon as an
  upload ends. (Tried on the iOS simulator so far, not on an iPhone.)
- **The first photos are uploaded within seconds:** on an iPhone ASync used to read the whole photo library before it sent anything, and
  started from the beginning when iOS stopped it, so a large library might never get going. Now it uploads while it is still reading, the
  oldest photos first, and remembers what it has read. Backup folders in the older layout keep what a stopped run had uploaded, too.
- **More chances to sync on an iPhone:** a folder that syncs only *while charging* no longer makes the other folders wait for the
  charger; a folder that was stopped before it was through asks iOS for the next slot soon; and with the new setting *Wake ASync when
  this iPhone moves* (off unless you turn it on) iOS also wakes ASync when the phone has moved a few hundred metres. It needs the
  location permission *Always*; ASync does not read, keep or send where you are.
- **Sync now only suggests ignoring what is in the way:** in the apps and the web UI, only the conditions that do not hold right now are
  ticked, and the text says that a tick means *ignore*.
- **Photos that are only in iCloud are no errors:** with folders in the current layout, originals that could not be downloaded yet were
  reported as errors. They wait for a later run.

## v1.8.0 — 2026-12-18

- **A sync stops when the folder's conditions are lost:** *Wi-Fi only*, *while charging* and *battery not low* were only checked
  before a sync started, so a Wi-Fi-only folder could carry on over mobile data. Now the sync stops at once when the device
  leaves Wi-Fi (no retry goes out over mobile data either), and after about a minute when it is unplugged or the battery gets low.
  The folder says why it waits and goes on as soon as the condition holds again, with large files continuing where they stopped;
  on a network that keeps changing it waits a little longer each time. Conditions you ignored in *Sync now* stay ignored.
- **Sync now for an offline phone keeps your choice:** when the web UI had to wake the phone with a push, the conditions you chose to
  ignore got lost, so the phone answered for example "Waiting for the charger", and it ran every folder. The push now says which folder
  and which conditions to ignore. Needs 1.8 on both the server and the phone.
- **An interrupted Sync now keeps your choice too:** on an iPhone a sync stops about 30 seconds after you leave the app. The rest then
  waited for the conditions you had chosen to ignore ("Waiting for the charger" on opening the app again). What is left of a *Sync now*
  now ignores the same conditions until it is through, you stop it, or 12 hours have passed (or the app was closed).
- **Blank screen on phones:** *Settings → Blank screen* keeps the app open behind an all-black screen, for long syncs that the phone
  keeps stopping in the background (an iPhone gives them about 30 seconds). The phone stays awake and an OLED screen does not wear. Tap
  twice to come back.
- **Wi-Fi only works on Windows:** ASync now sees connections that Windows treats as metered. (On a Mac the rule is still ignored.)
- **Releases no longer build everything again:** CI builds and tests each part once for the same sources, on a `ci/` branch,
  on `main` or for a pull request, and a version tag publishes those packages. Macs and Windows runners are only used when
  something they build has changed. The Docker images and the GitHub Release now come out together, with the .ipa in the
  release (and in `SHA256SUMS`) from the start, and the iPhone app goes to TestFlight without waiting for a Mac.
- **Older clients are tested against a new server:** CI runs the last released `async-cli` against each server change, so a
  change that would break installed clients shows before a release.
- **`async-cli` and the app wait longer for a busy agent:** up to 10 seconds instead of 2 before they say that it does not answer.

## v1.7.0 — 2026-12-18

- **iPhone wake-ups find their folders:** when iOS started the app fresh for a push or a background task, the app opened its
  live connection first and only then asked for its folders, so a slow connection could end the wake-up with nothing synced
  ("no folders (signed out, or the server did not answer)"). It now does both at once, gives up on a request that is never
  answered, and tries again within seconds when the network is not up yet. The other apps and `async-cli` start the same way.
  If it still happens, the log now says that the folder list did not arrive in time.

## v1.6.0 — 2026-12-18

- **Purges and conversions survive a slow database:** when PostgreSQL did not answer in time ("The operation has timed
  out"), a purge could end as failed, and a backup repository whose conversion had just finished could stay at
  "This folder already has the open layout" with its devices paused. Both are now tried again and completed; a conversion
  stuck that way completes by itself after the update. The server also waits longer for the database (60 seconds) and keeps
  a few connections open, unless the connection string sets `Timeout`, `Command Timeout` or `Minimum Pool Size`.
- **Android emulator test:** when the emulator has no mobile network with Wi-Fi off, the test still makes the file its Wi-Fi
  checks wait for (it failed v1.5.0's run though the app was fine).
- **TestFlight:** when App Store Connect refuses to add a build to the public group, the log says what it reports about
  the build (its state, export compliance, beta review), to find out why v1.4.0 and v1.5.0 were refused.

## v1.5.0 — 2026-12-17

- **Sync now asks which conditions to ignore:** when a folder has *Run by itself only* conditions on a device (Wi-Fi,
  charging, battery not low), *Sync now* first asks which of them to ignore this time, each with whether it holds now
  ("Not now: on mobile data", "Holds now: charging"). It does so in the apps (the folder's *Sync now*, *Sync all* and the
  tray's *Sync now*) and in the web UI, where the state comes from the device's last report. All are ignored unless you
  untick some, so one click and *Sync now* run as before. If a condition you kept does not hold, the folder does not start
  and you are told why: at the top of the app and in a notification, or in the device's row in the web UI ("Did not start:
  Waiting for Wi-Fi…"). It then syncs by itself once the condition holds. `async-cli sync --keep-conditions
  wifi,charging,battery` does the same from a terminal.
- **See and stop running syncs:** the web UI's Folders page shows *Syncing* (or *Backing up*) next to a device while it runs
  the folder, with a *Stop* button in place of *Sync now*, and *Waiting* when the device's conditions hold its runs back.
  In the apps a running folder's card shows *Stop* in place of *Sync now*; `async-cli stop [--folder N]` stops runs from a
  terminal. A stopped run keeps what it transferred, and the folder continues when it is next due.
- **TestFlight:** adding an uploaded build to the public tester group now retries when App Store Connect answers 404 for a
  build it has just listed as processed, which kept v1.4.0 from the public testers. It retries for up to 15 minutes, also
  through Apple's other endpoint for the same link.

## v1.4.0 — 2026-12-17

- **Permissions in the phone apps' Settings:** one *Permissions* card lists everything ASync may ask for, one compact row each
  with a short line ("Allow this to back up all photos or chosen albums.") and the details behind its ⓘ: background sync
  (Android's battery optimisation, iOS's Background App Refresh), photos and videos, contacts and calendars on both phones; on
  Android also All files access, the location in photos, adding contacts and events back for a restore, notifications,
  background data with Data Saver on, and keeping permissions while the app is unused; on iOS the local network, which a
  server on your home network needs. Allow everything you want on the phone, then set up the folders from the web. Refused
  once, the button opens the system settings; with partial access (*Select photos*, *Limited Access*) it leads to full access.
  The battery and All files access moved here from their own cards; *Background sync* keeps wake-ups and the reminder.
- **Fixed: *Sync now* on a backup folder of an offline phone did nothing.** The web UI woke the phone, but with the wake-up for
  "another device changed something", which skips backups (Photos, Contacts, Calendars, Backup folders): the log said "no folder
  to run". It now sends its own wake-up that runs every folder; phones still on 1.3 get one that does the same there.
- **Fixed: the Devices page showed "Charging, %"** without the battery level.

## v1.3.0 — 2026-12-16

- **Network and battery on the Devices page:** each device shows whether it is on Wi-Fi, mobile data or offline, whether it
  is charging, and its charge (or Low Power Mode), as of its last sync or wake-up. Phones send this only with something they
  do anyway, never on a timer.
- **Every sync attempt in your log**, with what started it and the network and battery then, including the ones that did not
  start ("not started: Waiting for Wi-Fi", "Another device is syncing"), stopped runs, and each wake-up and background slot
  a phone got and what it did. Lines a phone could not send while offline follow later. *Details… → Sync attempts* on the
  Devices page opens a device's lines.
- **Wake-ups you can check:** the server logs every wake-up it sent and Apple or the push server accepted, and on an iPhone
  *Send wake-up* also brings the app online for a moment, so the Devices page shows it as *Online* when it arrived.

## v1.2.0 — 2026-12-15

- **iPhone: the first TestFlight build with 1.1.0's fixes** (1.1.0 itself did not reach TestFlight): the app no longer
  closes a few seconds after you switch away from it, so you can leave it to copy the server address or the code and come
  back. If it still closes, the Files app shows *ASync crash report.txt* under *On My iPhone › ASync*: please send it.
- **Releases no longer stall when GitHub has no Mac free:** a build job that never got a machine is run again by itself
  (up to twice), so the release and the TestFlight upload follow without anyone starting them again.

## v1.1.0 — 2026-12-15

- **Apps, less crowded:** explanations moved behind small ⓘ icons next to what they explain: tap or click one to read it.
  The add-folder form, Settings, the folder cards (Locked, Not set up yet), the conditions dialog, the photo and calendar
  choices, enrolling and the agent setup are shorter. Problems and what needs doing are still shown as text.
- **Web UI, less crowded too:** the same ⓘ icons replace the explanations under the fields of the folder, device, storage and
  alert forms and the Log pages.
- **Pickers in their own dialogs:** in the web UI, *Browse…* (a device's folders), *Choose albums…* (and accounts, calendars)
  and *Choose what to ignore…* open over the form instead of inside it, so only their list scrolls; Cancel leaves the form as it
  was. In the apps, the albums, accounts or calendars to back up are a dialog of their own too.
- **Apps:** *Sync all* and *Pause all* moved to the top bar; a folder's long path takes one line (tap it to see it whole); the
  folder types show only their names, with the chosen one explained once under them; the phones' "sync in the background"
  prompt is a slim banner.
- **iOS: a crash report you can read.** When the iPhone app stops because of an error, it writes what happened to
  *ASync crash report.txt*, which the Files app shows under *On My iPhone › ASync*. Send that file along with a bug report.
- **iOS: the TestFlight app no longer closes a few seconds after you leave it** (seen before it could even be enrolled):
  iOS stopped it for holding a file lock in the storage it shares with the Files app location. The app holds none now.
- **Keyboards:** the server address and the code are no longer autocorrected, and the server address gets the keyboard for
  web addresses; on the iPhone no text box offers suggestions.

## v1.0.0 — 2026-12-15

- **A log of your own:** everyone has a Log page in the web UI with what their devices, folders and account did. Large uploads
  show the file's own path there, not the temporary one. The admins' page is now called *Server log*.
- **Server log:** filter by user and by *user/device*, so two people's "laptop" are told apart; folders are listed the same way.
- **Version numbers** are now X.Y.Z: X for major changes, Y for every release, Z for the same release built again (only
  TestFlight needs that, since its builds expire). In TestFlight the app is "1.0 (1.0.0)".
- **iOS:** built with Xcode 27.2 and the iOS 27 SDK (Apple requires it from April 2027), and declares the scene life cycle that SDK insists on.
- **iOS, in the background:** when iOS says the app's background time is up, ASync now always answers in time, even
  when stopping a running sync takes long. The Files app location is no longer added again at every start.
- **TestFlight never runs out:** every 10 days a workflow looks at the newest build, and when it is older than 79 days builds the
  last release again and uploads it (1.0.0 → 1.0.1).
- **Public TestFlight testers** get every release too: it is submitted for Apple's TestFlight review by itself.
- **iOS builds on GitHub take less time:** the simulator test and the device build run side by side, the simulator's app is built
  once and used again while its sources stay the same, one part of the test can run alone, and sources that passed the test are not
  tested again for `main` and the version tag.

## v0.2.3 — 2026-12-13

- **The iOS icon** fills its square (the App Store takes no transparency).
- **TestFlight:** the iOS app carries the privacy manifest App Store Connect asks for, and `scripts/apple-signing.cs` sets up
  its signing (certificate, profiles, GitHub secrets) from an App Store Connect API key, without a Mac. Once that is done,
  version tags upload the app to TestFlight. README: "Publishing the iOS app to TestFlight".

## v0.2.2 — 2026-12-13

- **Very long file names** (more than about 210 bytes, e.g. 110 Cyrillic letters) no longer fail with "The path … is too
  long": converting a folder, restoring, replacing a file whose earlier version is kept, and conflict copies. A conversion
  that stopped at such a file continues by itself after the update.

## v0.2.1 — 2026-12-12

- **A Log page in the web UI** (admins): what the server is doing, newest first and following live, like the apps'
  Activity log: syncs and their results, devices connecting, sign-ins, uploads, background jobs and problems, with
  filters by level, folder, device, part of the server and text. The server keeps its last 5,000 lines in memory.
- **Links that add a device:** the *Add device* dialog offers its code as a link, `async://pair?s=<server>&c=<code>` (*Open in
  the ASync app*, *Copy link*). The desktop app now opens these links too, as the Android and iOS apps do: it comes up with
  the server and code filled in. `async-cli enroll "<link>"` takes one as well, and a device that is already added says so.
- The server now also logs syncs starting and finishing, devices connecting and disconnecting, sign-ins (refused ones as
  warnings), and folders created and deleted.

## v0.2.0 — 2026-12-12

A cleanup release: the same ASync with fewer screens, options and moving parts, one look on the web and in the apps,
and folders kept as ordinary files on the storage.

**New**
- **Folders are ordinary files on the storage.** A new folder is the folder itself on its storage, so Nextcloud, an SMB
  share or a bucket shows it as it is; ASync keeps its history beside it in `.async/`. Backups keep deduplicated
  snapshots there (a replaced file's old version moves into the history instead of being uploaded twice), a file another
  app adds is in the next snapshot, and files already on the storage are taken over without uploading them again (the
  server compares contents). Photos go to `2026/05/IMG_1234.jpg` by default (*Advanced → Where photos go*); contacts and
  calendars are files too. Design: `docs/design/open-layout.md`; README: "Moving from Nextcloud".
- **Encryption for every folder and mode:** *None* (the new default), *Encrypted with the server's key* or *End-to-end*.
- **Convert…** in a folder's ⋯ menu turns a Backup folder of an earlier version into an ordinary folder (every snapshot
  kept) or changes a folder's encryption in place; it runs in the background and continues after a restart.
  Conversions that involve end-to-end encryption run on a device: `async-cli convert`.
- **Reclaim…** a device after a reinstall: the earlier device carries on with its folders, history and alerts.
- **Sync now** per device in a folder (wakes a phone if it is offline), and **Move to…** for a removed device's place
  in a folder.

**Changed**
- **The web UI:** create, edit and delete happen in dialogs; rare actions are in a ⋯ menu and rare settings under
  *Advanced*; folder cards show at most two pills; one *Add device* dialog (codes, approving a code, open codes); usage
  only on Storage, problems only on Alerts; questions open in the page instead of the browser's pop-ups. Pages update
  from live events instead of polling and load faster (split into chunks).
- **The apps look and speak like the web UI:** the same words and pills, folder cards with their main buttons and a ⋯
  menu, dialogs in one style, *Add folder…* in the web form's order, one icon set, a shorter Settings page, and one
  level drop-down in the log.
- `async-cli status` describes the agent in the app's words; `restore` without `--snapshot` takes the newest snapshot
  of the device or of the whole folder.

**Removed**
- Bearer-token download routes for snapshots and plain files (downloads use links), `GET /api/purges/{id}`, and
  everything kept for older apps, agents and servers, including the one-time move of Android installs from before
  v0.1.6 and of the iOS store into the app group.
- Web: the Devices page's separate approve-code and enrollment cards, the folder problems banner and usage card, the
  Users page's *Sign-in* column, the sidebar credits, the Account identity card, the "added from" note.
- Apps: the Settings button that opened the web UI (the top bar and the tray have it), the separate Updates card, the
  pid in the agent line, the inline Restore/Conditions/Stop-syncing panels.
- Unused data: `Folder.CreatedByDeviceId`/`CreatedByDeviceName` (migration `DropFolderCreatedByDevice`) and three DTO
  fields nothing read.

**Fixed**
- Two-way folders with encryption (the server's key or end-to-end) downloaded nothing that other devices changed: "Sync
  now" said "0 down" (seen on the iPhone). Also on the phones: a reclaimed device's app reconnects for live updates at
  once, and the restore list marks the phone's own snapshots "this phone" again. The iOS and Android apps are now tested
  on GitHub (simulator and emulator).
- A phone backup no longer stops with "would delete N of N files" after you choose fewer calendars or albums: a Backup run keeps what it removes in the history.
- The desktop app follows the agent live again (enrolling, folders attached in the web UI, sync progress).
- A folder whose local folder became unreadable now fails and notifies instead of reporting "up to date".
- WebDAV (Nextcloud) listings with spaces or escaped characters in names on Linux servers.
- A conversion run on a device left the old repository's empty directories behind.
- A device's alert pill in a folder was red for every kind but *Overdue*; a removed device in a folder offered an *Edit*
  that failed.

## v0.1.9 — 2026-12-07

- ci(ios): the photos smoke test also accepts "No changes since snapshot …" after a photo leaves the album (the change
  observer may have made that snapshot by itself already); it was the only failing check, so tags got no iOS .ipa since v0.1.6.
- ci(android): **the APK is signed with a permanent release key** (CI secrets) instead of the runner's throw-away debug
  key, so a new version installs over the old one. Phones with an earlier APK need one last uninstall (and the device
  enrolled again); after that, updates install normally. `ANDROID_KEY_PASSWORD` defaults to the store password.

## v0.1.8 — 2026-12-07

- feat: **what a run is doing.** A sync or backup names its current step with a live count (scanning the local folder,
  listing the storage, comparing, applying N changes: uploading/downloading, cleaning up, reporting) on the folder's card
  in the apps and in `async-cli service status`, instead of a bare progress bar and "Starting…". The agent's log gets a
  line when each step starts and one with how long it took.
- feat(apps): **activity log.** ☰ in the app's top bar opens what the agent is doing, newest first and following live: run
  steps with durations, results, skipped folders and problems, with an error's details on demand. Filters by level, folder
  and text, *Pause*, and *Older lines*. The agent keeps its last 5,000 lines in memory (new control operation `logs`). The
  same page on Android and iOS (the message goes under the time and folder on a narrow screen). The top bar's *Web UI*
  (now with a globe icon), *Log* and *Settings* buttons collapse to their icons when the window is narrow.

## v0.1.7 — 2026-12-03

- fix(app): a folder preset joins its path with the separator of the device's system, not of the machine running the code
  (it only showed in the app's tests on Windows).
- ci: **faster builds.** The Docker images are compiled on the build machine's own platform instead of emulating arm64,
  pushes to `main` fill the NuGet, npm and Docker layer caches that release builds start from, and the end-to-end test
  builds its images from the same layers.
- feat: **presets, and what each device ignores.** Attaching a device to a folder in the web UI, and *New folder* / *Add to a
  folder* in the desktop and Android apps, can start from a preset for the device's system. The presets are: Windows user folder
  or personal files only; macOS home or personal files only; Linux home or personal files only; Android internal storage without
  the Android folder or with Android/media; SD card without the Android folder; SD card camera photos. A preset fills in the
  folder and what the device leaves out, such as caches, locked system files, cloud drives and the Android folder. A device
  whose system is not known (the CLI agent) is offered all of them. A new tree view, *Choose what to ignore…* in the web UI and
  the apps and *Ignored here…* on each app folder card, shows the folder's files and folders with ticks: untick one to leave it
  out on that device. You can also type patterns such as `*.tmp`. What a device ignores is its own: other devices keep syncing
  it, and nothing is deleted. The server keeps it with the device's membership (database migration `DeviceExcludes`).

## v0.1.6 — 2026-11-27

- feat(apps): **stop syncing a folder from the device.** Each folder card in the Android, desktop and iOS apps has *Stop
  syncing here…*: after you confirm, this device leaves the folder. Its files stay on the device and on the server, and the
  folder carries on for your other devices. It works even with *Adds folders* off; the server no longer needs that switch for
  a device to leave. A folder that was already deleted or detached on the server is dropped from the device, where before
  this gave an error.

- perf(sync): **a run that finds nothing changed writes nothing on the device.** A two-way or mirror folder's sync state
  (`sync-state.json`, several MB on a large folder) was written at the end of every run, even when nothing changed: it is now
  written only when something in it changed. A backup that finds nothing changed since its last snapshot makes no new snapshot
  (and forgets none); it reports "No changes since snapshot …" and counts as a successful run, so overdue detection is
  unaffected. Measured on 100,000 small files: see `docs/orchestration/test-records/task-26/`.
- feat(sync): **wait after changes.** Two-way and mirror folders have a new setting in the web UI's folder form and in the apps'
  *New folder…*: how long a device waits after you change files before it syncs them (*Immediately*, as before, or 1, 5, 15 or
  30 minutes). Every change restarts the wait, so a burst of saves becomes one sync, and files that keep changing still sync at
  the latest after a cap (10 minutes, or four times the wait). Longer waits mean fewer runs and fewer stored versions, but on
  two-way folders more chance of a conflict with another device. While changes wait, the apps and the web UI's *Folders* page
  say *Changes waiting* and when they will sync. Also fixed: a file written without pause (a log) no longer keeps the watcher's
  sync from ever starting.
- perf(sync): **runs look only at what changed.** The agent records which files and directories change in each folder, and a run
  looks at just those instead of reading through the whole folder; a backup reuses what it stored for directories nothing changed
  in. On 100,000 files with 10 edited: a two-way sync 1.5 s → 0.9 s, a backup 1.3 s → 0.3 s (warm cache; much more on a phone
  or a cold disk). The folder is still read in full when changes may have been missed (the first run after a start, an overflow
  of the watcher, too many changes at once), with the reason in the log. A file that cannot be looked at is never taken for
  deleted. On Linux, very large folders may need a higher `fs.inotify.max_user_watches`; the log says so.
- perf(sync): **the storage is not listed on every run.** The server keeps a log of what changed in each two-way and mirror
  folder (every change made through ASync: devices, the web UI's restores, the Android and iPhone Files apps), and devices ask
  it what is new since their last run instead of listing the whole storage (on WebDAV one request per directory). On 100,000
  files with 10 edited: 0.9 s → 0.4 s with the server in the same machine, far more over a network. The log is kept for a month
  (at most 100,000 entries per folder); a device that missed more than that lists in full. Files put on the storage directly,
  outside ASync, are seen at the next full rescan.
- feat(sync): **an occasional full rescan.** A new folder setting, *Read the whole folder* (twice a day by default), makes
  devices read through the whole folder now and then although they follow what changed, so a change watching missed shows
  within hours. Devices spread it out so they do not all do it at once, and phones do it only on Wi-Fi and the charger.
- feat(ios): **your ASync folders in the iPhone's Files app.** With a signed build (iOS 16 and later), *Files → Browse* has the
  location **ASync — <your server>** and every app's file picker reaches it: two-way folders to browse, open, save, rename, move
  and delete (an overwritten file keeps its old content as a version, a deleted one goes to the folder's trash), mirror folders
  and backups (one folder per snapshot) read-only, files fetched when opened and large ones streamed, changes from other devices
  shown as ASync hears of them. The sideloaded unsigned .ipa cannot have it (it needs an app group, which only a paid Apple
  account signs): it works as before and *Settings* says "The Files app location needs a signed build". Also: picked folders in
  iCloud Drive or another app's storage are read even when their files are not downloaded to the iPhone yet (ASync asks the
  provider for them).
- fix(android): the Files app could keep showing an old listing of a directory after a change (a fetch that finished very fast
  stayed registered as running, and every later listing of that directory returned its result).
- feat(ios): **the iPhone backs up its contacts and calendars.** *Contacts* and *Calendars* folders work on the iPhone as on
  Android: everything, or the accounts (the iPhone itself, iCloud, Exchange, CardDAV) and calendars you choose in the web UI from
  the iPhone's own lists, and for calendars how far back (two years by default). Each contact is a vCard with its photo, labels
  (iOS's own, such as *iPhone* or *Main*, and yours), birthday and other dates, messaging and social profiles and groups; each event
  an iCalendar file with its repetitions, the occurrences you moved or deleted, alerts and guests. Unchanged contacts are not read
  again, so their photos cost nothing after the first backup. Changes are backed up within seconds while ASync is open, and
  otherwise in iOS's background slots. *Restore into the contacts… / calendars…* adds them back into the account or calendar they
  came from (on a new iPhone, the one of the same name, such as iCloud's), or one you choose, skipping what is there and never
  changing or deleting anything. Limits set by iOS: contacts' notes are not backed up (only apps Apple approves may read them),
  guests cannot be put back by an app (they stay in the backup), and with *Limited Access* only the contacts you share with ASync
  are backed up. The Birthdays calendar is left out: it is made from the contacts.
- fix(test): the iOS smoke test's background-task check waits for the task's own result instead of reading it once (it raced
  when a server event ran the folder first).
- feat(ios): **the iPhone backs up its photos and videos.** A *Photos & videos* folder works on the iPhone as on Android: all
  photos and videos or the albums you choose in the web UI from the iPhone's own list (your albums and system albums such as
  Favorites, Screenshots, Videos, Selfies, Live Photos, Portrait), without videos or screenshots if you like. Each photo is kept as
  it is, with everything that belongs to it: the original, a Live Photo's video, your edit as iOS renders it and a RAW, beside a
  small `.json` of its details; a photo in several albums is stored once. With iCloud Photos' *Optimize iPhone Storage*, originals
  that are only in iCloud are downloaded for their first backup (only on Wi-Fi for a Wi-Fi-only folder; *Download originals from
  iCloud* on the Photos screen turns it off) and a photo that cannot come down now simply waits for a later run: nothing is lost or
  taken for deleted, and a favourite or an album change never downloads a photo again. New photos are backed up within seconds
  while ASync is open, and otherwise in iOS's background slots. *Limit Access* is explained, with *Choose photos…* to change the
  selection. *Restore into the library…* puts photos back with their date, location and favourite mark, Live Photos as Live
  Photos, into their albums (made when missing), skipping what is there.
- feat(ios): **the iPhone syncs in the background.** Folders run when iOS gives the app background time (a short refresh slot
  and longer slots, usually overnight on the charger; how often is iOS's decision: more for apps you use, rarely in Low Power
  Mode, never after closing the app from the app switcher), every time you open the app, and while it stays open when they are
  due. A run that started while the app was open carries on for a while after you leave it, and large files continue where
  they stopped. Folder conditions now work on the iPhone (Wi-Fi only: cellular, hotspots and Low Data Mode count as metered;
  while charging; battery not low, which Low Power Mode counts as). The iPhone reminds you when a folder has not synced for the
  days chosen in Settings (3 by default), and asks for the notification permission from a card on the dashboard. *Back up
  now* is a home-screen quick action and an `async://sync` link for Shortcuts automations. Server wake-ups through Apple push
  need a build signed with push (the sideloaded .ipa has none and simply does without) and a server with
  `Push__Mode=Direct`, which now sends APNs pushes itself with your `Push__Apns__*` key (see README "Push").
- feat: **An iOS app, first version (sideloaded).** `ASync-<version>-unsigned.ipa` installs with SideStore or AltStore on iOS 15
  and later. Add the iPhone with a scanned QR code (the app's scanner or the Camera app), an `async://pair` link, the server and
  code, or a code approved on your computer; its key is made in the Secure Enclave and what the app stores is sealed with a
  Keychain key. Folders live in the app's own *On My iPhone › ASync* folder or in any folder picked with the system's picker
  (iCloud Drive and other apps' storage too), kept across restarts; *New folder…*, *Add to a folder…*, *Sync now*, end-to-end
  setup and unlocking work as on Android, and the web UI's *Browse…* lists the app's folder. Syncing happens while the app is
  open; background syncing, photos, contacts and calendars come next. Built and tested on GitHub's macOS runners (a simulator
  run with a real server), only when the iOS app changes or someone asks for it (`ios-ci/*` branches), so other work never waits
  on a Mac; the .ipa joins a version's release once it is built.
- feat: **Back up contacts and calendars from your phone.** Two new kinds of folder, *Contacts* and *Calendars* (in the web UI and
  in the phone's *New folder…*), back up the phone's address book and calendars: everything, or the accounts (Google, the phone,
  the SIM, …) or calendars you choose from the phone's own list in the web UI (asked live, or the list it reported last), and for
  calendars how far back (the last two years by default, or everything). Each contact is kept as a vCard 4.0 file with its photo,
  each event as an iCalendar file with its repetitions, changed occurrences, reminders and guests, so `async-cli restore` and the web
  snapshot browser give plain files any address book or calendar imports; the web UI also downloads a whole account as one .vcf and a
  whole calendar as one .ics. Unchanged contacts are not read again and are stored once; changes are backed up soon after you make
  them. The app asks to read contacts or calendars and explains why; it asks to add to them only for *Restore into the contacts… /
  calendars…*, which imports a chosen snapshot into the original accounts or one you pick, skipping what is already there and never
  deleting anything.
- ci: **a version tag publishes the GitHub Release itself** (no draft to publish by hand): once every test and package job
  has passed, the release goes out with every installer, archive and the APK, and installed apps offer the update at
  once.
- fix(android): **the app installs on phones that run Android in 32-bit mode.** Budget phones and Android Go editions (even
  on Android 14) said the app was "not compatible": the APK had no 32-bit ARM (armeabi-v7a) code. It now covers 64-bit and
  32-bit ARM and x86_64, on Android 8.0 and later.
- fix(android): the background folder runs have a stable worker name again (task 17 had put it on the browse wake-up
  worker by mistake). On the first start after this update the app re-enqueues the folders' scheduled work under the new
  name, so phones that already have the app keep running their folders in the background.
- feat: **the version pill links to the GitHub repository** (web UI sidebar and sign-in page, the apps' top bar), and the
  web UI has **credits**: "by CHDS · built with Claude" under the sidebar and the sign-in card, a Credits card on the
  Account page; the apps' Settings → About says the same with a link to the source code.
- ci: **the Docker Hub pages describe the images**: publishing a release fills each image's description with the README
  adapted for Docker Hub (for `async-server` how to run the server, alerts, quotas and limits; for `async-cli` how to run an
  agent; the rest as links to GitHub) and a short description.
- docs: the design plan, task briefs (tasks 1–25), planning notes, worker drafts and test records the app was built from are kept in
  `docs/orchestration/`.
- refactor(web): **a quieter, more consistent web UI.** Adding, editing and deleting always open a dialog with Cancel next
  to the main button; rarely used actions are in a ⋯ menu on each row or card, and rarely changed settings under
  *Advanced* (the folder form's timing, retention, housekeeping and excludes; a device's preset and ignores; the alert
  rules). The folder form has one type picker and retention presets (*Default*, *Keep more*, *Keep less*, *Custom*).
  Devices has one *Add device* dialog (code, approve a code, reusable codes, open codes) and a *Details…* dialog with the
  version, wake-ups and *May add folders*; *Browse…* there is gone (browsing stays in the folder form). Each fact is shown
  once: storage use on *Storage*, open problems on *Alerts* and as a count in the sidebar, credits on *Account*. Pages load
  on demand, so the first load is smaller. The API no longer returns `hasPassword` in the user list, `pushMode` in the
  alert settings or `addedFromDevice` on folders.

## v0.1.5 — 2026-11-17

- feat: **Back up photos and videos from your phone.** A new kind of folder, *Photos & videos* (in the web UI and in the
  phone's *New folder…*), backs up the phone's photo library: everything, or the albums you choose from the phone's own
  list in the web UI (asked live from the phone, or the list it reported last when it is offline), optionally without
  videos or screenshots or only from a date. Originals are kept exactly as they are, each with a small file of its
  details (date taken, size, dimensions, location, albums, favourite), in year and month directories, so a restore gives
  plain files. A photo in two albums or renamed is stored once, unchanged photos are not read again, and new photos are
  backed up soon after you take them. The app asks for access to photos and explains why (and what Android 14's *Select
  photos* means), shows how many photos and videos the last backup holds, and puts a snapshot back into the phone's
  photos with *Restore into the library…*, skipping what is still there. Several phones can share one Photos folder.
  If an album is emptied on the phone, no empty snapshot replaces the last good one; *Restore into the library…* lets you
  pick the snapshot (an older one brings back photos deleted since). Browsing folders and listing albums from the web
  are one setting on the phone.
- fix: a phone woken to be browsed from the web UI could miss a folder added or attached at that moment until its next
  reconnect; it now reloads its folders when it opens the fresh connection.
- fix: the *Devices* page fits a 1280 px window again (*Rename* and *Remove* stacked), and its screenshot is back in the
  README.
- ci: **Packages are built only after the tests pass.** The desktop/CLI packages and the Android APK now wait for the
  test, end-to-end and Windows/macOS jobs, so a failing commit no longer spends runner time on packages that the
  release would not use anyway.
- fix(test): the first v0.1.5 tag failed on Windows: eight app tests of the phone's storage paths (All files access,
  browsing, adding a folder), which are Unix paths and only run on Android, now skip on Windows. A photo-restore test
  that could read the progress before it was complete waits for it, and the app sets the progress before the
  "restoring" flag.
- feat: **Add folders from the apps.** The Android and desktop apps have *New folder…* (name; Two-way, Mirror or
  Backup; the Mirror direction; end-to-end encryption for backups; which of your storage back-ends; the directory on it,
  filled in from the name; how often it runs; and where it lives on the device, chosen with the phone's folder picker,
  All files access included) and *Add to a folder…* (one of your folders this device is not in yet, then where it lives
  here). A new end-to-end backup goes straight into choosing its passphrase; a standard one shows its recovery key once.
  The folder follows the same rules as in the web UI (no overlapping directories, only storage you may use), shows up
  there at once marked "added from <device>", and is edited or removed there as usual. Each device has *Adds folders* on
  the *Devices* page: on for phones and computers added with a one-time code or approved in the browser, off for devices
  added with a reusable code (scripted agents) and for devices added before this version; with it off, the app says
  "Allowed in the web UI under Devices". A device can only ever add itself: never other devices, storage settings or
  your account.
- fix: a CLI agent in Docker no longer offers its `/config` volume (which holds the device's key) as a place to start
  browsing from the web UI.
- feat: **Choose a device's folder from the web instead of typing its path.** *Browse…* next to *Folder on the device*
  (attaching a device to a folder, or changing where it syncs) lets the device itself list its folders, live: home,
  Desktop, Documents, Pictures…, the drives on Windows, mounted disks on Linux and macOS, a phone's internal storage and
  SD cards; folders open with a click, files are shown greyed so you recognise the place, *New folder here…* makes one,
  and *Use this folder* fills in the path. The device must be online, or a phone with UnifiedPush wake-ups, which is
  woken for it (up to 30 seconds); a phone also needs All files access. The *Devices* page shows per device whether it
  can be browsed, and typing the path always works. Only you can browse your
  devices, nothing is stored on the server, and it can be turned off per device (*Settings → Allow browsing folders from
  the web* in the apps, `async-cli browsing --off`, or `--no-browse`/`ASYNC_ALLOW_BROWSE=0` for an agent).
- feat(android): **Folders anywhere on the phone, including the top of the storage.** Android's own folder picker refuses
  the root of the internal storage, of an SD card and Download "to protect your privacy"; like FolderSync, Solid Explorer
  and Syncthing-fork, ASync can now ask for *All files access* instead. *Choose folder…* explains why in one screen and
  opens Android's switch for ASync (or keeps the system picker if you say no); with it, ASync's own picker shows the
  internal storage, each SD card and USB drive by name, and every folder on them, roots and Download included (not
  Android/data and Android/obb, which no app may read since Android 13). The server and the web UI show such a folder as
  its real path (`/storage/emulated/0/DCIM`). A folder chosen with the system picker before is offered its real path
  once the access is on, keeping its sync state: nothing is uploaded again. *Settings → Folders on this phone* shows
  whether it is on. Turned off later, those folders stop with "All files access was turned off" and nothing is deleted
  anywhere. Tried on an Android 15 emulator.
- feat(android): **ASync in the Files app.** Your folders and backups show in Android's Files app and in every app's
  file picker ("attach a file", "open", "save to") as *ASync — <your server>*, without syncing them to the phone first:
  files are fetched when you open them, kept in a 512 MB cache, and anything over 128 MB streams (videos can be skipped
  through). Two-way folders can be edited there (save, create, rename, move, copy, delete), stored exactly as a sync
  stores them: replaced files keep their old version, deleted ones go to the trash, other devices pick the change up, and
  a copy synced to a folder on the phone follows. Mirror folders are read-only there; backups show one directory per
  snapshot, newest first, to open or copy files out of (end-to-end encrypted ones once unlocked in the app). Search,
  recent files and thumbnails work; large transfers show the usual notification. It needs the server: offline, the
  folders cannot be listed. Tried on an Android 15 emulator.
- feat(android): **The Android app syncs and backs up in the background, and the server can wake it.** Folders run on
  their interval with the app closed (at least every 15 minutes, Android's shortest; also after a restart of the phone),
  and every folder runs when the app is opened. While a folder runs, a notification shows its progress with a *Cancel*
  button and Android keeps the network for it; a transfer that is cut off continues where it stopped at the next run.
  The first time, the app explains and offers to lift Android's battery optimisation for ASync (with what Xiaomi,
  Samsung, Huawei and other makers additionally need, as text). With a UnifiedPush distributor such as ntfy installed
  (*Settings → Background sync → Wake-ups*), the server wakes the phone when another device changed a folder it
  downloads, and while it is overdue; the wake-up carries no data. Without one, everything still syncs on its schedule.
  A phone notification says when a folder has not synced for 3 days (1–14 or never). Tried on an Android 15 emulator.
- feat: **Run conditions per device and folder:** *only on Wi-Fi*, *only while charging*, *not on a low battery*, set in
  the web UI's device form of a folder or in the app (*Conditions…*). Scheduled runs and wake-ups wait for them and the
  app shows why ("Waiting for Wi-Fi"); *Sync now* ignores them. Phones honour all three; computers the charging and
  battery rules, and the Wi-Fi rule on Linux with NetworkManager (ignored on Windows and macOS).
- feat(android): **The phone never needs its browser.** Everything done on the phone is in the app: the code to approve
  a new phone is entered in the web UI on your computer (the phone no longer opens its own browser), and a new
  end-to-end encrypted folder is set up on the phone itself (*Set up encryption…*: its passphrase, then its recovery
  key, shown once), which before needed `async-cli init-encryption`. The desktop app can do the same.
- feat(server): **Wake-ups through UnifiedPush.** `Push__Mode=UnifiedPush` is the new default: the server posts a tiny
  "wake" to the address a phone registered (http/https only, no redirects, 10 s), at most once a minute per phone for
  changes (`Push__ChangedSeconds`) and every 6 hours while overdue (`Push__OverdueHours`). Phones without a distributor
  are never contacted; `Push__Mode=None` turns it off. The Devices page shows which devices can be woken, through which
  server, the last wake-up, and *Send wake-up* to try it.
- fix(server): continuing an interrupted large upload could fail with "500 Internal Server Error" when a part the
  server had already stored was sent again (the device was cut off before it heard back); it is stored again now.
  Found by the end-to-end test.
- fix(android): a file written in the last 10 seconds waits for the next run, so Android touching its time once more no
  longer uploads it twice (one version instead of two).
- fix(ui): **The add-device QR code is dark on white in the dark theme too.** It was drawn in the page's pale text
  colour on its white card, which phones could hardly read.
- test: the desktop app's tests record what their fakes were asked in a thread-safe list; a plain list could fail a run
  now and then with "Collection was modified" when the app called a fake while a test read it.

## v0.1.4 — 2026-11-16

- feat(cli): **The agent runs in the background as a service.** `async-cli service install` sets it up for your
  user and starts it: a systemd user unit on Linux (logs in the journal), a LaunchAgent on macOS, a logon task on
  Windows (`--system` for a system unit, LaunchDaemon or Windows Service); `service uninstall` and `service status`
  go with it. While it runs, `status`, `sync`, `pause`, `resume`, `set-path` and `unlock` go to it over a local
  channel only your user can open (a Unix socket or a named pipe), so a folder is never synced twice at once, and
  `status` shows what each folder is doing right now, with files and bytes, its last result and its next run. A
  second `async-cli run` is refused while one runs. On Windows the device key is now encrypted with DPAPI, on macOS
  it is kept in the login Keychain; existing identities keep working and move over by themselves. The service was
  tried on Linux; on Windows and macOS it is built and unit-tested in CI but not tried on a real machine yet. The
  control channel is what the desktop app will use.
- feat: **Storage use, quotas and storage health checks.** The *Folders* and *Storage* pages show how much each
  folder takes on its storage (old versions and trash separately; for standard-encryption backups also how much
  data the snapshots hold after deduplication), your total and your use of each storage. The server counts this in
  the background every 6 hours (*Count again* asks for it now) and adds accepted uploads at once in between. Admins
  set a quota per user (*Users → Quota*) and, on shared storage, how much each user may keep there. Over a quota new
  uploads are refused (devices report a failed sync saying "Storage quota exceeded"); deleting, pruning, restoring
  and downloading keep working. Every storage is now tested every hour (again after 5 minutes when it failed). New
  alerts: *nearly full* (90%), *quota full*, and *storage failing* after two failed tests in a row (to admins for
  shared storage), each with a "back to normal" message. New settings: `Usage__ScanIntervalHours`,
  `Quotas__WarnPercent`, `Health__IntervalMinutes`, `Health__RetryMinutes`, `Health__FailuresBeforeAlert`.
- perf: **Large uploads are fast again:** up to 3 parts of a file travel at once, so the next part is on its way
  while the server stores the previous one. Resuming after an interruption works as before.
- fix(security): renewing or releasing a folder's sync lease now checks that the device belongs to the folder, and
  renaming someone else's device answers "not found" whatever the request holds. Found by new API-level tests that
  check every endpoint for who may call it and that nobody reaches another person's folders, storage, devices,
  snapshots, files or alerts (they run in CI against PostgreSQL).
- feat(cli): `async-cli prune` claims the folder's prune first, so it can still repack data when the owner is over
  quota.

- feat: **Large files in Mirror and two-way folders are transferred in parts and resume after an interruption.**
  Files over 32 MB go to the server in 16 MB parts, each stored on the storage as soon as it arrives; if the
  connection drops, the agent is stopped or either side restarts, the next sync sends only the parts that are
  missing, and the file appears on the storage only once it is complete. Downloads continue from what is already
  on the device. The server no longer keeps a copy of an upload on its own disk, and holds at most a few parts in
  memory. On S3, files over 5 GB can now be moved (versions, trash, putting an upload in place) with a multipart
  copy; SFTP and SMB stream large files instead of copying them to the server's disk first. Unfinished uploads
  are thrown away after a day without progress. `async-cli sync --progress` shows each stored part. New server
  settings: `Uploads__PartSizeMB`, `Uploads__MaxParallelParts`, `Uploads__AbandonAfterHours`,
  `Uploads__MaxSinglePutMB` (files sent in one piece, by older agents, are limited to 256 MB by default).

- feat: **Dropped snapshots now free their space, and backups are verified.** Every Backup folder is pruned
  every 7 days and verified every 30 days (nothing missing, and 10% of the stored data read back), without
  anyone asking. The server does it for folders with standard encryption; for end-to-end folders a device
  running `async-cli run` does it. Both wait while a backup or download is using the folder. Change the
  schedule, or switch it off with 0, under "Housekeeping" in the folder form. Until now repositories only
  grew, and damage was noticed only when restoring.
- feat(ui): **The Folders page shows when each Backup folder was last pruned and verified**, and a failed
  verification in red with what was found.
- feat(cli): **`async-cli prune` and `async-cli check`** do the same by hand, for one folder or all.
  `check --read-data 100` reads everything back; it lists the problems and exits with code 1 when there are
  any.
- fix: **Creating a second Backup folder within a few minutes of the first no longer fails** with "there is
  already a backup repository in that directory".
- fix: **A download from the snapshot browser no longer breaks off after a device pruned the folder.**
- fix: A backup that meets a running prune waits and retries instead of being reported as failed, and a
  backup of a very large file keeps its lock alive.
- New server settings: `Maintenance__PollSeconds` (how often the server looks for due folders, default 900)
  and `Maintenance__Enabled`.

- docs: **The documentation matches the code again.** The README no longer says the CLI agent is still to come,
  and it gains a "Known limits" section. Most important: backups with standard (Transport) encryption can only
  be opened with a key kept in the server's database, so keep a database backup. The design document
  (`AGENTS.md`) marks milestone M2 as done, describes the folder tables as they are, lists the gaps to close
  before the desktop app, and describes how devices keep backing up without push notifications.

- feat: **Backups with standard encryption survive losing the server's database.** A new Backup folder with
  standard encryption shows a recovery key once: keep it safe. With it and the storage, the backups can be
  restored without any server, and a new server can take them over with their history. Existing folders get
  one with *Recovery key* on the Folders page (after re-entering your password), which also makes a new key
  later; the previous key then stops working. Until they have one, they show a notice.
- feat(cli): **Restore without a server:** `async-cli snapshots --repo <dir>` and `async-cli restore --repo <dir>`
  open a Backup folder's directory straight from the storage with its recovery key (or an end-to-end
  passphrase). A local directory, or S3, WebDAV, SFTP and SMB with `--storage <settings.json>`. No enrolment
  needed.
- feat: **Take backups over on a new server:** creating a standard-encryption Backup folder on a directory that
  already holds backups asks for their recovery key and continues from the old snapshots. An end-to-end folder
  created on existing backups is ready at once; its devices run `async-cli unlock`.
- feat(admin): **`secrets export-folder-keys`** prints the server's key for every standard-encryption folder,
  for disaster recovery. The output opens all of those backups: keep it like the backups.

- feat: **You are told when a device stops syncing or backing up, or when something fails.** The server notices
  on its own when a device has gone too long without a successful run (by default 4 hours, or 3 times the
  folder's interval if longer), when its runs keep failing, or when a backup's verification or space freeing
  failed. Each problem is announced once, again when it is fixed, and once a day while it lasts; one message
  covers all folders, and a server restart raises no false alarms. No push service and nothing on the devices
  is needed (`Push__Mode=None`, the only mode so far).
- feat(ui): **New Alerts page**: where alerts go (ntfy, webhook with a documented JSON payload, or e-mail), each
  with *Send test*; the open problems and recently fixed ones; and your own rules. The Folders page marks devices
  *Overdue* or *Failing* and links there. ntfy tokens and webhook headers are stored encrypted and never shown.
- New server settings: `Alerts__*` (defaults for the rules, how often to look), `Smtp__*` (mail account for
  e-mail alerts) and `Push__Mode` (only `None` for now).
- fix: **A removed device's running agent now stops within a second.** It is told directly instead of waiting
  to notice its closed connection, which sometimes took 30 seconds.

- feat(ui): **Change your own password** on the new *Account* page (sidebar). The current password is required;
  every other browser you are signed in with is signed out, this one stays, and devices keep syncing. Accounts
  that only use single sign-on change their password at the identity provider.
- feat: **Admins can delete accounts** (*Users → Delete*). The confirmation lists what goes with it: devices
  (removed at once, so running agents stop), folders, personal storage, alert channels, codes and sessions.
  Shared storage stays, and so does the stored data unless you also ask for it to be deleted (typing the
  username). You cannot delete yourself or the last admin. A deleted account's sign-in stops working at once.
- feat: **Deleting a folder can delete its stored data too.** Tick *Also delete the stored data* and type the
  folder's name: the server empties the folder's directory on the storage, and nothing outside it, in the
  background, and the Folders page shows the progress and how much was removed. It is refused while a device is
  syncing the folder, and when another storage entry points into the same place. Without it, the data stays as
  before; for standard-encryption backups the page now says that the recovery key is then the only way to open
  them.
- fix: **A browser coming back with a cookie from before a sign-out or password change no longer signs you out
  everywhere.** Only a cookie that was already exchanged for a new one (a sign of theft) does that now.
- Database migration `PurgeJobs` (applied at start).

- feat(ui): **Files, old versions and the trash of Mirror and two-way folders in the browser.** *Files* on such a
  folder shows what is on the storage: walk through it and download a file or a folder as a ZIP. *Versions (n)*
  next to a file lists the copies it replaced; download one or restore it (the current file is kept as a
  version). The *Versions* tab lists every file with old versions, the *Trash* tab deleted files grouped by when
  they went, to download, restore (one or a whole group) or empty for good. A restore onto a file that exists
  again asks whether to keep both or replace it. Restores are refused while a device is syncing the folder, and
  afterwards the devices fetch the restored files at once; the page warns that a Mirror *Upload* device undoes a
  restore on its next run.
- fix(test): `SameFileTwiceFromTheTrash_TheSecondGetsANewName` failed about half the time: both deletions could
  get the same millisecond trash stamp, and their order then came down to the random suffix.
- docs: **ASync is MIT-licensed** (`LICENSE`).
- chore: the version check-bump rule in `CLAUDE.md` looks for the release tag `v<VERSION>`, not for `VERSION` on
  origin, since pushing `main` no longer releases anything.
- ci: **the test job passes reliably again.** It had failed on most runs since the storage tests came in: it
  started the tests right after `docker compose up -d`, while SeaweedFS still refused connections (about 10 s
  after a cold start), so the S3 tests failed whenever they ran early. Every test server now has a health check
  that passes only once it serves requests, and CI (and `CLAUDE.md`) start the stack with `up -d --wait`. Failed
  tests now appear as annotations and in the job summary, the TRX and the test servers' logs are uploaded as
  artifacts, all actions are on their Node 24 versions, and the runners are pinned to `ubuntu-24.04`.
- feat: **The desktop app.** `async-desktop` (Linux, Windows, macOS) replaces the CLI for people at a computer. On
  first start it installs and starts the background agent for your user (or starts a stopped one), then adds the
  device with a code from the web UI (a pasted `async://pair` link fills in the server too) or by approving it in the
  browser. It shows this device and its server, the connection, and every folder with its mode, encryption, local
  folder, live progress, last result, next run and whether the server sees it as overdue or failing; per folder *Sync
  now*, *Pause/Resume*, *Open folder*, *Change folder…* and *Unlock…* for end-to-end folders (passphrase or recovery
  key, never shown or logged). A tray icon shows up to date / syncing / a problem, with *Sync now*, *Pause all*, *Open
  the web UI* and *Quit* (which leaves the agent running); closing the window keeps the app in the tray. Desktop
  notifications when a folder starts failing, recovers, or kept both versions of a file. Settings: start at login,
  light/dark/system theme, sign out of this device. Same look and palette as the web UI. The agent's control channel
  gained `enroll`, `device-code` and `forget`, and devices can read their folders' open alerts
  (`GET /api/sync/folders/alerts`). Tried on Linux, including a scripted run of the real app on a virtual display with
  the real agent service; on Windows and macOS it is built and its tests run in CI, but it has not been tried there.
- fix: **a folder (or a directory in it) that the agent cannot read no longer counts as empty.** A two-way sync then
  deleted its files on the storage (into the storage's trash) when there were too few to trip the mass-deletion guard.
  Now the run fails with "Cannot read … (permission denied). Nothing was changed". Found by the desktop app's smoke test.
- feat: **Installers, and the desktop app updates itself.** Every release now has the desktop app for Windows (x64 and
  ARM64: `Setup.exe`, per user, no administrator), macOS (Apple silicon: `.dmg` and `.pkg`) and Linux (x64 and ARM64:
  AppImage, `.deb`, `.rpm`), and `async-cli` as one self-contained file per system plus `.deb`/`.rpm`. The app looks for
  a new version after it starts and once a day (*Settings → Updates* turns that off) and shows it in the window and the
  tray; *Install and restart* waits for a running sync to finish, stops the agent, installs the update and starts the
  app and the agent again on the new version. The `.deb`/`.rpm` are updated by the package manager, which restarts
  running agents. Uninstalling removes the agent service too and keeps your device's identity and keys (`async-desktop
  uninstall --remove-data`, or delete the config folder, removes them): Windows' uninstaller does it, on macOS and for
  the AppImage run `async-desktop uninstall`, and removing the `.deb`/`.rpm` does it for every user. Windows
  notifications now show under "ASync". The builds are not code-signed yet (the README says how to open them); signing
  switches on in CI once certificates are added. Tried on Linux (the `.deb`/`.rpm` on Debian and Fedora, the AppImage
  including an update with the agent restart); the Windows and macOS installers are built in CI but not tried yet.
- feat: **The Android app (first part: syncing while it is open).** A sideloadable APK for Android 8 and later
  (`ASync-<version>-android.apk` in the release; not in Google Play). Add the phone by scanning the QR code of *Devices →
  Add device*, by opening or pasting its `async://pair` link, with the code, or by approving it in the browser. Its key
  is made in the Android Keystore and never leaves it, and what the app stores about the device is encrypted with
  another Keystore key. Folders attached to the phone in the web UI are placed with Android's own folder picker
  (internal storage, SD cards, USB drives, other apps' storage); two-way, Mirror and Backup folders work there, with Sync
  now, pause/resume, live progress and unlocking end-to-end folders, as on the desktop. It syncs while the app is open;
  background syncing comes next. Tried on an Android 15 emulator against a real server, with a computer syncing the
  same folder and a backup restored with `async-cli`.
- refactor: the sync engine reads and writes a device's files through a "local file tree", so the same sync and backup
  code works on Android's content URIs; nothing changes for the desktop and the CLI, and the storage format is the same.
  A device run that fails for an unexpected reason no longer stops the background agent: it tries again after 30
  seconds.
- fix(ci): **the macOS package build failed** on macOS's bash 3.2, which treats an empty array as unset under
  `set -u` (`scripts/package.sh`); and a Linux-only systemd unit test now skips on Windows, where the config-path
  comparison also handles `\` separators. A desktop-argument test no longer expects a Unix path where Windows gives
  `D:\tmp\cfg`.

## v0.1.3 — 2026-11-12

- feat(ui): **New look, in the family style**: a collapsible sidebar (Folders, Devices, Storage, Users) with the
  version, your name, sign-out and a light/dark/system theme switch; flat cards, pills for mode, encryption,
  sharing and status, and the Inter font. ASync's own palette: deep plum with a fuchsia accent at night,
  lilac-white by day. Every colour comes from CSS tokens.
- fix(ui): **Long paths and error messages no longer stretch the Folders page** past the window; tables stay
  inside their cards and wrap long values.
- fix(ui): **Every page fits a phone screen** (390 px): the sidebar becomes an icon rail with a drawer, and table
  rows turn into small labelled cards.
- fix: **Snapshot ids are shown by their last 8 digits** (in sync messages, `async-cli snapshots` and the
  snapshot browser). The first digits are a timestamp, so snapshots made within a minute looked identical.
  `async-cli restore --snapshot` accepts the start or the end of an id, and says when it matches several.

## v0.1.2 — 2026-11-12

- ci: **Docker images are published only for version tags** (`v<VERSION>`; a mismatched tag fails), no longer on
  every push to `main`. `latest` now points to the newest release. Pull requests still run all tests.

## v0.1.1 — 2026-11-12

- fix: **Creating a Backup folder on failing storage** now gives a readable error instead of a 500 error (SDK
  exceptions such as `AmazonS3Exception` were not caught).
- fix(test): the SeaweedFS S3 test server gets `-volume.max=100`; the default ran out of volumes after a few
  test buckets, and every write then failed with "internal error".

## v0.1.0 — 2026-11-12

- feat: **Project scaffold**: .NET 10 solution with central package versions (Contracts, Core, Infrastructure,
  Api, Tests), a React 19 + Vite UI served by the server, a Docker image and compose file, and a CI workflow
  that builds multi-arch images. Migration `InitialCreate`.
- feat(auth): **Accounts and sign-in**, as in abook: JWT access tokens with rotating refresh cookies, the
  first account becomes admin, and admins manage users. **Optional OIDC single sign-on**, with accounts
  created automatically on first sign-in.
- feat(devices): **Device provisioning**:
  - QR and enrollment codes: one-time, or reusable for scripted CLI installs.
  - A device-code flow with an approval page for headless devices.
  - Challenge–response sign-in with per-device ECDSA P-256 keys.
  - Revocation that takes effect immediately.
  - The device list shows name, platform, version and last seen.
- docs: **Push design**: a minimal, stateless relay (one endpoint, no database) as a free Cloudflare Worker and as a .NET container, plus a direct mode for self-hosters with their own app builds. App id `ua.pp.chds.async`.
- feat(engine): **Sync engine** (`ASync.Engine`, BCL-only so it runs on iOS and Android too):
  - FastCDC chunking.
  - AES-256-GCM encryption with keyed blob ids, and key files for a passphrase, a recovery key or a
    server-held key.
  - A deduplicating repository format (packs, index, trees, snapshots, locks).
  - Backup and restore, retention policies, prune with repacking, and integrity check.
  - The plain-file layout with versions and trash for mirror and two-way folders.
- feat(storage): **Storage back-ends**: S3-compatible, WebDAV/Nextcloud, SFTP (host key pinning) and SMB
  (no mount needed), plus server-disk directories for admins.
  - Each passes a shared conformance suite against real servers (`docker-compose.test.yml`).
  - Backup and restore are verified on each.
- feat(storage): **Storage management**:
  - Personal and shared back-ends (each user gets their own area on shared ones).
  - Settings encrypted with Data Protection, and secrets that are write-only.
  - Connection tests that clearly explain a missing S3 bucket.
  - A Storage page in the web UI.
  - Migration `StorageBackends`.
- feat(sync): **Syncing**:
  - Folders (Backup, Mirror, TwoWay) on any storage back-end, with devices attached by local path.
  - A storage gateway so devices run the engine themselves.
  - Leases, and live SignalR events.
  - Three-way TwoWay sync with conflict copies and deletion safety guards.
  - Backups with retention, including end-to-end encrypted ones (passphrase and recovery key).
  - Migration `Folders`.
- feat(cli): **async-cli**: `enroll` (code or approval link), `status`, `folders`, `sync`, `run` (daemon),
  `set-path`, `pause`/`resume`, `init-encryption`, `unlock`, `snapshots`, `restore`, `forget`.
- feat(ui): **Folders page**:
  - Lists folders with each device's last sync, and updates live over SignalR `/hubs/sync`.
  - Create and edit folders; fixed fields are read-only, and a conflicting edit asks you to reload.
  - Delete folders, and attach, edit, pause or detach devices.
  - Shows the `async-cli init-encryption` hint for end-to-end folders that are not set up yet.
- feat(snapshots): **Snapshot browsing and downloads** for Backup folders with standard (Transport)
  encryption:
  - List snapshots, walk directories, download files, or download a directory as a ZIP.
  - Downloads stream from the repository under a shared lock, through short-lived download links.
  - End-to-end folders answer 409 and point to `async-cli restore`.
  - `scripts/smoke-snapshots.cs` checks it all end to end.
- feat(docker): a `/data` volume for server-disk storage; the container runs as the unprivileged `app` user.
- feat: `scripts/smoke-devices.cs` runs an end-to-end check of sign-in and every device flow against a
  running server; `scripts/smoke-storage.cs` does the same for storage management.
- feat(docker): **async-cli image** (`Dockerfile.cli`, amd64 and arm64, published by CI next to
  `async-server`). It enrolls from `ASYNC_SERVER`/`ASYNC_ENROLL_CODE` on first start, then runs `run`. Its
  identity is kept in the `/config` volume. There is a commented-out example service in `docker-compose.yml`,
  and `ASYNC_PORT` sets the server's host port.
- test: **end-to-end sync test** (`scripts/e2e-sync.sh`, CI job `e2e`). It runs a throw-away server stack
  with two CLI agents and one in Docker, and checks:
  - TwoWay with conflicts and trash;
  - Mirror both ways;
  - Transport and end-to-end Backup with byte-identical restores;
  - live updates in `run` mode;
  - revocation.
- fix(cli): every command signed in again. A few agents behind one address then hit the 30-a-minute sign-in
  limit (429). The access token is now kept in `token.json`, and device sign-in has its own, higher per-IP
  limit (240 a minute).
- fix(sync): a removed device's running agent kept its live-updates connection and retried forever. The
  server now closes the connection on revocation, and the agent stops with an explanation.
- fix(cli): `sync --folder N` for a folder that isn't assigned to the device, or `sync` with no folders,
  did nothing and still succeeded. It now says why and exits with code 1.
- fix(cli): the agent crashed when it could not chmod a mounted `/config`. Errors with the config directory
  are now one readable line.
- fix(backup): snapshots record the device name instead of the machine name, which in Docker is a random
  container id.
- fix: `async-cli --version` and the app version devices report showed 1.0.0, the .NET default. They now
  come from the `VERSION` file.
