#!/bin/bash
# Checks that a packaged mm can open a PowerShell remoting session, which --version doesn't show: its native libraries
# load only then. An ssh on the PATH stands in for the real one and starts PowerShell here. Usage: check-remoting.sh <mm>
set -euo pipefail

work=$(mktemp -d)
eval "$(ssh-agent -s)" > /dev/null
trap 'ssh-agent -k > /dev/null; rm -rf "$work"' EXIT
ssh-keygen -q -t ed25519 -N '' -f "$work/key"
ssh-add -q "$work/key"

mkdir "$work/bin"
printf '#!/bin/bash\nexec "%s" -sshs -NoLogo -NoProfile\n' "$(command -v pwsh)" > "$work/bin/ssh"
chmod +x "$work/bin/ssh"
echo '{ "hosts": ["stand-in"] }' > "$work/settings.json"

# This machine isn't a Hyper-V host, so the read fails there: once PowerShell answers that a command is missing, the
# session has worked both ways.
said=$(PATH="$work/bin:$PATH" MM_SETTINGS="$work/settings.json" "$1" vm list 2>&1 || true)
echo "$said"
grep -q "is not recognized as a name of a cmdlet" <<< "$said"
