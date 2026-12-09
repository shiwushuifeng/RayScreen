// RayScreen — 内嵌虚拟显示器（VDD）驱动
//
// 驱动包（MttVDD.dll / .inf / .cat / vdd_settings.xml）以资源形式嵌在 exe 里，
// 首次运行时解包、用 pnputil 装包、再用 SetupAPI 建一个 ROOT\MttVDD 设备节点。
// 因此发布物就是 exe 本身，不再需要独立的安装脚本或驱动目录。
using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

static class Vdd
{
    public const string DeviceId = @"ROOT\MTTVDD\0000";
    const string DeviceKeyPath = @"SYSTEM\CurrentControlSet\Enum\ROOT\MTTVDD\0000";
    const string HardwareId = @"Root\MttVDD";
    const string ConfigDir = @"C:\VirtualDisplayDriver";
    const string DataDir = @"C:\ProgramData\RayScreen";
    const string MarkerFile = @"C:\ProgramData\RayScreen\vdd-package.txt";

    static readonly string[] ResourceNames = new string[]
    {
        "RayScreen.MttVDD.dll",
        "RayScreen.MttVDD.inf",
        "RayScreen.mttvdd.cat",
        "RayScreen.vdd_settings.xml"
    };

    static readonly string[] FileNames = new string[]
    {
        "MttVDD.dll",
        "MttVDD.inf",
        "mttvdd.cat",
        "vdd_settings.xml"
    };

    /// <summary>虚拟显示设备节点是否已在系统里注册。</summary>
    public static bool Installed
    {
        get
        {
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(DeviceKeyPath))
                    return k != null;
            }
            catch { return false; }
        }
    }

    /// <summary>驱动读取的配置文件是否存在。</summary>
    public static bool ConfigPresent
    {
        get
        {
            try { return File.Exists(Path.Combine(ConfigDir, "vdd_settings.xml")); }
            catch { return false; }
        }
    }

    /// <summary>给 --vdd-info / 自检用的可读状态。</summary>
    public static string Describe()
    {
        StringBuilder sb = new StringBuilder();
        sb.AppendLine("虚拟显示器驱动 : " + (Installed ? "已安装" : "未安装"));
        sb.AppendLine("设备实例       : " + DeviceId + (Installed ? "" : "（不存在）"));

        bool visible = false;
        string name = "";
        try { visible = VScreen.Probe(); name = VScreen.VirtualName; } catch { }
        sb.AppendLine("当前显示输出   : " + (visible ? "可见 · " + name : "不可见"));
        sb.AppendLine("配置文件       : " + (ConfigPresent
            ? Path.Combine(ConfigDir, "vdd_settings.xml")
            : "缺失（" + Path.Combine(ConfigDir, "vdd_settings.xml") + "）"));

        sb.AppendLine("内嵌资源       :");
        Assembly asm = Assembly.GetExecutingAssembly();
        for (int i = 0; i < ResourceNames.Length; i++)
        {
            long len = -1;
            try
            {
                using (Stream s = asm.GetManifestResourceStream(ResourceNames[i]))
                    if (s != null) len = s.Length;
            }
            catch { }
            sb.AppendLine("  " + FileNames[i] + " : " + (len >= 0 ? len + " 字节" : "缺失"));
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>安装驱动 + 建设备 + 写配置。已安装时直接返回 true。</summary>
    public static bool Install(out string message)
    {
        try
        {
            if (Installed)
            {
                message = "虚拟显示器已安装，跳过。";
                return true;
            }

            string dir = ExtractResources();
            string inf = Path.Combine(dir, "MttVDD.inf");

            // 1) 把驱动包加入驱动库（同时校验签名）
            string output;
            int rc = RunTool("pnputil.exe", "/add-driver \"" + inf + "\" /install", out output);
            if (rc != 0)
            {
                message = "驱动包安装失败（pnputil 返回 " + rc + "）。\n" + Tail(output);
                return false;
            }

            // 2) 记下发布名（形如 oem42.inf），卸载时只删这一条
            string pkg = MatchPackage(output);
            if (pkg == null)
            {
                string dump;
                RunTool("pnputil.exe", "/enum-drivers", out dump);
                pkg = MatchPackage(dump);
            }
            if (pkg != null) SaveMarker(pkg);

            // 3) 创建根枚举设备节点并绑定驱动
            string setupMsg;
            int drc = SetupApi.Install(inf, HardwareId, out setupMsg);
            if (drc != 0)
            {
                message = "创建虚拟显示设备失败：" + setupMsg;
                return false;
            }

            // 4) 驱动从固定目录读配置
            try
            {
                Directory.CreateDirectory(ConfigDir);
                string cfgDst = Path.Combine(ConfigDir, "vdd_settings.xml");
                string cfgSrc = Path.Combine(dir, "vdd_settings.xml");
                if (!File.Exists(cfgDst) && File.Exists(cfgSrc))
                    File.Copy(cfgSrc, cfgDst);
            }
            catch { }

            bool visible = WaitVisible(15);
            message = visible
                ? "虚拟显示器已安装并就绪。"
                : "驱动已安装，但虚拟屏暂未出现；重新启用设备或重启后生效。";
            return true;
        }
        catch (Exception e)
        {
            message = "安装失败：" + e.Message;
            return false;
        }
    }

    /// <summary>移除设备、驱动包、配置目录。程序文件本身请手动删除。</summary>
    public static bool Uninstall(out string message)
    {
        StringBuilder sb = new StringBuilder();
        try
        {
            if (Installed)
            {
                string o;
                int rc = RunTool("pnputil.exe", "/remove-device \"" + DeviceId + "\" /subtree", out o);
                if (rc != 0)
                    rc = RunTool("pnputil.exe", "/remove-device \"" + DeviceId + "\"", out o);
                sb.AppendLine("移除设备 " + DeviceId + " → " + rc);
            }
            else
            {
                sb.AppendLine("没有发现虚拟显示设备。");
            }

            string pkg = ReadMarker();
            if (pkg == null)
            {
                string dump;
                RunTool("pnputil.exe", "/enum-drivers", out dump);
                pkg = MatchPackage(dump);
            }
            if (pkg != null)
            {
                string o;
                int rc = RunTool("pnputil.exe", "/delete-driver " + pkg + " /uninstall /force", out o);
                sb.AppendLine("删除驱动包 " + pkg + " → " + rc);
            }
            else
            {
                sb.AppendLine("驱动库里没有 mttvdd 驱动包。");
            }

            TryDeleteDir(ConfigDir);
            TryDeleteDir(DataDir);
            sb.AppendLine("已清理 " + ConfigDir + " 与 " + DataDir);
            sb.AppendLine("现在可以直接删除 RayScreen 的 exe。");

            message = sb.ToString().TrimEnd();
            return true;
        }
        catch (Exception e)
        {
            message = "卸载失败：" + e.Message;
            return false;
        }
    }

    static string ExtractResources()
    {
        string dir = Path.Combine(Path.GetTempPath(), "RayScreen-vdd");
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
        catch { }
        Directory.CreateDirectory(dir);

        Assembly asm = Assembly.GetExecutingAssembly();
        for (int i = 0; i < ResourceNames.Length; i++)
        {
            using (Stream s = asm.GetManifestResourceStream(ResourceNames[i]))
            {
                if (s == null)
                    throw new InvalidOperationException("exe 中缺少内嵌资源 " + ResourceNames[i]);
                using (FileStream f = File.Create(Path.Combine(dir, FileNames[i])))
                {
                    byte[] buf = new byte[81920];
                    int n;
                    while ((n = s.Read(buf, 0, buf.Length)) > 0)
                        f.Write(buf, 0, n);
                }
            }
        }
        return dir;
    }

    static int RunTool(string exe, string args, out string output)
    {
        output = "";
        try
        {
            ProcessStartInfo psi = new ProcessStartInfo(exe, args);
            psi.UseShellExecute = false;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.CreateNoWindow = true;
            using (Process p = Process.Start(psi))
            {
                string so = p.StandardOutput.ReadToEnd();
                string se = p.StandardError.ReadToEnd();
                p.WaitForExit();
                output = (so + se).Trim();
                return p.ExitCode;
            }
        }
        catch (Exception e)
        {
            output = e.Message;
            return -1;
        }
    }

    static string MatchPackage(string text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        Match m = Regex.Match(text, @"(oem\d+\.inf)(?s).{0,400}?MttVDD",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);
        return m.Success ? m.Groups[1].Value : null;
    }

    static void SaveMarker(string pkg)
    {
        try
        {
            Directory.CreateDirectory(DataDir);
            File.WriteAllText(MarkerFile, pkg, Encoding.ASCII);
        }
        catch { }
    }

    static string ReadMarker()
    {
        try
        {
            if (!File.Exists(MarkerFile)) return null;
            string s = File.ReadAllText(MarkerFile).Trim();
            Match m = Regex.Match(s, @"oem\d+\.inf", RegexOptions.IgnoreCase);
            return m.Success ? m.Value : null;
        }
        catch { return null; }
    }

    static bool WaitVisible(int seconds)
    {
        for (int i = 0; i < seconds * 2; i++)
        {
            try { if (VScreen.Probe()) return true; }
            catch { }
            Thread.Sleep(500);
        }
        return false;
    }

    static void TryDeleteDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
        catch { }
    }

    static string Tail(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        s = s.Replace("\r\n", " | ").Replace("\n", " | ").Trim();
        return s.Length > 400 ? s.Substring(s.Length - 400) : s;
    }

    // ---- SetupAPI：创建根枚举设备节点 ----
    static class SetupApi
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct SP_DEVINFO_DATA
        {
            public uint cbSize;
            public Guid ClassGuid;
            public uint DevInst;
            public IntPtr Reserved;
        }

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool SetupDiGetINFClassW(string infName, ref Guid classGuid, StringBuilder className,
            uint classNameSize, out uint requiredSize);

        [DllImport("setupapi.dll", SetLastError = true)]
        static extern IntPtr SetupDiCreateDeviceInfoList(ref Guid classGuid, IntPtr hwndParent);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool SetupDiCreateDeviceInfoW(IntPtr set, string deviceName, ref Guid classGuid,
            string description, IntPtr hwndParent, uint creationFlags, ref SP_DEVINFO_DATA data);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool SetupDiSetDeviceRegistryPropertyW(IntPtr set, ref SP_DEVINFO_DATA data,
            uint property, byte[] buffer, uint size);

        [DllImport("setupapi.dll", SetLastError = true)]
        static extern bool SetupDiCallClassInstaller(uint function, IntPtr set, ref SP_DEVINFO_DATA data);

        [DllImport("setupapi.dll", SetLastError = true)]
        static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

        [DllImport("newdev.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool UpdateDriverForPlugAndPlayDevicesW(IntPtr hwnd, string hardwareId, string infPath,
            uint flags, out bool reboot);

        const uint DIF_REGISTERDEVICE = 0x19;
        const uint SPDRP_HARDWAREID = 0x1;
        const uint DICD_GENERATE_ID = 0x1;
        const uint INSTALLFLAG_FORCE = 0x1;

        public static int Install(string inf, string hwid, out string message)
        {
            message = null;
            Guid classGuid = Guid.Empty;
            StringBuilder className = new StringBuilder(64);
            uint required;
            if (!SetupDiGetINFClassW(inf, ref classGuid, className, 64, out required))
            {
                message = "SetupDiGetINFClass " + Marshal.GetLastWin32Error();
                return 3;
            }

            IntPtr set = SetupDiCreateDeviceInfoList(ref classGuid, IntPtr.Zero);
            if (set == IntPtr.Zero || set == new IntPtr(-1))
            {
                message = "SetupDiCreateDeviceInfoList " + Marshal.GetLastWin32Error();
                return 4;
            }

            SP_DEVINFO_DATA did = new SP_DEVINFO_DATA();
            did.cbSize = (uint)Marshal.SizeOf(typeof(SP_DEVINFO_DATA));

            if (!SetupDiCreateDeviceInfoW(set, "MttVDD", ref classGuid, "Virtual Display Driver",
                IntPtr.Zero, DICD_GENERATE_ID, ref did))
            {
                message = "SetupDiCreateDeviceInfo " + Marshal.GetLastWin32Error();
                SetupDiDestroyDeviceInfoList(set);
                return 5;
            }

            byte[] hwidBytes = Encoding.Unicode.GetBytes(hwid + "\0\0");
            if (!SetupDiSetDeviceRegistryPropertyW(set, ref did, SPDRP_HARDWAREID, hwidBytes, (uint)hwidBytes.Length))
            {
                message = "SetupDiSetDeviceRegistryProperty " + Marshal.GetLastWin32Error();
                SetupDiDestroyDeviceInfoList(set);
                return 6;
            }

            if (!SetupDiCallClassInstaller(DIF_REGISTERDEVICE, set, ref did))
            {
                message = "DIF_REGISTERDEVICE " + Marshal.GetLastWin32Error();
                SetupDiDestroyDeviceInfoList(set);
                return 7;
            }

            SetupDiDestroyDeviceInfoList(set);

            bool reboot;
            if (!UpdateDriverForPlugAndPlayDevicesW(IntPtr.Zero, hwid, inf, INSTALLFLAG_FORCE, out reboot))
            {
                message = "UpdateDriverForPlugAndPlayDevices " + Marshal.GetLastWin32Error();
                return 8;
            }

            message = "reboot required = " + reboot;
            return 0;
        }
    }
}
