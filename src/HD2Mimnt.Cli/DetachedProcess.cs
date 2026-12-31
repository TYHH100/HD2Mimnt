using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace HD2Mimnt.Cli;

/// <summary>
/// 以不持有调用方标准句柄的方式启动分离进程。Windows 走 CreateProcessW(bInheritHandles=FALSE)；
/// Linux 经 /bin/sh 把 stdin/stdout/stderr 重定向到 /dev/null，再用 setsid -f 脱离当前会话。
/// 否则 CLI 从 bash 管道/重定向启动时，serve/ui 持有管道写端会让上游永远等不到 EOF。
/// </summary>
internal static class DetachedProcess
{
    private const uint CreateNoWindow = 0x08000000;
    private const uint CreateUnicodeEnvironment = 0x00000400;

    public static bool Start(string exe, string arguments, string? workingDirectory)
    {
        if (OperatingSystem.IsWindows())
            return StartWindows(exe, arguments, workingDirectory);
        if (OperatingSystem.IsLinux())
            return StartLinux(exe, arguments, workingDirectory);
        return false;
    }

    private static bool StartWindows(string exe, string arguments, string? workingDirectory)
    {
        var si = new STARTUPINFOW { Cb = Marshal.SizeOf<STARTUPINFOW>() };
        PROCESS_INFORMATION pi = default;
        try
        {
            return CreateProcessW(exe, $"\"{exe}\" {arguments}", IntPtr.Zero, IntPtr.Zero,
                bInheritHandles: false, CreateNoWindow | CreateUnicodeEnvironment,
                IntPtr.Zero, workingDirectory, ref si, out pi);
        }
        finally
        {
            // 进程/线程句柄用不到（分离式启动，不等退出）；不管成败都要关闭，避免泄漏内核句柄。
            if (pi.hProcess != IntPtr.Zero) CloseHandle(pi.hProcess);
            if (pi.hThread != IntPtr.Zero) CloseHandle(pi.hThread);
        }
    }

    private static bool StartLinux(string exe, string arguments, string? workingDirectory)
    {
        var startInfo = new ProcessStartInfo("/bin/sh")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory) ? "/" : workingDirectory
        };
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(
            "exec 0</dev/null 1>/dev/null 2>/dev/null\n" +
            "if command -v setsid >/dev/null 2>&1; then exec setsid -f -- \"$@\"; fi\n" +
            "exec \"$@\"");
        startInfo.ArgumentList.Add("sh");
        startInfo.ArgumentList.Add(exe);
        foreach (var argument in SplitArguments(arguments))
            startInfo.ArgumentList.Add(argument);
        try
        {
            using var process = Process.Start(startInfo);
            return process is not null;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException)
        {
            return false;
        }
    }

    /// <summary>把命令行字符串拆成参数列表；支持双引号包裹空白，供 Linux 分支经 "$@" 传递。</summary>
    internal static IReadOnlyList<string> SplitArguments(string arguments)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(arguments))
            return result;

        var current = new StringBuilder();
        var inQuotes = false;
        var hasToken = false;
        foreach (var ch in arguments)
        {
            if (ch == '"')
            {
                inQuotes = !inQuotes;
                hasToken = true;
                continue;
            }
            if (char.IsWhiteSpace(ch) && !inQuotes)
            {
                if (hasToken)
                {
                    result.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                }
                continue;
            }
            current.Append(ch);
            hasToken = true;
        }
        if (hasToken)
            result.Add(current.ToString());
        return result;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFOW
    {
        public int Cb;
        public IntPtr lpReserved;
        public IntPtr lpDesktop;
        public IntPtr lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public ushort wShowWindow;
        public ushort cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern bool CreateProcessW(string? lpApplicationName, string lpCommandLine,
        IntPtr lpProcessAttributes, IntPtr lpThreadAttributes, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
        uint dwCreationFlags, IntPtr lpEnvironment, string? lpCurrentDirectory,
        ref STARTUPINFOW lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern bool CloseHandle(IntPtr hObject);
}
