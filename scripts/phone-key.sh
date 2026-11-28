#!/usr/bin/env bash
# Adds the owner's built-in phone key to the agent API key file (docs/phone-api.md, section 2):
#   {"id": "phone-owner", "secret": <32 random bytes, base64>, "scopes": ["playback", "library"], "lan": true}
# The TV package embeds the key file (scripts/package-probe.sh, scripts/tv-dev.sh: -p:ApiKeysPath), so the next TV build
# accepts the phone on its LAN listener (port 45552); the phone build embeds the same entry (-p:PhoneKeyPath).
#
#   scripts/phone-key.sh
#
# Does nothing when a phone-owner key is already there. Keeps the file's other keys and its mode 600, and never prints
# a secret. The key file must exist already (the TV build scripts create it with the agent keys).
#
# Environment:
#   RU7100_ARTIFACTS  shared artifacts dir holding ru7100-api-keys.json (default: the main checkout's artifacts/, found
#                     the same way as scripts/tv-dev.sh, so worktrees share it)
set -euo pipefail
project="$(cd "$(dirname "$0")/.." && pwd)"
artifacts="${RU7100_ARTIFACTS:-$(dirname "$(git -C "$project" rev-parse --path-format=absolute --git-common-dir)")/artifacts}"
api_keys="$artifacts/ru7100-api-keys.json"

if [[ ! -s "$api_keys" ]]; then
  printf 'error: no key file at %s\n' "$api_keys" >&2
  printf 'Create the agent keys first (scripts/package-probe.sh or scripts/tv-dev.sh), or set RU7100_ARTIFACTS to the folder that has them.\n' >&2
  exit 1
fi

umask 077
python3 -I - "$api_keys" <<'PY'
import base64, json, os, secrets, sys, tempfile

path = sys.argv[1]
with open(path, encoding="utf-8") as f:
    data = json.load(f)
keys = data.get("keys") if isinstance(data, dict) else None
if not isinstance(keys, list):
    sys.exit("error: %s has no keys array" % path)

existing = next((k for k in keys if isinstance(k, dict) and k.get("id") == "phone-owner"), None)
if existing is not None:
    note = "" if existing.get("lan") is True else " (note: it is not marked lan, so the LAN listener will refuse it)"
    print("phone-owner key already in %s; left unchanged%s" % (path, note))
    sys.exit(0)

keys.append({
    "id": "phone-owner",
    "secret": base64.b64encode(secrets.token_bytes(32)).decode("ascii"),
    "scopes": ["playback", "library"],
    "lan": True,
})
folder = os.path.dirname(os.path.abspath(path))
fd, temp = tempfile.mkstemp(prefix=".ru7100-api-keys.", dir=folder)
try:
    with os.fdopen(fd, "w", encoding="utf-8") as f:
        json.dump(data, f, separators=(",", ":"))
        f.write("\n")
    os.chmod(temp, 0o600)
    os.replace(temp, path)
except BaseException:
    try:
        os.unlink(temp)
    except OSError:
        pass
    raise
print("Added the phone-owner key (lan; playback and library) to %s (%d keys)" % (path, len(keys)))
PY
