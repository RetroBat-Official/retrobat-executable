using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace RetroBat
{
    class Program
    {
        private static Mutex _singleInstanceMutex;

        [STAThread]
        static void Main(string[] args)
        {
            // Refuse to start a second black splash / intro video sequence while a
            // previous RetroBat.exe instance is still starting up
            _singleInstanceMutex = new Mutex(true, "RetroBat_SingleInstance_Mutex", out bool isNewInstance);
            if (!isNewInstance)
            {
                // With DisableWindowsInterface enabled, RetroBat.exe now lives for the whole session,
                // so this branch is reached whenever the user starts RetroBat again while it is
                // already running. Tell them instead of exiting silently.
                SimpleLogger.Instance.Warning("Another instance of RetroBat.exe is already running, exiting this one.");
                MessageBox.Show(
                "RetroBat is already running.",
                "RetroBat",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information
                );
                return;
            }

            var esProcess = Process.GetProcessesByName("emulationstation").FirstOrDefault();
            if (esProcess != null)
            {
                SimpleLogger.Instance.Warning("EmulationStation already running");
                DialogResult result = MessageBox.Show(
                "RetroBat already running! Do you want to continue?",
                "Warning",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning
                );

                if (result == DialogResult.No)
                {
                    // Quit the program
                    return;
                }
            }

            bool isExternalLauncher = args.Contains("--external-launcher", StringComparer.OrdinalIgnoreCase);

            string appFolder = AppDomain.CurrentDomain.BaseDirectory;
            Directory.SetCurrentDirectory(appFolder);

            File.WriteAllText(Path.Combine(appFolder, "RetroBat.log"), string.Empty); // Clear log file at startup
            SimpleLogger.Instance.Info("--------------------------------------------------------------");

            string actualPath = Process.GetCurrentProcess().MainModule.FileName;
            string actual = Path.GetFileName(actualPath).Trim().Normalize(NormalizationForm.FormC);

            SimpleLogger.Instance.Info("Actual executable name: " + actual);

            if (!actual.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !string.Equals(actual, "RetroBat.exe", StringComparison.OrdinalIgnoreCase))
            {
                MessageBox.Show("Executable name has been changed!", "Warning", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }

            SimpleLogger.Instance.Info("[Startup] RetroBat.exe");

            CultureInfo windowsCulture = CultureInfo.CurrentUICulture;
            SimpleLogger.Instance.Info("Current culture: " + windowsCulture.ToString());

            string esPath = Path.Combine(appFolder, "emulationstation");

            // Ini file check and creation
            SimpleLogger.Instance.Info("Check ini file");
            string iniPath = Path.Combine(appFolder, "retrobat.ini");
            if (!File.Exists(iniPath))
            {
                SimpleLogger.Instance.Info("ini file does not exist yet, creating default file.");
                string iniDefault = IniFile.GetDefaultIniContent();
                try
                {
                    File.WriteAllText(iniPath, iniDefault);
                    SimpleLogger.Instance.Info("ini file written to " + iniPath);
                }
                catch { SimpleLogger.Instance.Warning("Impossible to create ini file."); }
            }

            // Check existence of required files
            StartupFileChecker.EnsureRequiredFilesExist(appFolder, esPath);

            // Write path to registry
            RegistryTools.SetRegistryKey(appFolder);

            // Get values from ini file
            RetroBatConfig config = RetroBatConfigLoader.Load(iniPath);

            // Launch companion apps as early as possible, in parallel with the rest of the startup sequence
            EmulationStationLauncher.RunExternalApps(config.AppLaunchers);

            // Get emulationstation.exe path
            string emulationStationExe = Path.Combine(esPath, "emulationstation.exe");

            if (!File.Exists(emulationStationExe))
            {
                SimpleLogger.Instance.Error("Emulationstation executable not found in: " + emulationStationExe);
                return;
            }
            SimpleLogger.Instance.Info("EmulationStation.exe found.");

            // DPI Awareness
            DpiAwarenessManager.ApplyOverridesIfNeeded(appFolder);

            // Reset es_settings (before writing the language and renderer in it)
            if (config.ResetConfigMode)
                EmulationStationSettings.ResetToDefaults(appFolder);

            // Language
            if (config.LanguageDetection)
                EmulationStationSettings.WriteLanguage(esPath, windowsCulture);

            // Set old OpenGL
            EmulationStationSettings.SetGLVersion(esPath, config.OpenGL2_1);

            // Set theme to random if enabled
            EmulationStationSettings.SetRandomTheme(esPath, config.RandomTheme);

            // Set RetroBat to start at startup
            AutostartManager.CleanupLegacyShortcut();
            AutostartManager.Apply(config.Autostart, appFolder, "RetroBat.exe");

            // Run splash video if enabled
            var screens = Screen.AllScreens;
            Screen targetScreen = Screen.PrimaryScreen;

            if (config.MonitorIndex > 0 && config.MonitorIndex < screens.Length)
            {
                targetScreen = screens[config.MonitorIndex];
                SimpleLogger.Instance.Info($"Using monitor index {config.MonitorIndex} ({targetScreen.DeviceName}).");
            }
            else
            {
                SimpleLogger.Instance.Info("Monitor index out of range or 0, using primary screen.");
            }

            bool canRunIntro = SplashVideo.CanRunIntroVideo(config, esPath);

            Process esInstance = null;

            try
            {
                if (canRunIntro)
                {
                    SplashVideo.ShowBlackSplash(targetScreen);
                    var splashStart = DateTime.UtcNow;

                    var videoDone = SplashVideo.RunIntroVideo(config, esPath, targetScreen, isExternalLauncher);

                    // Wait depending on mode
                    if (config.WaitForVideoEnd)
                    {
                        videoDone.WaitOne();
                    }
                    else if (config.VideoDelay > 0)
                    {
                        videoDone.WaitOne(config.VideoDelay);
                    }

                    // Ensure total splash duration >= VideoDelay
                    int elapsed = (int)(DateTime.UtcNow - splashStart).TotalMilliseconds;
                    int remaining = config.VideoDelay - elapsed;

                    if (remaining > 0)
                    {
                        Thread.Sleep(remaining);
                    }
                }

                // Arguments
                SimpleLogger.Instance.Info("Setting up arguments to run EmulationStation.");
                string elargs = EmulationStationLauncher.BuildArguments(config, esPath, screens);

                // Run the Wiimote gun tool if enabled (1 = WiimoteGun, 2 = Wiimote4Guns)
                if (config.WiimoteGun == 1)
                    EmulationStationLauncher.RunWiimoteGun(esPath);
                else if (config.WiimoteGun == 2)
                    EmulationStationLauncher.RunWiimote4Guns(appFolder);

                // Run EmulationStation
                SimpleLogger.Instance.Info("Preparing to run emulationstation.");

                var start = new ProcessStartInfo()
                {
                    FileName = emulationStationExe,
                    WorkingDirectory = esPath,
                    Arguments = elargs,
                    UseShellExecute = false
                };

                TimeSpan uptime = TimeSpan.FromMilliseconds(Environment.TickCount);
                if (config.Autostart != 0 && uptime.TotalSeconds < 10 && config.AutoStartDelay > 0)
                {
                    SimpleLogger.Instance.Info("RetroBat set to run at startup, adding a delay.");
                    int delay = config.AutoStartDelay;
                    Thread.Sleep(delay);
                }

                esInstance = EmulationStationLauncher.LaunchAndFocus(start, config, isExternalLauncher);
                if (esInstance == null)
                    return;
            }

            finally
            {
                SplashVideo.CloseBlackSplash();
            }

            // Windows interface handling. Applied only now, once the frontend is up and has been
            // given the focus: closing the shell earlier would steal that focus back.
            // When the setting is 0 (default), RetroBat.exe quits right away as it always did.
            if (config.DisableWindowsInterface > 0)
            {
                try
                {
                    WindowsInterfaceManager.Apply(appFolder, config.DisableWindowsInterface);

                    SimpleLogger.Instance.Info("Waiting for EmulationStation to exit before restoring Windows.");

                    // Mode 3 (arcade cabinet): Windows keys and exit shortcuts blocked until the frontend exits
                    if (config.DisableWindowsInterface >= 3)
                        KioskKeyboardLock.RunUntilExit(esInstance);
                    else
                        esInstance.WaitForExit();
                }
                finally
                {
                    WindowsInterfaceManager.Restore(appFolder);
                }
            }

            SimpleLogger.Instance.Info("All is good, enjoy, quitting RetroBat launcher.");
        }
    }
}
