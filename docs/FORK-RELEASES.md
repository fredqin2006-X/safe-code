# Windows fork releases

Publish each completed Windows update to `fredqin2006-X/safe-code` as a GitHub Release tagged at the exact source commit used for the build. Attach a Windows x64 ZIP containing the installer and a SHA-256 checksum for the ZIP.

1. Fetch upstream `main` and its release tag, then merge the published source into the fork and preserve the local relay and gateway changes. Compare the version embedded in the public Windows project against the upstream release tag. Record both versions when they differ.
2. Build the Windows payload with `tools/build_portable.py`, using the verified OpenSSH and FRP archives. Set `SafeCodeDisableUpdates=true` for this fork so the fork installation stays on its release channel. Compile `tools/windows-installer.iss` with Inno Setup and the signed Microsoft WebView2 x64 offline installer.
3. Verify the package and install the same build locally. Push the source and tag, publish the installer ZIP and checksum, then compare the published asset digest with the local ZIP.

Build from a source checkout. Keep installed configuration, history, credentials and all machine-specific state out of the release ZIP.

## CloudCLI 1.37.13

Safe Code 0.5.5.4 includes a deployment diff and the matching AGPL source patch. See `third_party/THIRD_PARTY_NOTICES.md` for the upstream commit and build instructions. Run `python tools/build_cloudcli_patch.py <npm-tarball> <dist-server.next/server/modules>` to regenerate the runtime diff. Review the printed stock, patched and diff hashes against `agent.py` and test the patched package before releasing.

New installs and managed upgrades patch the staged npm files before activation. Managed stock installations and the exact 0.5.5.3 fork at the same version are eligible for a gateway update. Current, unknown same-version, newer and external installations are left alone by automatic upgrades. Explicit reinstall uses the existing lock and applies the patch only to 1.37.13.

The 0.5.5.4 gateway package adds Opus 5.6 and Sonnet 5.6 pins and usage estimates. Existing servers need a managed update for these changes. With older gateways the desktop picker can display an automatic family route when the gateway identifies it as 5.6 and the key has no matching pin. The automatic route follows the account default for that family.
