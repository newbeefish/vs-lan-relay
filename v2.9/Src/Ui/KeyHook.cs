using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace VsLan
{
    /// <summary>全局键盘钩子：按 1~6 发一个表情（不拦截原键，不影响打字）</summary>
    internal class KeyHook
    {
        const int WH_KEYBOARD_LL = 13;
        const int WM_KEYDOWN = 0x0100;
        const int WM_SYSKEYDOWN = 0x0104;

        delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);
        [DllImport("user32.dll", SetLastError = true)]
        static extern bool UnhookWindowsHookEx(IntPtr hhk);
        [DllImport("user32.dll", SetLastError = true)]
        static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr GetModuleHandle(string lpModuleName);

        [StructLayout(LayoutKind.Sequential)]
        struct KBDLLHOOKSTRUCT
        {
            public int vkCode;
            public int scanCode;
            public int flags;
            public int time;
            public IntPtr dwExtraInfo;
        }

        LowLevelKeyboardProc proc;
        IntPtr hookId = IntPtr.Zero;
        IntPtr gameHwnd = IntPtr.Zero;
        DateTime lastGameScan = DateTime.MinValue;

        public event Action<int> OnEmojiKey;

        /// <summary>6 个表情对应的按键（可在表情设置里改）</summary>
        public static Keys[] EmojiKeys = LoadKeys();

        static string KeyPath { get { return Path.Combine(Profile.Dir, "emojikeys.txt"); } }

        public static Keys[] Defaults
        {
            get { return new Keys[] { Keys.D1, Keys.D2, Keys.D3, Keys.D4, Keys.D5, Keys.D6 }; }
        }

        public static Keys[] LoadKeys()
        {
            Keys[] k = Defaults;
            try
            {
                if (File.Exists(KeyPath))
                {
                    string[] lines = File.ReadAllLines(KeyPath);
                    for (int i = 0; i < 6 && i < lines.Length; i++)
                    {
                        int v;
                        if (int.TryParse(lines[i].Trim(), out v) && v > 0) k[i] = (Keys)v;
                    }
                }
            }
            catch { }
            return k;
        }

        public static void SaveKeys(Keys[] k)
        {
            try
            {
                string[] lines = new string[6];
                for (int i = 0; i < 6; i++) lines[i] = ((int)k[i]).ToString();
                File.WriteAllLines(KeyPath, lines);
            }
            catch { }
        }

        public bool Installed { get { return hookId != IntPtr.Zero; } }

        public void Install()
        {
            if (hookId != IntPtr.Zero) return;
            proc = Hook;
            using (System.Diagnostics.Process cur = System.Diagnostics.Process.GetCurrentProcess())
            using (System.Diagnostics.ProcessModule mod = cur.MainModule)
                hookId = SetWindowsHookEx(WH_KEYBOARD_LL, proc, GetModuleHandle(mod.ModuleName), 0);
        }

        public void Uninstall()
        {
            if (hookId == IntPtr.Zero) return;
            UnhookWindowsHookEx(hookId);
            hookId = IntPtr.Zero;
        }

        bool GameForeground()
        {
            if ((DateTime.Now - lastGameScan).TotalMilliseconds > 1500)
            {
                lastGameScan = DateTime.Now;
                gameHwnd = GameWindow.Find();
            }
            return gameHwnd != IntPtr.Zero && gameHwnd == GetForegroundWindow();
        }

        [DllImport("user32.dll")]
        static extern IntPtr GetForegroundWindow();

        IntPtr Hook(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && (wParam == (IntPtr)WM_KEYDOWN || wParam == (IntPtr)WM_SYSKEYDOWN))
            {
                try
                {
                    KBDLLHOOKSTRUCT info = (KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(KBDLLHOOKSTRUCT));
                    bool injected = (info.flags & 0x10) != 0;
                    if (!injected && GameForeground())
                    {
                        Keys k = (Keys)info.vkCode;
                        for (int i = 0; i < 6; i++)
                        {
                            if (EmojiKeys[i] == k)
                            {
                                Action<int> h = OnEmojiKey;
                                if (h != null) h(i);
                                break;
                            }
                        }
                    }
                }
                catch { }
            }
            return CallNextHookEx(hookId, nCode, wParam, lParam);
        }
    }
}
