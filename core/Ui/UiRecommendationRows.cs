// Discovery rows for Home: the recommendation snapshot keeps its rows (New for you, Because you watched X, ...)
// instead of one flat "For you" list, and Home hears when the TV's discovery engine wrote a new feed.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Ru7100.Core.Ui
{
    public sealed class RecommendationRowView
    {
        public string Id { get; set; }
        public string Title { get; set; }
        /// Translation of Title in other UI languages (Tr.Data): the key and its arguments; null for titles without one.
        public string TitleKey { get; set; }
        public string[] TitleArgs { get; set; }
        public IReadOnlyList<RecommendationItem> Items { get; set; } = Array.Empty<RecommendationItem>();
    }

    /// A recommendations feed that can also hand out its rows. Home shows each row on its own when the feed has this.
    public interface IRecommendationRowsFeed : IRecommendationsFeed
    {
        Task<IReadOnlyList<RecommendationRowView>> GetRowsAsync(CancellationToken token);
    }

    public sealed partial class UiServices
    {
        /// Raised (on any thread) after a new recommendation feed was stored, so Home can reload its rows.
        public event Action RecommendationsChanged;

        public void NotifyRecommendationsChanged() => RecommendationsChanged?.Invoke();
    }
}
