// The phone's drag-direction rule (phone/Client/DragAxis.cs): mostly vertical drags scroll the page, mostly
// horizontal ones scroll the row, and nothing is decided inside the touch slop.
using Direct.Phone.Client;
using Xunit;

namespace Ru7100.Tests.Phone
{
    public sealed class DragAxisTests
    {
        private const float Slop = 22f;

        [Theory]
        [InlineData(0, 0)]
        [InlineData(10, 10)]
        [InlineData(-15, 15)]
        [InlineData(0, 22)]
        public void Nothing_is_decided_inside_the_slop(float dx, float dy)
        {
            Assert.Equal(Axis.None, DragAxis.Decide(dx, dy, Slop));
        }

        [Theory]
        [InlineData(0, 40)]
        [InlineData(5, -200)]
        [InlineData(30, 40)]      // a thumb arc: sideways past the slop, but more upward
        [InlineData(-30, 25)]     // close to diagonal: the page wins
        [InlineData(30, 30)]      // a tie goes to the page
        public void Steep_drags_scroll_the_page(float dx, float dy)
        {
            Assert.Equal(Axis.Vertical, DragAxis.Decide(dx, dy, Slop));
        }

        [Theory]
        [InlineData(40, 0)]
        [InlineData(-200, 20)]
        [InlineData(60, 30)]      // about 27°: still a row swipe
        [InlineData(-45, -30)]    // about 34°
        public void Flat_drags_scroll_the_row(float dx, float dy)
        {
            Assert.Equal(Axis.Horizontal, DragAxis.Decide(dx, dy, Slop));
        }

        [Fact]
        public void A_thumb_that_starts_sideways_and_then_sweeps_up_scrolls_the_page()
        {
            Assert.Equal(Axis.None, DragAxis.Decide(30, -8, Slop));      // sideways past the slop, but short of a row's reach
            Assert.Equal(Axis.Vertical, DragAxis.Decide(45, -60, Slop)); // then up: the page takes it
        }

        [Fact]
        public void A_big_first_move_is_judged_by_its_direction_not_by_which_axis_crossed_the_slop_first()
        {
            // A fast flick can report its first move well past the slop on both axes.
            Assert.Equal(Axis.Horizontal, DragAxis.Decide(80, 30, Slop));
            Assert.Equal(Axis.Vertical, DragAxis.Decide(30, 80, Slop));
        }
    }
}
