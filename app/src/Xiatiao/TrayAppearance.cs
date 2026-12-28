// SPDX-License-Identifier: MIT
using System.Drawing;
using System.Windows.Forms;

namespace Winawdl.Xiatiao;

internal static class TrayAppearance
{
    private sealed class Palette(bool dark) : ProfessionalColorTable
    {
        internal Color Paper => dark ? Color.FromArgb(42, 45, 53) : Color.FromArgb(250, 251, 253);
        internal Color Text => dark ? Color.FromArgb(243, 244, 247) : Color.FromArgb(32, 35, 42);
        public override Color ToolStripDropDownBackground => Paper;
        public override Color ImageMarginGradientBegin => Paper;
        public override Color ImageMarginGradientMiddle => Paper;
        public override Color ImageMarginGradientEnd => Paper;
        public override Color MenuItemSelected => dark ? Color.FromArgb(52, 69, 94) : Color.FromArgb(216, 230, 251);
        public override Color MenuItemBorder => MenuItemSelected;
        public override Color MenuBorder => dark ? Color.FromArgb(98, 104, 117) : Color.FromArgb(184, 191, 203);
        public override Color SeparatorDark => dark ? Color.FromArgb(66, 70, 79) : Color.FromArgb(222, 225, 232);
        public override Color SeparatorLight => Paper;
        public override Color CheckBackground => Paper;
        public override Color CheckSelectedBackground => MenuItemSelected;
    }
    internal static void Apply(ContextMenuStrip menu, ToolStripLabel header, ToolStripLabel status)
    {
        var palette = new Palette(DesktopTheme.Dark);
        menu.Renderer = new ToolStripProfessionalRenderer(palette);
        menu.BackColor = palette.Paper;
        var scale = Math.Max(1, menu.DeviceDpi / 96d);
        var width = Math.Max((int)(226 * scale), menu.Items.OfType<ToolStripMenuItem>()
            .Select(item => TextRenderer.MeasureText(item.Text, item.Font).Width).DefaultIfEmpty().Max() + (int)(48 * scale));
        int height = menu.Padding.Vertical + 2;
        foreach (ToolStripItem item in menu.Items)
        {
            item.ForeColor = palette.Text;
            item.AutoSize = false;
            item.Size = new Size(width, (int)(scale * (item is ToolStripSeparator ? 10 : item == status ? 22 : 27)));
            height += item.Height + item.Margin.Vertical;
        }
        header.AutoToolTip = true;
        status.ForeColor = DesktopTheme.Dark ? Color.Silver : Color.DimGray;
        menu.Size = new Size(width, height);
    }
}
