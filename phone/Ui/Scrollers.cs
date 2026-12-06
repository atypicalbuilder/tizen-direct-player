// The page's vertical scroller and the rows' horizontal scroller, agreeing on who takes a drag.
//
// The stock pair gets it wrong in three ways: a row grabs any drag whose sideways travel crosses the touch slop before
// the vertical travel does (a thumb sweeping up the page moves in an arc and often starts sideways), a row that is
// still coasting from a fling grabs the whole next touch on ACTION_DOWN and locks the page out of it, and the pull to
// refresh above the page ignores a row's claim (SwipeRefreshLayout honours a child's disallow-intercept only when its
// scroll view has nested scrolling on). Here both scrollers decide the axis once per gesture with DragAxis, from the
// travel since the finger went down: mostly vertical scrolls the page, mostly horizontal scrolls the row.
using Android.Content;
using Android.Views;
using Android.Widget;
using Direct.Phone.Client;
using Axis = Direct.Phone.Client.Axis;

namespace Direct.Phone.Ui
{
    /// Home's vertical scroller. A drag that starts on a row and goes mostly sideways is left to the row.
    public sealed class PageScrollView : ScrollView
    {
        private readonly int slop;
        private float downX, downY;
        private Axis axis;
        private bool onRail;

        public PageScrollView(Context c) : base(c)
        {
            slop = ViewConfiguration.Get(c).ScaledTouchSlop;
            VerticalScrollBarEnabled = false;
            // Pull to refresh then follows this view's own drags (nested scrolling) and honours a row's claim.
            NestedScrollingEnabled = true;
        }

        /// A row under the finger says so on ACTION_DOWN, so the page knows a sideways drag has a taker.
        internal void TouchStartedOnRail() => onRail = true;

        public override bool DispatchTouchEvent(MotionEvent e)
        {
            if (e.ActionMasked == MotionEventActions.Down)
            {
                downX = e.RawX;
                downY = e.RawY;
                axis = Axis.None;
                onRail = false;
            }
            var handled = base.DispatchTouchEvent(e);
            // A row that took the drag kept this view from seeing the end of it; close the nested scroll it started.
            if (e.ActionMasked == MotionEventActions.Up || e.ActionMasked == MotionEventActions.Cancel) StopNestedScroll();
            return handled;
        }

        public override bool OnInterceptTouchEvent(MotionEvent e)
        {
            if (e.ActionMasked == MotionEventActions.Move)
            {
                if (axis == Axis.None) axis = DragAxis.Decide(e.RawX - downX, e.RawY - downY, slop);
                if (onRail && axis != Axis.Vertical) return false;
            }
            return base.OnInterceptTouchEvent(e);
        }
    }

    /// A row of cards. Takes a drag only when it is mostly sideways; touching it while it coasts stops it without
    /// opening the card under the finger, and a vertical drag from there still scrolls the page.
    public sealed class RailScrollView : HorizontalScrollView
    {
        private readonly int slop;
        private float downX, downY;
        private Axis axis;

        public RailScrollView(Context c) : base(c)
        {
            slop = ViewConfiguration.Get(c).ScaledTouchSlop;
            HorizontalScrollBarEnabled = false;
        }

        public override bool DispatchTouchEvent(MotionEvent e)
        {
            switch (e.ActionMasked)
            {
                case MotionEventActions.Down:
                    downX = e.RawX;
                    downY = e.RawY;
                    axis = Axis.None;
                    Page()?.TouchStartedOnRail();
                    break;
                case MotionEventActions.Move:
                    if (axis == Axis.None)
                    {
                        axis = DragAxis.Decide(e.RawX - downX, e.RawY - downY, slop);
                        if (axis == Axis.Horizontal) Parent?.RequestDisallowInterceptTouchEvent(true);
                    }
                    break;
            }
            return base.DispatchTouchEvent(e);
        }

        public override bool OnInterceptTouchEvent(MotionEvent e)
        {
            switch (e.ActionMasked)
            {
                case MotionEventActions.Down:
                    // True only while the row coasts (or its edge stretch settles): the touch stops it, not a card tap.
                    return base.OnInterceptTouchEvent(e);
                case MotionEventActions.Move:
                    return axis == Axis.Horizontal && base.OnInterceptTouchEvent(e);
            }
            return base.OnInterceptTouchEvent(e);
        }

        public override bool OnTouchEvent(MotionEvent e)
        {
            switch (e.ActionMasked)
            {
                case MotionEventActions.Down:
                {
                    var handled = base.OnTouchEvent(e);
                    // Stopping a fling makes the stock view claim the whole gesture; give the page its chance back.
                    if (axis != Axis.Horizontal) Parent?.RequestDisallowInterceptTouchEvent(false);
                    return handled;
                }
                case MotionEventActions.Move:
                    // Undecided, or the page's: don't nudge the row sideways meanwhile.
                    if (axis != Axis.Horizontal) return true;
                    break;
            }
            return base.OnTouchEvent(e);
        }

        private PageScrollView Page()
        {
            for (var p = Parent; p != null; p = p.Parent)
                if (p is PageScrollView page) return page;
            return null;
        }
    }
}
