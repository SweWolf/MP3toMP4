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
            // Light, Dark or System, before the first window exists
            StyleManager.Apply(AppSettings.AppStyle);
            Application.Run(new Form1());
        }
    }
}