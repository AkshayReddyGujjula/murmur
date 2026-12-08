#!/bin/zsh
# Builds Murmur.app from this checkout, installs it into ~/Applications and launches it.
# Always rebuilds, so running it again after `git pull` installs the update.
set -euo pipefail
cd "${0:A:h}/.."

# Preflight: explain what is missing instead of failing inside the Swift build.
fail() { print -u2 "\n✗ $1\n"; exit 1; }
major=$(sw_vers -productVersion | cut -d. -f1)
(( major >= 13 )) || fail "Murmur needs macOS 13 (Ventura) or later. This Mac has $(sw_vers -productVersion)."
xcode-select -p >/dev/null 2>&1 && xcrun --find swift >/dev/null 2>&1 ||
  fail "Apple's Command Line Tools are missing. Run:  xcode-select --install
  then run this script again once the installer finishes."
swift_version=$(xcrun swift --version 2>/dev/null | sed -nE 's/.*Swift version ([0-9]+\.[0-9]+).*/\1/p' | head -n 1 || true)
if [[ -n $swift_version ]] && ! printf '5.10\n%s\n' "$swift_version" | sort -V -C; then
  fail "Swift $swift_version is too old; Murmur needs Swift 5.10 or later (Xcode 15.3+ or current Command Line Tools).
  Update them in System Settings › General › Software Update, or run:  xcode-select --install"
fi

claude=""
for candidate in ~/.local/bin/claude ~/.claude/local/claude /opt/homebrew/bin/claude /usr/local/bin/claude; do
  [[ -x $candidate ]] && { claude=$candidate; break; }
done
[[ -n $claude ]] || claude=$(command -v claude 2>/dev/null || true)
if [[ -z $claude ]]; then
  print "! Claude Code is not installed. Murmur will build, but needs it to dictate. Install it with:"
  print "    curl -fsSL https://claude.ai/install.sh | bash"
  print "  (see https://code.claude.com/docs/en/setup), then open Murmur again.\n"
else
  version=$("$claude" --version 2>/dev/null | awk '{print $1}' || true)
  if [[ -n $version ]] && ! printf '2.1.326\n%s\n' "$version" | sort -V -C; then
    print "! Claude Code $version is older than 2.1.326, which long dictations need. Run:  claude update\n"
  fi
fi

scripts/build.sh
osascript -e 'tell application id "io.github.akshayreddygujjula.murmur" to quit' >/dev/null 2>&1 || true
sleep 1
mkdir -p ~/Applications
rm -rf ~/Applications/Murmur.app
cp -R build/Murmur.app ~/Applications/
echo "Installed ~/Applications/Murmur.app"
[[ "${1:-}" == "--no-launch" ]] || open ~/Applications/Murmur.app
