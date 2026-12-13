# Changelog

All notable changes to iDryve. Each release that ships an installer bumps the minor version (`<Version>` in
`DiD.csproj`, which also names `dist\iDryve-Setup-<version>.exe`).

## 0.35.0 - 2026-12-12

First public release. iDryve is freeware and free software under the GNU GPL version 3.

- Maps the camera roll (`DCIM`) of a USB-connected iPhone or iPad to a read-only drive letter, and the files its
  apps share to a second read-only drive.
- Settings for both drive letters, the log folder, start at sign-in, the tray icon animation, an optional Microsoft
  Defender exclusion for the drives, and read tracing. The About part shows the version, the phone's storage, recent
  copy speeds, the license and the third-party notices.
- Setup installs WinFsp when it is missing, offers to install iTunes with winget, and installs `LICENSE` and
  `THIRD-PARTY-NOTICES.txt` beside `DiD.exe`.
- Upgrading from the earlier private versions, which were called DiD, keeps their settings. Setup replaces the
  certificate trust it added for them with trust in the current certificate.
