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

        /// The tests see the public build (English only) even when a pack has been dropped in for a private build, and
        /// every embedded pack still has to parse.
        [Fact]
        public void TestsSeeEnglishOnlyAndEveryEmbeddedPackParses()
        {
            Assert.True(AppContext.TryGetSwitch(UiLanguages.IgnoreEmbeddedSwitch, out var ignored) && ignored);
            Assert.Empty(UiLanguages.LoadErrors);
            var assembly = typeof(UiLanguages).Assembly;
            foreach (var name in UiLanguages.EmbeddedResourceNames())
            {
                using (var stream = assembly.GetManifestResourceStream(name))
                using (var reader = new StreamReader(stream))
                {
                    var pack = UiLanguagePack.Parse(reader.ReadToEnd());
                    Assert.Equal(UiLanguages.ResourcePrefix + pack.Code + ".json", name);
                    Assert.False(string.IsNullOrWhiteSpace(pack.NativeName), name + " needs a nativeName");
                    Assert.All(pack.Keyboards, k => Assert.NotEmpty(k.Rows));
                }
            }
        }

        [Fact]
        public void APackNeverBreaksTheKeyboard()
        {
            var pack = UiLanguagePack.Parse("{\"code\":\"zz\",\"keyboards\":[{\"id\":\"a\",\"rows\":[\"abc\",\"\",\"  \",null]},{\"id\":\"b\",\"rows\":[]},{\"id\":\"c\"},null,{\"rows\":[\"x\"]}]}");
            var keyboard = Assert.Single(pack.Keyboards);
            Assert.Equal("a", keyboard.Id);
            Assert.Equal(new[] { "abc" }, keyboard.Rows);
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
