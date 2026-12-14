using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;

namespace WindowsTweaksApp
{
    // Runs the embedded WingetInstaller.ps1 hidden and elevated, and reports its progress lines.
    internal static class WingetInstaller
    {
        private const string ScriptResource = "WingetInstaller.ps1";

        // Returns the working winget version (for example "v1.30.320"), or null when winget does not run.
        internal static string GetInstalledVersion()
        {
            string exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                @"Microsoft\WindowsApps\winget.exe");
            if (!File.Exists(exe)) return null;
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(exe, "--version");
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.CreateNoWindow = true;
                using (Process p = Process.Start(psi))
                {
                    p.ErrorDataReceived += delegate { };
                    p.BeginErrorReadLine();
                    string output = p.StandardOutput.ReadToEnd().Trim();
                    if (!p.WaitForExit(15000)) { try { p.Kill(); } catch { } return null; }
                    if (p.ExitCode != 0 || output.Length == 0) return null;
                    string first = output.Split('\n')[0].Trim();
                    return first.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? first : "v" + first;
                }
            }
            catch
            {
                return null;
            }
        }

        // Blocks until the install finishes. onLine receives (level, message) for each progress line.
        // Returns the installed version on success, or null on failure.
        internal static string Install(Action<string, string> onLine)
        {
            string workDir = Path.Combine(Path.GetTempPath(), "WindowsTweaks-winget-" + Guid.NewGuid().ToString("N"));
            string scriptDir = Path.Combine(Path.GetTempPath(), "WindowsTweaks-winget-script-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(scriptDir);
            string script = Path.Combine(scriptDir, ScriptResource);
            string version = null;
            try
            {
                using (Stream resource = Assembly.GetExecutingAssembly().GetManifestResourceStream(ScriptResource))
                {
                    if (resource == null) throw new InvalidOperationException("The winget installer script is missing from this build.");
                    using (FileStream file = new FileStream(script, FileMode.CreateNew, FileAccess.Write))
                        resource.CopyTo(file);
                }

                ProcessStartInfo psi = new ProcessStartInfo(GetPowerShellPath(),
                    "-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File " +
                    ShortcutIntegration.QuoteArgument(script) + " -WorkDir " + ShortcutIntegration.QuoteArgument(workDir));
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.CreateNoWindow = true;
                psi.WorkingDirectory = scriptDir;

                using (Process p = new Process())
                {
                    p.StartInfo = psi;
                    p.OutputDataReceived += delegate(object sender, DataReceivedEventArgs e)
                    {
                        if (string.IsNullOrEmpty(e.Data)) return;
                        int bar = e.Data.IndexOf('|');
                        string level = bar > 0 ? e.Data.Substring(0, bar) : "INFO";
                        string message = bar > 0 ? e.Data.Substring(bar + 1) : e.Data;
                        if (level == "VERSION") { version = message; return; }
                        onLine(level, message);
                    };
                    p.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e)
                    {
                        if (!string.IsNullOrEmpty(e.Data) && e.Data.Trim().Length > 0) onLine("WARN", e.Data.Trim());
                    };
                    p.Start();
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    p.WaitForExit();
                    if (p.ExitCode != 0) return null;
                }
                return version;
            }
            finally
            {
                TryDeleteDirectory(workDir);
                TryDeleteDirectory(scriptDir);
            }
        }

        private static string GetPowerShellPath()
        {
            string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            // A 32-bit process must use Sysnative to reach the 64-bit Appx cmdlets.
            string system = (!Environment.Is64BitProcess && Environment.Is64BitOperatingSystem) ? "Sysnative" : "System32";
            return Path.Combine(windows, system + @"\WindowsPowerShell\v1.0\powershell.exe");
        }

        private static void TryDeleteDirectory(string path)
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, true); }
            catch { }
        }
    }
}
