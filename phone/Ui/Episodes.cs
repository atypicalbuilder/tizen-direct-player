// The title page's season picker and episode list, from the approved mock docs/design/phone/02-title.html (.season,
// .ep): a season chip with the episode count, then each episode's still, "4. Down", where the viewer is (Watched in
// green, Resume / Up next in amber, Coming, New) and a two-line synopsis. The episode Play means sits on a panel. A tap
// plays that episode on the TV through the usual Play on TV path. The list comes from the TV (title.episodes).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Android.App;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Views;
using Android.Widget;
using Direct.Phone.App;
using Direct.Phone.Client;

namespace Direct.Phone.Ui
{
    public sealed class EpisodesSection
    {
        private readonly Activity c;
        private readonly SheetHost sheets;
        private readonly TvLink link;
        private readonly Tile tile;
        private readonly Action<PlayArgs, Tile> play;
        private readonly Action close;
        private readonly LinearLayout view;
        private readonly LinearLayout seasonRow;
        private readonly LinearLayout chip;
        private readonly TextView chipLabel;
        private readonly TextView count;
        private readonly LinearLayout list;
        private readonly Dictionary<int, EpisodeList> seasons = new Dictionary<int, EpisodeList>();
        private EpisodeList shown;
        private int generation;

        public EpisodesSection(Activity c, SheetHost sheets, TvLink link, Tile tile, Action<PlayArgs, Tile> play, Action close)
        {
            this.c = c;
            this.sheets = sheets;
            this.link = link;
            this.tile = tile;
            this.play = play;
            this.close = close;
            var g = Theme.Dp(c, Theme.Gutter);
            view = new LinearLayout(c) { Orientation = Orientation.Vertical };
            view.SetPadding(g, 0, g, 0);

            seasonRow = new LinearLayout(c) { Orientation = Orientation.Horizontal, Visibility = ViewStates.Gone };
            seasonRow.SetGravity(GravityFlags.CenterVertical);
            chip = TitleSheet.Chip(c, "Season", Resource.Drawable.ic_down, PickSeason);
            chipLabel = (TextView)chip.GetChildAt(chip.ChildCount - 1);
            // The mock's chip puts the arrow after the label.
            var arrow = chip.GetChildAt(0);
            chip.RemoveView(arrow);
            chip.AddView(arrow, Lp.Linear(Theme.Dp(c, 18), Theme.Dp(c, 18), 0, Theme.Dp(c, 6)));
            ((LinearLayout.LayoutParams)chipLabel.LayoutParameters).LeftMargin = 0;
            seasonRow.AddView(chip, Lp.Linear(Lp.Wrap, Theme.Dp(c, 44)));
            seasonRow.AddView(new View(c), Lp.Linear(0, 1, 1));
            count = Theme.NewText(c, Theme.MetaSize, 500, Theme.Meta);
            seasonRow.AddView(count);
            view.AddView(seasonRow, Lp.Linear(Lp.Match, Lp.Wrap, 0, 0, Theme.Dp(c, 18)));

            list = new LinearLayout(c) { Orientation = Orientation.Vertical };
            view.AddView(list, Lp.Linear(Lp.Match, Lp.Wrap, 0, 0, Theme.Dp(c, 8)));
            Load(null);
        }

        public View View => view;

        private void Load(int? season)
        {
            var mine = ++generation;
            if (season != null && seasons.TryGetValue(season.Value, out var cached)) { Show(cached, animate: true); return; }
            if (shown == null) ShowSkeleton();
            else list.Animate().Alpha(0.4f).SetDuration(120).SetInterpolator(Theme.FadeOut).Start();
            var id = tile.Id;
            Task.Run(() => link.Client.EpisodesAsync(id, season, System.Threading.CancellationToken.None)).ContinueWith(t =>
            {
                var result = t.Status == TaskStatus.RanToCompletion ? t.Result : null;
                view.Post(() =>
                {
                    if (mine != generation || !view.IsAttachedToWindow) return;
                    var parsed = result != null && result.Ok ? EpisodeList.Parse(result.Result) : null;
                    if (parsed == null || parsed.Episodes.Count == 0) { ShowProblem(result, season); return; }
                    seasons[parsed.Season] = parsed;
                    Show(parsed, animate: true);
                });
            });
        }

        private void Show(EpisodeList episodes, bool animate)
        {
            var first = shown == null;
            shown = episodes;
            seasonRow.Visibility = ViewStates.Visible;
            chipLabel.Text = EpisodeList.SeasonName(episodes.Season);
            chip.ContentDescription = EpisodeList.SeasonName(episodes.Season) + ", choose a season";
            chip.Enabled = episodes.Seasons.Count > 1;
            chip.GetChildAt(chip.ChildCount - 1).Visibility = episodes.Seasons.Count > 1 ? ViewStates.Visible : ViewStates.Gone;
            var released = episodes.Episodes.Count(e => e.IsReleased);
            count.Text = episodes.Episodes.Count == 1 ? "1 episode" : episodes.Episodes.Count + " episodes"
                + (released < episodes.Episodes.Count && released > 0 ? Formats.Sep + (episodes.Episodes.Count - released) + " coming" : "");
            list.RemoveAllViews();
            list.Animate().Cancel();
            list.Alpha = 1;
            var today = DateTime.Now;
            for (var i = 0; i < episodes.Episodes.Count; i++)
            {
                var row = Row(episodes, episodes.Episodes[i], today);
                list.AddView(row, Lp.Linear(Lp.Match, Lp.Wrap, 0, -Theme.Dp(c, 8), 0, -Theme.Dp(c, 8)));
                // The first screenful rises in, one after another; a season switch only fades.
                if (animate && i < 6) Motion.Rise(row, first ? i : 0, first ? 14 : 6);
            }
        }

        /// One .ep row: still (dimmed once watched, amber progress on the current one), heading, status, synopsis.
        private View Row(EpisodeList episodes, EpisodeItem episode, DateTime today)
        {
            var row = new LinearLayout(c) { Orientation = Orientation.Horizontal, Clickable = true, Focusable = true };
            var pad = Theme.Dp(c, 8);
            row.SetPadding(pad, pad, pad, pad);
            var radius = Theme.Dp(c, Theme.RPanel);
            var current = episode.IsPrimary || episode.HasProgress;
            Drawable rest = current
                ? Theme.Rounded(Theme.Panel, radius, Theme.White(0.06), Theme.Dp(c, 1))
                : new ColorDrawable(Color.Transparent);
            row.Background = Theme.Pressable(rest, Theme.Rounded(Theme.White(0.15), radius));
            Motion.Press(row, 0.98f);

            var stillW = Theme.Dp(c, 124);
            var stillH = Theme.Dp(c, 70);
            var still = new FrameLayout(c) { Background = Theme.Rounded(Theme.Raised, Theme.Dp(c, 8)) };
            Theme.ClipRounded(still, Theme.Dp(c, 8));
            var image = new CoverImageView(c);
            if (episode.Watched && !episode.HasProgress) image.ImageAlpha = 184;   // .ep.seen .still img { opacity: .72 }
            still.AddView(image, Lp.Frame(Lp.Match, Lp.Match));
            Images.Load(image, Stills(episode), stillW, stillH);
            if (episode.HasProgress)
            {
                var line = new ProgressLine(c, Theme.White(0.3)) { Fraction = (float)episode.Progress.Value };
                still.AddView(line, Lp.Frame(Lp.Match, Theme.Dp(c, 3), GravityFlags.Bottom, pad, 0, pad, Theme.Dp(c, 7)));
            }
            row.AddView(still, Lp.Linear(stillW, stillH));

            var body = new LinearLayout(c) { Orientation = Orientation.Vertical };
            var heading = Theme.NewText(c, Theme.MetaSize, 700, episode.IsReleased ? Theme.Text : Theme.Meta);
            heading.Text = episode.Heading;
            body.AddView(heading);
            var state = episode.State(today);
            var status = new LinearLayout(c) { Orientation = Orientation.Horizontal };
            status.SetGravity(GravityFlags.CenterVertical);
            var color = state == EpisodeState.Watched ? Theme.Ok
                : state == EpisodeState.Resume || state == EpisodeState.UpNext ? Theme.Accent
                : Theme.Meta;
            if (state == EpisodeState.Watched)
                status.AddView(Theme.Icon(c, Resource.Drawable.ic_check, Theme.Ok, 14), Lp.Linear(Theme.Dp(c, 14), Theme.Dp(c, 14), 0, 0, 0, Theme.Dp(c, 4)));
            var statusText = Theme.NewText(c, Theme.Label, 600, color);
            statusText.Text = episode.StatusText(today);
            status.AddView(statusText);
            body.AddView(status, Lp.Linear(Lp.Match, Lp.Wrap, 0, 0, Theme.Dp(c, 3)));
            if (!string.IsNullOrWhiteSpace(episode.Overview))
            {
                var overview = Theme.NewText(c, Theme.MetaSize, 500, Theme.Meta, 2);
                overview.Text = episode.Overview.Trim();
                body.AddView(overview, Lp.Linear(Lp.Match, Lp.Wrap, 0, 0, Theme.Dp(c, 4)));
            }
            row.AddView(body, Lp.Linear(0, Lp.Wrap, 1, Theme.Dp(c, 12)));

            row.ContentDescription = episode.Heading + ", " + statusText.Text + (episode.IsReleased ? ". Play on TV" : "");
            if (episode.IsReleased)
                row.Click += (s, e) =>
                {
                    Haptics.Confirm(row);
                    close();
                    play(episode.ToPlay(episodes), TileFor(episode));
                };
            else row.Enabled = false;
            return row;
        }

        /// The episode's own still, Cinemeta's still for it, then the show's art.
        private string[] Stills(EpisodeItem episode)
        {
            var urls = new List<string> { episode.Thumbnail };
            if (tile.Id != null && tile.Id.StartsWith("tt", StringComparison.Ordinal))
                urls.Add("https://episodes.metahub.space/" + tile.Id + "/" + episode.Season + "/" + episode.Episode + "/w780.jpg");
            urls.AddRange(Artwork.Wide(tile));
            return urls.Where(u => !string.IsNullOrEmpty(u)).Distinct().ToArray();
        }

        /// What the Play on TV sheet and the TV bar show while this episode starts.
        private Tile TileFor(EpisodeItem episode) => new Tile
        {
            Id = tile.Id, Type = "series", Name = tile.Name, Poster = tile.Poster, Logo = tile.Logo,
            Background = episode.Thumbnail ?? tile.Background, VideoId = episode.VideoId,
            Season = episode.Season, Episode = episode.Episode,
            EpisodeTitle = episode.Heading.StartsWith("Episode ", StringComparison.Ordinal) ? null : episode.Title,
            Progress = episode.Progress, RemainingMs = episode.RemainingMs, Action = episode.HasProgress ? "resume" : "play",
        };

        /// The seasons in a small sheet over the title page; the listed one is amber with a tick.
        private void PickSeason()
        {
            if (shown == null || shown.Seasons.Count < 2) return;
            var picker = sheets.NewPanel();
            var title = Theme.NewText(c, Theme.Head, 700, Theme.Text);
            title.Text = "Seasons";
            picker.AddView(title, Lp.Linear(Lp.Match, Lp.Wrap, 0, 0, 0, 0, Theme.Dp(c, 8)));
            var scroller = sheets.NewList();
            var items = new LinearLayout(c) { Orientation = Orientation.Vertical };
            scroller.AddView(items, new ViewGroup.LayoutParams(Lp.Match, Lp.Wrap));
            picker.AddView(scroller, Lp.Linear(Lp.Match, Lp.Wrap));
            View selectedRow = null;
            foreach (var season in shown.Seasons)
            {
                var on = season == shown.Season;
                var row = new LinearLayout(c) { Orientation = Orientation.Horizontal, Clickable = true, Focusable = true };
                row.SetGravity(GravityFlags.CenterVertical);
                row.SetPadding(Theme.Dp(c, 12), 0, Theme.Dp(c, 12), 0);
                row.Background = Theme.Pressable(new ColorDrawable(Color.Transparent), Theme.Rounded(Theme.White(0.15), Theme.Dp(c, 12)));
                var label = Theme.NewText(c, Theme.Prose, on ? 700 : 500, on ? Theme.Accent : Theme.Text);
                label.Text = EpisodeList.SeasonName(season);
                row.AddView(label, Lp.Linear(0, Lp.Wrap, 1));
                if (on) { row.AddView(Theme.Icon(c, Resource.Drawable.ic_check, Theme.Accent, 20)); selectedRow = row; }
                var chosen = season;
                row.Click += (s, e) =>
                {
                    sheets.Close(picker);
                    if (chosen == shown.Season) return;
                    Haptics.Segment(row);
                    Load(chosen);
                };
                items.AddView(row, Lp.Linear(Lp.Match, Theme.Dp(c, 52)));
            }
            sheets.Show(picker);
            if (selectedRow != null) scroller.Post(() => scroller.ScrollTo(0, Math.Max(0, selectedRow.Top - Theme.Dp(c, 52))));
        }

        /// Three rows in the shape of episodes, pulsing, while the TV answers.
        private void ShowSkeleton()
        {
            list.RemoveAllViews();
            var box = new LinearLayout(c) { Orientation = Orientation.Vertical };
            for (var i = 0; i < 3; i++)
            {
                var row = new LinearLayout(c) { Orientation = Orientation.Horizontal };
                row.AddView(Block(8), Lp.Linear(Theme.Dp(c, 124), Theme.Dp(c, 70)));
                var lines = new LinearLayout(c) { Orientation = Orientation.Vertical };
                lines.AddView(Block(Theme.RBadge), Lp.Linear(Theme.Dp(c, 140), Theme.Dp(c, 12), 0, 0, Theme.Dp(c, 4)));
                lines.AddView(Block(Theme.RBadge), Lp.Linear(Theme.Dp(c, 80), Theme.Dp(c, 10), 0, 0, Theme.Dp(c, 8)));
                lines.AddView(Block(Theme.RBadge), Lp.Linear(Lp.Match, Theme.Dp(c, 10), 0, 0, Theme.Dp(c, 10)));
                row.AddView(lines, Lp.Linear(0, Lp.Wrap, 1, Theme.Dp(c, 12)));
                box.AddView(row, Lp.Linear(Lp.Match, Lp.Wrap, 0, 0, Theme.Dp(c, i == 0 ? 18 : 16)));
            }
            var pulse = Android.Animation.ObjectAnimator.OfFloat(box, "alpha", 1f, 0.45f);
            pulse.SetDuration(900);
            pulse.RepeatMode = Android.Animation.ValueAnimatorRepeatMode.Reverse;
            pulse.RepeatCount = Android.Animation.ValueAnimator.Infinite;
            pulse.SetInterpolator(Theme.FadeIn);
            box.ViewAttachedToWindow += (s, e) => pulse.Start();
            box.ViewDetachedFromWindow += (s, e) => pulse.Cancel();
            box.ContentDescription = "Loading episodes";
            list.AddView(box);
        }

        private View Block(float radiusDp) => new View(c) { Background = Theme.Rounded(Theme.Panel, Theme.Dp(c, radiusDp)) };

        /// Why there is no list: an older TV, a TV that isn't answering, or a catalog without the show; tap to retry.
        private void ShowProblem(TvResult result, int? season)
        {
            list.Animate().Cancel();
            list.Alpha = 1;
            // With a season already on screen it stays, and the note goes above it; otherwise the note replaces the skeleton.
            if (shown == null) list.RemoveAllViews();
            var text = result == null ? "Couldn't load the episodes. Tap to try again."
                : result.Code == "unknown_command" ? "Update Direct on the TV to choose episodes from the phone."
                : result.Code == "not_paired" ? "This copy of Direct can't reach a TV, so it can't list episodes."
                : result.Unreachable ? "The TV isn't answering, so its episodes can't load. Tap to try again."
                : "The TV couldn't list this show's episodes. Tap to try again.";
            var note = Theme.NewText(c, Theme.MetaSize, 500, Theme.Meta, 3);
            note.Text = text;
            note.SetPadding(0, Theme.Dp(c, 14), 0, Theme.Dp(c, 6));
            note.SetMinHeight(Theme.Dp(c, Theme.Target));
            var retry = result == null || (result.Code != "unknown_command" && result.Code != "not_paired");
            if (retry)
            {
                note.Clickable = true;
                note.Click += (s, e) => { list.RemoveView(note); Load(season); };
            }
            if (shown != null) list.AddView(note, 0); else list.AddView(note);
        }
    }
}
