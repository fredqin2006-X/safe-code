# Windows fork releases

Publish each completed Windows update to `fredqin2006-X/safe-code` as a GitHub Release tagged at the exact source commit used for the build. Attach a Windows x64 ZIP containing the installer and a SHA-256 checksum for the ZIP.

1. Fetch upstream `main` and its release tag, then merge the published source into the fork and preserve the local relay and gateway changes. Compare the version embedded in the public Windows project against the upstream release tag. Record both versions when they differ.
2. Build the Windows payload with `tools/build_portable.py`, using the verified OpenSSH and FRP archives. Set `SafeCodeDisableUpdates=true` for this fork so the fork installation stays on its release channel. Compile `tools/windows-installer.iss` with Inno Setup and the signed Microsoft WebView2 x64 offline installer.
3. Verify the package and install the same build locally. Push the source and tag, publish the installer ZIP and checksum, then compare the published asset digest with the local ZIP.

Build from a source checkout. Keep installed configuration, history, credentials and all machine-specific state out of the release ZIP.
