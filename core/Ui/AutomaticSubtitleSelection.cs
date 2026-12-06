namespace Ru7100.Core.Ui
{
    /// Player controls that can apply a subtitle on the viewer's behalf (their saved language) without it counting as the
    /// viewer's own pick: the engine may still swap it for a subtitle made for the playing release in the same language.
    public interface IAutomaticSubtitleSelection
    {
        /// null = off.
        void SelectSubtitleAutomatically(string subtitleId);
    }
}
