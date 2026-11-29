// Bottom sheets (docs/design/phone/phone.css .sheet): raised panel, 22 dp top corners, a handle, over a dim scrim.
// They slide up on the move curve, close by Back, a tap on the scrim or a drag down from the top, and stack (a track
// picker over the remote).
using System;
using System.Collections.Generic;
using Android.App;
using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Widget;

namespace Direct.Phone.Ui
{
    public sealed class SheetHost
    {
        private readonly Activity activity;
        private readonly FrameLayout root;
        private readonly List<Layer> layers = new List<Layer>();
        private readonly List<Layer> closing = new List<Layer>();
        private readonly HashSet<View> settling = new HashSet<View>();
        private Android.Window.IOnBackInvokedCallback backCallback;

        public SheetHost(Activity activity, FrameLayout root)
        {
            this.activity = activity;
            this.root = root;
        }

        public int BottomInset { get; set; }
        private int ime;

        /// Lifts open sheets above the keyboard (edge to edge, the window is not resized for it).
        public void SetImeInset(int px)
        {
            ime = px;
            foreach (var layer in layers) layer.Frame.SetPadding(0, 0, 0, ime);
        }
        public bool IsOpen => layers.Count > 0;

        /// A sheet's body: a vertical panel with the handle on top. Add content to it, then Show it.
        public LinearLayout NewPanel(bool handle = true, int sidePaddingDp = 16)
        {
            var c = activity;
            var panel = new LinearLayout(c) { Orientation = Orientation.Vertical, Clickable = true };
            var radius = Theme.Dp(c, Theme.RSheet);
            var bg = new Android.Graphics.Drawables.GradientDrawable();
            bg.SetColor(Theme.Raised);
            bg.SetCornerRadii(new float[] { radius, radius, radius, radius, 0, 0, 0, 0 });
            panel.Background = bg;
            panel.Elevation = Theme.Dp(c, 16);
            panel.OutlineProvider = new TopRounded(radius);
            panel.ClipToOutline = true;
            panel.SetPadding(Theme.Dp(c, sidePaddingDp), handle ? Theme.Dp(c, 10) : 0, Theme.Dp(c, sidePaddingDp), Theme.Dp(c, 18) + BottomInset);
            if (handle) panel.AddView(Handle(c), Lp.Linear(Theme.Dp(c, 36), Theme.Dp(c, 4), 0, 0, 0, 0, Theme.Dp(c, 14)));
            if (handle) ((LinearLayout.LayoutParams)panel.GetChildAt(0).LayoutParameters).Gravity = GravityFlags.CenterHorizontal;
            return panel;
        }

        /// A scrolling list for inside a sheet, no taller than the given share of the screen (long track lists).
        public ScrollView NewList(float maxScreenShare = 0.55f) => new SheetList(activity, maxScreenShare);

        private sealed class SheetList : ScrollView
        {
            private readonly float share;
            public SheetList(Context c, float share) : base(c)
            {
                this.share = share;
                VerticalScrollBarEnabled = false;
                OverScrollMode = OverScrollMode.IfContentScrolls;
            }

            protected override void OnMeasure(int widthMeasureSpec, int heightMeasureSpec)
            {
                var max = (int)(Resources.DisplayMetrics.HeightPixels * share);
                base.OnMeasure(widthMeasureSpec, MeasureSpec.MakeMeasureSpec(max, MeasureSpecMode.AtMost));
            }
        }

        public static View Handle(Context c)
        {
            var handle = new View(c) { Background = Theme.Rounded(Theme.White(0.3), Theme.Dp(c, 2)) };
            return handle;
        }

        public void Show(View panel, Action closed = null)
        {
            var c = activity;
            // A sheet that keeps its panel (the remote) can come back while its last close is still animating.
            FinishClosing(panel);
            (panel.Parent as ViewGroup)?.RemoveView(panel);
            panel.Animate().Cancel();
            // The bottom padding follows the gesture bar as it is now (the panel may have been built before insets).
            panel.SetPadding(panel.PaddingLeft, panel.PaddingTop, panel.PaddingRight, Theme.Dp(c, 18) + BottomInset);
            var frame = new SheetFrame(c, this);
            var scrim = new View(c) { Clickable = true };
            scrim.SetBackgroundColor(layers.Count == 0 ? Color.Argb(179, 5, 7, 11) : Color.Argb(90, 5, 7, 11));
            frame.AddView(scrim, Lp.Frame(Lp.Match, Lp.Match));
            frame.AddView(panel, Lp.Frame(Lp.Match, Lp.Wrap, GravityFlags.Bottom));
            var layer = new Layer { Frame = frame, Scrim = scrim, Panel = panel, Closed = closed };
            scrim.Click += (s, e) => Close(layer);
            frame.Panel = panel;
            frame.Scrim = scrim;
            layers.Add(layer);
            frame.SetPadding(0, 0, 0, ime);
            frame.SetClipToPadding(false);
            root.AddView(frame, Lp.Frame(Lp.Match, Lp.Match));
            scrim.Alpha = 0;
            scrim.Animate().Alpha(1).SetDuration(220).SetInterpolator(Theme.FadeIn).Start();
            panel.Visibility = ViewStates.Invisible;
            panel.Post(() =>
            {
                panel.TranslationY = panel.Height;
                panel.Visibility = ViewStates.Visible;
                panel.Animate().TranslationY(0).SetDuration(300).SetInterpolator(Theme.Move).Start();
            });
            UpdateBack();
        }

        public void CloseTop()
        {
            if (layers.Count > 0) Close(layers[layers.Count - 1]);
        }

        public void CloseAll()
        {
            for (var i = layers.Count - 1; i >= 0; i--) Close(layers[i], animate: false);
        }

        /// Closes the sheet that holds this panel (the panel itself or any view inside it).
        public void Close(View panel)
        {
            foreach (var layer in layers.ToArray())
                if (layer.Panel == panel) { Close(layer); return; }
        }

        public bool Contains(View panel)
        {
            foreach (var layer in layers) if (layer.Panel == panel) return true;
            return false;
        }

        private void Close(Layer layer, bool animate = true, float velocity = 0)
        {
            if (!layers.Remove(layer)) return;
            UpdateBack();
            closing.Add(layer);
            // Touches pass through a sheet on its way out, so a quick tap after Back reaches the page.
            ((SheetFrame)layer.Frame).Closing = true;
            Action remove = () =>
            {
                if (!closing.Remove(layer)) return;
                // Free the panel too: a sheet that is built once (the remote) adds the same panel to its next frame,
                // and Android throws if it still has a parent (the crash on the second tap on the TV bar).
                layer.Frame.RemoveView(layer.Panel);
                root.RemoveView(layer.Frame);
                layer.Closed?.Invoke();
            };
            layer.Remove = remove;
            if (!animate) { remove(); return; }
            var panel = layer.Panel;
            var target = Math.Max(panel.Height, 1);
            var left = Math.Max(0, target - panel.TranslationY);
            // A flung sheet keeps the finger's speed on its way out (linear, as long as the rest of the trip takes at
            // that speed); otherwise the exit curve. Both stay within the exit time.
            var flung = velocity > Theme.Dp(activity, 800);
            var duration = flung ? (long)Math.Max(80, Math.Min(Motion.Exit, left / velocity * 1000)) : Motion.Exit;
            layer.Scrim.Animate().Alpha(0).SetDuration(Math.Max(80, duration - 20)).SetInterpolator(Theme.FadeOut).Start();
            panel.Animate().TranslationY(target).SetDuration(duration)
                .SetInterpolator(flung ? (Android.Views.Animations.IInterpolator)new Android.Views.Animations.LinearInterpolator() : Theme.FadeOut)
                .WithEndAction(new Java.Lang.Runnable(remove)).Start();
        }

        /// Ends a close animation of this panel at once, so the panel can be shown again.
        private void FinishClosing(View panel)
        {
            foreach (var layer in closing.ToArray())
                if (layer.Panel == panel)
                {
                    layer.Scrim.Animate().Cancel();
                    layer.Panel.Animate().Cancel();
                    layer.Remove?.Invoke();
                }
        }

        /// Letting go of a dragged sheet past a quarter of its height, or flinging it down, closes it; anything else
        /// (a fling back up included) settles it back on the move curve.
        internal void DragRelease(View panel, View scrim, float velocity)
        {
            foreach (var layer in layers.ToArray())
                if (layer.Panel == panel)
                {
                    if (ShouldClose(panel, velocity)) Close(layer, velocity: velocity);
                    else
                    {
                        settling.Add(panel);
                        panel.Animate().TranslationY(0).SetDuration(250).SetInterpolator(Theme.Move)
                            .WithEndAction(new Java.Lang.Runnable(() => settling.Remove(panel))).Start();
                        scrim.Animate().Alpha(1).SetDuration(250).SetInterpolator(Theme.FadeIn).Start();
                    }
                    return;
                }
        }

        /// Settling back after a drag (not opening): a touch then catches the sheet instead of tapping through.
        internal bool IsSettling(View panel) => settling.Contains(panel);
        internal void StopSettling(View panel) => settling.Remove(panel);

        internal bool PastThreshold(View panel) => panel.TranslationY > panel.Height * 0.25f;

        private bool ShouldClose(View panel, float velocity)
        {
            var fling = Theme.Dp(activity, 800);
            if (velocity < -fling) return false;
            return velocity > fling || PastThreshold(panel);
        }

        /// Back closes the top sheet (predictive back on Android 13+, the classic key below).
        public bool HandleBack()
        {
            if (layers.Count == 0) return false;
            CloseTop();
            return true;
        }

        private void UpdateBack()
        {
            if (Build.VERSION.SdkInt < BuildVersionCodes.Tiramisu) return;
            var dispatcher = activity.OnBackInvokedDispatcher;
            if (layers.Count > 0 && backCallback == null)
            {
                backCallback = new BackCallback(this);
                dispatcher.RegisterOnBackInvokedCallback(Android.Window.IOnBackInvokedDispatcher.PriorityDefault, backCallback);
            }
            else if (layers.Count == 0 && backCallback != null)
            {
                dispatcher.UnregisterOnBackInvokedCallback(backCallback);
                backCallback = null;
            }
        }

        private sealed class Layer
        {
            public FrameLayout Frame;
            public View Scrim;
            public View Panel;
            public Action Closed;
            public Action Remove;
        }

        private sealed class BackCallback : Java.Lang.Object, Android.Window.IOnBackInvokedCallback
        {
            private readonly SheetHost host;
            public BackCallback(SheetHost host) { this.host = host; }
            public void OnBackInvoked() => host.HandleBack();
        }

        private sealed class TopRounded : ViewOutlineProvider
        {
            private readonly float radius;
            public TopRounded(float radius) { this.radius = radius; }
            public override void GetOutline(View view, Outline outline) =>
                outline.SetRoundRect(0, 0, view.Width, view.Height + (int)radius, radius);
        }

        /// Takes over a downward drag that starts anywhere on the sheet (controls that drag sideways, like the scrub bar,
        /// keep their own touches) and follows the finger: the scrim lightens as the sheet goes, an upward pull meets
        /// rubber-band resistance, and crossing the close point gives a haptic tick both ways.
        private sealed class SheetFrame : FrameLayout
        {
            private readonly SheetHost host;
            private readonly int slop;
            private float downY, downX, startTranslation;
            private bool dragging, armed, past;
            private Direct.Phone.Client.Axis axis;
            private VelocityTracker velocity;

            public SheetFrame(Context c, SheetHost host) : base(c)
            {
                this.host = host;
                slop = ViewConfiguration.Get(c).ScaledTouchSlop;
            }

            public View Panel { get; set; }
            public View Scrim { get; set; }
            public bool Closing { get; set; }

            public override bool DispatchTouchEvent(MotionEvent e) => !Closing && base.DispatchTouchEvent(e);

            public override bool OnInterceptTouchEvent(MotionEvent e)
            {
                if (Panel == null) return false;
                switch (e.ActionMasked)
                {
                    case MotionEventActions.Down:
                        downY = e.RawY;
                        downX = e.RawX;
                        dragging = false;
                        axis = Direct.Phone.Client.Axis.None;
                        var location = new int[2];
                        Panel.GetLocationOnScreen(location);
                        armed = e.RawY >= location[1];
                        velocity?.Recycle();
                        velocity = VelocityTracker.Obtain();
                        velocity.AddMovement(e);
                        if (armed && host.IsSettling(Panel))
                        {
                            // Caught while settling: hold it where it is and follow the finger from there.
                            Panel.Animate().Cancel();
                            Scrim?.Animate().Cancel();
                            host.StopSettling(Panel);
                            Start();
                            return true;
                        }
                        return false;
                    case MotionEventActions.Move:
                        velocity?.AddMovement(e);
                        if (!armed || axis != Direct.Phone.Client.Axis.None) return false;
                        axis = Direct.Phone.Client.DragAxis.Decide(e.RawX - downX, e.RawY - downY, slop);
                        // A list inside the sheet scrolls back up first; the sheet moves once it is at its top.
                        if (axis == Direct.Phone.Client.Axis.Vertical && e.RawY > downY && !ListCanScrollUp(Panel, downX, downY))
                        {
                            downY = e.RawY;   // start following from here, so the sheet doesn't jump by the slop
                            Start();
                            return true;
                        }
                        return false;
                }
                return false;
            }

            private static bool ListCanScrollUp(View view, float rawX, float rawY)
            {
                if (view.Visibility != ViewStates.Visible) return false;
                var at = new int[2];
                view.GetLocationOnScreen(at);
                if (rawX < at[0] || rawY < at[1] || rawX > at[0] + view.Width || rawY > at[1] + view.Height) return false;
                if (view is ScrollView && view.CanScrollVertically(-1)) return true;
                if (view is ViewGroup group)
                    for (var i = 0; i < group.ChildCount; i++)
                        if (ListCanScrollUp(group.GetChildAt(i), rawX, rawY)) return true;
                return false;
            }

            private void Start()
            {
                dragging = true;
                startTranslation = Panel.TranslationY;
                past = host.PastThreshold(Panel);
                Parent?.RequestDisallowInterceptTouchEvent(true);
            }

            public override bool OnTouchEvent(MotionEvent e)
            {
                if (!dragging) return base.OnTouchEvent(e);
                velocity?.AddMovement(e);
                switch (e.ActionMasked)
                {
                    case MotionEventActions.Move:
                        Follow(startTranslation + e.RawY - downY);
                        return true;
                    case MotionEventActions.Up:
                    case MotionEventActions.Cancel:
                        velocity?.ComputeCurrentVelocity(1000);
                        dragging = false;
                        host.DragRelease(Panel, Scrim, e.ActionMasked == MotionEventActions.Cancel ? 0 : velocity?.YVelocity ?? 0);
                        return true;
                }
                return true;
            }

            private void Follow(float offset)
            {
                var height = Math.Max(1, Panel.Height);
                if (offset < 0)
                {
                    // Rubber band: the further up, the less it gives, never more than 24 dp.
                    var max = Theme.Dp(Context, 24);
                    offset = -max * (1 - 1 / (-offset / max * 0.6f + 1));
                }
                Panel.TranslationY = offset;
                if (Scrim != null) Scrim.Alpha = Math.Max(0, 1 - Math.Max(0, offset) / height);
                var now = host.PastThreshold(Panel);
                if (now != past)
                {
                    past = now;
                    if (now) Haptics.Threshold(Panel); else Haptics.ThresholdOff(Panel);
                }
            }
        }
    }
}
