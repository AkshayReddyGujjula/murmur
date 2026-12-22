# Releasing Murmur

`VERSION` is the only place the version is kept; the build embeds it. Releases are built and published from
our own PC, not on GitHub's servers:

1. Set `VERSION` and write `docs/RELEASE-NOTES.md` (the text of the release page). Commit and push to `main`.
2. `node scripts/build.mjs test`, then `node scripts/package.mjs` on that commit.
3. Tag the commit `v<VERSION>`, push the tag, and publish the four files from `release/`:

```
gh release create v<VERSION> release/Murmur-Setup.exe release/Murmur-Setup.exe.sha256 release/Murmur-<VERSION>-windows-x64.zip release/Murmur-<VERSION>-windows-x64.zip.sha256 --verify-tag --title "Murmur <VERSION>" --notes-file docs/RELEASE-NOTES.md --latest
```

The updater (`src/App/Update`) needs a plain `vX.Y.Z` tag, `Murmur-Setup.exe` and `Murmur-Setup.exe.sha256` on
the release marked Latest. Versions up to 0.3.0 cannot update themselves to it.

Release packages must contain only Murmur.exe, Install.ps1, README.txt and SHA256SUMS.txt. A standalone
`Murmur-Setup.exe` (the same Murmur.exe bytes) and its `.sha256` are published beside the ZIP. Never
package data, history, logs or credentials.
