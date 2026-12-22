# Releasing Murmur

`VERSION` is the only place the version is kept; the build embeds it. Pushing a tag `v<VERSION>` runs
`.github/workflows/release.yml`, which publishes the files and the release page. Write the "What's new"
part of its notes for each release. The updater (`src/App/Update`) needs a plain `vX.Y.Z` tag,
`Murmur-Setup.exe` and `Murmur-Setup.exe.sha256` on the release marked Latest. Versions up to 0.3.0
cannot update themselves to it.

Release packages must contain only Murmur.exe, Install.ps1, README.txt and SHA256SUMS.txt. A standalone
`Murmur-Setup.exe` (the same Murmur.exe bytes) and its `.sha256` are published beside the ZIP. Never
package data, history, logs or credentials.
