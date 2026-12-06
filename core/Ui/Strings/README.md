# UI language packs

English is built in: its text is written inline at every `Tr.T` / `Tr.F` / `Tr.P` / `Tr.Ref` call. Any other UI language
is a JSON pack in this folder named `<code>.json`. `core/Core.props` embeds every pack as `ui-strings.<code>.json` in
each app that compiles the core, and Settings offers the language once a pack exists. This repository ships none.

`scripts/strings-extract.sh` writes a template with every id and its English text. Pack fields:

- `code`: the language tag (`fr`), `aliases`: other tags a system locale may report, `nativeName`: the language's own
  name, `rtl`: true for a right-to-left script (the whole layout is mirrored).
- `strings`: text by id. Plurals: `<id>` (other), `<id>.one`, and `<id>.two` where the language has a dual. `{0}`...
  are the call's arguments in the same order. A missing id falls back to English.
- `daysShort` (Sunday first), `monthsShort`, `dateFormat` (`{d}`, `{dd}`, `{M}`, `{MM}`, `{MMM}`, `{yyyy}`).
- `keyboards`: extra on-screen letter grids `{ "id", "nativeName", "rtl", "rows": ["abcdefg", ...] }`, rows in reading
  order with one character per key. Search shows a key to switch scripts when more than one exists.

Packs are parsed once on a worker when settings load, and a host's system locale tag (`UiServices.SystemLocale`: the TV's
`SystemSettings.LocaleLanguage`, Android's default `Locale`) waits
for that. On a cold start the launch intro waits up to `LaunchIntro.LanguageWaitMs` for the saved language, so a
right-to-left choice never flips the layout in the middle of the intro.

The tests describe the repository's own build (English only): `tests/Core.Tests.csproj` sets the runtime switch
`Ru7100.Ui.IgnoreEmbeddedLanguagePacks`, so a pack added here leaves their results unchanged. They still parse every
embedded pack (`StringTableTests`), and the test-only pseudo pack covers the right-to-left layout.
