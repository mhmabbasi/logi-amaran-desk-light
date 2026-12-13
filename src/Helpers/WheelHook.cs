namespace Loupedeck.DeskLightPlugin
{
    using System;
    using System.Diagnostics;
    using System.Runtime.InteropServices;
    using System.Threading;

    // The plugin API reports Actions Ring wheel ticks without saying which wheel moved.
    // This low-level mouse hook watches Windows' own wheel messages: WM_MOUSEWHEEL (vertical)
    // and WM_MOUSEHWHEEL (horizontal thumb wheel), so a ring tick can be matched to the wheel
    // that moved just before it. Runs on its own thread with a message loop; the callback only
    // stores timestamps, so it never slows the mouse down.
    internal static class WheelHook
    {
        private const Int32 WH_MOUSE_LL = 14;
        private const Int32 WM_MOUSEWHEEL = 0x020A;
        private const Int32 WM_MOUSEHWHEEL = 0x020E;

        private static Int64 _lastVertical;    // Stopwatch ticks
        private static Int64 _lastHorizontal;
        private static Int32 _verticalCount;
        private static Int32 _horizontalCount;
        private static IntPtr _hook;
        private static HookProc _proc;          // kept alive for the GC
        private static Thread _thread;
        private static UInt32 _threadId;

        public static Boolean IsRunning => _hook != IntPtr.Zero;

        public static void Start()
        {
            if (_thread != null)
            {
                return;
            }

            _thread = new Thread(Run) { IsBackground = true, Name = "DeskLight wheel hook" };
            _thread.Start();
        }

        public static void Stop()
        {
            if (_threadId != 0)
            {
                PostThreadMessage(_threadId, 0x0012 /* WM_QUIT */, IntPtr.Zero, IntPtr.Zero);
            }
        }

        // Milliseconds since each wheel last moved (Int32.MaxValue = never).
        public static (Int32 vertical, Int32 horizontal) Ages()
        {
            var now = Stopwatch.GetTimestamp();
            Int32 Age(Int64 t) => t == 0 ? Int32.MaxValue : (Int32)Math.Min(Int32.MaxValue, (now - t) * 1000 / Stopwatch.Frequency);
            return (Age(Interlocked.Read(ref _lastVertical)), Age(Interlocked.Read(ref _lastHorizontal)));
        }

        public static (Int32 vertical, Int32 horizontal) Counts() => (_verticalCount, _horizontalCount);

        private static void Run()
        {
            try
            {
                _threadId = GetCurrentThreadId();
                _proc = Callback;
                _hook = SetWindowsHookEx(WH_MOUSE_LL, _proc, GetModuleHandle(null), 0);
                if (_hook == IntPtr.Zero)
                {
                    PluginLog.Warning($"Wheel hook: SetWindowsHookEx failed ({Marshal.GetLastWin32Error()})");
                    return;
                }

                PluginLog.Info("Wheel hook: running");
                while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
                {
                    TranslateMessage(ref msg);
                    DispatchMessage(ref msg);
                }
            }
            catch (Exception ex)
            {
                PluginLog.Error(ex, "Wheel hook failed");
            }
            finally
            {
                if (_hook != IntPtr.Zero)
                {
                    UnhookWindowsHookEx(_hook);
                    _hook = IntPtr.Zero;
                }
            }
        }

        private static IntPtr Callback(Int32 code, IntPtr wParam, IntPtr lParam)
        {
            if (code >= 0)
            {
                var m = (Int32)wParam;
                if (m == WM_MOUSEWHEEL)
                {
                    Interlocked.Exchange(ref _lastVertical, Stopwatch.GetTimestamp());
                    if (Interlocked.Increment(ref _verticalCount) == 1)
                    {
                        ThreadPool.QueueUserWorkItem(_ => PluginLog.Info("Wheel hook: first vertical wheel message seen"));
                    }
                }
                else if (m == WM_MOUSEHWHEEL)
                {
                    Interlocked.Exchange(ref _lastHorizontal, Stopwatch.GetTimestamp());
                    if (Interlocked.Increment(ref _horizontalCount) == 1)
                    {
                        ThreadPool.QueueUserWorkItem(_ => PluginLog.Info("Wheel hook: first horizontal wheel message seen"));
                    }
                }
            }

            return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
        }

        private delegate IntPtr HookProc(Int32 code, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct MSG
        {
            public IntPtr hwnd;
            public UInt32 message;
            public IntPtr wParam;
            public IntPtr lParam;
            public UInt32 time;
            public Int32 x;
            public Int32 y;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(Int32 idHook, HookProc lpfn, IntPtr hMod, UInt32 dwThreadId);

        [DllImport("user32.dll")]
        private static extern Boolean UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, Int32 nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern Int32 GetMessage(out MSG lpMsg, IntPtr hWnd, UInt32 wMsgFilterMin, UInt32 wMsgFilterMax);

        [DllImport("user32.dll")]
        private static extern Boolean TranslateMessage(ref MSG lpMsg);

        [DllImport("user32.dll")]
        private static extern IntPtr DispatchMessage(ref MSG lpMsg);

        [DllImport("user32.dll")]
        private static extern Boolean PostThreadMessage(UInt32 idThread, UInt32 msg, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll")]
        private static extern UInt32 GetCurrentThreadId();

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandle(String lpModuleName);
    }
}
