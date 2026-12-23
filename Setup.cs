// Installer and uninstaller for Screen Noodle. ScreenNoodle.exe is embedded inside.
// Installs for the current user only, so no administrator rights are needed.
using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Screen Noodle Setup")]
[assembly: AssemblyProduct("Screen Noodle")]
[assembly: AssemblyVersion("1.2.0.0")]

namespace ScreenNoodleSetup
{
    static class Installer
    {
        const string AppName = "Screen Noodle";

        static readonly string LocalPrograms = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs");
        public static string InstallDir = Path.Combine(LocalPrograms, AppName);
        public static string StartMenuDir = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
        public static string DesktopDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        public static string PicturesDir = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        public static string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        public static string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\ScreenNoodle";
        public static string ProcessName = "ScreenNoodle";

        // The app was first called ScreenDraw. That version is replaced, so two copies don't fight over F8.
        public static string OldName = "ScreenDraw";
        public static string OldInstallDir = Path.Combine(LocalPrograms, "ScreenDraw");
        public static string OldUninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\ScreenDraw";

        static string AppPath { get { return Path.Combine(InstallDir, "ScreenNoodle.exe"); } }
        static string UninstallerPath { get { return Path.Combine(InstallDir, "Uninstall.exe"); } }
        static string StartMenuLink { get { return Path.Combine(StartMenuDir, AppName + ".lnk"); } }
        static string DesktopLink { get { return Path.Combine(DesktopDir, AppName + ".lnk"); } }
        static string OldPathEnd { get { return @"\" + OldName + @"\" + OldName + ".exe"; } }

        // ---- Closing a running copy ----

        static Process[] Running()
        {
            int session = Process.GetCurrentProcess().SessionId;
            return Process.GetProcessesByName(ProcessName)
                .Concat(Process.GetProcessesByName(OldName).Where(IsOurOldVersion))
                .Where(p => p.SessionId == session).ToArray();
        }

        // Someone else's program could be called ScreenDraw too. Ours always ran from a
        // ScreenDraw folder inside the user's own files.
        static bool IsOurOldVersion(Process p)
        {
            try
            {
                string path = p.MainModule.FileName;
                return path.EndsWith(OldPathEnd, StringComparison.OrdinalIgnoreCase)
                    && path.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception)
            {
                return false; // just closed, or not ours to look at
            }
        }

        public static bool IsRunning { get { return Running().Length > 0; } }

        static void CloseApp()
        {
            if (!IsRunning) return;
            bool asked = false;
            foreach (string name in new[] { ProcessName, OldName })
            {
                EventWaitHandle quit;
                if (!EventWaitHandle.TryOpenExisting(name + ".Quit", out quit)) continue;
                using (quit) quit.Set();
                asked = true;
            }
            if (asked) foreach (Process p in Running()) p.WaitForExit(4000);
            // The first versions don't know the quit signal.
            foreach (Process p in Running())
            {
                p.Kill();
                p.WaitForExit(4000);
            }
        }

        // ---- Install ----

        public static void Install(bool desktop, bool startup)
        {
            CloseApp();
            RemoveOldVersion();
            Directory.CreateDirectory(InstallDir);
            using (Stream app = Assembly.GetExecutingAssembly().GetManifestResourceStream("ScreenNoodle.exe"))
            using (FileStream file = File.Create(AppPath))
                app.CopyTo(file);
            string self = Assembly.GetExecutingAssembly().Location;
            if (!string.Equals(self, UninstallerPath, StringComparison.OrdinalIgnoreCase)) File.Copy(self, UninstallerPath, true);

            CreateShortcut(StartMenuLink);
            if (desktop) CreateShortcut(DesktopLink);
            else File.Delete(DesktopLink);

            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (startup) key.SetValue("ScreenNoodle", "\"" + AppPath + "\" --background");
                else key.DeleteValue("ScreenNoodle", false);
            }
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(UninstallKey))
            {
                key.SetValue("DisplayName", AppName);
                key.SetValue("DisplayVersion", Assembly.GetExecutingAssembly().GetName().Version.ToString(3));
                key.SetValue("DisplayIcon", AppPath);
                key.SetValue("InstallLocation", InstallDir);
                key.SetValue("UninstallString", "\"" + UninstallerPath + "\" /uninstall");
                key.SetValue("EstimatedSize", (int)((new FileInfo(AppPath).Length + new FileInfo(UninstallerPath).Length) / 1024), RegistryValueKind.DWord);
                key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            }
        }

        static void CreateShortcut(string link)
        {
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
            dynamic shortcut = shell.CreateShortcut(link);
            shortcut.TargetPath = AppPath;
            shortcut.WorkingDirectory = InstallDir;
            shortcut.Description = "Draw on your screen (F8)";
            shortcut.Save();
        }

        public static void Launch() { Process.Start(AppPath); }

        // ---- Replacing ScreenDraw ----

        static void RemoveOldVersion()
        {
            RemoveStartup(OldName, OldPathEnd);
            if (Directory.Exists(OldInstallDir))
            {
                File.Delete(Path.Combine(StartMenuDir, OldName + ".lnk"));
                File.Delete(Path.Combine(DesktopDir, OldName + ".lnk"));
                File.Delete(Path.Combine(OldInstallDir, OldName + ".exe"));
                File.Delete(Path.Combine(OldInstallDir, "Uninstall.exe"));
                DeleteIfEmpty(OldInstallDir);
                Registry.CurrentUser.DeleteSubKeyTree(OldUninstallKey, false);
            }
            try
            {
                MovePictures(Path.Combine(PicturesDir, OldName), Path.Combine(PicturesDir, AppName));
            }
            catch (IOException) { } // a picture is open somewhere: it stays in the old folder
            catch (UnauthorizedAccessException) { }
        }

        static void MovePictures(string from, string to)
        {
            if (!Directory.Exists(from)) return;
            if (!Directory.Exists(to))
            {
                Directory.Move(from, to);
                return;
            }
            foreach (string file in Directory.GetFiles(from))
            {
                string target = Path.Combine(to, Path.GetFileName(file));
                if (!File.Exists(target)) File.Move(file, target);
            }
            DeleteIfEmpty(from);
        }

        static void DeleteIfEmpty(string folder)
        {
            if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
        }

        // Leaves the entry alone if it starts something from another folder.
        static void RemoveStartup(string name, string path)
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKey, true))
            {
                string command = key == null ? null : key.GetValue(name) as string;
                if (command != null && command.IndexOf(path, StringComparison.OrdinalIgnoreCase) >= 0) key.DeleteValue(name);
            }
        }

        // ---- Uninstall ----

        public static void Uninstall()
        {
            CloseApp();
            File.Delete(StartMenuLink);
            File.Delete(DesktopLink);
            RemoveStartup("ScreenNoodle", AppPath);
            File.Delete(AppPath);
            Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false);
            // A program can't delete itself while running, so cmd does it a moment later.
            // rmdir only removes the folder if it is empty.
            Process.Start(new ProcessStartInfo("cmd.exe",
                "/d /c \"ping -n 3 127.0.0.1 >nul & del \"" + UninstallerPath + "\" & rmdir \"" + InstallDir + "\"\"")
            {
                CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = Path.GetTempPath()
            });
        }
    }

    class SetupForm : Form
    {
        readonly CheckBox desktop = new CheckBox { Text = "Add a desktop shortcut", Checked = true, AutoSize = true };
        readonly CheckBox startup = new CheckBox { Text = "Start with Windows (waits hidden until you press F8)", Checked = true, AutoSize = true };
        readonly CheckBox launch = new CheckBox { Text = "Open Screen Noodle when done", Checked = true, AutoSize = true };
        readonly Button install = new Button { Text = "Install", AutoSize = true, MinimumSize = new Size(100, 32) };

        public SetupForm()
        {
            Text = "Screen Noodle Setup";
            Font = new Font("Segoe UI", 10);
            AutoScaleMode = AutoScaleMode.Dpi;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Icon = Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location);

            FlowLayoutPanel title = Stack(FlowDirection.TopDown);
            title.Controls.Add(new Label { Text = "Install Screen Noodle", Font = new Font("Segoe UI Semibold", 15), AutoSize = true, Margin = new Padding(0, 4, 0, 2) });
            title.Controls.Add(new Label { Text = "Draw, write and place pictures on top of anything on your screen.", AutoSize = true, Margin = new Padding(3, 0, 3, 0) });
            FlowLayoutPanel header = Stack(FlowDirection.LeftToRight);
            header.Margin = new Padding(0, 0, 0, 14);
            header.Controls.Add(new PictureBox { Image = Logo(64), SizeMode = PictureBoxSizeMode.AutoSize, Margin = new Padding(0, 0, 12, 0) });
            header.Controls.Add(title);

            FlowLayoutPanel panel = Stack(FlowDirection.TopDown);
            panel.Padding = new Padding(20);
            panel.Controls.Add(header);
            panel.Controls.Add(desktop);
            panel.Controls.Add(startup);
            panel.Controls.Add(launch);
            install.Margin = new Padding(3, 16, 3, 0);
            install.Click += delegate { Run(); };
            panel.Controls.Add(install);
            Controls.Add(panel);
            AcceptButton = install;
        }

        static FlowLayoutPanel Stack(FlowDirection direction)
        {
            return new FlowLayoutPanel { FlowDirection = direction, WrapContents = false, AutoSize = true, Margin = Padding.Empty };
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr LoadImage(IntPtr module, IntPtr name, uint type, int width, int height, uint flags);

        // The logo built into this exe, sized for the screen's scaling.
        static Image Logo(int size)
        {
            Bitmap result;
            using (Graphics screen = Graphics.FromHwnd(IntPtr.Zero)) size = (int)(size * screen.DpiX / 96);
            result = new Bitmap(size, size);
            IntPtr handle = LoadImage(Marshal.GetHINSTANCE(typeof(SetupForm).Module), new IntPtr(32512), 1, 256, 256, 0);
            if (handle == IntPtr.Zero) return result;
            using (Icon icon = Icon.FromHandle(handle))
            using (Bitmap full = icon.ToBitmap())
            using (Graphics g = Graphics.FromImage(result))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(full, 0, 0, size, size);
            }
            return result;
        }

        void Run()
        {
            if (Installer.IsRunning && MessageBox.Show(this, "Screen Noodle (or ScreenDraw, its old name) is open and needs to close first. Drawings on your screen will be lost.\n\nContinue?",
                Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;
            install.Enabled = false;
            try
            {
                Installer.Install(desktop.Checked, startup.Checked);
                if (launch.Checked) Installer.Launch();
                MessageBox.Show(this, launch.Checked
                    ? "Screen Noodle is installed. Press F8 any time to turn it on or off."
                    : "Screen Noodle is installed. Open it from the Start menu, then press F8 to turn it on or off.", Text);
                Close();
            }
            catch (Exception e)
            {
                MessageBox.Show(this, "Screen Noodle couldn't be installed.\n\n" + e.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
                install.Enabled = true;
            }
        }
    }

    static class Program
    {
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

        [STAThread]
        static void Main(string[] args)
        {
            SetProcessDPIAware();
            Application.EnableVisualStyles();
            if (!args.Contains("/uninstall"))
            {
                Application.Run(new SetupForm());
                return;
            }
            if (MessageBox.Show("Remove Screen Noodle from this computer?\n\nPictures you saved in Pictures\\Screen Noodle are kept.",
                "Screen Noodle", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            try
            {
                Installer.Uninstall();
                MessageBox.Show("Screen Noodle was removed.", "Screen Noodle");
            }
            catch (Exception e)
            {
                MessageBox.Show("Screen Noodle couldn't be removed completely.\n\n" + e.Message, "Screen Noodle", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }
}
