// Motion and touch feedback in the approved language (docs/design/phone/phone.css): travel and scale on the move
// curve, fades ease-out in and ease-in out, exits shorter than entrances, white still means press. Haptics use the
// platform's feedback constants, so they follow the phone's own touch-feedback setting.
using Android.Animation;
using Android.App;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Views;
using Android.Widget;

namespace Direct.Phone.Ui
{
    public static class Motion
    {
        /// Entrances and sheet travel.
        public const long Enter = 300;
        /// Exits: shorter than entrances.
        public const long Exit = 200;
        /// Press in and out: quick in, a little slower out so the release reads.
        public const long PressIn = 90, PressOut = 220;

        /// Pressed views sink slightly (scale on the move curve), on top of their white press state. Cards and pills
        /// take 0.97, round icon buttons 0.92. Runs off the view's drawable state, so it never fights a click or a
        /// scroll (pressed state is delayed inside scroll views until the touch is clearly a tap).
        public static void Press(View view, float scale = 0.97f)
        {
            var list = new StateListAnimator();
            list.AddState(new[] { Android.Resource.Attribute.StatePressed }, Scale(view, scale, PressIn));
            list.AddState(new int[0], Scale(view, 1f, PressOut));
            view.StateListAnimator = list;
        }

        private static Animator Scale(View view, float scale, long duration)
        {
            var animator = ObjectAnimator.OfPropertyValuesHolder(view,
                PropertyValuesHolder.OfFloat("scaleX", scale), PropertyValuesHolder.OfFloat("scaleY", scale));
            animator.SetDuration(duration);
            animator.SetInterpolator(Theme.Move);
            return animator;
        }

        /// Fades a view in while it rises into place; index staggers a group (45 ms apart).
        public static void Rise(View view, int index = 0, float riseDp = 14)
        {
            view.Animate().Cancel();
            view.Alpha = 0;
            view.TranslationY = Theme.Dp(view.Context, riseDp);
            view.Animate().Alpha(1).TranslationY(0).SetStartDelay(index * 45L).SetDuration(Enter).SetInterpolator(Theme.Move).Start();
        }

        /// Swaps a view's content behind a quick dip: out on the fade-out curve, change, back in on the fade-in curve.
        public static void Swap(View view, System.Action change)
        {
            view.Animate().Cancel();
            view.Animate().Alpha(0).ScaleX(0.85f).ScaleY(0.85f).SetStartDelay(0).SetDuration(90).SetInterpolator(Theme.FadeOut)
                .WithEndAction(new Java.Lang.Runnable(() =>
                {
                    change();
                    view.Animate().Alpha(1).ScaleX(1).ScaleY(1).SetDuration(160).SetInterpolator(Theme.FadeIn).Start();
                })).Start();
        }
    }

    /// A card's picture grows into the sheet it opens (the title page): drawn in the window's overlay, it travels
    /// from the card to the sheet's header on the move curve while the sheet slides up, then hands over to the
    /// header's own picture with a short crossfade. Skipped when the card has no picture yet or animations are off.
    public static class Grow
    {
        public static void Into(Activity activity, ImageView from, CoverImageView to, View panel, float toRadiusPx)
        {
            var bitmap = (from?.Drawable as BitmapDrawable)?.Bitmap;
            if (bitmap == null || bitmap.IsRecycled || to == null || !from.IsAttachedToWindow || !ValueAnimator.AreAnimatorsEnabled()) return;
            var start = new int[2];
            from.GetLocationInWindow(start);
            var fromW = from.Width * from.ScaleX;
            var fromH = from.Height * from.ScaleY;
            var src = new RectF(start[0], start[1], start[0] + fromW, start[1] + fromH);
            if (src.Width() <= 0 || src.Height() <= 0) return;
            var radius = Theme.Dp(activity, Theme.RCard);

            var decor = (ViewGroup)activity.Window.DecorView;
            var fly = new CoverImageView(activity, to.FocusX, to.FocusY);
            var outline = new Corners(radius);
            fly.OutlineProvider = outline;
            fly.ClipToOutline = true;
            fly.SetImageBitmap(bitmap);
            Android.Runtime.Extensions.JavaCast<ViewGroupOverlay>(decor.Overlay).Add(fly);
            Place(fly, src);
            to.Visibility = ViewStates.Invisible;

            // After SheetHost has measured the panel and parked it below the screen.
            panel.Post(() =>
            {
                var end = new int[2];
                to.GetLocationInWindow(end);
                var dst = new RectF(end[0], end[1] - panel.TranslationY, end[0] + to.Width, end[1] - panel.TranslationY + to.Height);
                if (to.Width == 0 || to.Height == 0) { Finish(decor, fly, to); return; }
                var travel = ValueAnimator.OfFloat(0f, 1f);
                travel.SetDuration(Motion.Enter);
                travel.SetInterpolator(Theme.Move);
                travel.Update += (s, e) =>
                {
                    var f = (float)e.Animation.AnimatedValue;
                    Place(fly, new RectF(Lerp(src.Left, dst.Left, f), Lerp(src.Top, dst.Top, f), Lerp(src.Right, dst.Right, f), Lerp(src.Bottom, dst.Bottom, f)));
                    outline.Radius = Lerp(radius, toRadiusPx, f);
                    fly.InvalidateOutline();
                    // The last 40% of the time is a crossfade (the move curve has covered ~95% of the way by then), so the
                    // header's title and gradient show through instead of popping in at the end.
                    var t = e.Animation.AnimatedFraction;   // time, not the eased value
                    if (t >= 0.6f && to.Visibility != ViewStates.Visible)
                    {
                        to.Visibility = ViewStates.Visible;
                        to.Alpha = 1;
                    }
                    fly.Alpha = t < 0.6f ? 1 : 1 - (t - 0.6f) / 0.4f;
                };
                travel.AnimationEnd += (s, e) => Finish(decor, fly, to);
                travel.Start();
            });
        }

        private static void Finish(ViewGroup decor, View fly, View to)
        {
            to.Visibility = ViewStates.Visible;
            to.Alpha = 1;
            Android.Runtime.Extensions.JavaCast<ViewGroupOverlay>(decor.Overlay).Remove(fly);
        }

        private static void Place(View view, RectF r) =>
            view.Layout((int)r.Left, (int)r.Top, (int)System.Math.Round(r.Right), (int)System.Math.Round(r.Bottom));

        private static float Lerp(float a, float b, float f) => a + (b - a) * f;

        private sealed class Corners : ViewOutlineProvider
        {
            public Corners(float radius) { Radius = radius; }
            public float Radius { get; set; }
            public override void GetOutline(View view, Outline outline) => outline.SetRoundRect(0, 0, view.Width, view.Height, Radius);
        }
    }

    /// Named haptics, so every screen uses the same feel for the same kind of action.
    public static class Haptics
    {
        private static bool Api34 => Build.VERSION.SdkInt >= BuildVersionCodes.UpsideDownCake;

        /// A command that goes to the TV (Play on TV, a track picked, My list): a firm confirm.
        public static void Confirm(View view) => view?.PerformHapticFeedback(FeedbackConstants.Confirm);

        /// Play / pause and other on-off switches.
        public static void Toggle(View view, bool on) =>
            view?.PerformHapticFeedback(Api34 ? (on ? FeedbackConstants.ToggleOn : FeedbackConstants.ToggleOff) : FeedbackConstants.ContextClick);

        /// A light tap for small repeated actions (back / forward 10 s, next episode).
        public static void Tick(View view) => view?.PerformHapticFeedback(FeedbackConstants.ClockTick);

        /// Moving the selection in a segmented control or a list.
        public static void Segment(View view) =>
            view?.PerformHapticFeedback(Api34 ? FeedbackConstants.SegmentTick : FeedbackConstants.ClockTick);

        /// A drag crossed the point where letting go acts (dismiss a sheet, refresh).
        public static void Threshold(View view) =>
            view?.PerformHapticFeedback(Api34 ? FeedbackConstants.GestureThresholdActivate : FeedbackConstants.ContextClick);

        /// A drag went back under that point.
        public static void ThresholdOff(View view)
        {
            if (Api34) view?.PerformHapticFeedback(FeedbackConstants.GestureThresholdDeactivate);
        }

        /// A drag of a control starts and ends (the scrub bar).
        public static void DragStart(View view) => view?.PerformHapticFeedback(FeedbackConstants.GestureStart);
        public static void DragEnd(View view) => view?.PerformHapticFeedback(FeedbackConstants.GestureEnd);
    }
}
