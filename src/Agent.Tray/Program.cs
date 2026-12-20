namespace PaperlessAgent.Tray;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        // The tray UI is implemented in #8; until then the app exits immediately.
    }
}
