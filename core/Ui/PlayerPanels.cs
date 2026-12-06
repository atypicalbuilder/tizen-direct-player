using System;
using Ru7100.Core.Playback;
using System.Collections.Generic;
using System.Linq;

namespace Ru7100.Core.Ui
{
    /// Overlay sub-panels opened from a button: Audio & subtitles (two columns; the first subtitle item opens the
    /// Subtitle settings side panel), Episodes (side panel) and More (side panel).
    public enum PlayerPanel { None, Tracks, Episodes, Style, More }

    public sealed class TrackChoice
    {
        public string Label { get; set; }
        public bool Selected { get; set; }
        public bool Divider { get; set; }       // drawn as a separator line above this item
        public int AudioIndex { get; set; } = -1;
        public string SubtitleId { get; set; }   // null with IsOff = the Off item
        public bool IsOff { get; set; }
        /// The first item of the subtitles column: opens Subtitle settings (timing, size, style). It used to be the last
        /// item, below every add-on language, where viewers could not find the timing control.
        public bool IsSettings { get; set; }
        public string Language { get; set; }
    }

    /// Next-episode preview, Episodes panel, two-column Audio & subtitles, and the credits countdown card.
    public sealed partial class PlayerViewModel
    {
        /// Next-episode card: the last 60 s, or from 98 %, whenever a next episode exists. With binge on it counts
        /// down to the automatic advance; with binge off it waits for OK.
        public const int CreditsWindowMs = 60_000;
        public const double CreditsRatio = 0.98;

        private string creditsDismissedFor;
        private string extrasFor;

        public PlayerPanel Panel { get; private set; }
        public MetaExtras Extras { get; private set; }
        public int TracksColumn { get; private set; }     // 0 audio, 1 subtitles
        public int AudioIndex { get; private set; }
        public int SubtitleIndex { get; private set; }
        public int EpisodesSeason { get; private set; }
        public int EpisodesIndex { get; private set; }
        public bool CreditsCardVisible { get; private set; }
        public long CreditsRemainingMs { get; private set; }

        /// The title and episode on screen. They outlive the session (end card, failure card) and follow binge advances.
        private MetaDetail CurrentMeta => Snapshot.Meta ?? lastMeta ?? request?.Meta;
        private VideoInfo CurrentVideo => Snapshot.Video ?? (lastMeta != null ? lastVideo : request?.Video);

        /// With binge on (and no stop-after) the card counts down and the engine advances by itself.
        public bool CreditsAutoplay => Snapshot.Binge && !Snapshot.StopAfterCurrent;

        private MetaDetail cachedNavMeta;
        private int cachedNavVideoCount = -1;
        private string cachedNavVideoId;
        private bool cachedNavSkipSpecials;
        private VideoInfo cachedPrevVideo;
        private VideoInfo cachedNextVideo;

        private void EnsureNavCache(MetaDetail meta, VideoInfo current)
        {
            var videos = meta?.Videos;
            var count = videos?.Count ?? 0;
            var skipSpecials = current != null && current.Season > 0;
            if (ReferenceEquals(cachedNavMeta, meta) && cachedNavVideoCount == count
                && cachedNavVideoId == current?.Id && cachedNavSkipSpecials == skipSpecials)
                return;
            cachedNavMeta = meta;
            cachedNavVideoCount = count;
            cachedNavVideoId = current?.Id;
            cachedNavSkipSpecials = skipSpecials;
            cachedPrevVideo = null;
            cachedNextVideo = null;
            if (videos == null || current == null)
                return;
            VideoInfo prev = null;
            var found = false;
            for (var i = 0; i < count; i++)
            {
                var v = videos[i];
                if (skipSpecials && v.Season <= 0)
                    continue;
                if (found)
                {
                    cachedNextVideo = v;
                    return;
                }
                if (v.Id == current.Id)
                {
                    cachedPrevVideo = prev;
                    found = true;
                }
                else
                {
                    prev = v;
                }
            }
        }

        /// The episode before the current one, or null.
        public VideoInfo PreviousVideo
        {
            get
            {
                var meta = CurrentMeta;
                var current = CurrentVideo;
                if (meta == null || current == null)
                    return null;
                EnsureNavCache(meta, current);
                return cachedPrevVideo;
            }
        }

        /// The released episode after the current one, or null (movies, finales).
        public VideoInfo NextVideo
        {
            get
            {
                var meta = CurrentMeta;
                var current = CurrentVideo;
                if (meta == null || current == null)
                    return null;
                EnsureNavCache(meta, current);
                var next = cachedNextVideo;
                return next != null && UiFormat.IsReleased(next, Services.Clock.UtcNow) ? next : null;
            }
        }

        public EpisodeExtras ExtrasFor(VideoInfo video) =>
            video != null && Extras != null && Extras.Episodes.TryGetValue(video.Id, out var e) ? e : null;

        private void LoadExtras()
        {
            var meta = CurrentMeta;
            if (Services.Extras == null || meta?.Summary?.Id == null || extrasFor == meta.Summary.Id)
                return;
            extrasFor = meta.Summary.Id;
            Load(token => Services.Extras.GetAsync(meta.Summary.Type, meta.Summary.Id, token), e => Extras = e, _ => { });
        }

        // ---- Audio & subtitles: audio with [Original] first; subtitles Off, preferred languages, divider, rest ----

        private IReadOnlyList<TrackInfo> cachedAudioTracks;
        private int cachedAudioTracksCount = -1;
        private int cachedSelectedAudio = int.MinValue;
        private int cachedAudioTrVersion = -1;
        private TrackChoice[] cachedAudioChoices;

        public IReadOnlyList<TrackChoice> AudioChoices
        {
            get
            {
                var s = Snapshot;
                var tracks = s.AudioTracks;
                var count = tracks.Count;
                var trVer = Tr.Version;
                if (cachedAudioChoices != null
                    && ReferenceEquals(cachedAudioTracks, tracks)
                    && cachedAudioTracksCount == count
                    && cachedSelectedAudio == s.SelectedAudio
                    && cachedAudioTrVersion == trVer)
                    return cachedAudioChoices;

                if (count == 0)
                {
                    cachedAudioTracks = tracks;
                    cachedAudioTracksCount = 0;
                    cachedSelectedAudio = s.SelectedAudio;
                    cachedAudioTrVersion = trVer;
                    cachedAudioChoices = Array.Empty<TrackChoice>();
                    return cachedAudioChoices;
                }
                // The first track is the stream's original/default audio unless a label says otherwise.
                var originalIndex = 0;
                for (var i = 0; i < count; i++)
                {
                    if ((tracks[i].Label ?? "").IndexOf("original", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        originalIndex = i;
                        break;
                    }
                }
                var result = new TrackChoice[count];
                var orig = tracks[originalIndex];
                result[0] = new TrackChoice
                {
                    Label = Tr.F("player.tracks.original", "{0} [Original]", UiFormat.TrackLabel(orig)),
                    Selected = orig.Index == s.SelectedAudio,
                    AudioIndex = orig.Index,
                    Language = orig.Language
                };
                var write = 1;
                for (var i = 0; i < count; i++)
                {
                    if (i == originalIndex) continue;
                    var t = tracks[i];
                    result[write++] = new TrackChoice
                    {
                        Label = UiFormat.TrackLabel(t),
                        Selected = t.Index == s.SelectedAudio,
                        AudioIndex = t.Index,
                        Language = t.Language
                    };
                }
                cachedAudioTracks = tracks;
                cachedAudioTracksCount = count;
                cachedSelectedAudio = s.SelectedAudio;
                cachedAudioTrVersion = trVer;
                cachedAudioChoices = result;
                return result;
            }
        }

        private IReadOnlyList<SubtitleOption> cachedSubtitles;
        private int cachedSubtitlesCount = -1;
        private string cachedSelectedSubtitleId;
        private int cachedSubtitleOffsetMs = int.MinValue;
        private MetaDetail cachedSubtitleMeta;
        private string cachedSubtitleShowId;
        private int cachedTracksVersion = -1;
        private string cachedDefaultSubLang;
        private int cachedSubTrVersion = -1;
        private IReadOnlyList<TrackChoice> cachedSubtitleChoices;

        public IReadOnlyList<TrackChoice> SubtitleChoices
        {
            get
            {
                var s = Snapshot;
                var meta = CurrentMeta;
                var showId = meta?.Summary?.Id;
                var subs = s.Subtitles;
                var subCount = subs.Count;
                var tracksVersion = Settings.TracksVersion;
                var defaultSubLang = Languages.Subtitles;
                var trVer = Tr.Version;
                if (cachedSubtitleChoices != null
                    && ReferenceEquals(cachedSubtitles, subs)
                    && cachedSubtitlesCount == subCount
                    && cachedSelectedSubtitleId == s.SelectedSubtitleId
                    && cachedSubtitleOffsetMs == s.SubtitleOffsetMs
                    && ReferenceEquals(cachedSubtitleMeta, meta)
                    && cachedSubtitleShowId == showId
                    && cachedTracksVersion == tracksVersion
                    && cachedDefaultSubLang == defaultSubLang
                    && cachedSubTrVersion == trVer)
                    return cachedSubtitleChoices;

                var pref = Settings.GetTrackPreference(showId, UiFormat.IsAnime(meta));
                var preferred = new List<string>(4);
                void AddPref(string lang)
                {
                    if (lang == null || lang == "off") return;
                    var n = PlayerSettings.Normalize(lang);
                    if (!preferred.Contains(n)) preferred.Add(n);
                }
                AddPref(pref.SubtitleLanguage);
                foreach (var lang in Languages.SubtitleOrder(false))
                    AddPref(lang);

                var list = new List<TrackChoice>(subCount + 2)
                {
                    new TrackChoice { Label = SettingsLabel(s.SubtitleOffsetMs), IsSettings = true },
                    new TrackChoice { Label = Tr.T("subtitles.off", "Off"), IsOff = true, Selected = s.SelectedSubtitleId == null, Divider = true }
                };
                var top = new List<(SubtitleOption Option, int PrefIdx, int OrigIdx)>(subCount);
                var rest = new List<(SubtitleOption Option, string Name, int OrigIdx)>(subCount);
                for (var i = 0; i < subCount; i++)
                {
                    var o = subs[i];
                    var norm = PlayerSettings.Normalize(o.Language);
                    var pIdx = preferred.IndexOf(norm);
                    if (pIdx >= 0)
                        top.Add((o, pIdx, i));
                    else
                        rest.Add((o, UiFormat.LanguageName(o.Language), i));
                }
                top.Sort((a, b) =>
                {
                    var c = a.PrefIdx.CompareTo(b.PrefIdx);
                    if (c != 0) return c;
                    c = (a.Option.External ? 1 : 0).CompareTo(b.Option.External ? 1 : 0);
                    return c != 0 ? c : a.OrigIdx.CompareTo(b.OrigIdx);
                });
                rest.Sort((a, b) =>
                {
                    var c = string.Compare(a.Name, b.Name, StringComparison.CurrentCulture);
                    return c != 0 ? c : a.OrigIdx.CompareTo(b.OrigIdx);
                });
                for (var i = 0; i < top.Count; i++)
                    list.Add(Choice(top[i].Option, s));
                for (var i = 0; i < rest.Count; i++)
                {
                    var choice = Choice(rest[i].Option, s);
                    if (i == 0) choice.Divider = true;
                    list.Add(choice);
                }
                cachedSubtitles = subs;
                cachedSubtitlesCount = subCount;
                cachedSelectedSubtitleId = s.SelectedSubtitleId;
                cachedSubtitleOffsetMs = s.SubtitleOffsetMs;
                cachedSubtitleMeta = meta;
                cachedSubtitleShowId = showId;
                cachedTracksVersion = tracksVersion;
                cachedDefaultSubLang = defaultSubLang;
                cachedSubTrVersion = trVer;
                cachedSubtitleChoices = list;
                return list;
            }
        }

        /// Names the timing first (the setting viewers look for) and shows the current offset when there is one.
        public static string SettingsLabel(int offsetMs) =>
            offsetMs == 0 ? Tr.T("player.tracks.settings", "Timing, size & style  ›") : Tr.F("player.tracks.timing", "Timing {0}  ›", TimingShort(offsetMs));

        /// "Spanish · Forced (add-on)": the language in the UI language, then what the option's own label adds (labels
        /// come from the engine in English and may start with the English language name).
        private static string SubtitleChoiceLabel(SubtitleOption o)
        {
            var label = UiFormat.SubtitleName(o);
            return o.External ? Tr.F("player.tracks.addon", "{0} (add-on)", label) : label;
        }

        private static TrackChoice Choice(SubtitleOption o, PlayerSnapshot s) => new TrackChoice
        {
            Label = SubtitleChoiceLabel(o),
            Selected = o.Id == s.SelectedSubtitleId,
            SubtitleId = o.Id,
            Language = o.Language
        };

        /// The menu entry's label already starts with the language ("Hebrew · matches your file", "Hebrew 2"); it is
        /// prefixed with the language only when it does not.
        internal static string ChoiceLabel(SubtitleOption o)
        {
            var name = UiFormat.LanguageName(o.Language);
            var label = string.IsNullOrEmpty(o.Label) || o.Label == name ? name
                : o.Label.StartsWith(name, StringComparison.OrdinalIgnoreCase) ? o.Label : name + " · " + o.Label;
            return label + (o.External ? " (add-on)" : "");
        }

        private void OpenTracksPanel()
        {
            Panel = PlayerPanel.Tracks;
            TracksColumn = 1;
            AudioIndex = Math.Max(0, AudioChoices.ToList().FindIndex(c => c.Selected));
            var subs = SubtitleChoices.ToList();
            var selected = subs.FindIndex(c => c.Selected);
            SubtitleIndex = selected >= 0 ? selected : subs.FindIndex(c => c.IsOff);   // never lands on the settings row
        }

        // ---- Episodes panel ----

        public IReadOnlyList<int> EpisodeSeasons =>
            (CurrentMeta?.Videos ?? Array.Empty<VideoInfo>()).Select(v => v.Season).Distinct().OrderBy(x => x <= 0 ? int.MaxValue : x).ToList();

        public IReadOnlyList<VideoInfo> PanelEpisodes =>
            (CurrentMeta?.Videos ?? Array.Empty<VideoInfo>()).Where(v => v.Season == EpisodesSeason).ToList();

        /// The show's library entry, read when the Episodes panel opens: which episodes are watched, and where the
        /// one in progress stopped. Null until loaded or when the show is not in the library.
        public LibraryEntry EpisodesEntry { get; private set; }

        /// A tick on the episode list: watched in the library.
        public bool EpisodeWatched(VideoInfo video) =>
            video != null && EpisodesEntry != null && CurrentMeta != null && Services.Library != null
            && Services.Library.IsWatched(EpisodesEntry, CurrentMeta, video.Id);

        /// How far into the episode, 0..1: live for the one playing, else where the library says it stopped
        /// (Stremio keeps one stopping point per show), else 0.
        public double EpisodeProgress(VideoInfo video)
        {
            if (video == null)
                return 0;
            var s = Snapshot;
            if (video.Id == CurrentVideo?.Id)
                return s.DurationMs > 0 ? Math.Min(1.0, Math.Max(0, DisplayPositionMs) / (double)s.DurationMs) : 0;
            var state = EpisodesEntry?.State;
            return state != null && state.VideoId == video.Id && state.DurationMs > 0 && state.TimeOffsetMs > 1000
                ? Math.Min(1.0, state.TimeOffsetMs / (double)state.DurationMs) : 0;
        }

        private void OpenEpisodesPanel()
        {
            Panel = PlayerPanel.Episodes;
            var current = CurrentVideo;
            EpisodesSeason = current?.Season ?? EpisodeSeasons.FirstOrDefault();
            EpisodesIndex = Math.Max(0, PanelEpisodes.ToList().FindIndex(v => v.Id == current?.Id));
            LoadExtras();
            var id = CurrentMeta?.Summary?.Id;
            if (Services.Library != null && id != null)
                Load(token => Services.Library.GetAsync(id, token), entry => EpisodesEntry = entry, _ => { });
        }

        private bool HandlePanelKey(KeyPress key)
        {
            if (key.Key == RemoteKey.Back)
            {
                var closed = Panel;
                if (closed == PlayerPanel.Style)
                {
                    Panel = PlayerPanel.Tracks;   // one level up: back to the list it was opened from
                    return true;
                }
                Panel = PlayerPanel.None;
                FocusedRow = closed == PlayerPanel.Episodes ? OverlayRow.Episodes : closed == PlayerPanel.More ? OverlayRow.More : OverlayRow.AudioSubtitles;
                return true;
            }
            switch (Panel)
            {
                case PlayerPanel.Tracks: return TracksKey(key);
                case PlayerPanel.Style: return StyleKey(key);
                case PlayerPanel.More: return MoreKey(key);
                default: return EpisodesKey(key);
            }
        }

        private bool TracksKey(KeyPress key)
        {
            var audio = AudioChoices;
            var subs = SubtitleChoices;
            switch (key.Key)
            {
                case RemoteKey.Left: TracksColumn = 0; break;
                case RemoteKey.Right: TracksColumn = 1; break;
                case RemoteKey.Up:
                    if (TracksColumn == 0) AudioIndex = Math.Max(0, AudioIndex - 1);
                    else SubtitleIndex = Math.Max(0, SubtitleIndex - 1);
                    break;
                case RemoteKey.Down:
                    // Never below 0: a stream with no audio tracks leaves the audio column empty.
                    if (TracksColumn == 0) AudioIndex = Math.Max(0, Math.Min(audio.Count - 1, AudioIndex + 1));
                    else SubtitleIndex = Math.Max(0, Math.Min(subs.Count - 1, SubtitleIndex + 1));
                    break;
                case RemoteKey.Select:
                    var showId = CurrentMeta?.Summary?.Id;
                    if (TracksColumn == 0 && AudioIndex >= 0 && AudioIndex < audio.Count)
                    {
                        var choice = audio[AudioIndex];
                        Services.Player.SelectAudio(choice.AudioIndex);
                        Settings.RememberTracks(showId, choice.Language, null);
                    }
                    else if (TracksColumn == 1 && SubtitleIndex >= 0 && SubtitleIndex < subs.Count)
                    {
                        var choice = subs[SubtitleIndex];
                        if (choice.IsSettings)
                        {
                            Panel = PlayerPanel.Style;
                            FocusedStyleRow = StyleRow.Timing;
                            break;
                        }
                        Services.Player.SelectSubtitle(choice.IsOff ? null : choice.SubtitleId);
                        Settings.RememberTracks(showId, null, choice.IsOff ? "off" : choice.Language);
                    }
                    break;
            }
            return true;
        }

        private bool EpisodesKey(KeyPress key)
        {
            var seasons = EpisodeSeasons.ToList();
            var episodes = PanelEpisodes;
            switch (key.Key)
            {
                case RemoteKey.Left:
                case RemoteKey.Right:
                    var at = seasons.IndexOf(EpisodesSeason) + (key.Key == RemoteKey.Left ? -1 : 1);
                    if (at >= 0 && at < seasons.Count)
                    {
                        EpisodesSeason = seasons[at];
                        EpisodesIndex = 0;
                    }
                    break;
                case RemoteKey.Up: EpisodesIndex = Math.Max(0, EpisodesIndex - 1); break;
                case RemoteKey.Down: EpisodesIndex = Math.Min(Math.Max(0, episodes.Count - 1), EpisodesIndex + 1); break;
                case RemoteKey.Select:
                    if (EpisodesIndex >= episodes.Count)
                        break;
                    var video = episodes[EpisodesIndex];
                    if (video.Id == CurrentVideo?.Id)
                    {
                        CloseOverlay();
                        break;
                    }
                    var request = new PlayRequest { Meta = CurrentMeta, Video = video, Mode = Snapshot.Binge ? PlaybackMode.Binge : PlaybackMode.Single };
                    if (!UiFormat.IsReleased(video, Services.Clock.UtcNow))
                    {
                        // Dated in the future: it may be out already (the catalog's date can be late), so ask first.
                        var meta = CurrentMeta;
                        var sources = Services.Sources;
                        var now = Services.Clock.UtcNow;
                        Load(token => EarlyReleases.CheckOneAsync(sources, meta, video, now, token), isOut =>
                        {
                            if (!isOut)
                            {
                                Shell.ShowToast(Tr.F("details.not-out", "{0} is not out yet", UiFormat.EpisodeColon(video)));
                                return;
                            }
                            Switch(request);
                        }, _ => Shell.ShowToast(Tr.F("details.not-out", "{0} is not out yet", UiFormat.EpisodeColon(video))));
                        break;
                    }
                    Switch(request);
                    break;
            }
            return true;
        }

        // ---- next-episode card near the end ----

        private bool TickCredits(PlayerSnapshot s, long nowMs)
        {
            var next = NextVideo;
            var key = s.Video?.Id;
            var remaining = s.DurationMs - s.PositionMs;
            var inCredits = next != null && s.DurationMs > 0 && s.SessionActive && key != creditsDismissedFor && !Loading
                && (remaining <= CreditsWindowMs || s.PositionMs >= CreditsRatio * s.DurationMs);
            // With binge on, the card counts down to the engine's hand-over point (EpisodeHandOff: 98 % or 30 s before
            // the end), not to the end of the file: it used to read "56 s" when the next episode was already starting.
            var autoplay = CreditsAutoplay;
            var countdown = autoplay ? EpisodeHandOff.RemainingMs(s.PositionMs, s.DurationMs) : Math.Max(0, remaining);
            var changed = inCredits != CreditsCardVisible || inCredits && SecondsShown(countdown) != SecondsShown(CreditsRemainingMs);
            CreditsCardVisible = inCredits;
            CreditsRemainingMs = inCredits ? countdown : 0;
            if (inCredits)
                LoadExtras();
            // The engine itself starts the next episode (it keeps binge's quality and size cap and records a natural
            // end); its monitor runs every 5 s, so the card can rest on "0 s" for up to one monitor tick.
            return changed;
        }

        private static long SecondsShown(long ms) => (long)Math.Ceiling(ms / 1000.0);

        /// Card visible with the overlay hidden: center plays the next episode now; Back puts the card away and keeps
        /// the credits playing (no automatic hand-over for this item; binge and stop-after keep what the viewer set).
        private bool HandleCreditsKey(KeyPress key)
        {
            if (!CreditsCardVisible)
                return false;
            switch (key.Key)
            {
                case RemoteKey.Select:
                    CreditsCardVisible = false;
                    PlayNext();
                    return true;
                case RemoteKey.Back:
                    creditsDismissedFor = Snapshot.Video?.Id;
                    CreditsCardVisible = false;
                    (Services.Player as ICreditsControls)?.KeepWatchingCredits();
                    return true;
                default:
                    return false;
            }
        }
    }
}
