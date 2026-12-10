using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace NextShare.HuaweiShare;

/// <summary>
/// 当 5684 端口起不来时，把「到底谁占了它」查清楚。
///
/// 这个端口上的失败几乎都不是权限问题：要么被别的程序独占（华为电脑管家的分享服务最典型），
/// 要么落在 Hyper-V / WinNAT 保留的端口段里。两种情况用「管理员身份运行」都解决不了，
/// 所以直接把真实原因和对应的处理办法告诉用户，比让他反复试权限有用。
/// </summary>
public static class HuaweiPortDiagnostics
{
    /// <summary>描述某个 UDP 端口的占用者；没人占用返回 null。</summary>
    public static string? DescribeUdpOwner(int port)
    {
        foreach (UdpEndpoint endpoint in EnumerateUdpEndpoints())
        {
            if (endpoint.Port != port)
            {
                continue;
            }

            if (endpoint.OwnerPid == 0)
            {
                return "系统进程";
            }

            try
            {
                using Process process = Process.GetProcessById((int)endpoint.OwnerPid);
                return $"{process.ProcessName}（PID {endpoint.OwnerPid}）";
            }
            catch (ArgumentException)
            {
                return $"PID {endpoint.OwnerPid}";
            }
            catch (InvalidOperationException)
            {
                return $"PID {endpoint.OwnerPid}";
            }
        }

        return null;
    }

    /// <summary>端口是否落在系统保留（排除）的端口段里。</summary>
    public static bool IsPortReserved(int port)
    {
        try
        {
            var start = new ProcessStartInfo("netsh", "interface ipv4 show excludedportrange protocol=udp")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using Process process = Process.Start(start) ?? throw new InvalidOperationException();
            string output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(3000);
            return IsPortInExcludedRange(output, port);
        }
        catch (Exception)
        {
            // 拿不到保留段信息不影响主流程，调用方会退回到通用建议。
        }

        return false;
    }

    /// <summary>
    /// 解析 netsh 的端口排除表。表格两列分别是起始端口与结束端口，
    /// 不是「起始 + 长度」——当成长度会算错整段范围，把正常端口也判成保留。
    /// </summary>
    public static bool IsPortInExcludedRange(string netshOutput, int port)
    {
        foreach (string line in netshOutput.Split('\n'))
        {
            string[] parts = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
            {
                continue;
            }

            if (!int.TryParse(parts[0], out int first) || !int.TryParse(parts[1], out int last))
            {
                continue;
            }

            if (port >= first && port <= last)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>把这个端口的启动失败翻译成用户能照着做的说明。</summary>
    public static string Explain(SocketException exception, int port)
    {
        string owner = DescribeUdpOwner(port) ?? "另一个程序";
        string code = $"0x{exception.SocketErrorCode}";

        if (IsPortReserved(port))
        {
            return $"端口 {port} 落在系统为 Hyper-V / WSL / Docker 保留的端口段里，任何程序（包括管理员）都绑不上。" +
                   "这不是权限问题，关闭杀毒软件或用管理员身份运行都不会有用。" +
                   "可以关闭 Hyper-V 或 WSL 后重启，或用 netsh 把这个端口从保留段里排除。";
        }

        if (!string.IsNullOrEmpty(DescribeUdpOwner(port)))
        {
            return $"端口 {port} 已被 {owner} 占用。华为电脑管家的「华为分享 / 多屏协同」服务最常占这个端口。" +
                   "这不是权限问题，关闭杀毒软件或用管理员身份运行都不会有用。" +
                   "请退出该程序（或在它的设置里关掉华为分享）后重新打开本功能。";
        }

        return $"端口 {port} 无法绑定（{code}）。若装了第三方防火墙或安全软件，" +
               $"请放行本程序的 UDP {port} 入站；否则确认没有别的软件正在使用这个端口。";
    }

    private readonly record struct UdpEndpoint(uint Port, uint OwnerPid);

    private static List<UdpEndpoint> EnumerateUdpEndpoints()
    {
        var endpoints = new List<UdpEndpoint>();
        int size = 0;
        GetExtendedUdpTable(IntPtr.Zero, ref size, false, AfInet, UdpTableOwnerPid, 0);
        if (size <= 0)
        {
            return endpoints;
        }

        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedUdpTable(buffer, ref size, false, AfInet, UdpTableOwnerPid, 0) != 0)
            {
                return endpoints;
            }

            int count = Marshal.ReadInt32(buffer);
            int rowSize = Marshal.SizeOf<UdpRowOwnerPid>();
            IntPtr row = IntPtr.Add(buffer, 4);
            for (int index = 0; index < count; index++)
            {
                UdpRowOwnerPid entry = Marshal.PtrToStructure<UdpRowOwnerPid>(IntPtr.Add(row, index * rowSize));
                // 端口字段是网络字节序，只取低 16 位再换回主机序。
                uint port = (uint)(((entry.LocalPort & 0xFF) << 8) | ((entry.LocalPort >> 8) & 0xFF));
                endpoints.Add(new UdpEndpoint(port, entry.OwningPid));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        return endpoints;
    }

    private const int AfInet = 2;
    private const int UdpTableOwnerPid = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct UdpRowOwnerPid
    {
        public uint LocalAddress;
        public uint LocalPort;
        public uint OwningPid;
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedUdpTable(IntPtr table, ref int size, bool order, int family, int tableClass, int reserved);
}
