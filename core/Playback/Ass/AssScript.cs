using System;
using System.Collections.Generic;
using System.Globalization;

namespace Ru7100.Core.Playback.Ass
{
    /// ASS colours keep the file's layout: 0xAABBGGRR, where alpha 00 is opaque and FF invisible.
    public static class AssColor
    {
        /// "&H00FFFFFF&", "&HFFFFFF", "H0000FF" or a decimal number (SSA). Unreadable values give the fallback.
        public static uint Parse(string value, uint fallback)
        {
            if (string.IsNullOrWhiteSpace(value))
                return fallback;
            var v = value.Trim().TrimEnd('&');
            var hex = false;
            if (v.StartsWith("&H", StringComparison.OrdinalIgnoreCase)) { v = v.Substring(2); hex = true; }
            else if (v.StartsWith("&", StringComparison.Ordinal)) { v = v.Substring(1); hex = true; }
            if (v.StartsWith("H", StringComparison.OrdinalIgnoreCase)) { v = v.Substring(1); hex = true; }
            v = v.Trim();
            if (hex)
            {
                // A stray non-hex character ends the number, as renderers read it.
                var end = 0;
                while (end < v.Length && Uri.IsHexDigit(v[end])) end++;
                if (end == 0) return fallback;
                return uint.TryParse(v.Substring(0, Math.Min(end, 8)), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var h) ? h : fallback;
            }
            if (long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var d))
                return unchecked((uint)d);
            return fallback;
        }

        /// The colour part of an override value (\c&HBBGGRR&): alpha comes from the current colour.
        public static uint WithRgb(uint current, string value)
        {
            var parsed = Parse(value, current & 0xFFFFFF);
            return (current & 0xFF000000) | (parsed & 0xFFFFFF);
        }

        /// The alpha part of an override value (\alpha&H80&).
        public static uint WithAlpha(uint current, string value)
        {
            var alpha = Parse(value, current >> 24) & 0xFF;
            return (current & 0xFFFFFF) | (alpha << 24);
        }

        /// "#RRGGBBAA" for painters (alpha flipped to 00 = invisible), with an extra opacity factor.
        public static string ToRgba(uint ass, double opacity = 1)
        {
            var r = ass & 0xFF;
            var g = (ass >> 8) & 0xFF;
            var b = (ass >> 16) & 0xFF;
            var a = 255 - ((ass >> 24) & 0xFF);
            var shown = (int)Math.Round(a * Math.Max(0, Math.Min(1, opacity)));
            return "#" + r.ToString("X2", CultureInfo.InvariantCulture) + g.ToString("X2", CultureInfo.InvariantCulture)
                + b.ToString("X2", CultureInfo.InvariantCulture) + shown.ToString("X2", CultureInfo.InvariantCulture);
        }
    }

    /// One [V4+ Styles] (or SSA [V4 Styles]) entry.
    public sealed class AssStyle
    {
        public string Name { get; set; } = "Default";
        public string FontName { get; set; } = "Arial";
        public double FontSize { get; set; } = 20;
        public uint Primary { get; set; } = 0x00FFFFFF;
        public uint Secondary { get; set; } = 0x000000FF;
        public uint Outline { get; set; } = 0x00000000;
        public uint Back { get; set; } = 0x80000000;
        public bool Bold { get; set; }
        public bool Italic { get; set; }
        public bool Underline { get; set; }
        public bool Strike { get; set; }
        public double ScaleX { get; set; } = 100;
        public double ScaleY { get; set; } = 100;
        public double Spacing { get; set; }
        public double Angle { get; set; }
        /// 1: outline and shadow. 3: an opaque box behind each line (in the outline colour).
        public int BorderStyle { get; set; } = 1;
        public double OutlineWidth { get; set; } = 2;
        public double Shadow { get; set; } = 2;
        /// Numpad layout: 1-3 bottom, 4-6 middle, 7-9 top; left, centre, right.
        public int Alignment { get; set; } = 2;
        public int MarginL { get; set; } = 10;
        public int MarginR { get; set; } = 10;
        public int MarginV { get; set; } = 10;

        public AssStyle Clone() => (AssStyle)MemberwiseClone();
    }

    /// One Dialogue line. Margins of 0 mean "the style's".
    public sealed class AssEvent
    {
        public int ReadOrder { get; set; }
        public int Layer { get; set; }
        public long StartMs { get; set; }
        public long EndMs { get; set; }
        public string Style { get; set; }
        public string Name { get; set; }
        public int MarginL { get; set; }
        public int MarginR { get; set; }
        public int MarginV { get; set; }
        public string Effect { get; set; }
        public string Text { get; set; }
    }

    /// An ASS/SSA script: its [Script Info] values, styles and (for a whole file) its events. Matroska keeps the header
    /// in the track's private data and each event in a block (ParseMatroskaBlock).
    public sealed class AssScript
    {
        private readonly Dictionary<string, AssStyle> styles = new Dictionary<string, AssStyle>(StringComparer.Ordinal);
        private readonly Dictionary<string, AssStyle> stylesIgnoringCase = new Dictionary<string, AssStyle>(StringComparer.OrdinalIgnoreCase);
        private readonly List<AssEvent> events = new List<AssEvent>();

        public int PlayResX { get; private set; }
        public int PlayResY { get; private set; }
        /// Outline and shadow sizes are in script pixels (scaled with the picture). Most scripts say yes.
        public bool ScaledBorderAndShadow { get; private set; } = true;
        /// 0 smart wrap, 1 wrap at the end of line, 2 no wrapping (only \N breaks), 3 smart with the wider line below.
        public int WrapStyle { get; private set; }
        public IReadOnlyCollection<AssStyle> Styles => styles.Values;
        public IReadOnlyList<AssEvent> Events => events;

        /// The named style, else the same name in another case, else "Default", else a built-in default.
        public AssStyle StyleFor(string name)
        {
            var key = (name ?? "").Trim().TrimStart('*');
            if (styles.TryGetValue(key, out var style) || stylesIgnoringCase.TryGetValue(key, out style))
                return style;
            if (styles.TryGetValue("Default", out style) || stylesIgnoringCase.TryGetValue("Default", out style))
                return style;
            return Fallback;
        }

        private static readonly AssStyle Fallback = new AssStyle();

        public static AssScript Parse(string text)
        {
            var script = new AssScript();
            var section = "";
            string[] styleFormat = null, eventFormat = null;
            var legacy = false;
            var readOrder = 0;
            int resX = 0, resY = 0;
            foreach (var raw in (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
            {
                var line = raw.Trim().TrimStart('﻿');
                if (line.Length == 0 || line.StartsWith(";", StringComparison.Ordinal) || line.StartsWith("!:", StringComparison.Ordinal))
                    continue;
                if (line.StartsWith("[", StringComparison.Ordinal) && line.EndsWith("]", StringComparison.Ordinal))
                {
                    section = line.Substring(1, line.Length - 2).Trim().ToLowerInvariant();
                    if (section == "v4 styles")
                        legacy = true;
                    continue;
                }
                var colon = line.IndexOf(':');
                if (colon <= 0)
                    continue;
                var key = line.Substring(0, colon).Trim();
                var value = line.Substring(colon + 1).Trim();
                switch (section)
                {
                    case "script info":
                        switch (key.ToLowerInvariant())
                        {
                            case "playresx": resX = Int(value, 0); break;
                            case "playresy": resY = Int(value, 0); break;
                            case "scaledborderandshadow": script.ScaledBorderAndShadow = !value.Equals("no", StringComparison.OrdinalIgnoreCase); break;
                            case "wrapstyle": script.WrapStyle = Math.Max(0, Math.Min(3, Int(value, 0))); break;
                        }
                        break;
                    case "v4+ styles":
                    case "v4 styles":
                    case "v4 styles+":
                        if (key.Equals("Format", StringComparison.OrdinalIgnoreCase))
                            styleFormat = Fields(value, int.MaxValue);
                        else if (key.Equals("Style", StringComparison.OrdinalIgnoreCase))
                        {
                            var style = ParseStyle(styleFormat ?? DefaultStyleFormat, value, legacy);
                            script.styles[style.Name] = style;
                            script.stylesIgnoringCase[style.Name] = style;
                        }
                        break;
                    case "events":
                        if (key.Equals("Format", StringComparison.OrdinalIgnoreCase))
                            eventFormat = Fields(value, int.MaxValue);
                        else if (key.Equals("Dialogue", StringComparison.OrdinalIgnoreCase))
                        {
                            var e = ParseDialogue(eventFormat ?? DefaultEventFormat, value);
                            if (e != null)
                            {
                                e.ReadOrder = readOrder++;
                                script.events.Add(e);
                            }
                        }
                        break;
                }
            }
            // libass defaults: 384x288, or the other side from a 4:3 picture (1280x1024 as a special case).
            if (resX <= 0 && resY <= 0) { resX = 384; resY = 288; }
            else if (resY <= 0) resY = resX == 1280 ? 1024 : Math.Max(1, resX * 3 / 4);
            else if (resX <= 0) resX = resY == 1024 ? 1280 : Math.Max(1, resY * 4 / 3);
            script.PlayResX = resX;
            script.PlayResY = resY;
            return script;
        }

        /// One Matroska ASS block: "ReadOrder,Layer,Style,Name,MarginL,MarginR,MarginV,Effect,Text" (SSA has Marked
        /// for Layer). Times come from the block. Null when the payload has too few fields.
        public static AssEvent ParseMatroskaBlock(string payload, long startMs, long durationMs)
        {
            var parts = Fields(payload ?? "", 9);
            if (parts.Length < 9)
                return null;
            return new AssEvent
            {
                ReadOrder = Int(parts[0], 0),
                Layer = Int(parts[1].Replace("Marked=", ""), 0),
                Style = parts[2],
                Name = parts[3],
                MarginL = Int(parts[4], 0),
                MarginR = Int(parts[5], 0),
                MarginV = Int(parts[6], 0),
                Effect = parts[7],
                Text = parts[8],
                StartMs = startMs,
                EndMs = startMs + Math.Max(0, durationMs),
            };
        }

        private static readonly string[] DefaultStyleFormat =
        {
            "Name", "Fontname", "Fontsize", "PrimaryColour", "SecondaryColour", "OutlineColour", "BackColour", "Bold", "Italic",
            "Underline", "StrikeOut", "ScaleX", "ScaleY", "Spacing", "Angle", "BorderStyle", "Outline", "Shadow", "Alignment",
            "MarginL", "MarginR", "MarginV", "Encoding",
        };

        private static readonly string[] DefaultEventFormat =
            { "Layer", "Start", "End", "Style", "Name", "MarginL", "MarginR", "MarginV", "Effect", "Text" };

        private static AssStyle ParseStyle(string[] format, string value, bool legacy)
        {
            var parts = Fields(value, format.Length);
            var style = new AssStyle();
            for (var i = 0; i < format.Length && i < parts.Length; i++)
            {
                var v = parts[i];
                switch (format[i].ToLowerInvariant())
                {
                    case "name": style.Name = v.TrimStart('*'); break;
                    case "fontname": style.FontName = v; break;
                    case "fontsize": style.FontSize = Num(v, style.FontSize); break;
                    case "primarycolour": style.Primary = AssColor.Parse(v, style.Primary); break;
                    case "secondarycolour": style.Secondary = AssColor.Parse(v, style.Secondary); break;
                    case "outlinecolour":
                    case "tertiarycolour": style.Outline = AssColor.Parse(v, style.Outline); break;
                    case "backcolour": style.Back = AssColor.Parse(v, style.Back); break;
                    case "bold": style.Bold = Flag(v); break;
                    case "italic": style.Italic = Flag(v); break;
                    case "underline": style.Underline = Flag(v); break;
                    case "strikeout": style.Strike = Flag(v); break;
                    case "scalex": style.ScaleX = Num(v, 100); break;
                    case "scaley": style.ScaleY = Num(v, 100); break;
                    case "spacing": style.Spacing = Num(v, 0); break;
                    case "angle": style.Angle = Num(v, 0); break;
                    case "borderstyle": style.BorderStyle = Int(v, 1); break;
                    case "outline": style.OutlineWidth = Math.Max(0, Num(v, 2)); break;
                    case "shadow": style.Shadow = Math.Max(0, Num(v, 2)); break;
                    case "alignment":
                        var a = Int(v, 2);
                        style.Alignment = legacy ? FromLegacyAlignment(a) : (a >= 1 && a <= 9 ? a : 2);
                        break;
                    case "marginl": style.MarginL = Int(v, 10); break;
                    case "marginr": style.MarginR = Int(v, 10); break;
                    case "marginv": style.MarginV = Int(v, 10); break;
                }
            }
            return style;
        }

        private static AssEvent ParseDialogue(string[] format, string value)
        {
            var parts = Fields(value, format.Length);
            var e = new AssEvent();
            for (var i = 0; i < format.Length && i < parts.Length; i++)
            {
                var v = parts[i];
                switch (format[i].ToLowerInvariant())
                {
                    case "layer": e.Layer = Int(v, 0); break;
                    case "marked": break;
                    case "start": e.StartMs = Time(v); break;
                    case "end": e.EndMs = Time(v); break;
                    case "style": e.Style = v; break;
                    case "name":
                    case "actor": e.Name = v; break;
                    case "marginl": e.MarginL = Int(v, 0); break;
                    case "marginr": e.MarginR = Int(v, 0); break;
                    case "marginv": e.MarginV = Int(v, 0); break;
                    case "effect": e.Effect = v; break;
                    case "text": e.Text = v; break;
                }
            }
            return e.Text == null || e.EndMs <= e.StartMs ? null : e;
        }

        /// SSA alignment: 1-3 bottom, +4 top, +8 middle.
        public static int FromLegacyAlignment(int a)
        {
            var column = a & 3;
            if (column == 0) column = 2;
            var row = (a & 4) != 0 ? 6 : (a & 8) != 0 ? 3 : 0;
            return column + row;
        }

        /// Comma-separated fields; the last of `count` keeps any further commas (event text).
        internal static string[] Fields(string value, int count)
        {
            var result = new List<string>();
            var start = 0;
            while (result.Count < count - 1)
            {
                var comma = value.IndexOf(',', start);
                if (comma < 0)
                    break;
                result.Add(value.Substring(start, comma - start).Trim());
                start = comma + 1;
            }
            var last = value.Substring(Math.Min(start, value.Length));
            result.Add(count == int.MaxValue || result.Count < count - 1 ? last.Trim() : last);
            return result.ToArray();
        }

        /// "H:MM:SS.cc" (centiseconds; more digits are read as a fraction).
        internal static long Time(string value)
        {
            var parts = (value ?? "").Trim().Split(':');
            if (parts.Length != 3)
                return 0;
            if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var h)
                || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var m)
                || !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var s))
                return 0;
            return (long)Math.Round(((h * 60.0 + m) * 60.0 + s) * 1000);
        }

        internal static int Int(string value, int fallback) =>
            double.TryParse((value ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? (int)Math.Round(d) : fallback;

        internal static double Num(string value, double fallback) =>
            double.TryParse((value ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : fallback;

        /// -1 or 1 is on; a font weight of 600 or more is bold.
        private static bool Flag(string value)
        {
            var v = Int(value, 0);
            return v == -1 || v == 1 || v >= 600;
        }
    }
}
