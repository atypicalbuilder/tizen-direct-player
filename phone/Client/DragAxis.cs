// Which way a drag goes, decided once per gesture, so a row inside the page and the page itself agree on who scrolls.
// Platform-neutral (C# 8) so tests/Phone can check it; the Android scroll views in phone/Ui/Scrollers.cs use it.
using System;

namespace Direct.Phone.Client
{
    public enum Axis
    {
        /// The finger has not moved past the touch slop yet.
        None,
        Horizontal,
        Vertical,
    }

    public static class DragAxis
    {
        /// How much the sideways travel must beat the vertical travel before a row takes the drag. A thumb sweeping up
        /// the screen moves in an arc and often starts a little sideways; at 1.4 a drag must stay within about 35°
        /// of horizontal to scroll a row, and anything steeper scrolls the page. Ties go to the page.
        public const float HorizontalBias = 1.4f;

        /// A row waits for this many slops of travel before it takes a sideways drag (the page needs one), so a thumb
        /// that starts sideways and then sweeps up still scrolls the page. Rows lose ~half a slop of response; with
        /// the stock views the first axis to cross the slop won.
        public const float HorizontalReach = 1.5f;

        /// The axis of a drag that has moved (dx, dy) since the finger went down, or None until that is clear (inside the
        /// touch slop, or sideways but short of a row's reach). Call it on every move until it returns an axis, then keep that axis for the rest of the gesture.
        public static Axis Decide(float dx, float dy, float slop)
        {
            var x = Math.Abs(dx);
            var y = Math.Abs(dy);
            var travel = x * x + y * y;
            if (travel <= slop * slop) return Axis.None;
            if (x <= y * HorizontalBias) return Axis.Vertical;
            var reach = slop * HorizontalReach;
            return travel > reach * reach ? Axis.Horizontal : Axis.None;
        }
    }
}
