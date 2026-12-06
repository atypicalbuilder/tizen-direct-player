// The phone design tokens (docs/design/phone/phone.css, approved 2026-11-28) and small view helpers.
// Colours and their meanings are the TV's (core/Ui/UiFrame.cs UiTheme): ink page, panels, white for press, amber only
// for the viewer's state (progress, the selected option, the primary Play), green for watched and live.
using System;
using Android.Content;
using Android.Content.Res;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Util;
using Android.Views;
using Android.Widget;
using Ru7100.Core.Ui;

namespace Direct.Phone.Ui
{
    public static class Theme
    {
        public static readonly Color Ink = Hex(UiTheme.Background);
        public static readonly Color Panel = Hex(UiTheme.CardPanel);      // #151A22
        public static readonly Color Raised = Hex(UiTheme.Panel);         // #1E2530
        public static readonly Color Line = Hex(UiTheme.Line);
        public static readonly Color Text = Hex(UiTheme.Text);
        public static readonly Color Meta = Hex(UiTheme.TextDim);
        public static readonly Color Dim = Hex(UiTheme.TextFaint);
        public static readonly Color Accent = Hex(UiTheme.Accent);
        public static readonly Color OnAccent = Hex(UiTheme.TextOnAccent);
        public static readonly Color Ok = Hex(UiTheme.Watched);
        public static readonly Color FocusFill = Hex(UiTheme.FocusFill);

        // Phone type ramp (sp), scaled by the phone's font setting: Display 30, Title 24, Head 18, Prose 15, Meta 13, Label 11.
        public const float Display = 30, Title = 24, Head = 18, Prose = 15, MetaSize = 13, Label = 11, Word = 20;
        // Phone radii (dp): card 10, panel 14, sheet 22, badge 6.
        public const float RCard = 10, RPanel = 14, RSheet = 22, RBadge = 6;
        public const float Gutter = 16;
        /// Every tappable target is at least this tall.
        public const float Target = 44;

        public static Color Hex(string hex)
        {
            // UiTheme writes #RRGGBB or #RRGGBBAA; Android's parser wants #AARRGGBB.
            if (hex.Length == 9) hex = "#" + hex.Substring(7, 2) + hex.Substring(1, 6);
            return Color.ParseColor(hex);
        }

        public static Color White(double alpha) => Color.Argb((int)Math.Round(alpha * 255), 255, 255, 255);
        public static Color InkA(double alpha) => Color.Argb((int)Math.Round(alpha * 255), 11, 14, 20);
        public static Color RaisedA(double alpha) => Color.Argb((int)Math.Round(alpha * 255), 30, 37, 48);

        public static int Dp(Context context, float dp) =>
            (int)Math.Round(TypedValue.ApplyDimension(ComplexUnitType.Dip, dp, context.Resources.DisplayMetrics));

        /// Text size in sp, scaled linearly by the font setting, as the approved mocks were drawn (Android 14+ would
        /// otherwise shrink the large steps non-linearly: Display 30 sp at 115% becomes 30 dp instead of 34.5).
        public static void Size(TextView view, float sp)
        {
            var scale = view.Context.Resources.Configuration.FontScale;
            view.SetTextSize(ComplexUnitType.Dip, sp * scale);
        }

        public static Typeface Weight(int weight) => Typeface.Create(Typeface.SansSerif, weight, false);

        public static TextView NewText(Context context, float sp, int weight, Color color, int maxLines = 1)
        {
            var view = new TextView(context);
            Size(view, sp);
            view.Typeface = Weight(weight);
            view.SetTextColor(color);
            view.SetIncludeFontPadding(false);
            view.FontFeatureSettings = "tnum";
            if (maxLines > 0)
            {
                view.SetMaxLines(maxLines);
                view.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
                if (maxLines == 1) view.SetSingleLine(true);
            }
            view.SetLineSpacing(0, sp >= Head ? 1.05f : 1.12f);
            return view;
        }

        public static GradientDrawable Rounded(Color fill, float radiusPx, Color? stroke = null, int strokePx = 0)
        {
            var d = new GradientDrawable();
            d.SetShape(ShapeType.Rectangle);
            d.SetColor(fill);
            d.SetCornerRadius(radiusPx);
            if (stroke != null && strokePx > 0) d.SetStroke(strokePx, stroke.Value);
            return d;
        }

        public static GradientDrawable Oval(Color fill, Color? stroke = null, int strokePx = 0)
        {
            var d = new GradientDrawable();
            d.SetShape(ShapeType.Oval);
            d.SetColor(fill);
            if (stroke != null && strokePx > 0) d.SetStroke(strokePx, stroke.Value);
            return d;
        }

        /// A vertical (or angled) gradient with colour stops, like the mocks' linear-gradient().
        public static GradientDrawable Gradient(GradientDrawable.Orientation orientation, int[] colors, float[] stops)
        {
            var d = new GradientDrawable(orientation, colors);
            if (stops != null) d.SetColors(colors, stops);
            return d;
        }

        /// White means press: a resting drawable that turns into the given pressed drawable while touched.
        public static StateListDrawable Pressable(Drawable rest, Drawable pressed)
        {
            var list = new StateListDrawable();
            list.AddState(new[] { Android.Resource.Attribute.StatePressed }, pressed);
            list.AddState(new int[0], rest);
            list.SetExitFadeDuration(120);
            return list;
        }

        /// Ink on press (for labels and icons on a pill that turns white).
        public static ColorStateList PressColors(Color rest, Color pressed) =>
            new ColorStateList(new[] { new[] { Android.Resource.Attribute.StatePressed }, new int[0] }, new int[] { pressed, rest });

        /// A white ring drawn over a card while it is pressed.
        public static Drawable PressRing(Context context, float radiusDp)
        {
            var ring = Rounded(Color.Transparent, Dp(context, radiusDp), Text, Dp(context, 2));
            return Pressable(new ColorDrawable(Color.Transparent), ring);
        }

        /// Clips a view (and its children) to a rounded rectangle.
        public static void ClipRounded(View view, float radiusPx)
        {
            view.OutlineProvider = new RoundedOutline(radiusPx);
            view.ClipToOutline = true;
        }

        public static ImageView Icon(Context context, int resource, Color tint, float sizeDp)
        {
            var view = new ImageView(context);
            view.SetImageResource(resource);
            view.ImageTintList = ColorStateList.ValueOf(tint);
            view.SetScaleType(ImageView.ScaleType.FitCenter);
            view.LayoutParameters = new ViewGroup.LayoutParams(Dp(context, sizeDp), Dp(context, sizeDp));
            return view;
        }

        public static Android.Views.Animations.IInterpolator Move =>
            new Android.Views.Animations.PathInterpolator(0.2f, 0f, 0f, 1f);
        public static Android.Views.Animations.IInterpolator FadeIn =>
            new Android.Views.Animations.PathInterpolator(0f, 0f, 0.2f, 1f);
        public static Android.Views.Animations.IInterpolator FadeOut =>
            new Android.Views.Animations.PathInterpolator(0.4f, 0f, 1f, 1f);

        private sealed class RoundedOutline : ViewOutlineProvider
        {
            private readonly float radius;
            public RoundedOutline(float radius) { this.radius = radius; }
            public override void GetOutline(View view, Outline outline) => outline.SetRoundRect(0, 0, view.Width, view.Height, radius);
        }
    }

    /// Lays out with LinearLayout parameters in one line.
    public static class Lp
    {
        public const int Match = ViewGroup.LayoutParams.MatchParent;
        public const int Wrap = ViewGroup.LayoutParams.WrapContent;

        public static LinearLayout.LayoutParams Linear(int width, int height, float weight = 0, int left = 0, int top = 0, int right = 0, int bottom = 0)
        {
            var p = new LinearLayout.LayoutParams(width, height, weight);
            p.SetMargins(left, top, right, bottom);
            return p;
        }

        public static FrameLayout.LayoutParams Frame(int width, int height, GravityFlags gravity = GravityFlags.Left | GravityFlags.Top, int left = 0, int top = 0, int right = 0, int bottom = 0)
        {
            var p = new FrameLayout.LayoutParams(width, height, gravity);
            p.SetMargins(left, top, right, bottom);
            return p;
        }
    }
}
