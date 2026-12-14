using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;

namespace WindowsTweaksApp
{
    // Writes the embedded MsiDriverInstaller.bat next to the extracted MSI drivers and runs it
    // in a visible console. WindowsTweaks is elevated, so the batch inherits Administrator rights.
    internal static class MsiDriverInstaller
    {
        private const string ScriptResource = "MsiDriverInstaller.bat";

        private static readonly string[] FolderPatterns =
        {
            "Chipset-*", "MEI_*", "SerialIO_*", "Install_PCIE_*", "win64_*", "intel(r)_dtt_*",
            "9244_UAD_*", "PHWFW*", "PHBTW*", "Intel_SST_ADL_*", "gna_*", "IntelMvaExtensionInf_*"
        };

        // Returns the driver package folders the batch knows how to install.
        internal static List<string> FindDriverPackages(string folder)
        {
            List<string> found = new List<string>();
            foreach (string pattern in FolderPatterns)
            {
                try
                {
                    foreach (string dir in Directory.GetDirectories(folder, pattern))
                        found.Add(Path.GetFileName(dir));
                }
                catch { }
            }
            return found;
        }

        // Blocks until the console window closes and returns its exit code.
        internal static int Run(string folder)
        {
            string script = WriteScript(folder);
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(
                    Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                    "/c \"\"" + script + "\" \"" + folder.TrimEnd('\\') + "\"\"");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = false;
                psi.WorkingDirectory = folder;
                using (Process p = Process.Start(psi))
                {
                    p.WaitForExit();
                    return p.ExitCode;
                }
            }
            finally
            {
                try { File.Delete(script); } catch { }
            }
        }

        // Prefers a temporary .bat inside the drivers folder; falls back to %TEMP% when it is read-only.
        private static string WriteScript(string folder)
        {
            string text;
            using (Stream resource = Assembly.GetExecutingAssembly().GetManifestResourceStream(ScriptResource))
            {
                if (resource == null) throw new InvalidOperationException("The MSI driver script is missing from this build.");
                using (StreamReader reader = new StreamReader(resource))
                    text = reader.ReadToEnd();
            }
            text = text.Replace("\r\n", "\n").Replace("\n", "\r\n");
            string name = "WindowsTweaks-MsiDrivers-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".bat";
            Encoding ascii = new UTF8Encoding(false);

            string inFolder = Path.Combine(folder, name);
            try
            {
                File.WriteAllText(inFolder, text, ascii);
                return inFolder;
            }
            catch (UnauthorizedAccessException) { }
            catch (IOException) { }

            string inTemp = Path.Combine(Path.GetTempPath(), name);
            File.WriteAllText(inTemp, text, ascii);
            return inTemp;
        }
    }
}
