using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32;

namespace WindowsTweaksApp
{
    // Windows 11 draws a thin light 1px border around every top-level window. It is not the
    // accent color: DWM keeps it per window (DWMWA_BORDER_COLOR). This helper sets that attribute
    // to black on every existing window and on each new one as it appears. It runs unelevated
    // from the user's startup programs (HKCU Run), and WindowsTweaks covers elevated windows while open.
    public static class BorderPainter
    {
        private const string MutexName = @"Local\WindowsTweaks-BlackBorders";
        private const string StopEventName = @"Local\WindowsTweaks-BlackBorders-Stop";

        private const int DWMWA_BORDER_COLOR = 34;
        private const uint ColorBlack = 0x00000000;      // COLORREF 0x00BBGGRR
        private const uint ColorDefault = 0xFFFFFFFF;    // DWMWA_COLOR_DEFAULT

        private const string HelperFolder = @"projectGloria\WindowsTweaks";
        private const string HelperName = "BorderPainter.exe";
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValue = "WindowsTweaks-BlackBorders";

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
        private delegate void WinEventProc(IntPtr hHook, uint evt, IntPtr hWnd, int idObject, int idChild, uint thread, uint time);

        [StructLayout(LayoutKind.Sequential)]
        private struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public int ptX;
            public int ptY;
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hWnd, int attr, ref uint value, int size);
        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc proc, IntPtr lParam);
        [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr hWnd, uint flags);
        [DllImport("user32.dll")]
        private static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr hmod, WinEventProc proc, uint pid, uint tid, uint flags);
        [DllImport("user32.dll")]
        private static extern bool UnhookWinEvent(IntPtr hHook);
        [DllImport("user32.dll")]
        private static extern uint MsgWaitForMultipleObjects(uint count, IntPtr[] handles, bool waitAll, uint ms, uint wakeMask);
        [DllImport("user32.dll")]
        private static extern bool PeekMessage(out MSG msg, IntPtr hWnd, uint min, uint max, uint remove);
        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("winmm.dll")]
        private static extern uint timeBeginPeriod(uint ms);
        [DllImport("winmm.dll")]
        private static extern uint timeEndPeriod(uint ms);
        [DllImport("user32.dll")]
        private static extern bool TranslateMessage(ref MSG msg);
        [DllImport("user32.dll")]
        private static extern IntPtr DispatchMessage(ref MSG msg);

        private const uint GA_ROOT = 2;
        private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
        private const uint EVENT_SYSTEM_SWITCHSTART = 0x0014;  // Alt+Tab; the range runs through
        private const uint EVENT_SYSTEM_MINIMIZEEND = 0x0017;  // switch end and minimize start/end
        private const uint EVENT_OBJECT_CREATE = 0x8000;
        private const uint EVENT_OBJECT_SHOW = 0x8002;
        private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
        private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;
        private const uint QS_ALLINPUT = 0x04FF;
        private const uint PM_REMOVE = 0x0001;
        private const uint INFINITE = 0xFFFFFFFF;
        private const uint WAIT_TIMEOUT = 0x102;

        // Some apps (Chromium/Electron ones such as Claude, Chrome, VS Code) set their own border
        // color again whenever they gain or lose focus, so a one-time paint does not stick. The
        // helper repaints in a quick burst after every focus change or Alt+Tab (with a 1 ms timer
        // only during the burst, so the light border is back to black within a frame or two) and
        // also sweeps all visible windows regularly.
        private const int SweepIntervalMs = 2000;
        private static readonly int[] BurstOffsetsMs = { 4, 10, 18, 30, 50, 80, 130, 220, 400, 700 };

        private static readonly WinEventProc _hookProc = OnWinEvent;
#if BORDER_CLI
        private static readonly Stopwatch _clock = Stopwatch.StartNew();
        private static long NowMs() { return _clock.ElapsedMilliseconds; }
        private static long _burstStart = -1;  // NowMs() when the current repaint burst began, -1 = none
        private static int _burstStep;
#endif

        private static void Paint(IntPtr hWnd, uint color)
        {
            try { DwmSetWindowAttribute(hWnd, DWMWA_BORDER_COLOR, ref color, 4); }
            catch { }
        }

        public static void PaintAll(uint color)
        {
            EnumWindows(delegate(IntPtr h, IntPtr l) { Paint(h, color); return true; }, IntPtr.Zero);
        }

        private static void PaintVisible(uint color)
        {
            EnumWindows(delegate(IntPtr h, IntPtr l) { if (IsWindowVisible(h)) Paint(h, color); return true; }, IntPtr.Zero);
        }

        public static bool IsRunning()
        {
            try
            {
                Mutex m;
                if (Mutex.TryOpenExisting(MutexName, out m))
                {
                    m.Dispose();
                    return true;
                }
            }
            catch (UnauthorizedAccessException)
            {
                return true;
            }
            catch { }
            return false;
        }

#if !BORDER_CLI
        // The WPF dispatcher delivers out-of-context events on the UI thread. Keep this
        // supplement independent of the logon helper's mutex and shutdown event.
        private static System.Windows.Threading.DispatcherTimer _sweep;
        private static IntPtr _showHook;
        private static IntPtr _focusHook;

        public static void SetElevatedPainting(bool enabled)
        {
            if (enabled == (_sweep != null)) return;
            if (!enabled)
            {
                _sweep.Stop();
                _sweep = null;
                if (_showHook != IntPtr.Zero) UnhookWinEvent(_showHook);
                if (_focusHook != IntPtr.Zero) UnhookWinEvent(_focusHook);
                return;
            }

            _sweep = new System.Windows.Threading.DispatcherTimer();
            _sweep.Interval = TimeSpan.FromMilliseconds(SweepIntervalMs);
            _sweep.Tick += delegate
            {
                if (IsRunning()) PaintVisible(ColorBlack);
                else SetElevatedPainting(false);
            };
            uint flags = WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS;
            _showHook = SetWinEventHook(EVENT_OBJECT_SHOW, EVENT_OBJECT_SHOW, IntPtr.Zero, _hookProc, 0, 0, flags);
            _focusHook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, _hookProc, 0, 0, flags);
            _sweep.Start();
            PaintVisible(ColorBlack);
        }

        // True when the per-user startup entry points at an installed helper.
        public static bool IsStartupEntryInstalled()
        {
            bool installed = false;
            ShortcutIntegration.WithUserProfile(delegate(string localAppData, RegistryKey hive)
            {
                string helper = Path.Combine(localAppData, HelperFolder, HelperName);
                using (RegistryKey run = hive.OpenSubKey(RunKey))
                {
                    string cmd = run == null ? null : run.GetValue(RunValue) as string;
                    installed = cmd != null && File.Exists(helper) &&
                        string.Equals(cmd, ShortcutIntegration.QuoteArgument(helper), StringComparison.OrdinalIgnoreCase);
                }
            });
            return installed;
        }

        // Installs the helper in the user's Local AppData, adds it to the user's startup programs
        // and starts it now, all unelevated, as the signed-in user.
        public static void Install()
        {
            SetElevatedPainting(false);
            StopRunning();
            RemoveLegacyInstall();

            byte[] payload;
            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream(HelperName))
            using (MemoryStream bytes = new MemoryStream())
            {
                if (s == null) throw new InvalidOperationException("Embedded resource BorderPainter.exe not found.");
                s.CopyTo(bytes);
                payload = bytes.ToArray();
            }

            string helper = null;
            ShortcutIntegration.WithUserProfile(delegate(string localAppData, RegistryKey hive)
            {
                helper = Path.Combine(localAppData, HelperFolder, HelperName);
                Directory.CreateDirectory(Path.GetDirectoryName(helper));
                File.WriteAllBytes(helper, payload);
                using (RegistryKey run = hive.CreateSubKey(RunKey))
                    run.SetValue(RunValue, ShortcutIntegration.QuoteArgument(helper), RegistryValueKind.String);
            });

            // The running Explorer shell starts it, so it runs as the signed-in user, unelevated.
            Process.Start(new ProcessStartInfo("explorer.exe", ShortcutIntegration.QuoteArgument(helper)) { UseShellExecute = false });
            for (int i = 0; i < 20 && !IsRunning(); i++) Thread.Sleep(150);
            if (!IsRunning()) throw new InvalidOperationException("The border helper did not start.");
        }

        public static void Uninstall()
        {
            SetElevatedPainting(false);
            StopRunning();
            PaintAll(ColorDefault);
            RemoveLegacyInstall();
            ShortcutIntegration.WithUserProfile(delegate(string localAppData, RegistryKey hive)
            {
                using (RegistryKey run = hive.OpenSubKey(RunKey, true))
                    if (run != null) run.DeleteValue(RunValue, false);
                string helper = Path.Combine(localAppData, HelperFolder, HelperName);
                try { if (File.Exists(helper)) File.Delete(helper); }
                catch { }
            });
        }

        // An earlier build copied the helper to ProgramData.
        private static void RemoveLegacyInstall()
        {
            try
            {
                string old = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"WindowsTweaks\BorderPainter.exe");
                if (File.Exists(old)) File.Delete(old);
            }
            catch { }
        }
#endif

        // Signals a running helper to exit and waits for it.
        private static void StopRunning()
        {
            try
            {
                EventWaitHandle stop;
                if (EventWaitHandle.TryOpenExisting(StopEventName, out stop))
                {
                    using (stop) stop.Set();
                }
            }
            catch { }

            for (int i = 0; i < 30 && IsRunning(); i++) Thread.Sleep(100);
        }

        private static void OnWinEvent(IntPtr hHook, uint evt, IntPtr hWnd, int idObject, int idChild, uint thread, uint time)
        {
#if BORDER_CLI
            // Focus changes and Alt+Tab make some apps reset their border: repaint everything now
            // and keep repainting for a moment.
            if (evt == EVENT_SYSTEM_FOREGROUND || (evt >= EVENT_SYSTEM_SWITCHSTART && evt <= EVENT_SYSTEM_MINIMIZEEND))
            {
                PaintVisible(ColorBlack);
                StartBurst();
                return;
            }
#else
            if (_sweep == null || (hHook != _showHook && hHook != _focusHook)) return;
#endif
            if (hWnd == IntPtr.Zero || idObject != 0 || idChild != 0) return;
            if (GetAncestor(hWnd, GA_ROOT) != hWnd) return;
            Paint(hWnd, ColorBlack);
        }

#if BORDER_CLI
        private static void StartBurst()
        {
            if (_burstStart < 0) timeBeginPeriod(1);
            _burstStart = NowMs();
            _burstStep = 0;
        }

        private static void EndBurst()
        {
            if (_burstStart < 0) return;
            _burstStart = -1;
            timeEndPeriod(1);
        }
#endif

#if BORDER_CLI
        [STAThread]
        public static int Main(string[] args)
        {
            if (args != null && args.Length > 0 && string.Equals(args[0], "--revert", StringComparison.OrdinalIgnoreCase))
            {
                StopRunning();
                PaintAll(ColorDefault);
                return 0;
            }

            bool created;
            using (Mutex mutex = new Mutex(true, MutexName, out created))
            {
                if (!created) return 0;
                using (EventWaitHandle stop = new EventWaitHandle(false, EventResetMode.ManualReset, StopEventName))
                {
                    uint flags = WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS;
                    IntPtr hookShow = SetWinEventHook(EVENT_OBJECT_CREATE, EVENT_OBJECT_SHOW, IntPtr.Zero, _hookProc, 0, 0, flags);
                    IntPtr hookFg = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, _hookProc, 0, 0, flags);
                    IntPtr hookSwitch = SetWinEventHook(EVENT_SYSTEM_SWITCHSTART, EVENT_SYSTEM_MINIMIZEEND, IntPtr.Zero, _hookProc, 0, 0, flags);

                    PaintAll(ColorBlack);

                    IntPtr[] handles = new IntPtr[] { stop.SafeWaitHandle.DangerousGetHandle() };
                    long nextSweep = NowMs() + SweepIntervalMs;
                    while (true)
                    {
                        long now = NowMs();
                        long due = nextSweep;
                        if (_burstStart >= 0)
                        {
                            long burstDue = _burstStart + BurstOffsetsMs[_burstStep];
                            if (burstDue < due) due = burstDue;
                        }
                        uint wait = due <= now ? 0 : (uint)(due - now);

                        uint r = MsgWaitForMultipleObjects(1, handles, false, wait, QS_ALLINPUT);
                        if (r == WAIT_TIMEOUT)
                        {
                            now = NowMs();
                            if (_burstStart >= 0)
                            {
                                while (_burstStep < BurstOffsetsMs.Length && now >= _burstStart + BurstOffsetsMs[_burstStep]) _burstStep++;
                                if (_burstStep >= BurstOffsetsMs.Length) EndBurst();
                            }
                            if (now >= nextSweep) nextSweep = now + SweepIntervalMs;
                            PaintVisible(ColorBlack);
                            continue;
                        }
                        if (r != 1) break; // 0 = stop requested, anything else = failure
                        MSG msg;
                        while (PeekMessage(out msg, IntPtr.Zero, 0, 0, PM_REMOVE))
                        {
                            TranslateMessage(ref msg);
                            DispatchMessage(ref msg);
                        }
                    }

                    if (hookShow != IntPtr.Zero) UnhookWinEvent(hookShow);
                    if (hookFg != IntPtr.Zero) UnhookWinEvent(hookFg);
                    if (hookSwitch != IntPtr.Zero) UnhookWinEvent(hookSwitch);
                    EndBurst();
                    PaintAll(ColorDefault);
                    GC.KeepAlive(_hookProc);
                }
                mutex.ReleaseMutex();
            }
            return 0;
        }
#endif
    }
}
