namespace MP3toMP4
{
    /// <summary>
    /// The style (color scheme) of the app: "System" (follows Windows), "Light" or "Dark".
    /// Uses the built-in dark mode of WinForms in .NET 10 (<c>Application.SetColorMode</c>),
    /// which themes the standard controls. The few things the app paints or colors itself
    /// (progress bar, About window, grid, links) ask <see cref="IsDark"/>.
    ///
    /// The style is applied once, at start-up: WinForms themes a control when its window is
    /// created, and switching a window that is already open leaves it half-themed (tried
    /// 2026-12-16). So a changed style is used from the next start.
    ///
    /// Same idea as FileInfoViewer's SettingsService.ApplyStyle. Self-contained: to copy it to
    /// another app, change the namespace and call <c>StyleManager.Apply(...)</c> in Program.Main
    /// right after <c>ApplicationConfiguration.Initialize()</c>.
    ///
    /// History:
    ///   2026-12-16  First version in MP3toMP4 (System / Light / Dark; Cyber Cyan and Custom are not done).
    /// </summary>
    internal static class StyleManager
    {
        /// <summary>True while the dark colors are in use (Dark, or System with Windows in dark mode).</summary>
        public static bool IsDark
        {
            get
            {
#pragma warning disable WFO5001 // dark mode is experimental in .NET 10
                return Application.IsDarkModeEnabled;
#pragma warning restore WFO5001
            }
        }

        /// <summary>Applies a style. Call it before the first window is created.</summary>
        public static void Apply(string style)
        {
#pragma warning disable WFO5001
            Application.SetColorMode(style switch
            {
                "Dark" => SystemColorMode.Dark,
                "Light" => SystemColorMode.Classic,
                _ => SystemColorMode.System,
            });
#pragma warning restore WFO5001
        }
    }
}
