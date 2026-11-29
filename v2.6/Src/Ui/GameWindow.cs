using System;
using System.Diagnostics;

namespace VsLan
{
    /// <summary>游戏窗口/进程探测（叠加层定位用）</summary>
    internal static class GameWindow
    {
        public static bool GameAlive()
        {
            try
            {
                foreach (Process p in Process.GetProcesses())
                {
                    try
                    {
                        string n = p.ProcessName;
                        if (n.IndexOf("VSLan", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                        if (n.IndexOf("LANBridge", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                        if (n.IndexOf("Bleach", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            n.IndexOf("Naruto", StringComparison.OrdinalIgnoreCase) >= 0)
                            return true;
                    }
                    catch { }
                    finally { try { p.Dispose(); } catch { } }
                }
            }
            catch { }
            return false;
        }

        public static IntPtr Find()
        {
            try
            {
                int me = Process.GetCurrentProcess().Id;
                foreach (Process p in Process.GetProcesses())
                {
                    try
                    {
                        if (p.Id == me) continue;
                        if (p.MainWindowHandle == IntPtr.Zero) continue;
                        string n = p.ProcessName;
                        if (n.IndexOf("VSLan", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                        if (n.IndexOf("LANBridge", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                        string t = p.MainWindowTitle;
                        if (t != null && t.IndexOf("联机助手", StringComparison.Ordinal) >= 0) continue;
                        if (n.IndexOf("Bleach", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            n.IndexOf("Naruto", StringComparison.OrdinalIgnoreCase) >= 0)
                            return p.MainWindowHandle;
                        if (t != null && (t.IndexOf("死神", StringComparison.Ordinal) >= 0 ||
                                          t.IndexOf("火影", StringComparison.Ordinal) >= 0))
                            return p.MainWindowHandle;
                    }
                    catch { }
                    finally { try { p.Dispose(); } catch { } }
                }
            }
            catch { }
            return IntPtr.Zero;
        }
    }
}
