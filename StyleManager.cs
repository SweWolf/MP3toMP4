namespace MP3toMP4
{
    /// <summary>
    /// The style (color scheme) of the app: "System" (follows Windows), "Light", "Dark" or "Custom".
    /// Uses the built-in dark mode of WinForms in .NET 10 (<c>Application.SetColorMode</c>),
    /// which themes the standard controls. The few things the app paints or colors itself
    /// (progress bar, About window, grid, links) ask <see cref="IsDark"/>, <see cref="TextColor"/>
    /// and <see cref="AccentColor"/>.
    ///
    /// Custom is the Dark style with a color of the user's own for the text (as in SweWolf File
    /// Explorer), also used for the accents the app paints itself: the line on the selected tab,
    /// the progress bar and links. The check marks and focus frames of the standard controls
    /// come from Windows and keep its color.
    ///
    /// The style is applied once, at start-up: WinForms themes a control when its window is
    /// created, and switching a window that is already open leaves it half-themed (tried
    /// 2026-12-16). So a changed style is used from the next start.
    ///
    /// Same idea as FileInfoViewer's SettingsService.ApplyStyle. Self-contained: to copy it to
    /// another app, change the namespace and call <c>StyleManager.Apply(...)</c> in Program.Main
    /// right after <c>ApplicationConfiguration.Initialize()</c>, and <c>StyleManager.ApplyTo(form)</c>
    /// in the constructor of each window, after <c>InitializeComponent()</c>.
    ///
    /// History:
    ///   2026-12-16  First version in MP3toMP4 (System / Light / Dark).
    ///   2026-12-16  Custom: Dark with a text color of the user's own (TextColor, AccentColor, ApplyTo).
    ///   2026-12-16  --safe-appearance / --reset-appearance / Shift at start (ReadSwitches, SafeMode, StartArguments), as in SweWolf File Explorer.
    /// </summary>
    internal static class StyleManager
    {
        public const string SafeSwitch = "--safe-appearance";
        public const string ResetSwitch = "--reset-appearance";

        /// <summary>
        /// This run ignores the saved style and uses System (the saved style is not changed). Set by
        /// <c>--safe-appearance</c> or by holding Shift while the program starts: a way out when a
        /// text color has made the windows unreadable. Same switches as SweWolf File Explorer.
        /// </summary>
        public static bool SafeMode { get; private set; }

        /// <summary>The start arguments, with the program's own path first (like Environment.GetCommandLineArgs) and without the appearance switches.</summary>
        public static string[] StartArguments { get; private set; } = Environment.GetCommandLineArgs();

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        /// <summary>
        /// Reads <c>--safe-appearance</c>, <c>--reset-appearance</c> (which also puts the default style and
        /// text color back for good) and the Shift key, once at start-up, before <see cref="Apply"/>.
        /// </summary>
        public static void ReadSwitches()
        {
            string[] all = Environment.GetCommandLineArgs();
            bool safe = all.Any(a => a.Equals(SafeSwitch, StringComparison.OrdinalIgnoreCase));
            bool reset = all.Any(a => a.Equals(ResetSwitch, StringComparison.OrdinalIgnoreCase));
            if (!safe && !reset)
            {
                try { safe = (GetAsyncKeyState(0x10) & 0x8000) != 0; } catch { }   // Shift held while the program starts
            }
            if (reset)
            {
                AppSettings.AppStyle = "System";
                AppSettings.CustomColor = DefaultCustomColor;
            }
            SafeMode = safe && !reset;
            StartArguments = all.Where(a => !a.Equals(SafeSwitch, StringComparison.OrdinalIgnoreCase)
                                         && !a.Equals(ResetSwitch, StringComparison.OrdinalIgnoreCase)).ToArray();
        }

        /// <summary>The dark background of the windows, as WinForms paints it.</summary>
        private static readonly Color DarkBackground = Color.FromArgb(32, 32, 32);

        /// <summary>The text color a new Custom style starts with: light blue.</summary>
        public const string DefaultCustomColor = "#4CC2FF";

        private static bool _custom;
        private static bool _menusColored;
        private static Color _customColor = ParseColor(DefaultCustomColor)!.Value;

        /// <summary>True while the dark colors are in use (Dark, Custom, or System with Windows in dark mode).</summary>
        public static bool IsDark
        {
            get
            {
#pragma warning disable WFO5001 // dark mode is experimental in .NET 10
                return Application.IsDarkModeEnabled;
#pragma warning restore WFO5001
            }
        }

        /// <summary>True for the Custom style.</summary>
        public static bool IsCustom => _custom;

        /// <summary>The color of the text: the user's color in Custom, otherwise near-white on dark and black on light.</summary>
        public static Color TextColor =>
            _custom ? _customColor : IsDark ? Color.FromArgb(240, 240, 240) : SystemColors.ControlText;

        /// <summary>The color of secondary text (hints, the Duration column): the text color, dimmer.</summary>
        public static Color DimTextColor =>
            _custom ? Mix(_customColor, DarkBackground, 0.45) : IsDark ? Color.FromArgb(150, 150, 150) : SystemColors.GrayText;

        /// <summary>The color of the accents the app paints itself: the user's color in Custom, otherwise the Windows accent color.</summary>
        public static Color AccentColor => _custom ? _customColor : WindowsAccentColor();

        /// <summary>Applies a style ("System", "Light", "Dark" or "Custom"). Call it before the first window is created.</summary>
        public static void Apply(string style, string customColor)
        {
            if (SafeMode) style = "System";   // this run only, nothing is saved
            _custom = style == "Custom";
            if (_custom)
                _customColor = ReadableOnDark(ParseColor(customColor) ?? ParseColor(DefaultCustomColor)!.Value);

#pragma warning disable WFO5001
            Application.SetColorMode(style switch
            {
                "Dark" or "Custom" => SystemColorMode.Dark,
                "Light" => SystemColorMode.Classic,
                _ => SystemColorMode.System,
            });
#pragma warning restore WFO5001
        }

        /// <summary>
        /// Gives a window the text color of the Custom style (nothing happens in the other styles).
        /// Call it in the constructor, after InitializeComponent. A window sets the ForeColor
        /// of its labels, buttons and boxes by itself; text boxes, lists and menus need it one by one.
        /// </summary>
        public static void ApplyTo(Form form)
        {
            if (!_custom) return;
            if (!_menusColored)
            {
                // The renderer of the menus draws their text in the dark mode's color, whatever ForeColor is; this changes it
                _menusColored = true;
                ToolStripManager.Renderer.RenderItemText += (_, e) =>
                    e.TextColor = e.Item.Enabled ? e.Item.ForeColor : DimTextColor;
            }
            form.ForeColor = TextColor;
            Color gray = SystemColors.GrayText;
            Recolor(form.Controls);

            void Recolor(Control.ControlCollection controls)
            {
                foreach (Control control in controls)
                {
                    switch (control)
                    {
                        case LinkLabel link:
                            link.LinkColor = link.ActiveLinkColor = link.VisitedLinkColor = TextColor;
                            break;
                        case Label { ForeColor: var c } label when c == gray:
                            label.ForeColor = DimTextColor;   // a hint, set to gray by the designer
                            break;
                        case Button { FlatStyle: not FlatStyle.Flat } button:
                            CustomButton(button);
                            break;
                        case ComboBox combo:
                            combo.FlatStyle = FlatStyle.Flat;
                            combo.ForeColor = TextColor;
                            break;
                        case TextBoxBase or NumericUpDown or CheckBox or RadioButton or GroupBox:
                            control.ForeColor = TextColor;
                            break;
                        case ToolStrip strip:
                            strip.ForeColor = TextColor;
                            RecolorItems(strip.Items);
                            break;
                    }
                    Recolor(control.Controls);
                }
            }

            void RecolorItems(ToolStripItemCollection items)
            {
                foreach (ToolStripItem item in items)
                {
                    item.ForeColor = TextColor;
                    if (item is ToolStripMenuItem menu && menu.HasDropDownItems)
                    {
                        menu.DropDown.ForeColor = TextColor;
                        RecolorItems(menu.DropDownItems);
                    }
                }
            }
        }

        /// <summary>
        /// A button of the dark mode always draws its text in the dark mode's own color, whatever ForeColor is.
        /// So in Custom a button is flat, and its face and text are painted here over what WinForms drew.
        /// </summary>
        private static void CustomButton(Button button)
        {
            button.FlatStyle = FlatStyle.Flat;
            button.UseVisualStyleBackColor = false;
            button.BackColor = Color.FromArgb(55, 55, 55);
            button.FlatAppearance.BorderColor = Color.FromArgb(110, 110, 110);
            button.FlatAppearance.MouseOverBackColor = Color.FromArgb(75, 75, 75);
            button.FlatAppearance.MouseDownBackColor = Color.FromArgb(90, 90, 90);

            bool hot = false, down = false;
            button.MouseEnter += (_, _) => { hot = true; button.Invalidate(); };
            button.MouseLeave += (_, _) => { hot = false; down = false; button.Invalidate(); };
            button.MouseDown += (_, _) => { down = true; button.Invalidate(); };
            button.MouseUp += (_, _) => { down = false; button.Invalidate(); };
            button.EnabledChanged += (_, _) => button.Invalidate();
            button.Paint += (_, e) =>
            {
                // The whole button is painted here, border included: the border WinForms draws has a lit edge (looks 3D)
                Rectangle face = button.ClientRectangle;
                using (var border = new SolidBrush(button.FlatAppearance.BorderColor))
                    e.Graphics.FillRectangle(border, face);
                face.Inflate(-1, -1);
                using (var brush = new SolidBrush(!button.Enabled ? button.BackColor
                           : down ? button.FlatAppearance.MouseDownBackColor
                           : hot ? button.FlatAppearance.MouseOverBackColor : button.BackColor))
                    e.Graphics.FillRectangle(brush, face);
                TextRenderer.DrawText(e.Graphics, button.Text, button.Font, face,
                    button.Enabled ? TextColor : DimTextColor,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                    TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
                if (button.Focused)
                {
                    face.Inflate(-3, -3);
                    ControlPaint.DrawFocusRectangle(e.Graphics, face, TextColor, button.BackColor);
                }
            };
        }

        /// <summary>"#RRGGBB" to a color, or null when the text is not one.</summary>
        public static Color? ParseColor(string? text)
        {
            if (text is { Length: 7 } && text[0] == '#' &&
                int.TryParse(text.AsSpan(1), System.Globalization.NumberStyles.HexNumber,
                             System.Globalization.CultureInfo.InvariantCulture, out int rgb))
                return Color.FromArgb(255, (rgb >> 16) & 0xFF, (rgb >> 8) & 0xFF, rgb & 0xFF);
            return null;
        }

        public static string ToHex(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

        /// <summary>The color moved towards white (keeping its hue) until it reads on the dark background (contrast 4.5 : 1).</summary>
        private static Color ReadableOnDark(Color color)
        {
            for (int i = 0; i < 20 && Contrast(color, DarkBackground) < 4.5; i++)
                color = Mix(color, Color.White, 0.1);
            return color;
        }

        private static Color Mix(Color from, Color to, double amount)
        {
            int M(int a, int b) => (int)Math.Round(a + (b - a) * amount);
            return Color.FromArgb(255, M(from.R, to.R), M(from.G, to.G), M(from.B, to.B));
        }

        private static double Luminance(Color c)
        {
            static double Channel(int v)
            {
                double s = v / 255.0;
                return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
            }
            return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
        }

        private static double Contrast(Color a, Color b)
        {
            double la = Luminance(a), lb = Luminance(b);
            return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
        }

        /// <summary>The Windows accent color (Settings > Personalization > Colors); the highlight color when it cannot be read.</summary>
        private static Color WindowsAccentColor()
        {
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\DWM");
                if (key?.GetValue("AccentColor") is int abgr)
                    return Color.FromArgb(255, abgr & 0xFF, (abgr >> 8) & 0xFF, (abgr >> 16) & 0xFF);
            }
            catch
            {
                // fall through
            }
            return SystemColors.Highlight;
        }
    }
}
