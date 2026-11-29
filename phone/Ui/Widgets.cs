// The phone mocks' small components (docs/design/phone/phone.css): pills, ring and icon buttons, badges, the live
// dot, the scrub bar, the spinner and the snack. Everything tappable is at least 44 dp; white means press.
using System;
using Android.Content;
using ColorStateList = Android.Content.Res.ColorStateList;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Views;
using Android.Widget;

namespace Direct.Phone.Ui
{
    public static class Widgets
    {
        public enum PillKind { Play, Glass }

        /// .pill (48 dp) or .pill.sm (44 dp): amber for the primary Play, glass otherwise; white with an ink label while pressed.
        public static LinearLayout Pill(Context c, string text, int icon, PillKind kind, bool small = false)
        {
            var height = Theme.Dp(c, small ? 44 : 48);
            var pill = new LinearLayout(c) { Orientation = Orientation.Horizontal, Clickable = true, Focusable = true };
            pill.SetGravity(GravityFlags.Center);
            pill.SetPadding(Theme.Dp(c, small ? 16 : 20), 0, Theme.Dp(c, small ? 16 : 20), 0);
            pill.SetMinimumHeight(height);
            var radius = height / 2f;
            Drawable rest = kind == PillKind.Play
                ? Theme.Rounded(Theme.Accent, radius)
                : Theme.Rounded(Theme.White(0.10), radius, Theme.White(0.22), Theme.Dp(c, 1.5f));
            pill.Background = Theme.Pressable(rest, Theme.Rounded(Theme.FocusFill, radius));
            if (kind == PillKind.Play) pill.Elevation = Theme.Dp(c, 6);
            var fg = kind == PillKind.Play ? Theme.PressColors(Theme.OnAccent, Theme.Ink) : Theme.PressColors(Theme.Text, Theme.Ink);
            if (icon != 0)
            {
                var image = Theme.Icon(c, icon, Theme.Text, small ? 18 : 22);
                image.ImageTintList = fg;
                image.DuplicateParentStateEnabled = true;
                pill.AddView(image);
            }
            if (!string.IsNullOrEmpty(text))
            {
                var label = Theme.NewText(c, small ? Theme.MetaSize : Theme.Prose, 700, Theme.Text);
                label.Text = text;
                label.SetTextColor(fg);
                label.DuplicateParentStateEnabled = true;
                pill.AddView(label, Lp.Linear(Lp.Wrap, Lp.Wrap, 0, icon != 0 ? Theme.Dp(c, 8) : 0));
            }
            pill.ContentDescription = text;
            Motion.Press(pill);
            return pill;
        }

        /// .ib.ring: a 44 dp (or given) round button with a soft ring; white fill and an ink icon while pressed.
        public static FrameLayout Ring(Context c, int icon, string description, float sizeDp = 44, float iconDp = 22, bool ring = true)
        {
            var button = new FrameLayout(c) { Clickable = true, Focusable = true, ContentDescription = description };
            Drawable rest = ring ? Theme.Oval(Theme.White(0.06), Theme.White(0.28), Theme.Dp(c, 1.5f)) : new ColorDrawable(Color.Transparent);
            button.Background = Theme.Pressable(rest, Theme.Oval(Theme.FocusFill));
            var image = Theme.Icon(c, icon, Theme.Text, iconDp);
            image.ImageTintList = Theme.PressColors(Theme.Text, Theme.Ink);
            image.DuplicateParentStateEnabled = true;
            button.AddView(image, Lp.Frame(Theme.Dp(c, iconDp), Theme.Dp(c, iconDp), GravityFlags.Center));
            button.LayoutParameters = new ViewGroup.LayoutParams(Theme.Dp(c, sizeDp), Theme.Dp(c, sizeDp));
            Motion.Press(button, 0.92f);
            return button;
        }

        public static void SetIcon(FrameLayout button, int icon)
        {
            if (button.ChildCount > 0 && button.GetChildAt(0) is ImageView image) image.SetImageResource(icon);
        }

        /// .badge: a small dark label over artwork.
        public static TextView Badge(Context c, string text)
        {
            var badge = Theme.NewText(c, Theme.Label, 700, Theme.Text);
            badge.Text = text;
            badge.LetterSpacing = 0.02f;
            badge.Gravity = GravityFlags.CenterVertical;
            badge.SetPadding(Theme.Dp(c, 8), 0, Theme.Dp(c, 8), 0);
            badge.SetMinHeight(Theme.Dp(c, 22));
            badge.Background = Theme.Rounded(Theme.InkA(0.72), Theme.Dp(c, Theme.RBadge));
            return badge;
        }

        /// .live: the green dot with its soft halo (green: the TV is on and live).
        public static View LiveDot(Context c, bool on)
        {
            var dot = new View(c);
            SetLive(dot, on);
            dot.LayoutParameters = Lp.Linear(Theme.Dp(c, 14), Theme.Dp(c, 14), 0, -Theme.Dp(c, 3), 0, Theme.Dp(c, 3));
            return dot;
        }

        public static void SetLive(View dot, bool on)
        {
            var c = dot.Context;
            var halo = Theme.Oval(on ? Color.Argb(46, 90, 209, 160) : Color.Transparent);
            var core = Theme.Oval(on ? Theme.Ok : Theme.Dim);
            var layers = new LayerDrawable(new Drawable[] { halo, core });
            var inset = Theme.Dp(c, 3);
            layers.SetLayerInset(1, inset, inset, inset, inset);
            dot.Background = layers;
        }

        /// .spin: a faint ring with a white quarter turning on it.
        public static View Spinner(Context c, float sizeDp = 18)
        {
            var spin = new SpinnerView(c);
            spin.LayoutParameters = new ViewGroup.LayoutParams(Theme.Dp(c, sizeDp), Theme.Dp(c, sizeDp));
            return spin;
        }

        /// .cap: the small dim caption above a value.
        public static TextView Caption(Context c, string text)
        {
            var cap = Theme.NewText(c, Theme.Label, 700, Theme.Dim);
            cap.LetterSpacing = 0.02f;
            cap.Text = text;
            return cap;
        }
    }

    public class SpinnerView : View
    {
        private readonly Paint track = new Paint(PaintFlags.AntiAlias);
        private readonly Paint arc = new Paint(PaintFlags.AntiAlias);
        private Android.Animation.ObjectAnimator spin;

        public SpinnerView(Context c) : base(c)
        {
            var stroke = Theme.Dp(c, 2.5f);
            track.SetStyle(Paint.Style.Stroke);
            track.StrokeWidth = stroke;
            track.Color = Theme.White(0.25);
            arc.SetStyle(Paint.Style.Stroke);
            arc.StrokeWidth = stroke;
            arc.StrokeCap = Paint.Cap.Round;
            arc.Color = Theme.Text;
        }

        protected override void OnAttachedToWindow()
        {
            base.OnAttachedToWindow();
            spin = Android.Animation.ObjectAnimator.OfFloat(this, "rotation", 0f, 360f);
            spin.SetDuration(900);
            spin.RepeatCount = Android.Animation.ValueAnimator.Infinite;
            spin.SetInterpolator(new Android.Views.Animations.LinearInterpolator());
            spin.Start();
        }

        protected override void OnDetachedFromWindow()
        {
            spin?.Cancel();
            base.OnDetachedFromWindow();
        }

        protected override void OnDraw(Canvas canvas)
        {
            var inset = track.StrokeWidth / 2;
            canvas.DrawOval(inset, inset, Width - inset, Height - inset, track);
            canvas.DrawArc(inset, inset, Width - inset, Height - inset, -90, 90, false, arc);
        }
    }

    /// The 2-3 dp progress line along the foot of a card or the TV bar: amber is the viewer's progress.
    public class ProgressLine : View
    {
        private readonly Paint track = new Paint(PaintFlags.AntiAlias);
        private readonly Paint done = new Paint(PaintFlags.AntiAlias);
        private float fraction;

        public ProgressLine(Context c, Color trackColor, bool rounded = true) : base(c)
        {
            track.Color = trackColor;
            done.Color = Theme.Accent;
            Rounded = rounded;
        }

        public bool Rounded { get; set; }

        public float Fraction
        {
            get => fraction;
            set { var v = Math.Max(0, Math.Min(1, value)); if (Math.Abs(v - fraction) > 0.0005f) { fraction = v; Invalidate(); } }
        }

        protected override void OnDraw(Canvas canvas)
        {
            var r = Rounded ? Height / 2f : 0;
            canvas.DrawRoundRect(0, 0, Width, Height, r, r, track);
            if (fraction > 0) canvas.DrawRoundRect(0, 0, Width * fraction, Height, r, r, done);
        }
    }

    /// The remote's scrub bar: a 44 dp drag target around a 4 dp track, amber progress and a white head.
    public class ScrubBar : View
    {
        private readonly Paint track = new Paint(PaintFlags.AntiAlias) { Color = Theme.White(0.2) };
        private readonly Paint done = new Paint(PaintFlags.AntiAlias) { Color = Theme.Accent };
        private readonly Paint head = new Paint(PaintFlags.AntiAlias) { Color = Theme.Text };
        private float fraction;
        private float headScale = 1f;
        private Android.Animation.ValueAnimator headAnimator;

        public ScrubBar(Context c) : base(c)
        {
            head.SetShadowLayer(Theme.Dp(c, 4), 0, Theme.Dp(c, 1), Color.Argb(128, 0, 0, 0));
            SetLayerType(LayerType.Software, head);
            ContentDescription = "Position";
        }

        /// The finger went down on the bar.
        public event Action Started;
        /// The head swells under the finger (scale on the move curve) and settles back when it lifts.
        private void GrowHead(float to)
        {
            headAnimator?.Cancel();
            headAnimator = Android.Animation.ValueAnimator.OfFloat(headScale, to);
            headAnimator.SetDuration(to > 1 ? Motion.PressIn * 2 : Motion.PressOut);
            headAnimator.SetInterpolator(Theme.Move);
            headAnimator.Update += (s, e) => { headScale = (float)e.Animation.AnimatedValue; Invalidate(); };
            headAnimator.Start();
        }

        /// While the finger is down: the fraction under it.
        public event Action<float> Dragging;
        /// When the finger lifts: seek there.
        public event Action<float> Released;
        public bool IsDragging { get; private set; }

        public float Fraction
        {
            get => fraction;
            set { if (!IsDragging) { fraction = Math.Max(0, Math.Min(1, value)); Invalidate(); } }
        }

        protected override void OnDraw(Canvas canvas)
        {
            var c = Context;
            var radius = Theme.Dp(c, 9);
            var y = Height / 2f;
            var h = Theme.Dp(c, 2);
            var left = radius / 2f;
            var right = Width - radius / 2f;
            var x = left + (right - left) * fraction;
            canvas.DrawRoundRect(left, y - h, right, y + h, h, h, track);
            canvas.DrawRoundRect(left, y - h, x, y + h, h, h, done);
            canvas.DrawCircle(x, y, radius * headScale, head);
        }

        public override bool OnTouchEvent(MotionEvent e)
        {
            var left = Theme.Dp(Context, 9) / 2f;
            var at = Math.Max(0, Math.Min(1, (e.GetX() - left) / Math.Max(1, Width - 2 * left)));
            switch (e.ActionMasked)
            {
                case MotionEventActions.Down:
                    Parent?.RequestDisallowInterceptTouchEvent(true);
                    IsDragging = true;
                    GrowHead(1.3f);
                    Started?.Invoke();
                    fraction = at;
                    Dragging?.Invoke(at);
                    Invalidate();
                    return true;
                case MotionEventActions.Move:
                    fraction = at;
                    Dragging?.Invoke(at);
                    Invalidate();
                    return true;
                case MotionEventActions.Up:
                    fraction = at;
                    IsDragging = false;
                    GrowHead(1f);
                    Released?.Invoke(at);
                    Invalidate();
                    return true;
                case MotionEventActions.Cancel:
                    IsDragging = false;
                    GrowHead(1f);
                    Invalidate();
                    return true;
            }
            return base.OnTouchEvent(e);
        }
    }

    /// A short message above the bottom bar that fades away on its own.
    public sealed class Snack
    {
        private readonly TextView view;
        private readonly Handler main = new Handler(Looper.MainLooper);
        private int generation;

        public Snack(Context c)
        {
            view = Theme.NewText(c, Theme.MetaSize, 600, Theme.Text, 3);
            view.SetPadding(Theme.Dp(c, 16), Theme.Dp(c, 12), Theme.Dp(c, 16), Theme.Dp(c, 12));
            view.Background = Theme.Rounded(Theme.Raised, Theme.Dp(c, Theme.RPanel), Theme.White(0.08), Theme.Dp(c, 1));
            view.Elevation = Theme.Dp(c, 8);
            view.Visibility = ViewStates.Gone;
        }

        public View View => view;

        public void Show(string text)
        {
            var mine = ++generation;
            view.Text = text;
            view.Visibility = ViewStates.Visible;
            view.Alpha = 0;
            view.TranslationY = Theme.Dp(view.Context, 8);
            view.Animate().Alpha(1).TranslationY(0).SetDuration(200).SetInterpolator(Theme.FadeIn).Start();
            main.PostDelayed(() =>
            {
                if (mine != generation) return;
                view.Animate().Alpha(0).SetDuration(150).SetInterpolator(Theme.FadeOut).WithEndAction(new Java.Lang.Runnable(() =>
                {
                    if (mine == generation) view.Visibility = ViewStates.Gone;
                })).Start();
            }, 3500);
        }
    }
}
