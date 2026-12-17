namespace MP3toMP4
{
    internal static class Program
    {
        /// <summary>
        ///  The main entry point for the application.
        /// </summary>
        [STAThread]
        static void Main()
        {
            // To customize application configuration such as set high DPI settings or default font,
            // see https://aka.ms/applicationconfiguration.
            ApplicationConfiguration.Initialize();
            // --safe-appearance / --reset-appearance / Shift held: a way out of an unreadable style
            StyleManager.ReadSwitches();
            if (StyleManager.ResetRequested)
            {
                AppSettings.AppStyle = "System";
                AppSettings.CustomColor = StyleManager.DefaultCustomColor;
            }
            // Light, Dark, Custom or System, before the first window exists
            StyleManager.Apply(AppSettings.AppStyle, AppSettings.CustomColor);
            Application.Run(new Form1());
        }
    }
}