using System;

namespace Ru7100.Core.Ui
{
    public static partial class UiLayout
    {
        private const int SettingsRowW = 1180;
        private const int SettingsRowH = UiScale.PanelRowH;
        private const int SettingsRowGap = 6;

        /// Settings: the page title, then one list in the player sheets' row style (label at the start, value at the end,
        /// a soft white fill on the focused row). Values that belong to the viewer (the chosen languages, a switch that
        /// is on) are amber; rows that open a screen end in a chevron. One hint line under the list explains the focused row.
        private static void Settings(UiFrame f, SettingsViewModel vm)
        {
            var top = Header(f, vm.Title) - 8;
            var rows = vm.Rows;
            var focusedRow = vm.Focused;
            var y = top;
            for (var i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                if (row == SettingsRow.Addons || (row == SettingsRow.Account && (i == 0 || rows[i - 1] != SettingsRow.Addons)))
                {
                    // Destinations after a hairline, apart from the values above them.
                    if (i > 0)
                        f.Box("settings:divider", M + SheetPad, y + 4, SettingsRowW - 2 * SheetPad, 1, UiTheme.Line);
                    y += 16;
                }
                var focused = focusedRow == row;
                var key = "settings:" + row;
                var value = vm.Value(row);
                var choice = SettingsViewModel.IsChoice(row);
                var amber = choice || SettingsViewModel.IsSwitch(row) && vm.IsOn(row);
                var rowStart = f.Nodes.Count;
                SettingRow(f, key, M, y, SettingsRowW, SettingsRowH, vm.Label(row), value, focused, choice, amber ? UiTheme.Accent : null);
                if (row == SettingsRow.Addons || row == SettingsRow.Account)
                {
                    const int chevron = 28;
                    f.GlyphIn(key + ":open", UiGlyphs.Right, M + SettingsRowW - SheetPad - chevron, y, chevron, SettingsRowH, chevron, focused ? UiTheme.Text : UiTheme.TextFaint);
                    if (!string.IsNullOrEmpty(value))
                    {
                        var valueKey = key + ":value";
                        for (var n = rowStart; n < f.Nodes.Count; n++)
                            if (f.Nodes[n].Key == valueKey)
                                f.Nodes[n].X -= chevron + 16;
                    }
                }
                y += SettingsRowH + SettingsRowGap;
            }
            if (focusedRow != null)
                f.Paragraph("settings:hint", M + SheetPad, Math.Max(y + 24, UiScale.Bottom - 2 * UiScale.LineH(UiScale.Meta)), SettingsRowW - 2 * SheetPad, 2,
                    vm.Hint(focusedRow.Value), UiScale.Meta, UiTheme.TextDim);
        }
    }
}
