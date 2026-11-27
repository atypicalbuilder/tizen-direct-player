using System;
using System.Collections.Generic;
using System.Linq;
using Ru7100.Core.Playback;

namespace Ru7100.Core.Ui
{
    public enum SettingsRow { Language, AudioLanguage, SubtitleLanguage, ReducedMotion, AutoplayPreviews, PreviewSound, LaunchSound, Addons, Account }

    /// Settings, from Home's menu: a list in the player sheets' row style. Choice rows (UI language, audio and subtitle
    /// language) change with Left/Right or OK; switches flip with OK; Add-ons and the Stremio account open their own
    /// screens. The language row shows only when a language pack besides English is installed. Changing the UI language
    /// rebuilds the screens in the new language (a running player keeps playing) and comes back here on that row.
    public sealed class SettingsViewModel : Screen
    {
        public SettingsViewModel(SettingsRow focus = SettingsRow.Language) => initialFocus = focus;

        private readonly SettingsRow initialFocus;
        private bool focusPlaced;

        public override ScreenKind Kind => ScreenKind.Settings;
        public override string Title => Tr.T("settings.title", "Settings");

        private PlayerSettings Settings => Services.Player?.Settings;

        /// The rows this build and these services offer, top to bottom.
        public IReadOnlyList<SettingsRow> Rows
        {
            get
            {
                // Read several times per key and layout: rebuilt only when what it depends on changes.
                var key = (UiLanguages.HasChoice ? 1 : 0) | (Settings != null ? 2 : 0) | (Services.Addons != null ? 4 : 0) | (Services.Account != null ? 8 : 0);
                if (rowsCache != null && rowsKey == key)
                    return rowsCache;
                var rows = new List<SettingsRow>();
                if (UiLanguages.HasChoice)
                    rows.Add(SettingsRow.Language);
                if (Settings != null)
                    rows.AddRange(new[]
                    {
                        SettingsRow.AudioLanguage, SettingsRow.SubtitleLanguage, SettingsRow.ReducedMotion, SettingsRow.AutoplayPreviews,
                        SettingsRow.PreviewSound, SettingsRow.LaunchSound
                    });
                if (Services.Addons != null)
                    rows.Add(SettingsRow.Addons);
                if (Services.Account != null)
                    rows.Add(SettingsRow.Account);
                rowsKey = key;
                return rowsCache = rows;
            }
        }
        private List<SettingsRow> rowsCache;
        private int rowsKey;

        public int Index { get; private set; }

        public SettingsRow? Focused
        {
            get
            {
                var rows = Rows;
                return rows.Count == 0 ? (SettingsRow?)null : rows[Math.Max(0, Math.Min(Index, rows.Count - 1))];
            }
        }

        protected internal override void OnPushed() => PlaceFocus();

        protected internal override void OnResumed()
        {
            var rows = Rows;
            Index = Math.Max(0, Math.Min(Index, rows.Count - 1));   // the account row may have changed
        }

        private void PlaceFocus()
        {
            if (focusPlaced)
                return;
            focusPlaced = true;
            var at = Rows.ToList().IndexOf(initialFocus);
            Index = Math.Max(0, at);
        }

        public static bool IsChoice(SettingsRow row) => row == SettingsRow.Language || row == SettingsRow.AudioLanguage || row == SettingsRow.SubtitleLanguage;
        public static bool IsSwitch(SettingsRow row) => row >= SettingsRow.ReducedMotion && row <= SettingsRow.LaunchSound;

        public string Label(SettingsRow row)
        {
            switch (row)
            {
                case SettingsRow.Language: return Tr.T("settings.language", "Language");
                case SettingsRow.AudioLanguage: return Tr.T("settings.audio-language", "Audio language");
                case SettingsRow.SubtitleLanguage: return Tr.T("settings.subtitle-language", "Subtitle language");
                case SettingsRow.ReducedMotion: return Tr.T("settings.reduced-motion", "Reduced motion");
                case SettingsRow.AutoplayPreviews: return Tr.T("settings.autoplay-previews", "Autoplay previews");
                case SettingsRow.PreviewSound: return Tr.T("settings.preview-sound", "Preview sound");
                case SettingsRow.LaunchSound: return Tr.T("settings.launch-sound", "Launch sound");
                case SettingsRow.Addons: return Tr.T("addons.title", "Add-ons");
                default:
                    return Services.Account != null && Services.Account.IsSignedIn ? Tr.T("settings.account", "Stremio account") : Tr.T("signin.title", "Sign in to Stremio");
            }
        }

        /// The row's current value as the viewer reads it ("" for rows that open a screen).
        public string Value(SettingsRow row)
        {
            var settings = Settings;
            switch (row)
            {
                case SettingsRow.Language: return LanguageName(Tr.Current ?? UiLanguages.English);
                case SettingsRow.AudioLanguage: return UiFormat.LanguageName(Languages.Normalize(Languages.Audio));
                case SettingsRow.SubtitleLanguage: return UiFormat.LanguageName(Languages.Normalize(Languages.Subtitles));
                case SettingsRow.ReducedMotion: return PlayerViewModel.OnOff(settings?.ReducedMotion ?? false);
                case SettingsRow.AutoplayPreviews: return PlayerViewModel.OnOff(settings?.AutoplayPreviews ?? true);
                case SettingsRow.PreviewSound: return PlayerViewModel.OnOff(settings?.PreviewSound ?? true);
                case SettingsRow.LaunchSound: return PlayerViewModel.OnOff(settings?.LaunchSound ?? true);
                case SettingsRow.Account: return Services.Account != null && Services.Account.IsSignedIn ? Tr.T("settings.account.signed-in", "Signed in") : "";
                default: return "";
            }
        }

        /// A switch row that is on (its value shows in the viewer's amber).
        public bool IsOn(SettingsRow row)
        {
            var settings = Settings;
            switch (row)
            {
                case SettingsRow.ReducedMotion: return settings?.ReducedMotion ?? false;
                case SettingsRow.AutoplayPreviews: return settings?.AutoplayPreviews ?? true;
                case SettingsRow.PreviewSound: return settings?.PreviewSound ?? true;
                case SettingsRow.LaunchSound: return settings?.LaunchSound ?? true;
                default: return false;
            }
        }

        /// One line under the list about the focused row.
        public string Hint(SettingsRow row)
        {
            switch (row)
            {
                case SettingsRow.Language: return Tr.T("settings.hint.language", "Menus and messages. Left/Right: change");
                case SettingsRow.AudioLanguage: return Tr.T("settings.hint.audio", "Played first when a title has it. Anime keeps Japanese audio. Left/Right: change");
                case SettingsRow.SubtitleLanguage: return Tr.T("settings.hint.subtitles", "Subtitles in this language come first, then English. Left/Right: change");
                case SettingsRow.ReducedMotion: return Tr.T("settings.hint.reduced-motion", "Reduced motion turns off animations.");
                case SettingsRow.AutoplayPreviews: return Tr.T("settings.hint.autoplay", "Previews are trailers that play on a title you rest on.");
                case SettingsRow.PreviewSound: return Tr.T("settings.hint.preview-sound", "Previews start with sound, at a lower volume.");
                case SettingsRow.LaunchSound: return Tr.T("settings.hint.launch-sound", "A short sound when the app opens.");
                case SettingsRow.Addons: return Tr.T("settings.hint.addons", "Catalogs, sources and subtitles come from your add-ons.");
                default: return Tr.T("settings.hint.account", "Library and progress sync with Stremio.");
            }
        }

        /// A language in its own script ("English", "Français"); Settings never translates language names of packs.
        public static string LanguageName(UiLanguagePack pack) => string.IsNullOrEmpty(pack?.NativeName) ? pack?.Code ?? "" : pack.NativeName;

        /// Codes the audio and subtitle rows cycle through.
        public static IReadOnlyList<string> TrackLanguages => Languages.Codes;

        public override bool HandleKey(KeyPress key)
        {
            PlaceFocus();
            var rows = Rows;
            if (rows.Count == 0)
                return false;
            Index = Math.Max(0, Math.Min(Index, rows.Count - 1));
            var row = rows[Index];
            // A language change rebuilds every screen, and the rebuilt Settings would take the next auto-repeat at once:
            // a held key on the Language row changes it once.
            if (key.IsRepeat && row == SettingsRow.Language && (key.Key == RemoteKey.Left || key.Key == RemoteKey.Right || key.Key == RemoteKey.Select))
                return true;
            switch (key.Key)
            {
                case RemoteKey.Up:
                    Index = Math.Max(0, Index - 1);
                    return true;
                case RemoteKey.Down:
                    Index = Math.Min(rows.Count - 1, Index + 1);
                    return true;
                case RemoteKey.Left:
                case RemoteKey.Right:
                    if (IsChoice(row))
                        Change(row, key.Key == RemoteKey.Left ? -1 : 1);
                    return true;
                case RemoteKey.Select:
                    Activate(row);
                    return true;
                default:
                    return false;
            }
        }

        private void Activate(SettingsRow row)
        {
            var settings = Settings;
            switch (row)
            {
                case SettingsRow.ReducedMotion: settings.SetReducedMotion(!settings.ReducedMotion); break;
                case SettingsRow.AutoplayPreviews: settings.SetAutoplayPreviews(!settings.AutoplayPreviews); break;
                case SettingsRow.PreviewSound: settings.SetPreviewSound(!settings.PreviewSound); break;
                case SettingsRow.LaunchSound: settings.SetLaunchSound(!settings.LaunchSound); break;
                case SettingsRow.Addons: Shell.Push(new AddonsViewModel()); break;
                case SettingsRow.Account:
                    if (Services.Account.IsSignedIn)
                        AccountDialog.Show(Shell, () =>
                        {
                            foreach (var home in Shell.Stack.OfType<HomeViewModel>())
                                home.ForgetAccountRows();
                        });
                    else
                        Shell.Push(new SignInViewModel());
                    break;
                default:
                    Change(row, 1);
                    break;
            }
            Changed();
        }

        private void Change(SettingsRow row, int step)
        {
            switch (row)
            {
                case SettingsRow.Language:
                {
                    var packs = UiLanguages.All;
                    var current = Tr.Current ?? UiLanguages.English;
                    var at = Math.Max(0, packs.ToList().FindIndex(p => string.Equals(p.Code, current.Code, StringComparison.OrdinalIgnoreCase)));
                    var next = packs[((at + step) % packs.Count + packs.Count) % packs.Count];
                    if (ReferenceEquals(next, current) || string.Equals(next.Code, current.Code, StringComparison.OrdinalIgnoreCase))
                        return;
                    Settings?.SetUiLanguage(next.Code);
                    UiLanguages.Choose(next);
                    // Every screen is rebuilt in the new language: a fresh Home, a running player kept, and Settings again
                    // on this row (the animators jump: the frame's language changed).
                    Shell.Rebuild(new HomeViewModel(), new SettingsViewModel(SettingsRow.Language));
                    return;
                }
                case SettingsRow.AudioLanguage:
                    Settings?.SetAudioLanguage(Cycle(Languages.Normalize(Languages.Audio), step));
                    break;
                case SettingsRow.SubtitleLanguage:
                    Settings?.SetSubtitleLanguage(Cycle(Languages.Normalize(Languages.Subtitles), step));
                    break;
            }
            Changed();
        }

        private static string Cycle(string current, int step)
        {
            var codes = TrackLanguages;
            var at = Math.Max(0, codes.ToList().IndexOf(current));
            return codes[((at + step) % codes.Count + codes.Count) % codes.Count];
        }
    }

    /// The signed-in account's dialog (Settings and Home's account action): Done, or Sign out.
    public static class AccountDialog
    {
        public static void Show(TvShell shell, Action signedOut)
        {
            var services = shell.Services;
            shell.ShowDialog(new ConfirmDialog(Tr.T("settings.account", "Stremio account"), Tr.T("settings.account.message", "Signed in. Library and progress sync with Stremio."),
                new DialogButton(Tr.T("common.done", "Done"), null),
                new DialogButton(Tr.T("settings.account.sign-out", "Sign out"), () => shell.RunDetached(async token =>
                {
                    await services.Account.SignOutAsync(token).ConfigureAwait(false);
                    services.Dispatcher.Post(() =>
                    {
                        signedOut?.Invoke();
                        shell.MarkChanged();
                    });
                }))));
        }
    }
}
