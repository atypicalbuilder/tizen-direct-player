// Motion and touch feedback in the approved language (docs/design/phone/phone.css): travel and scale on the move
// curve, fades ease-out in and ease-in out, exits shorter than entrances, white still means press. Haptics use the
// platform's feedback constants, so they follow the phone's own touch-feedback setting.
using Android.Animation;
using Android.OS;
using Android.Views;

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
