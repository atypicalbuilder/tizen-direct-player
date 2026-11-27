using System;
using System.IO;
using System.Linq;
using Ru7100.Core.Ui;
using Xunit;

namespace Ru7100.Tests.Ui.Direction
{
    public sealed class StringTableTests
    {
        [Fact]
        public void EveryCallHasLiteralIdAndEnglish()
        {
            Assert.NotEmpty(StringTable.Calls);
            Assert.Empty(StringTable.Problems());
        }

        [Fact]
        public void AnIdAlwaysHasTheSameEnglish()
        {
            var clashes = StringTable.Entries().GroupBy(e => e.Id)
                .Where(g => g.Select(e => e.English).Distinct().Count() > 1)
                .Select(g => g.Key + ": " + string.Join(" | ", g.Select(e => "\"" + e.English + "\" (" + e.Where + ")")))
                .ToList();
            Assert.Empty(clashes);
        }

        [Fact]
        public void PlaceholdersMatchTheArguments()
        {
            var wrong = StringTable.Entries()
                .Where(e => e.Args >= 0 && StringTable.PlaceholderCount(e.English) != e.Args
                            // Plural forms may leave out {0} ("One season"), never use more than given.
                            && !(e.Method == "P" && StringTable.PlaceholderCount(e.English) < e.Args))
                .Select(e => e.Where + ": " + e.Id + " has " + StringTable.PlaceholderCount(e.English) + " placeholders for " + e.Args + " arguments")
                .ToList();
            Assert.Empty(wrong);
        }

        [Fact]
        public void PublicBuildShipsEnglishOnly()
        {
            var dir = Path.Combine(RepoPaths.Root, "core", "Ui", "Strings");
            Assert.Empty(Directory.GetFiles(dir, "*.json"));
            Assert.Empty(UiLanguages.LoadErrors);
        }

        /// scripts/strings-extract.sh: writes the translator template to DIRECT_STRINGS_OUT.
        [Fact]
        public void WritesTemplate()
        {
            var json = StringTable.TemplateJson();
            var pack = UiLanguagePack.Parse(json.Replace("\"code\": \"\"", "\"code\": \"zz\""));
            Assert.Equal(StringTable.Table().Count, pack.Strings.Count);
            var path = Environment.GetEnvironmentVariable("DIRECT_STRINGS_OUT");
            if (!string.IsNullOrEmpty(path))
                File.WriteAllText(path, json);
        }
    }

    /// Makes the pseudo right-to-left pack ("xr") the UI language for one test; disposing restores English.
    internal sealed class PseudoRtlScope : IDisposable
    {
        private readonly IDisposable registration;

        public PseudoRtlScope(bool use = true, bool keyboard = true)
        {
            Pack = StringTable.PseudoRtl(keyboard);
            registration = UiLanguages.Register(Pack);
            if (use)
                UiLanguages.Choose(Pack);
        }

        public UiLanguagePack Pack { get; }

        public void Dispose() => registration.Dispose();
    }
}
