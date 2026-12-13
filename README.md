# iDryve (Dragyn iPhone Dryve)

Maps the camera roll (`DCIM`) of a USB-connected iPhone or iPad to a read-only Windows drive letter, so tools that
only accept a folder path can read photos straight off the phone. The files apps share (VLC, LocalSend and others)
appear read-only on a second drive. **Download the installer:**
[iDryve-Setup.exe](https://github.com/DragynX/iDryve/releases/latest/download/iDryve-Setup.exe) (Windows 10 or 11,
64-bit).

Copyright (C) 2026 Dragyn Development, https://dragyn.org. iDryve is freeware and free software under the GNU
General Public License version 3 (see [License](#license)). Its program file is `DiD.exe`.

<img src="docs/settings.png" width="460" alt="iDryve Settings window">

## Requirements

- Windows 10 or 11, 64-bit. Setup includes the .NET runtime.
- **iTunes**, which provides Apple Mobile Device Service, which iDryve talks to over AFC. Setup requires it: without
  iTunes, iDryve's performance will be really slow. `winget install -e --id Apple.iTunes`, or iTunes in the Microsoft
  Store (https://apps.microsoft.com/detail/9pb2mz1zmb1s).
- **WinFsp** (the virtual drive driver): `winget install -e --id WinFsp.WinFsp` (needs admin).
- The iPhone or iPad trusted by this PC: plug it in, open iTunes, unlock it, tap **Trust**. iDryve names the device by
  what it reports (iPhone, iPad or iPod touch), and says "iPhone or iPad" while none is connected.

## Install

Download [iDryve-Setup.exe](https://github.com/DragynX/iDryve/releases/latest/download/iDryve-Setup.exe), which is
always the latest version, and run it (admin approval needed). Earlier versions are under
[Releases](https://github.com/DragynX/iDryve/releases). Setup:

- requires iTunes (desktop or Microsoft Store). If it is missing, Setup offers to install it with winget; if that is
  declined or fails, it shows the Microsoft Store and Apple links and stops,
- installs WinFsp if it is missing (the MSI is bundled),
- installs iDryve into Program Files with a Start menu shortcut, and optionally starts it at sign-in,
- registers iDryve for uninstall, publisher "Dragyn Development (dragyn.org)" (Settings > Apps > Installed apps,
  and Control Panel > Programs and Features).

Setup, its uninstaller and DiD.exe are signed with a self-signed certificate, "Dragyn Development (dragyn.org)".
Windows' admin prompt names that publisher only on a PC that trusts the certificate; elsewhere it says "Unknown
publisher". Setup carries the certificate: when the PC does not trust it, Setup asks (default No) whether to trust
it, and adds it after installing. Windows shows its admin prompt before Setup runs, so the first install on a PC
still says "Unknown publisher"; later Setups and the uninstaller name the publisher. Uninstalling iDryve removes the
trust if Setup added it. Trusting it means anything signed with that certificate's key is trusted on that PC, so
say Yes only on PCs you own. `installer\trust-cert.ps1` (as administrator; `-Remove` to undo) does the same by hand.

The first time, plug the iPhone or iPad in, open iTunes, unlock the phone and tap **Trust**. Uninstall from Settings > Apps; WinFsp stays installed.

To upgrade, run the newer Setup over the old one. It stops iDryve, removes the previous version's program files
(keeping the uninstaller), installs the new ones and updates the single iDryve entry in Settings > Apps. The
"Start iDryve when I sign in" box decides autostart: unticking it removes autostart left by an earlier version.

## Use

Run `DiD.exe`. It sits in the tray, mounts the phone when it is plugged in and unmounts it when it is unplugged.
Photos appear as `P:\100APPLE\IMG_0001.HEIC`. `DiD.exe --drive X:` uses another photos letter for that run only.

When the phone needs something from you (trust this PC, tap Trust, unlock it), a notification says what, once.
Resting the pointer on the tray icon shows iDryve's version, its status and, while the phone is mounted, the phone's
storage (total and free).

The **apps drive** shows each app that shares files with computers (the list iTunes shows under File Sharing) as a
folder holding that app's Documents, for example `Q:\VLC\movie.mp4`. It goes on the next free letter after the
photos drive unless Settings names one. Apps installed while the phone is plugged in appear after Refresh file list.
Each app folder connects to the phone the first time it is opened (about a second) and disconnects after 2 minutes
unused, unless a program still has a file open in it.

If the connection to the phone drops while files are being read (seen mid-copy, sometimes with the phone
briefly leaving USB), iDryve reconnects and carries on with the drive still mounted. Programs reading the drive see
a pause of up to about 30 s rather than an error. The drive is unmounted if the phone does not come back in time,
or straight away if it is unplugged while nothing is being read.

If `P:` is already taken (a USB stick, a mapped network drive), iDryve uses the next free letter (`Q:`, `R:`, ...
then from `D:`) and shows a notification saying which one.

Tray menu: open the drive, refresh the file list (after taking new photos while plugged in),
reconnect the device (unmount and mount again, for a drive that seems stuck), open the log, open the log folder,
Settings, About iDryve with its version (opens Settings, whose About part also shows the build date as DD:MM:YYYY), exit. While a program reads either drive, the tray icon fills with neon "v"
chevrons moving down, faster as more data flows.

**Settings**: the photos drive letter, the apps drive (on or off, and its letter), the log folder (iDryve asks whether to
move the existing logs there), Start with Windows, the icon animation, and Trace reads. Under each letter it says
where the drive will land: when another drive holds the chosen letter, it names that drive and the next free letter
iDryve will use instead, and iDryve shows a notification when that happens. A changed letter applies at once; if a program
read the drive in the last 30 s, iDryve asks first, because moving the drive interrupts it. Settings are kept in
`%LOCALAPPDATA%\DiD\settings.json`. The bottom of the window is the About box.

Under the About box's "Now:" line, **Last observed data rates** lists the last 3 copies of 10 MB or more, newest
first, refreshed every 5 s. A copy still running shows first as "Current copy: 8.2 MB/s  (379 MB so far)", its
average so far; about 30 s after its last read it becomes a finished entry, "8.2 MB/s  (379 MB, 15:46)", with the
same figure. A copy is timed from its first read to its last, so browsing folders before or after it does not count.
The list is kept in memory only and is blank each time iDryve starts. Expect roughly 50-56 MB/s for large videos on a
fast USB link and much less for many small photos, where opening each file on the phone dominates.

**Trace reads** (or `DiD.exe --trace`) records every open, read and close on the drive to
`trace-<date>-<time>.csv` in the log folder: offset, size, and whether the read came from memory or the phone.
Use it to see how a program reads the drive. It stops by itself after 500,000 lines, and is off again whenever iDryve
starts.

Logs are in `%LOCALAPPDATA%\DiD` unless Settings names another folder, one file per day (`did-2026-11-16.log`). A
file over 5 MB is split (`did-2026-11-16-203845.log`). Log files not written for 14 days are deleted when iDryve starts
and with the first log line of each new day.

iDryve logs events, not every file: start, mount, unmount and why, dropped connections and reconnects, slow reads,
sleep and resume, errors. The first read after a quiet spell is logged at once as `Activity started: reading <file>`,
and the rest is summarised as `Activity: opened N files, read <size> (<speed>) and listed N folders in <time>`
once the drive has been idle for 30 s. While reading continues, an `Activity (last 20 s): ...` status line is
written every 20 s with that interval's figures and the total so far; an interval with no reads writes nothing.
Both lines also give the number and average size of the programs' reads and of iDryve's reads from the phone, and how long the
phone was busy: a low busy time means the program is the bottleneck, a low MB/s while busy means the USB link is.

iDryve reads ahead: a file read front to back is fetched from the phone in blocks that grow up to 4 MB, so a program
reading in small pieces does not pay a USB round trip for every piece. Recently fetched blocks are kept in a shared
64 MB cache. A second connection to the phone carries iDryve's background fetches: the next block, and the end of a file
whose start was just read.

Both drives are read-only. Nothing on the phone can be changed or deleted through them. Explorer shows the phone's
own storage (total and free, as AFC reports it) for both, not the PC's.

## Build

Needs Windows and the .NET 10 SDK. The sources are in `src\`. `dotnet build -c Release` builds `DiD.exe` (output in
`bin\Release\net10.0-windows\`).

Installer: `powershell -NoProfile -ExecutionPolicy Bypass -File installer\build.ps1` writes
`dist\iDryve-Setup-<version>.exe`, and also copies it to a folder given with `-CopyTo <folder>`. A release attaches
it as `iDryve-Setup.exe`, so the download link above always gets the latest. It needs Inno Setup 6 (`winget install -e --id JRSoftware.InnoSetup --scope user`)
and the WinFsp MSI in `installer\deps` (from https://github.com/winfsp/winfsp/releases). It signs with the certificate
`installer\make-cert.ps1` creates once in the building Windows account (private key non-exportable); without it the
build stops.

Icon: `tools\make-icon.ps1` regenerates `Assets\DiD.ico`.

## Tests

`dotnet run -c Release --project tests` builds iDryve's sources (all but `Program.cs`) against a fake phone in memory
and prints one PASS or FAIL line per check, then `RESULT: <n> passed, <n> failed`. The exit code is 0 only when
nothing failed. No iPhone is needed, but WinFsp must be installed: one group mounts two test drives on free letters
from W: on and unmounts them. Screenshots of the Settings window and the icon frames go to
`tests\bin\Release\net10.0-windows\out\` (pass a folder as the first argument to put them elsewhere).

## Report a problem

Open an issue at https://github.com/DragynX/iDryve/issues with:
- iDryve's version (tray menu > About iDryve),
- the Windows version,
- the iPhone or iPad model and its iOS version,
- what you did and what happened.

The day's log helps (tray menu > Open log). It names the files and folders that were read from the phone, so check
it before you attach it. For a security problem, see [SECURITY.md](SECURITY.md) instead.

## License

Copyright (C) 2026 Dragyn Development.

iDryve is free software: you can redistribute it and/or modify it under the terms of the GNU General Public License as
published by the Free Software Foundation, version 3 of the License. iDryve is distributed in the hope that it will be
useful, but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR
PURPOSE. See [LICENSE](LICENSE) for the full text.

iDryve uses, and its Setup installs, **WinFsp - Windows File System Proxy, Copyright (C) Bill Zissimopoulos**
(https://github.com/winfsp/winfsp), also under GPLv3. It also uses plist-cil (MIT) and ships the .NET runtime (MIT).
[THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt) holds their notices; Setup installs both files beside `DiD.exe`,
and the About part of Settings links to them.

iPhone, iPad, iPod touch and iTunes are trademarks of Apple Inc., registered in the U.S. and other countries. iDryve is
not affiliated with or endorsed by Apple Inc.
