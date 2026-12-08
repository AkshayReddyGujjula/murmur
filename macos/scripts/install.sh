#!/bin/zsh
# Builds Murmur.app from this checkout, installs it into ~/Applications and launches it.
# Always rebuilds, so running it again after `git pull` installs the update.
set -euo pipefail
cd "${0:A:h}/.."
scripts/build.sh
osascript -e 'tell application id "io.github.akshayreddygujjula.murmur" to quit' >/dev/null 2>&1 || true
sleep 1
mkdir -p ~/Applications
rm -rf ~/Applications/Murmur.app
cp -R build/Murmur.app ~/Applications/
echo "Installed ~/Applications/Murmur.app"
[[ "${1:-}" == "--no-launch" ]] || open ~/Applications/Murmur.app
