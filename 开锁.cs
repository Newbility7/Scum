using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace Unlocker
{
    internal static class Program
    {
        // --- Win32 constants ---
        private const int WH_KEYBOARD_LL = 13;
        private const int WM_KEYDOWN = 0x0100;
        private const int WM_KEYUP = 0x0101;
        private const int WM_SYSKEYDOWN = 0x0104;
        private const int WM_SYSKEYUP = 0x0105;
        private const int VK_F = 0x46;
        private const int VK_F12 = 0x7B;
        private const int LLKHF_INJECTED = 0x10;
        private const uint INPUT_KEYBOARD = 1;
        private const uint KEYEVENTF_KEYUP = 0x0002;
        private const uint MAPVK_VK_TO_VSC = 0;

        [StructLayout(LayoutKind.Sequential)]
        private struct KBDLLHOOKSTRUCT
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT
        {
            public uint type;
            public INPUTUNION U;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct INPUTUNION
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
            [FieldOffset(0)] public HARDWAREINPUT hi;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HARDWAREINPUT
        {
            public uint uMsg;
            public ushort wParamL;
            public ushort wParamH;
        }

        private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr GetModuleHandle(string lpModuleName);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        [DllImport("user32.dll")]
        private static extern uint MapVirtualKey(uint uCode, uint uMapType);

        // --- State ---
        private static LowLevelKeyboardProc _proc;
        private static IntPtr _hookId = IntPtr.Zero;
        private static volatile bool _active = false;
        private static volatile bool _physicalFDown = false;
        private static volatile bool _f12Down = false;
        private static readonly object _lock = new object();
        private static NotifyIcon _tray;
        private static Thread _tapThread;
        private static System.Threading.Timer _holdTimer;
        private static readonly AutoResetEvent _wake = new AutoResetEvent(false);

        [STAThread]
        private static void Main()
        {
            bool createdNew;
            using (var mutex = new Mutex(true, "Unlocker_F_Toggle_SingleInstance_v2", out createdNew))
            {
                if (!createdNew)
                {
                    MessageBox.Show("开锁程序已在运行中。", "开锁", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                _proc = HookCallback;
                using (var curProcess = Process.GetCurrentProcess())
                using (var curModule = curProcess.MainModule)
                {
                    _hookId = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(curModule.ModuleName), 0);
                }

                if (_hookId == IntPtr.Zero)
                {
                    MessageBox.Show("安装键盘钩子失败（错误码 " + Marshal.GetLastWin32Error() + "）。请尝试以管理员身份运行。", "开锁", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }

                _holdTimer = new System.Threading.Timer(HoldTick, null, Timeout.Infinite, Timeout.Infinite);

                _tapThread = new Thread(TapLoop);
                _tapThread.IsBackground = true;
                _tapThread.Start();

                Application.ApplicationExit += (s, e) => Cleanup();

                _tray = new NotifyIcon();
                _tray.Icon = System.Drawing.SystemIcons.Shield;
                _tray.Visible = true;
                _tray.Text = "开锁：已关闭 (F12切换)";

                var menu = new ContextMenuStrip();
                var statusItem = new ToolStripMenuItem("状态：已关闭") { Enabled = false };
                var toggleItem = new ToolStripMenuItem("开启/关闭 (F12)", null, (s, e) => ToggleActive());
                var exitItem = new ToolStripMenuItem("退出", null, (s, e) => { Cleanup(); Application.Exit(); });
                menu.Items.Add(statusItem);
                menu.Items.Add(toggleItem);
                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add(exitItem);
                menu.Opening += (s, e) => { statusItem.Text = "状态：" + (_active ? "已开启（每0.2秒按F）" : "已关闭"); };
                _tray.ContextMenuStrip = menu;
                _tray.DoubleClick += (s, e) => ToggleActive();
                _tray.BalloonTipTitle = "开锁";
                _tray.BalloonTipText = "已启动。按 F12 开启/关闭自动按F（0.2秒一次）。长按F键可紧急停止。";
                _tray.ShowBalloonTip(3000);

                Application.Run();
            }
        }

        private static void Cleanup()
        {
            try
            {
                _active = false;
                _wake.Set();
                if (_holdTimer != null) _holdTimer.Change(Timeout.Infinite, Timeout.Infinite);
                if (_hookId != IntPtr.Zero)
                {
                    UnhookWindowsHookEx(_hookId);
                    _hookId = IntPtr.Zero;
                }
                if (_tray != null)
                {
                    _tray.Visible = false;
                    _tray.Dispose();
                    _tray = null;
                }
            }
            catch { }
        }

        private static void ToggleActive()
        {
            lock (_lock)
            {
                _active = !_active;
                _physicalFDown = false;
                _holdTimer.Change(Timeout.Infinite, Timeout.Infinite);
                if (_active)
                {
                    UpdateTray("开锁：已开启 (F12切换)", "已开启：每0.2秒自动轻按F。长按F键可停止。");
                    _wake.Set();
                }
                else
                {
                    UpdateTray("开锁：已关闭 (F12切换)", "已关闭。按F12重新开启。");
                }
            }
        }

        private static void StopByLongPress()
        {
            lock (_lock)
            {
                if (!_active) return;
                _active = false;
                _physicalFDown = false;
                _holdTimer.Change(Timeout.Infinite, Timeout.Infinite);
                UpdateTray("开锁：已关闭 (F12切换)", "检测到长按F键，已停止。按F12重新开启。");
            }
        }

        private static void UpdateTray(string text, string balloon)
        {
            try
            {
                if (_tray == null) return;
                _tray.Text = text.Length > 63 ? text.Substring(0, 63) : text;
                _tray.BalloonTipText = balloon;
                _tray.ShowBalloonTip(1500);
            }
            catch { }
        }

        private static void TapLoop()
        {
            while (true)
            {
                while (!_active)
                {
                    _wake.WaitOne(500);
                }

                while (_active)
                {
                    SendKeyTap(VK_F);
                    int waited = 0;
                    while (waited < 165 && _active)
                    {
                        Thread.Sleep(10);
                        waited += 10;
                    }
                    if (!_active) break;
                }
            }
        }

        private static void SendKeyTap(ushort vk)
        {
            ushort scan = (ushort)MapVirtualKey(vk, MAPVK_VK_TO_VSC);
            SendScanKey(vk, scan, false);
            Thread.Sleep(35);
            SendScanKey(vk, scan, true);
        }

        private static void SendScanKey(ushort vk, ushort scan, bool keyUp)
        {
            INPUT[] inputs = new INPUT[1];
            inputs[0].type = INPUT_KEYBOARD;
            inputs[0].U.ki.wVk = vk;
            inputs[0].U.ki.wScan = scan;
            inputs[0].U.ki.dwFlags = (keyUp ? KEYEVENTF_KEYUP : 0);
            inputs[0].U.ki.time = 0;
            inputs[0].U.ki.dwExtraInfo = IntPtr.Zero;
            SendInput(1, inputs, Marshal.SizeOf(typeof(INPUT)));
        }

        private static IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                if (nCode >= 0)
                {
                    int msg = wParam.ToInt32();
                    bool isKeyDown = (msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN);
                    bool isKeyUp = (msg == WM_KEYUP || msg == WM_SYSKEYUP);

                    if (isKeyDown || isKeyUp)
                    {
                        KBDLLHOOKSTRUCT data = (KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(KBDLLHOOKSTRUCT));
                        bool injected = (data.flags & LLKHF_INJECTED) != 0;
                        int vk = (int)data.vkCode;

                        if (vk == VK_F12)
                        {
                            if (isKeyDown && !injected)
                            {
                                if (!_f12Down)
                                {
                                    _f12Down = true;
                                    ToggleActive();
                                }
                            }
                            else if (isKeyUp && !injected)
                            {
                                _f12Down = false;
                            }
                        }

                        if (vk == VK_F && !injected)
                        {
                            if (isKeyDown && _active)
                            {
                                if (!_physicalFDown)
                                {
                                    _physicalFDown = true;
                                    _holdTimer.Change(400, Timeout.Infinite);
                                }
                            }
                            else if (isKeyUp)
                            {
                                _physicalFDown = false;
                                _holdTimer.Change(Timeout.Infinite, Timeout.Infinite);
                            }
                        }
                    }
                }
            }
            catch { }
            return CallNextHookEx(_hookId, nCode, wParam, lParam);
        }

        private static void HoldTick(object state)
        {
            try
            {
                if (_physicalFDown && _active)
                {
                    StopByLongPress();
                }
            }
            catch { }
        }
    }
}
