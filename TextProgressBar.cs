namespace MP3toMP4
{
    /// <summary>
    /// A ProgressBar that renders a percentage label centred inside the bar.
    /// </summary>
    public class TextProgressBar : ProgressBar
    {
        public TextProgressBar()
        {
            // UserPaint lets us draw custom content; the other two flags eliminate flickering
            SetStyle(ControlStyles.UserPaint |
                     ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer, true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Rectangle rect    = ClientRectangle;
            Graphics  g       = e.Graphics;
            float     percent = Maximum > 0 ? (float)Value / Maximum : 0f;

            // Background
            bool dark = StyleManager.IsDark;
            // The Custom style fills with its color; the text on it is black or white, whichever reads better
            Color fillColor = StyleManager.IsCustom ? StyleManager.AccentColor : Color.FromArgb(6, 176, 37);
            bool darkText = !dark || (fillColor.GetBrightness() > 0.55f && percent > 0.5f);
            using (var back = new SolidBrush(dark ? Color.FromArgb(55, 55, 55) : Color.FromArgb(225, 225, 225)))
                g.FillRectangle(back, rect);

            // Filled portion
            if (percent > 0)
            {
                var fill = new Rectangle(rect.X, rect.Y, (int)(rect.Width * percent), rect.Height);
                using var brush = new SolidBrush(fillColor);
                g.FillRectangle(brush, fill);
            }

            // Border
            ControlPaint.DrawBorder(g, rect, StyleManager.BorderColor, ButtonBorderStyle.Solid);

            // Percentage text — drawn twice for a readable outline effect
            string text     = $"{percent * 100:0}%";
            using var font  = new Font("Segoe UI", 9F, FontStyle.Bold);
            SizeF textSize  = g.MeasureString(text, font);
            float tx        = (rect.Width  - textSize.Width)  / 2f;
            float ty        = (rect.Height - textSize.Height) / 2f;

            // Outline in the opposite color (draw at offsets): white around dark text, black around white text
            // Custom: while the text is mostly on the empty part of the bar, it has the user's text color
            bool ownColor = StyleManager.IsCustom && percent <= 0.5f;
            using (var outline = new SolidBrush(Color.FromArgb(200, darkText && !ownColor ? Color.White : Color.Black)))
                foreach (var offset in new[] { (-1,-1),(1,-1),(-1,1),(1,1) })
                    g.DrawString(text, font, outline, tx + offset.Item1, ty + offset.Item2);

            // The text on top
            using var textBrush = new SolidBrush(ownColor ? StyleManager.TextColor : darkText ? Color.Black : Color.White);
            g.DrawString(text, font, textBrush, tx, ty);
        }
    }
}
