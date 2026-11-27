using System;
using System.Collections.Generic;
using System.Linq;

namespace Ru7100.Core.Ui
{
    public enum KeyboardLayout { English, Symbols }

    public enum KeyAction { Insert, Space, Backspace, Clear, NextLayout, Shift, Submit }

    public sealed class KeyCap
    {
        public KeyCap(string label, KeyAction action = KeyAction.Insert, string insert = null)
        {
            Label = label;
            Action = action;
            Insert = insert ?? (action == KeyAction.Insert ? label : null);
        }

        public string Label { get; }
        public KeyAction Action { get; }
        public string Insert { get; }
    }

    public enum KeyboardResult { None, TextChanged, Submit }

    /// Grid keyboard driven by arrows + center. Search mode: letters and digits.
    /// URL mode: letters with Shift for uppercase, plus a symbols page (: / . - _ ? = & % | , ~ + @ ...),
    /// because add-on manifest URLs carry configuration in their path.
    public sealed class OnScreenKeyboard
    {
        private static readonly string[] English = { "abcdefg", "hijklmn", "opqrstu", "vwxyz-'", "1234567", "890.,:&" };
        private static readonly string[] UrlLetters = { "abcdefg", "hijklmn", "opqrstu", "vwxyz./", "1234567", "890:-_=" };
        private static readonly string[] UrlSymbols = { "?&%,|~+", "@#!*()'", "[]{};$^", "1234567", "890:/._" };

        public OnScreenKeyboard(bool urlMode, string submitLabel)
        {
            UrlMode = urlMode;
            SubmitLabel = submitLabel;
            Text = "";
            if (!urlMode)
            {
                // Search starts on the UI language's own letters when its pack brings a keyboard, else on English.
                var own = Tr.Current?.Keyboards?.FirstOrDefault(k => k?.Rows != null && k.Rows.Length > 0);
                if (own != null)
                    Script = own;
            }
        }

        /// The built-in English letter grid as a script (the toggle key shows its name when another script is active).
        public static readonly KeyboardScript EnglishScript = new KeyboardScript { Id = "en", NativeName = "English", Rows = English };

        /// Search mode's letter grids: English plus every language pack's keyboards, whatever the UI language.
        public static IReadOnlyList<KeyboardScript> Scripts
        {
            get
            {
                var list = new List<KeyboardScript> { EnglishScript };
                foreach (var pack in UiLanguages.All)
                    if (pack.Keyboards != null)
                        foreach (var k in pack.Keyboards)
                            if (k?.Rows != null && k.Rows.Length > 0 && list.All(x => x.Id != k.Id))
                                list.Add(k);
                return list;
            }
        }

        /// The search letter grid in use (English unless a pack's script was chosen).
        public KeyboardScript Script { get; private set; } = EnglishScript;

        public bool UrlMode { get; }
        public string SubmitLabel { get; }
        public string Text { get; set; }
        public KeyboardLayout Layout { get; private set; } = KeyboardLayout.English;
        public bool Shift { get; private set; }
        public int Row { get; private set; }
        public int Column { get; private set; }
        public int MaxLength { get; set; } = 512;

        public IReadOnlyList<IReadOnlyList<KeyCap>> Rows
        {
            get
            {
                string[] source;
                if (UrlMode)
                    source = Layout == KeyboardLayout.Symbols ? UrlSymbols : UrlLetters;
                else
                    source = Script.Rows;
                var rows = source.Select(r => (IReadOnlyList<KeyCap>)Keys(r).Select(s =>
                    new KeyCap(Shift && s.Length == 1 && char.IsLetter(s[0]) ? s.ToUpperInvariant() : s)).ToList()).ToList();
                rows.Add(ActionRow());
                return rows;
            }
        }

        public KeyCap Focused
        {
            get
            {
                var rows = Rows;
                var row = rows[Math.Min(Row, rows.Count - 1)];
                return row[Math.Min(Column, row.Count - 1)];
            }
        }

        private IReadOnlyList<KeyCap> ActionRow()
        {
            if (UrlMode)
            {
                return new[]
                {
                    new KeyCap(Shift ? "ABC" : "abc", KeyAction.Shift),
                    new KeyCap(Layout == KeyboardLayout.Symbols ? "abc" : "?#&", KeyAction.NextLayout),
                    new KeyCap(Tr.T("keyboard.delete", "Del"), KeyAction.Backspace),
                    new KeyCap(Tr.T("keyboard.clear", "Clear"), KeyAction.Clear),
                    new KeyCap("https://", KeyAction.Insert, "https://"),
                    new KeyCap("/manifest.json", KeyAction.Insert, "/manifest.json"),
                    new KeyCap(SubmitLabel, KeyAction.Submit)
                };
            }
            var keys = new List<KeyCap>
            {
                new KeyCap(Tr.T("keyboard.space", "Space"), KeyAction.Space),
                new KeyCap(Tr.T("keyboard.delete", "Del"), KeyAction.Backspace),
                new KeyCap(Tr.T("keyboard.clear", "Clear"), KeyAction.Clear)
            };
            // The script key shows only when there is another script to switch to; it names the next one.
            var scripts = Scripts;
            if (scripts.Count > 1)
                keys.Add(new KeyCap(NextScript(scripts).NativeName ?? NextScript(scripts).Id, KeyAction.NextLayout));
            keys.Add(new KeyCap(SubmitLabel, KeyAction.Submit));
            return keys;
        }

        private KeyboardScript NextScript(IReadOnlyList<KeyboardScript> scripts)
        {
            var at = -1;
            for (var i = 0; i < scripts.Count; i++)
                if (scripts[i].Id == Script.Id)
                    at = i;
            return scripts[(at + 1) % scripts.Count];
        }

        /// One key per text element of a row (a base letter with its combining marks stays one key).
        private static IEnumerable<string> Keys(string row)
        {
            var e = System.Globalization.StringInfo.GetTextElementEnumerator(row ?? "");
            while (e.MoveNext())
                yield return (string)e.Current;
        }

        /// Reading direction of a row as drawn: a right-to-left script's letter rows run right to left in any UI; the
        /// action row follows the UI direction (it is mirrored with the layout).
        public bool RowRtl(int row) => row == SourceRows.Length ? Tr.Rtl : !UrlMode && Script.Rtl;

        /// The letter rows in use (the action row follows them).
        private string[] SourceRows => UrlMode ? (Layout == KeyboardLayout.Symbols ? UrlSymbols : UrlLetters) : Script.Rows;

        /// Where a column sits across its row as drawn, 0 = left edge, 1 = right edge.
        private double VisualFraction(int row, int column, int count)
        {
            var f = count <= 1 ? 0 : column / (double)(count - 1);
            return RowRtl(row) ? 1 - f : f;
        }

        /// Moves focus by logical keys (the shell already swapped Left/Right for a right-to-left UI); returns false when
        /// the move would leave the grid at that side (the caller may move focus elsewhere). Rows are walked as drawn:
        /// a right-to-left script's letters run from the right, the action row follows the UI direction.
        public bool Move(int dx, int dy)
        {
            var rows = Rows;
            Row = Math.Min(Row, rows.Count - 1);
            Column = Math.Min(Column, rows[Row].Count - 1);
            if (dy != 0)
            {
                var row = Row + dy;
                if (row < 0 || row >= rows.Count)
                    return false;
                // Keep the horizontal position (proportional when rows differ in width, e.g. the action row).
                var fromCount = rows[Row].Count;
                var toCount = rows[row].Count;
                if (RowRtl(Row) == RowRtl(row))
                    Column = fromCount == toCount ? Column : Math.Min(toCount - 1, (int)Math.Round(Column * (toCount - 1) / (double)Math.Max(1, fromCount - 1)));
                else
                {
                    var f = VisualFraction(Row, Column, fromCount);
                    var to = (int)Math.Round((RowRtl(row) ? 1 - f : f) * Math.Max(0, toCount - 1));
                    Column = Math.Max(0, Math.Min(toCount - 1, to));
                }
                Row = row;
                return true;
            }
            var visual = Tr.Rtl ? -dx : dx;   // logical back to the drawn direction
            var column = Column + (RowRtl(Row) ? -visual : visual);
            if (column < 0 || column >= rows[Row].Count)
                return false;
            Column = column;
            return true;
        }

        public KeyboardResult Press()
        {
            var key = Focused;
            switch (key.Action)
            {
                case KeyAction.Insert:
                    return Append(key.Insert);
                case KeyAction.Space:
                    return Append(" ");
                case KeyAction.Backspace:
                    if (Text.Length == 0)
                        return KeyboardResult.None;
                    Text = Text.Substring(0, Text.Length - 1);
                    return KeyboardResult.TextChanged;
                case KeyAction.Clear:
                    if (Text.Length == 0)
                        return KeyboardResult.None;
                    Text = "";
                    return KeyboardResult.TextChanged;
                case KeyAction.NextLayout:
                    if (!UrlMode)
                    {
                        var scripts = Scripts;
                        if (scripts.Count < 2)
                            return KeyboardResult.None;
                        Script = NextScript(scripts);
                        Reanchor(KeyAction.NextLayout);
                        return KeyboardResult.None;
                    }
                    Layout = Layout == KeyboardLayout.Symbols ? KeyboardLayout.English : KeyboardLayout.Symbols;
                    Reanchor(KeyAction.NextLayout);
                    return KeyboardResult.None;
                case KeyAction.Shift:
                    Shift = !Shift;
                    Reanchor(KeyAction.Shift);
                    return KeyboardResult.None;
                case KeyAction.Submit:
                    return KeyboardResult.Submit;
                default:
                    return KeyboardResult.None;
            }
        }

        /// Layouts differ in row count: keep focus on the toggle key in the action row after switching.
        private void Reanchor(KeyAction action)
        {
            var rows = Rows;
            Row = rows.Count - 1;
            var actionRow = rows[Row];
            var index = -1;
            for (var i = 0; i < actionRow.Count; i++)
                if (actionRow[i].Action == action)
                    index = i;
            Column = index >= 0 ? index : Math.Min(Column, actionRow.Count - 1);
        }

        private KeyboardResult Append(string value)
        {
            if (string.IsNullOrEmpty(value) || Text.Length + value.Length > MaxLength)
                return KeyboardResult.None;
            Text += value;
            return KeyboardResult.TextChanged;
        }

        /// Focuses the first key with this label, for tests and the preview's typing shortcut.
        public bool FocusLabel(string label)
        {
            var rows = Rows;
            for (var r = 0; r < rows.Count; r++)
                for (var c = 0; c < rows[r].Count; c++)
                    if (rows[r][c].Label == label)
                    {
                        Row = r;
                        Column = c;
                        return true;
                    }
            return false;
        }

        public void SetLayout(KeyboardLayout layout) => Layout = layout;
    }
}
