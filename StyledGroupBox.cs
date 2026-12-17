// StyledGroupBox: a group box that draws its own frame in the Custom style.
//
// The group box of the dark mode always draws a white frame, whatever ForeColor is. In the Custom
// style this one draws the frame in StyleManager.BorderColor instead (a plain 1 px line, no 3D);
// in the other styles it is the ordinary group box.
//
// History
//   2026-12-16  First version, for the Custom style of MP3toMP4.

using System.Drawing;
using System.Windows.Forms;

namespace MP3toMP4
{
    internal class StyledGroupBox : GroupBox
    {
        protected override void OnPaint(PaintEventArgs e)
        {
            if (!StyleManager.IsCustom)
            {
                base.OnPaint(e);
                return;
            }

            Graphics g = e.Graphics;
            const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
            Size text = string.IsNullOrEmpty(Text) ? Size.Empty : TextRenderer.MeasureText(g, Text, Font, Size.Empty, flags);
            int textX = LogicalToDeviceUnits(10);
            int top = text.Height / 2;
            Color border = Enabled ? StyleManager.BorderColor : StyleManager.DimTextColor;

            using (var brush = new SolidBrush(border))
            {
                int gapStart = text.Width > 0 ? textX - LogicalToDeviceUnits(3) : Width;
                int gapEnd = text.Width > 0 ? textX + text.Width + LogicalToDeviceUnits(3) : Width;
                g.FillRectangle(brush, 0, top, Math.Min(gapStart, Width), 1);                    // top, left of the heading
                if (gapEnd < Width) g.FillRectangle(brush, gapEnd, top, Width - gapEnd, 1);      // top, right of the heading
                g.FillRectangle(brush, 0, top, 1, Height - top);                                  // left
                g.FillRectangle(brush, Width - 1, top, 1, Height - top);                          // right
                g.FillRectangle(brush, 0, Height - 1, Width, 1);                                  // bottom
            }

            if (text.Width > 0)
                TextRenderer.DrawText(g, Text, Font, new Point(textX, 0), Enabled ? ForeColor : StyleManager.DimTextColor, flags);
        }
    }
}
