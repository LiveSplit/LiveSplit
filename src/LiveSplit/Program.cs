using LiveSplit.Localization;
using LiveSplit.View;
using System;
using System.IO;
using System.Windows.Forms;

namespace LiveSplit;

internal static class Program
{
    /// <summary>
    /// Der Haupteinstiegspunkt für die Anwendung.
    /// </summary>
    [STAThread]
    private static void Main(string[] args)
    {
        try
        {
            { 
                var wpfWindow = new System.Windows.Window();
                wpfWindow.Show();
                wpfWindow.Hide();
                wpfWindow.Close();
            }

            string executableDirectory = Path.GetDirectoryName(Application.ExecutablePath) ?? string.Empty;
            bool enableDpiAwareness = DpiAwareness.ReadEnabledSetting(Path.Combine(executableDirectory, TimerForm.SETTINGS_PATH));
            DpiAwareness.Initialize(enableDpiAwareness);

            InitializeLocalization();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Environment.CurrentDirectory = executableDirectory;

#if !DEBUG
            Options.FiletypeRegistryHelper.RegisterFileFormatsIfNotAlreadyRegistered();
#endif

            string splitsPath = null;
            string layoutPath = null;

            for (int i = 0; i < args.Length; ++i)
            {
                if (args[i] == "-s")
                {
                    splitsPath = args[++i];
                }
                else if (args[i] == "-l")
                {
                    layoutPath = args[++i];
                }
            }

            Application.Run(new TimerForm(splitsPath: splitsPath, layoutPath: layoutPath));
        }
#if !DEBUG
        catch (Exception e)
        {
            Options.Log.Error(e);
            string message = string.Format(
                UiLocalizer.TranslateKey(LocalizationKeys.CrashReason, "LiveSplit has crashed due to the following reason:\n\n{0}"),
                e.Message);
            MessageBox.Show(message, UiLocalizer.TranslateKey(LocalizationKeys.Error, "Error"), MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
#endif
        finally
        {
        }
    }

    private static void InitializeLocalization()
    {
        try
        {
            UiTextCatalog.Initialize(Path.GetDirectoryName(Application.ExecutablePath) ?? string.Empty);
        }
        catch (Exception e)
        {
            Options.Log.Error(e);
        }
    }
}
