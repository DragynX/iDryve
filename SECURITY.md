<!-- ESP-1: living document -->
# Security

## Report a vulnerability

Please do not report a security problem in a public issue. Use GitHub's private reporting instead: open the
**Security** tab of https://github.com/DragynX/iDryve and choose **Report a vulnerability**. Only the latest release
gets fixes.

## What iDryve changes on a PC

- iDryve runs as the signed-in user, without administrator rights. It reads the phone through Apple Mobile Device
  Service and shows it as read-only drives through WinFsp. Nothing on the phone can be changed through them.
- Setup runs as administrator. It installs WinFsp when it is missing. If you say Yes when it asks, it also adds
  iDryve's self-signed certificate to the PC's trusted root certificates. Uninstalling iDryve removes that trust.
- The optional Microsoft Defender exclusion in Settings asks for administrator rights when you turn it on. Turning it
  off or uninstalling iDryve removes it.
