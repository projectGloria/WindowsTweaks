using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

namespace WindowsTweaksApp
{
    // One entry of a preset: a WPFTweaks* registry/PowerShell tweak or a WPFAppx* package removal.
    internal sealed class PresetItem
    {
        public string Id;
        public string Title;
        public string Detail;
        public string Group;
        public Action Apply;     // null when this build has no native equivalent
    }

    internal sealed class PresetReviewResult
    {
        public int Applied;
        public int Failed;
        public int Skipped;
    }

    // Reads preset.json (app folder first, then the copy embedded in the EXE) and turns its IDs into native actions.
    internal static class PresetEngine
    {
        private const string PresetFile = "preset.json";
        private const string AppxDefaultKey = "AppxDefault";
        private const string TweakPrefix = "WPFTweaks";
        private const string AppxPrefix = "WPFAppx";

        public static string SourceDescription = PresetFile;

        // ---------- Loading ----------

        private static Dictionary<string, List<string>> Load()
        {
            string json = null;
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, PresetFile);
            if (File.Exists(path))
            {
                json = File.ReadAllText(path, Encoding.UTF8);
                SourceDescription = path;
            }
            else
            {
                using (Stream resource = Assembly.GetExecutingAssembly().GetManifestResourceStream(PresetFile))
                {
                    if (resource == null) throw new FileNotFoundException("preset.json was not found next to WindowsTweaks.exe.");
                    using (StreamReader reader = new StreamReader(resource, Encoding.UTF8))
                        json = reader.ReadToEnd();
                }
                SourceDescription = "the built-in preset.json";
            }

            Dictionary<string, object> raw;
            try
            {
                raw = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
            }
            catch (Exception ex)
            {
                throw new InvalidDataException("preset.json is not valid JSON: " + ex.Message);
            }

            Dictionary<string, List<string>> presets = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            if (raw == null) return presets;
            foreach (KeyValuePair<string, object> pair in raw)
            {
                List<string> ids = new List<string>();
                IEnumerable values = pair.Value as IEnumerable;
                if (values != null && !(pair.Value is string))
                {
                    foreach (object v in values)
                    {
                        string id = Convert.ToString(v);
                        if (!string.IsNullOrWhiteSpace(id)) ids.Add(id.Trim());
                    }
                }
                presets[pair.Key] = ids;
            }
            return presets;
        }

        // The chosen profile plus AppxDefault, without duplicates, with the restore point first.
        public static List<string> BuildSelection(string profile)
        {
            Dictionary<string, List<string>> presets = Load();
            List<string> chosen;
            if (!presets.TryGetValue(profile, out chosen))
                throw new KeyNotFoundException("preset.json has no \"" + profile + "\" preset.");

            List<string> combined = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            List<string> appx;
            presets.TryGetValue(AppxDefaultKey, out appx);
            foreach (string id in chosen) if (seen.Add(id)) combined.Add(id);
            if (appx != null) foreach (string id in appx) if (seen.Add(id)) combined.Add(id);

            int rp = combined.FindIndex(delegate(string id) { return string.Equals(id, TweakPrefix + "RestorePoint", StringComparison.OrdinalIgnoreCase); });
            if (rp > 0)
            {
                string id = combined[rp];
                combined.RemoveAt(rp);
                combined.Insert(0, id);
            }
            return combined;
        }

        // ---------- Mapping IDs to names and actions ----------

        public static PresetItem Describe(string id)
        {
            PresetItem item = new PresetItem();
            item.Id = id;
            if (id.StartsWith(AppxPrefix, StringComparison.OrdinalIgnoreCase))
            {
                string stripped = id.Substring(AppxPrefix.Length);
                string package = stripped.Replace('_', '.');
                item.Title = "Uninstall " + AppxFriendlyName(stripped);
                item.Detail = "Removes the " + package + " app for all users and from the Windows image.";
                item.Group = "Apps to remove";
                item.Apply = delegate { RemoveAppx(package); };
                return item;
            }

            string key = id.StartsWith(TweakPrefix, StringComparison.OrdinalIgnoreCase) ? id.Substring(TweakPrefix.Length) : id;
            item.Group = "Tweaks";
            switch (key.ToLowerInvariant())
            {
                case "restorepoint":
                    item.Group = "Safety";
                    item.Title = "Create a System Restore Point";
                    item.Detail = "Turns on System Restore and saves a \"Preset Applied\" restore point before anything else runs.";
                    item.Apply = RestorePoint;
                    break;
                case "telemetry":
                    item.Title = "Disable Telemetry & Tracking";
                    item.Detail = "AllowTelemetry = 0, advertising ID off, diagnostics service and telemetry tasks disabled.";
                    item.Apply = Telemetry;
                    break;
                case "consumerfeatures":
                    item.Title = "Disable Consumer Features";
                    item.Detail = "Stops Windows from installing suggested and sponsored apps (DisableWindowsConsumerFeatures = 1).";
                    item.Apply = ConsumerFeatures;
                    break;
                case "activity":
                    item.Title = "Disable Activity History";
                    item.Detail = "EnableActivityFeed, PublishUserActivities and UploadUserActivities = 0.";
                    item.Apply = Activity;
                    break;
                case "disableexplorerautodiscovery":
                    item.Title = "Disable Explorer Folder Type Auto-Discovery";
                    item.Detail = "Clears saved folder views and treats every folder as General items, so large folders open faster.";
                    item.Apply = ExplorerAutoDiscovery;
                    break;
                case "wpbt":
                    item.Title = "Disable Windows Platform Binary Table (WPBT)";
                    item.Detail = "Stops firmware from making Windows run vendor programs at boot (DisableWpbtExecution = 1).";
                    item.Apply = Wpbt;
                    break;
                case "location":
                    item.Title = "Disable Location Tracking";
                    item.Detail = "Denies location access, turns off the geolocation service and offline map updates.";
                    item.Apply = Location;
                    break;
                case "services":
                    item.Title = "Set Non-Essential Services to Manual";
                    item.Detail = "Xbox, Maps, Retail Demo, Fax, error reporting and similar services start only when needed.";
                    item.Apply = Services;
                    break;
                case "deliveryoptimization":
                    item.Title = "Disable Delivery Optimization";
                    item.Detail = "Stops sharing Windows Update downloads with other PCs (DODownloadMode = 0).";
                    item.Apply = DeliveryOptimization;
                    break;
                case "diskcleanup":
                    item.Title = "Run Disk Cleanup";
                    item.Detail = "Runs Disk Cleanup on every category and cleans up superseded Windows components. Can take several minutes.";
                    item.Apply = DiskCleanup;
                    break;
                case "deletetempfiles":
                    item.Title = "Delete Temporary Files";
                    item.Detail = "Empties your Temp folder and C:\\Windows\\Temp. Files in use are left alone.";
                    item.Apply = DeleteTempFiles;
                    break;
                case "endtaskontaskbar":
                    item.Title = "Enable End Task on the Taskbar";
                    item.Detail = "Adds End task to the taskbar right-click menu (TaskbarEndTask = 1).";
                    item.Apply = EndTaskOnTaskbar;
                    break;
                case "disablestoresearch":
                    item.Title = "Disable Microsoft Store Results in Search";
                    item.Detail = "Blocks the Store's search database so Start search stops suggesting Store apps.";
                    item.Apply = DisableStoreSearch;
                    break;
                case "widget":
                    item.Title = "Remove Widgets";
                    item.Detail = "Turns off Widgets by policy and hides the taskbar Widgets button.";
                    item.Apply = Widgets;
                    break;
                case "removeonedrive":
                    item.Title = "Uninstall OneDrive";
                    item.Detail = "Closes and uninstalls OneDrive and blocks it from coming back. Your files in the OneDrive folder are kept.";
                    item.Apply = RemoveOneDrive;
                    break;
                case "windowsai":
                    item.Title = "Disable Copilot, Recall & Windows AI Features";
                    item.Detail = "Policies that turn off Copilot, Recall snapshots and the AI features in Paint, Notepad and Edge.";
                    item.Apply = WindowsAi;
                    break;
                case "rightclickmenu":
                    item.Title = "Restore the Classic Right-Click Menu";
                    item.Detail = "Brings back the full Windows 10 style context menu without Show more options.";
                    item.Apply = TweakEngine.ApplyContextMenu;
                    break;
                case "revertstartmenu":
                    item.Title = "Revert to the Classic Start Menu";
                    item.Detail = "Needs ViVeTool feature flags, which have no registry equivalent. Skipped.";
                    item.Apply = null;
                    break;
                default:
                    item.Title = Humanize(key);
                    item.Detail = "WindowsTweaks has no native equivalent for " + id + " yet. Skipped.";
                    item.Apply = null;
                    break;
            }
            return item;
        }

        private static string AppxFriendlyName(string stripped)
        {
            string name = stripped;
            int underscore = name.IndexOf('_');
            if (underscore >= 0) name = name.Substring(underscore + 1);
            switch (name.ToLowerInvariant())
            {
                case "windowsfeedbackhub": return "Feedback Hub";
                case "gethelp": return "Get Help";
                case "microsoftofficehub": return "Microsoft 365 (Office) Hub";
                case "windowscalculator": return "Calculator";
                case "clipchamp": return "Clipchamp Video Editor";
                case "windowsalarms": return "Clock (Alarms & Timers)";
                case "quickassist": return "Quick Assist";
                case "windowssoundrecorder": return "Sound Recorder";
                case "microsoftstickynotes": return "Sticky Notes";
                case "todos": return "Microsoft To Do";
                case "microsoftsolitairecollection": return "Microsoft Solitaire Collection";
                case "powerautomatedesktop": return "Power Automate";
                case "windowsdevhome": return "Dev Home";
                case "bingweather": return "Weather";
                case "startexperiencesapp": return "Start Experiences App";
                case "bingnews": return "Microsoft News";
                case "copilot": return "Microsoft Copilot";
                case "bingsearch": return "Bing Search";
                case "windowsmaps": return "Maps";
                case "zunemusic": return "Media Player";
                case "zunevideo": return "Movies & TV";
                case "xboxapp": case "gamingapp": return "Xbox";
                case "yourphone": return "Phone Link";
                case "outlookforwindows": return "Outlook (new)";
                case "windowscommunicationsapps": return "Mail and Calendar";
                case "people": return "People";
                case "skypeapp": return "Skype";
                case "getstarted": return "Tips";
            }
            string human = Humanize(name);
            if (human.StartsWith("Windows ", StringComparison.Ordinal) && human.Length > 8) human = human.Substring(8);
            if (human.StartsWith("Microsoft ", StringComparison.Ordinal)) return human;
            return human;
        }

        private static string Humanize(string text)
        {
            string spaced = Regex.Replace(text.Replace('_', ' '), "(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])", " ");
            return spaced.Trim();
        }

        // ---------- Tweaks ----------

        private static void RestorePoint()
        {
            // Windows skips a restore point if one was made in the last 24 hours unless this is 0.
            SetDword(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore", "SystemRestorePointCreationFrequency", 0);
            TweakEngine.CreateRestorePoint("Preset Applied");
        }

        private static void Telemetry()
        {
            SetDword(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\DataCollection", "AllowTelemetry", 0);
            SetDword(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection", "AllowTelemetry", 0);
            SetDword(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\AdvertisingInfo", "DisabledByGroupPolicy", 1);
            SetDword(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo", "Enabled", 0);
            SetDword(RegistryHive.CurrentUser, @"Software\Microsoft\Siuf\Rules", "NumberOfSIUFInPeriod", 0);
            SetDword(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Privacy", "TailoredExperiencesWithDiagnosticDataEnabled", 0);
            SetDword(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\Windows Error Reporting", "Disabled", 1);
            SetServiceStart("DiagTrack", 4, false);
            SetServiceStart("dmwappushservice", 3, true);
            string[] tasks =
            {
                @"\Microsoft\Windows\Application Experience\Microsoft Compatibility Appraiser",
                @"\Microsoft\Windows\Application Experience\ProgramDataUpdater",
                @"\Microsoft\Windows\Autochk\Proxy",
                @"\Microsoft\Windows\Customer Experience Improvement Program\Consolidator",
                @"\Microsoft\Windows\Customer Experience Improvement Program\UsbCeip",
                @"\Microsoft\Windows\DiskDiagnostic\Microsoft-Windows-DiskDiagnosticDataCollector",
                @"\Microsoft\Windows\Feedback\Siuf\DmClient",
                @"\Microsoft\Windows\Feedback\Siuf\DmClientOnScenarioDownload",
                @"\Microsoft\Windows\Windows Error Reporting\QueueReporting"
            };
            foreach (string task in tasks)
            {
                try { RunHidden("schtasks.exe", "/Change /TN \"" + task + "\" /Disable", 30000); } catch { }
            }
        }

        private static void ConsumerFeatures()
        {
            SetDword(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\CloudContent", "DisableWindowsConsumerFeatures", 1);
        }

        private static void Activity()
        {
            const string key = @"SOFTWARE\Policies\Microsoft\Windows\System";
            SetDword(RegistryHive.LocalMachine, key, "EnableActivityFeed", 0);
            SetDword(RegistryHive.LocalMachine, key, "PublishUserActivities", 0);
            SetDword(RegistryHive.LocalMachine, key, "UploadUserActivities", 0);
        }

        private static void ExplorerAutoDiscovery()
        {
            const string shell = @"Software\Classes\Local Settings\Software\Microsoft\Windows\Shell";
            using (RegistryKey hkcu = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64))
            {
                try { hkcu.DeleteSubKeyTree(shell + @"\Bags", false); } catch { }
                try { hkcu.DeleteSubKeyTree(shell + @"\BagMRU", false); } catch { }
            }
            SetString(RegistryHive.CurrentUser, shell + @"\Bags\AllFolders\Shell", "FolderType", "NotSpecified");
        }

        private static void Wpbt()
        {
            SetDword(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Session Manager", "DisableWpbtExecution", 1);
        }

        private static void Location()
        {
            SetString(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\location", "Value", "Deny");
            SetDword(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Sensor\Overrides\{BFA794E4-F964-4FDB-90F6-51056BFE4B44}", "SensorPermissionState", 0);
            SetDword(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Services\lfsvc\Service\Configuration", "Status", 0);
            SetDword(RegistryHive.LocalMachine, @"SYSTEM\Maps", "AutoUpdateEnabled", 0);
        }

        private static readonly string[] ManualServices =
        {
            "MapsBroker", "lfsvc", "RetailDemo", "Fax", "WerSvc", "PcaSvc", "TrkWks", "WpcMonSvc",
            "XblAuthManager", "XblGameSave", "XboxNetApiSvc", "XboxGipSvc", "edgeupdate", "edgeupdatem",
            "dmwappushservice", "DiagTrack", "SharedAccess", "SEMgrSvc", "wisvc", "PhoneSvc"
        };

        private static void Services()
        {
            int changed = 0;
            foreach (string name in ManualServices)
            {
                if (SetServiceStart(name, 3, true)) changed++;
            }
            if (changed == 0) throw new SkipException("No service needed changing (they were already Manual or Disabled).");
        }

        private static void DeliveryOptimization()
        {
            SetDword(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\DeliveryOptimization", "DODownloadMode", 0);
        }

        private static void DiskCleanup()
        {
            const string caches = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\VolumeCaches";
            using (RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (RegistryKey root = hklm.OpenSubKey(caches, true))
            {
                if (root != null)
                {
                    foreach (string name in root.GetSubKeyNames())
                    {
                        try
                        {
                            using (RegistryKey k = root.OpenSubKey(name, true))
                                if (k != null) k.SetValue("StateFlags0777", 2, RegistryValueKind.DWord);
                        }
                        catch { }
                    }
                }
            }
            RunHidden(Path.Combine(Environment.SystemDirectory, "cleanmgr.exe"), "/sagerun:777", 45 * 60 * 1000);
            RunHidden(Path.Combine(Environment.SystemDirectory, "Dism.exe"), "/Online /Cleanup-Image /StartComponentCleanup /NoRestart", 60 * 60 * 1000);
        }

        private static void DeleteTempFiles()
        {
            int deleted = 0;
            foreach (string dir in new[] { Path.GetTempPath(), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp") })
                deleted += EmptyFolder(dir);
            if (deleted == 0) throw new SkipException("Nothing could be deleted (the temp folders were empty or every file is in use).");
        }

        private static int EmptyFolder(string dir)
        {
            int count = 0;
            if (!Directory.Exists(dir)) return 0;
            string[] files = new string[0];
            string[] dirs = new string[0];
            try { files = Directory.GetFiles(dir); } catch { }
            try { dirs = Directory.GetDirectories(dir); } catch { }
            foreach (string f in files)
            {
                try { File.SetAttributes(f, FileAttributes.Normal); File.Delete(f); count++; } catch { }
            }
            foreach (string d in dirs)
            {
                try
                {
                    // Never follow junctions out of the temp folder.
                    if ((File.GetAttributes(d) & FileAttributes.ReparsePoint) != 0) { Directory.Delete(d, false); count++; continue; }
                    count += EmptyFolder(d);
                    Directory.Delete(d, false);
                    count++;
                }
                catch { }
            }
            return count;
        }

        private static void EndTaskOnTaskbar()
        {
            TweakEngine.ApplyEndTask();
            SetDword(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "TaskbarEndTask", 1);
        }

        private static void DisableStoreSearch()
        {
            string db = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                @"Packages\Microsoft.WindowsStore_8wekyb3d8bbwe\LocalState\store.db");
            if (!File.Exists(db)) throw new SkipException("The Microsoft Store search database was not found (Store not installed or never opened).");
            int code = RunHidden("icacls.exe", "\"" + db + "\" /deny Everyone:F", 30000);
            if (code != 0) throw new InvalidOperationException("icacls exited with code " + code + ".");
        }

        private static void Widgets()
        {
            SetDword(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Dsh", "AllowNewsAndInterests", 0);
            try { SetDword(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "TaskbarDa", 0); } catch { }
            foreach (string name in new[] { "Widgets", "WidgetService" })
            {
                try { foreach (Process p in Process.GetProcessesByName(name)) { try { p.Kill(); } catch { } } } catch { }
            }
        }

        private static void RemoveOneDrive()
        {
            try { foreach (Process p in Process.GetProcessesByName("OneDrive")) { try { p.Kill(); } catch { } } } catch { }

            string setup = null;
            string args = "/uninstall";
            string uninstall = GetString(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Uninstall\OneDriveSetup.exe", "UninstallString");
            if (!string.IsNullOrEmpty(uninstall))
            {
                Match m = Regex.Match(uninstall, "^\\s*\"([^\"]+)\"\\s*(.*)$");
                if (m.Success) { setup = m.Groups[1].Value; args = m.Groups[2].Value; }
                else
                {
                    int exe = uninstall.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
                    if (exe > 0) { setup = uninstall.Substring(0, exe + 4); args = uninstall.Substring(exe + 4).Trim(); }
                }
                if (args.IndexOf("/uninstall", StringComparison.OrdinalIgnoreCase) < 0) args = (args + " /uninstall").Trim();
            }
            if (setup == null || !File.Exists(setup))
            {
                string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                foreach (string candidate in new[] { Path.Combine(windows, @"System32\OneDriveSetup.exe"), Path.Combine(windows, @"SysWOW64\OneDriveSetup.exe") })
                {
                    if (File.Exists(candidate)) { setup = candidate; args = "/uninstall"; break; }
                }
            }

            SetDword(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\OneDrive", "DisableFileSyncNGSC", 1);
            try
            {
                using (RegistryKey hkcu = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64))
                using (RegistryKey run = hkcu.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                    if (run != null) run.DeleteValue("OneDrive", false);
            }
            catch { }

            if (setup == null) throw new SkipException("OneDrive is not installed. It has been blocked by policy.");
            RunHidden(setup, args, 10 * 60 * 1000);
        }

        private static void WindowsAi()
        {
            SetDword(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\WindowsCopilot", "TurnOffWindowsCopilot", 1);
            SetDword(RegistryHive.CurrentUser, @"Software\Policies\Microsoft\Windows\WindowsCopilot", "TurnOffWindowsCopilot", 1);
            SetDword(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\WindowsAI", "DisableAIDataAnalysis", 1);
            SetDword(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\WindowsAI", "AllowRecallEnablement", 0);
            SetDword(RegistryHive.CurrentUser, @"Software\Policies\Microsoft\Windows\WindowsAI", "DisableAIDataAnalysis", 1);
            SetDword(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Paint", "DisableCocreator", 1);
            SetDword(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Paint", "DisableGenerativeFill", 1);
            SetDword(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Paint", "DisableImageCreator", 1);
            SetDword(RegistryHive.LocalMachine, @"SOFTWARE\Policies\WindowsNotepad", "DisableAIFeatures", 1);
            SetDword(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "HubsSidebarEnabled", 0);
            SetDword(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "CopilotPageContext", 0);
            try { SetDword(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "ShowCopilotButton", 0); } catch { }
        }

        // ---------- Appx ----------

        private static void RemoveAppx(string package)
        {
            string name = package.Replace("'", "''");
            string script =
                "$ErrorActionPreference = 'Continue'; $n = '" + name + "'; $found = $false; " +
                "$pk = @(Get-AppxPackage -AllUsers -Name $n -ErrorAction SilentlyContinue); " +
                "if ($pk.Count -gt 0) { $found = $true; foreach ($p in $pk) { Remove-AppxPackage -Package $p.PackageFullName -AllUsers -ErrorAction SilentlyContinue } } " +
                "$pv = @(Get-AppxProvisionedPackage -Online -ErrorAction SilentlyContinue | Where-Object { $_.DisplayName -eq $n }); " +
                "if ($pv.Count -gt 0) { $found = $true; foreach ($p in $pv) { Remove-AppxProvisionedPackage -Online -AllUsers -PackageName $p.PackageName -ErrorAction SilentlyContinue | Out-Null } } " +
                "if (-not $found) { exit 3 }; " +
                "if (@(Get-AppxPackage -AllUsers -Name $n -ErrorAction SilentlyContinue).Count -gt 0) { exit 2 }; exit 0";
            string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            string powershell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            int code = RunHidden(powershell, "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + encoded, 10 * 60 * 1000);
            if (code == 3) throw new SkipException(package + " is not installed.");
            if (code == 2) throw new InvalidOperationException(package + " is still installed (Windows may protect it or it is in use).");
            if (code != 0) throw new InvalidOperationException("PowerShell exited with code " + code + ".");
        }

        // ---------- Helpers ----------

        // Thrown when there was nothing to do; the review window shows it as skipped rather than failed.
        internal sealed class SkipException : Exception
        {
            public SkipException(string message) : base(message) { }
        }

        private static void SetDword(RegistryHive hive, string subKey, string name, int value)
        {
            using (RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64))
            using (RegistryKey key = baseKey.CreateSubKey(subKey))
            {
                if (key == null) throw new InvalidOperationException("Unable to open " + subKey);
                key.SetValue(name, value, RegistryValueKind.DWord);
            }
        }

        private static void SetString(RegistryHive hive, string subKey, string name, string value)
        {
            using (RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64))
            using (RegistryKey key = baseKey.CreateSubKey(subKey))
            {
                if (key == null) throw new InvalidOperationException("Unable to open " + subKey);
                key.SetValue(name, value, RegistryValueKind.String);
            }
        }

        private static string GetString(RegistryHive hive, string subKey, string name)
        {
            try
            {
                using (RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64))
                using (RegistryKey key = baseKey.OpenSubKey(subKey))
                {
                    if (key == null) return null;
                    object v = key.GetValue(name);
                    return v == null ? null : Convert.ToString(v);
                }
            }
            catch { return null; }
        }

        // Sets a service's Start value. With onlyIfAutomatic, a service that is already Manual or Disabled is left alone
        // so nothing gets re-enabled. Returns true when the value changed.
        private static bool SetServiceStart(string service, int start, bool onlyIfAutomatic)
        {
            try
            {
                using (RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                using (RegistryKey key = hklm.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + service, true))
                {
                    if (key == null) return false;
                    object current = key.GetValue("Start");
                    int now = current == null ? -1 : Convert.ToInt32(current);
                    if (onlyIfAutomatic && now != 2) return false;
                    if (now == start) return false;
                    key.SetValue("Start", start, RegistryValueKind.DWord);
                    return true;
                }
            }
            catch { return false; }
        }

        private static int RunHidden(string fileName, string arguments, int timeoutMs)
        {
            ProcessStartInfo psi = new ProcessStartInfo(fileName, arguments);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            using (Process p = new Process())
            {
                p.StartInfo = psi;
                p.OutputDataReceived += delegate { };
                p.ErrorDataReceived += delegate { };
                p.Start();
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                if (!p.WaitForExit(timeoutMs))
                {
                    try { p.Kill(); } catch { }
                    throw new TimeoutException(Path.GetFileName(fileName) + " did not finish in time.");
                }
                p.WaitForExit();
                return p.ExitCode;
            }
        }
    }

    // Modal "Review Changes" window: every preset item with a checkbox, then applies only the checked ones.
    internal static class PresetReviewWindow
    {
        private sealed class Row
        {
            public PresetItem Item;
            public CheckBox Check;
            public TextBlock State;
        }

        private static Brush Hex(string hex)
        {
            return (Brush)new BrushConverter().ConvertFromString(hex);
        }

        public static PresetReviewResult Show(Window owner, string profile, List<string> ids, Action<string, string> mainLog)
        {
            PresetReviewResult result = new PresetReviewResult();
            List<Row> rows = new List<Row>();
            bool running = false;
            bool finished = false;

            Window w = new Window();
            w.Title = "Review Changes";
            w.Owner = owner;
            w.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            w.Width = 640;
            w.Height = Math.Min(760, Math.Max(520, SystemParameters.WorkArea.Height - 80));
            w.WindowStyle = WindowStyle.None;
            w.AllowsTransparency = true;
            w.Background = Brushes.Transparent;
            w.ResizeMode = ResizeMode.NoResize;
            w.ShowInTaskbar = false;
            w.FontFamily = owner.FontFamily;

            Border frame = new Border();
            frame.Margin = new Thickness(10);
            frame.Background = Hex("#0D1117");
            frame.BorderBrush = Hex("#253045");
            frame.BorderThickness = new Thickness(1);
            frame.CornerRadius = new CornerRadius(12);
            w.Content = frame;

            Grid root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            frame.Child = root;

            // Title bar
            Border titleBar = new Border();
            titleBar.Background = Hex("#0A0D13");
            titleBar.BorderBrush = Hex("#1C2434");
            titleBar.BorderThickness = new Thickness(0, 0, 0, 1);
            titleBar.CornerRadius = new CornerRadius(12, 12, 0, 0);
            titleBar.Padding = new Thickness(18, 12, 12, 12);
            titleBar.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e) { if (e.ButtonState == MouseButtonState.Pressed) w.DragMove(); };
            DockPanel titleDock = new DockPanel();
            Button close = new Button();
            close.Content = "\uE8BB";
            close.FontFamily = new FontFamily("Segoe MDL2 Assets");
            close.FontSize = 10;
            close.Style = (Style)owner.FindResource("SubtleBtn");
            close.Padding = new Thickness(10, 6, 10, 6);
            DockPanel.SetDock(close, Dock.Right);
            titleDock.Children.Add(close);
            StackPanel titleText = new StackPanel();
            titleText.Children.Add(new TextBlock { Text = "Review Changes", FontSize = 16, FontWeight = FontWeights.SemiBold, Foreground = Hex("#F1F5F9") });
            titleText.Children.Add(new TextBlock
            {
                Text = profile + " preset + AppxDefault · Untick anything you want to keep.",
                FontSize = 12,
                Foreground = Hex("#8B9BB4"),
                Margin = new Thickness(0, 3, 0, 0)
            });
            titleDock.Children.Add(titleText);
            titleBar.Child = titleDock;
            Grid.SetRow(titleBar, 0);
            root.Children.Add(titleBar);

            // Select all / none bar
            DockPanel selectBar = new DockPanel();
            selectBar.Margin = new Thickness(18, 12, 18, 6);
            TextBlock countText = new TextBlock { Foreground = Hex("#8B9BB4"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            StackPanel selectButtons = new StackPanel { Orientation = Orientation.Horizontal };
            Button selectAll = new Button { Content = "Select all", Style = (Style)owner.FindResource("SubtleBtn"), Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 6, 0) };
            Button selectNone = new Button { Content = "Select none", Style = (Style)owner.FindResource("SubtleBtn"), Padding = new Thickness(10, 4, 10, 4) };
            selectButtons.Children.Add(selectAll);
            selectButtons.Children.Add(selectNone);
            DockPanel.SetDock(selectButtons, Dock.Right);
            selectBar.Children.Add(selectButtons);
            selectBar.Children.Add(countText);
            Grid.SetRow(selectBar, 1);
            root.Children.Add(selectBar);

            // Item list
            ScrollViewer scroll = new ScrollViewer();
            scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            scroll.Margin = new Thickness(12, 0, 6, 0);
            StackPanel list = new StackPanel { Margin = new Thickness(6, 0, 10, 8) };
            scroll.Content = list;
            Grid.SetRow(scroll, 2);
            root.Children.Add(scroll);

            Action updateCount = delegate
            {
                int on = 0, available = 0;
                foreach (Row r in rows)
                {
                    if (r.Item.Apply == null) continue;
                    available++;
                    if (r.Check.IsChecked == true) on++;
                }
                countText.Text = on + " of " + available + " changes selected";
            };

            string currentGroup = null;
            List<PresetItem> items = new List<PresetItem>();
            foreach (string id in ids) items.Add(PresetEngine.Describe(id));
            // Keep groups together in a fixed order: Safety, Tweaks, Apps to remove.
            string[] groupOrder = { "Safety", "Tweaks", "Apps to remove" };
            foreach (string group in groupOrder)
            {
                foreach (PresetItem item in items)
                {
                    if (item.Group != group) continue;
                    if (currentGroup != group)
                    {
                        currentGroup = group;
                        list.Children.Add(new TextBlock
                        {
                            Text = group.ToUpperInvariant(),
                            FontSize = 11,
                            FontWeight = FontWeights.SemiBold,
                            Foreground = Hex("#60A5FA"),
                            Margin = new Thickness(4, list.Children.Count == 0 ? 4 : 14, 0, 6)
                        });
                    }

                    Border card = new Border
                    {
                        Background = Hex("#131925"),
                        BorderBrush = Hex("#222C3E"),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(8),
                        Padding = new Thickness(12, 9, 12, 9),
                        Margin = new Thickness(0, 0, 0, 6)
                    };
                    Grid cg = new Grid();
                    cg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    cg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    cg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    CheckBox check = new CheckBox
                    {
                        IsChecked = item.Apply != null,
                        IsEnabled = item.Apply != null,
                        VerticalAlignment = VerticalAlignment.Top,
                        Margin = new Thickness(0, 2, 10, 0)
                    };
                    Grid.SetColumn(check, 0);
                    cg.Children.Add(check);

                    StackPanel text = new StackPanel();
                    text.Children.Add(new TextBlock
                    {
                        Text = item.Title,
                        FontSize = 13,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = item.Apply != null ? Hex("#E2E8F0") : Hex("#64748B"),
                        TextWrapping = TextWrapping.Wrap
                    });
                    text.Children.Add(new TextBlock
                    {
                        Text = item.Detail,
                        FontSize = 11.5,
                        Foreground = Hex("#7C8BA1"),
                        TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(0, 2, 0, 0)
                    });
                    Grid.SetColumn(text, 1);
                    cg.Children.Add(text);
                    // Clicking anywhere on the card toggles its checkbox.
                    text.Cursor = item.Apply != null ? Cursors.Hand : Cursors.Arrow;
                    text.MouseLeftButtonUp += delegate
                    {
                        if (check.IsEnabled) check.IsChecked = check.IsChecked != true;
                    };

                    TextBlock state = new TextBlock
                    {
                        FontSize = 11,
                        FontWeight = FontWeights.SemiBold,
                        VerticalAlignment = VerticalAlignment.Top,
                        Margin = new Thickness(10, 2, 0, 0),
                        Foreground = Hex("#64748B"),
                        Text = item.Apply != null ? "" : "SKIPPED"
                    };
                    Grid.SetColumn(state, 2);
                    cg.Children.Add(state);

                    card.Child = cg;
                    list.Children.Add(card);
                    Row row = new Row { Item = item, Check = check, State = state };
                    rows.Add(row);
                    check.Checked += delegate { updateCount(); };
                    check.Unchecked += delegate { updateCount(); };
                }
            }
            updateCount();

            selectAll.Click += delegate { foreach (Row r in rows) if (r.Check.IsEnabled) r.Check.IsChecked = true; };
            selectNone.Click += delegate { foreach (Row r in rows) if (r.Check.IsEnabled) r.Check.IsChecked = false; };

            // Progress area
            StackPanel progressPanel = new StackPanel { Margin = new Thickness(18, 8, 18, 0), Visibility = Visibility.Collapsed };
            ProgressBar bar = new ProgressBar
            {
                Height = 6,
                Minimum = 0,
                Foreground = Hex("#10B981"),
                Background = Hex("#1E293B"),
                BorderThickness = new Thickness(0)
            };
            TextBlock status = new TextBlock { Foreground = Hex("#CBD5E1"), FontSize = 12, Margin = new Thickness(0, 6, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
            TextBox logBox = new TextBox
            {
                IsReadOnly = true,
                Height = 110,
                Margin = new Thickness(0, 8, 0, 0),
                Background = Hex("#0A0D13"),
                Foreground = Hex("#94A3B8"),
                BorderBrush = Hex("#1C2434"),
                FontFamily = new FontFamily("Consolas"),
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Padding = new Thickness(6)
            };
            progressPanel.Children.Add(bar);
            progressPanel.Children.Add(status);
            progressPanel.Children.Add(logBox);
            Grid.SetRow(progressPanel, 3);
            root.Children.Add(progressPanel);

            // Buttons
            StackPanel buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(18, 12, 18, 16) };
            Button cancel = new Button { Content = "Cancel", Style = (Style)owner.FindResource("SubtleBtn"), Margin = new Thickness(0, 0, 8, 0), MinWidth = 90 };
            Button apply = new Button { Content = "Confirm & Apply", Style = (Style)owner.FindResource("EmeraldBtn"), MinWidth = 140, IsDefault = true };
            buttons.Children.Add(cancel);
            buttons.Children.Add(apply);
            Grid.SetRow(buttons, 4);
            root.Children.Add(buttons);

            cancel.Click += delegate { w.Close(); };
            close.Click += delegate { w.Close(); };
            w.KeyDown += delegate(object s, KeyEventArgs e) { if (e.Key == Key.Escape && !running) w.Close(); };
            w.Closing += delegate(object s, System.ComponentModel.CancelEventArgs e)
            {
                if (running) e.Cancel = true;
            };

            Action<string, string> logLine = delegate(string msg, string level)
            {
                logBox.AppendText((logBox.Text.Length > 0 ? Environment.NewLine : "") + "[" + level + "] " + msg);
                logBox.ScrollToEnd();
                if (mainLog != null) mainLog(msg, level);
            };

            apply.Click += delegate
            {
                if (finished) { w.Close(); return; }
                List<Row> chosen = rows.FindAll(delegate(Row r) { return r.Item.Apply != null && r.Check.IsChecked == true; });
                if (chosen.Count == 0)
                {
                    MessageBox.Show(w, "Nothing is selected.", "Review Changes", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                running = true;
                apply.IsEnabled = false;
                cancel.IsEnabled = false;
                close.IsEnabled = false;
                selectAll.IsEnabled = false;
                selectNone.IsEnabled = false;
                foreach (Row r in rows)
                {
                    r.Check.IsEnabled = false;
                    if (r.Item.Apply != null && r.Check.IsChecked != true) { r.State.Text = "KEPT"; r.State.Foreground = Hex("#64748B"); }
                }
                foreach (Row r in chosen) { r.State.Text = "QUEUED"; r.State.Foreground = Hex("#64748B"); }
                progressPanel.Visibility = Visibility.Visible;
                bar.Maximum = chosen.Count;
                bar.Value = 0;
                logLine("Applying " + chosen.Count + " change(s) from the " + profile + " preset...", "INFO");

                ThreadPool.QueueUserWorkItem(delegate
                {
                    for (int i = 0; i < chosen.Count; i++)
                    {
                        Row r = chosen[i];
                        int index = i;
                        w.Dispatcher.Invoke(new Action(delegate
                        {
                            status.Text = "(" + (index + 1) + "/" + chosen.Count + ") " + r.Item.Title + "...";
                            r.State.Text = "RUNNING";
                            r.State.Foreground = Hex("#FBBF24");
                            r.Check.BringIntoView();
                        }));

                        string level;
                        string message;
                        string stateText;
                        string stateColor;
                        bool stop = false;
                        try
                        {
                            r.Item.Apply();
                            level = "OK"; message = r.Item.Title; stateText = "DONE"; stateColor = "#34D399";
                            result.Applied++;
                        }
                        catch (PresetEngine.SkipException ex)
                        {
                            level = "INFO"; message = r.Item.Title + " skipped: " + ex.Message; stateText = "SKIPPED"; stateColor = "#64748B";
                            result.Skipped++;
                        }
                        catch (Exception ex)
                        {
                            level = "ERROR"; message = r.Item.Title + " failed: " + ex.Message; stateText = "FAILED"; stateColor = "#F87171";
                            result.Failed++;
                            if (r.Item.Id.EndsWith("RestorePoint", StringComparison.OrdinalIgnoreCase) && index < chosen.Count - 1)
                            {
                                string reason = ex.Message;
                                MessageBoxResult answer = MessageBoxResult.No;
                                w.Dispatcher.Invoke(new Action(delegate
                                {
                                    answer = MessageBox.Show(w,
                                        "The restore point could not be created:\n\n" + reason + "\n\nContinue applying the preset without a restore point?",
                                        "Review Changes", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                                }));
                                stop = answer != MessageBoxResult.Yes;
                            }
                        }

                        string lvl = level, msg = message, st = stateText, sc = stateColor;
                        w.Dispatcher.Invoke(new Action(delegate
                        {
                            r.State.Text = st;
                            r.State.Foreground = Hex(sc);
                            bar.Value = index + 1;
                            logLine(msg, lvl);
                        }));

                        if (stop)
                        {
                            for (int j = i + 1; j < chosen.Count; j++)
                            {
                                Row left = chosen[j];
                                w.Dispatcher.Invoke(new Action(delegate { left.State.Text = "NOT RUN"; left.State.Foreground = Hex("#64748B"); }));
                            }
                            w.Dispatcher.Invoke(new Action(delegate { logLine("Stopped before applying the rest because no restore point was made.", "WARN"); }));
                            break;
                        }
                    }

                    w.Dispatcher.BeginInvoke(new Action(delegate
                    {
                        running = false;
                        finished = true;
                        string summary = result.Applied + " applied, " + result.Failed + " failed, " + result.Skipped + " skipped.";
                        status.Text = "Finished · " + summary + " Restart Windows to finish.";
                        logLine("Preset finished: " + summary, result.Failed > 0 ? "WARN" : "OK");
                        apply.Content = "Close";
                        apply.IsEnabled = true;
                        close.IsEnabled = true;
                        cancel.Visibility = Visibility.Collapsed;
                    }));
                });
            };

            w.ShowDialog();
            return result;
        }
    }
}
