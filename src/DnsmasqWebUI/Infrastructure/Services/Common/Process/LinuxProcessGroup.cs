using System.ComponentModel;
using System.Runtime.InteropServices;

namespace DnsmasqWebUI.Infrastructure.Services.Common.Process;

/// <summary>
/// Minimal Linux process-group operations used for commands that this process starts through
/// <c>setsid</c>. A negative pid addresses the whole process group, rather than only the shell
/// process which may already have spawned children.
/// </summary>
internal static class LinuxProcessGroup
{
    private const int SigTerm = 15;
    private const int SigKill = 9;
    private const int Esrch = 3;
    private const int Eperm = 1;

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int signal);

    [DllImport("libc", SetLastError = true)]
    private static extern int getpgid(int pid);

    public static bool IsGroupLeader(int processId) => getpgid(processId) == processId;

    public static bool TryTerminate(int processGroupId) => TrySignal(processGroupId, SigTerm);

    public static bool TryKill(int processGroupId) => TrySignal(processGroupId, SigKill);

    public static bool Exists(int processGroupId)
    {
        if (kill(-processGroupId, 0) == 0)
            return true;

        var error = Marshal.GetLastWin32Error();
        return error == Eperm;
    }

    private static bool TrySignal(int processGroupId, int signal)
    {
        if (kill(-processGroupId, signal) == 0)
            return true;

        var error = Marshal.GetLastWin32Error();
        if (error == Esrch)
            return true;

        if (error == Eperm)
            return false;

        throw new Win32Exception(error, $"Could not signal process group {processGroupId}.");
    }
}
