using System.Collections.Generic;
using System.Linq;
using Ru7100.Core.Ui;

namespace Ru7100.Core.Discovery
{
    /// A discovery title or reason: the English text the agent API and the store keep, plus the key and arguments the
    /// TV's UI uses to show it in another language (Tr.Data). Arguments are names (titles, people, add-on labels) or
    /// references the UI translates: Nested (a phrase without arguments), Genre(s), Day and MonthDay.
    public struct Phrase
    {
        public string Text;
        public string Key;
        public string[] Args;

        public static Phrase Of(TrRef text, params string[] args) => new Phrase
        {
            Key = text.Id,
            Args = args == null || args.Length == 0 ? null : args,
            Text = text.EnglishFormat((args ?? new string[0]).Select(a => (object)Tr.DataArgEnglish(a)).ToArray()),
        };

        public static string Nested(TrRef text) => "tr:" + text.Id + "|" + text.English;
        public static string Genre(string genre) => "genre:" + genre;
        public static string Genres(IEnumerable<string> genres) => "genres:" + string.Join("|", genres);
        public static string Day(System.DayOfWeek day) => "day:" + (int)day;
        public static string MonthDay(System.DateTime date) => "monthday:" + date.Month + "-" + date.Day;
    }
}
