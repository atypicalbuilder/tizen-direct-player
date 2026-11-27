#!/usr/bin/env bash
# Lists every UI string id with its English text as a language-pack template (JSON): what a translator fills in.
#
#   scripts/strings-extract.sh [out.json]      default: strings-template.json in the current directory
#
# Fill in "code", "nativeName", "rtl", the date names and "strings" (plural forms: add "<id>.one" / "<id>.two" beside
# "<id>"), add keyboard scripts if the language needs its own letters, and drop the file into core/Ui/Strings as
# <code>.json: every app that compiles the core embeds it (core/Core.props) and Settings offers the language.
# Ids missing from a pack fall back to English.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
out="${1:-strings-template.json}"
case "$out" in /*) ;; *) out="$PWD/$out" ;; esac
DIRECT_STRINGS_OUT="$out" dotnet test "$root/tests" --nologo -v quiet --filter "FullyQualifiedName~StringTableTests.WritesTemplate" >/dev/null
printf 'wrote %s\n' "$out"
