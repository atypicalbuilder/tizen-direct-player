using System;

namespace Ru7100.TvUi
{
    /// Keep the largest set of siblings already in the requested relative order. Lifting a card
    /// above its neighbours should move the card, not every neighbour and the whole billboard.
    /// Scratch space is reused across paints. A negative previous index denotes a new view.
    internal sealed class NuiStackOrder
    {
        private int[] tails = Array.Empty<int>();
        private int[] previous = Array.Empty<int>();
        private int[] values = Array.Empty<int>();
        private bool[] keep = Array.Empty<bool>();
        private int length;

        public void Begin(int count)
        {
            length = 0;
            if (count <= tails.Length)
                return;
            var capacity = Math.Max(count, Math.Max(256, tails.Length * 2));
            tails = new int[capacity];
            previous = new int[capacity];
            values = new int[capacity];
            keep = new bool[capacity];
        }

        public void Add(int index, int oldPosition)
        {
            keep[index] = false;
            if (oldPosition < 0)
                return;
            // Longest increasing subsequence of old positions, with a fast path for unchanged rows.
            var slot = length;
            if (length > 0 && values[tails[length - 1]] >= oldPosition)
            {
                var lo = 0;
                while (lo < slot)
                {
                    var mid = (lo + slot) / 2;
                    if (values[tails[mid]] < oldPosition) lo = mid + 1;
                    else slot = mid;
                }
            }
            previous[index] = slot == 0 ? -1 : tails[slot - 1];
            values[index] = oldPosition;
            tails[slot] = index;
            if (slot == length)
                length++;
        }

        public bool[] Finish()
        {
            for (var i = length == 0 ? -1 : tails[length - 1]; i >= 0; i = previous[i])
                keep[i] = true;
            return keep;
        }
    }
}
