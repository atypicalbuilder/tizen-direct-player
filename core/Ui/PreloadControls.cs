namespace Ru7100.Core.Ui
{
    /// Optional on IPlayerControls: prepares the title the viewer is about to play, so Play starts without waiting for a
    /// swarm. Only ever a hint: ignored while something plays, and by players that cannot prepare ahead.
    public interface IPreloadControls
    {
        /// videoId null: a movie. afterFinished: that episode is watched, so Play would start the next released one.
        void Preload(MediaType type, string metaId, string videoId, bool afterFinished);
        /// The viewer moved on: gives up what is not ready yet.
        void CancelPreload();
    }
}
