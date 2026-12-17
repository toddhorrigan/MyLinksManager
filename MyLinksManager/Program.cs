// MyLinks Manager startup entry point.
// This file retains the original project namespace to avoid breaking the
// existing Visual Studio project or its references to the MainForm class.
namespace MyNewLinksEditor;

/// <summary>Starts the Windows Forms user interface.</summary>
internal static class Program
{
    // Windows Forms uses a single-threaded apartment for UI components.
    [STAThread]
    static void Main()
    {
        // Configure Windows Forms defaults (for example application scaling).
        ApplicationConfiguration.Initialize();

        // Open the main editor and keep processing UI events until it closes.
        Application.Run(new MainForm());
    }
}
