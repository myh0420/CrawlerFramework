using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CrawlerFramework.CrawlerDesktop;

/// <summary>
/// 把后端子进程绑进一个 Job Object，并设置「Job 句柄关闭时结束其中所有进程」。
///
/// <para>
/// 为什么需要它：窗口被任务管理器强杀时，托管代码里任何 finally / Dispose 都不会执行，
/// 单纯 <c>Kill(entireProcessTree)</c> 帮不上忙 —— 结果是留下一个没人管、却还占着 5180 的后端。
/// 有了这层，壳一没，后端跟着没。
/// </para>
/// <para>
/// 创建失败时返回 <see langword="null"/>，外层按「没有这层保护」继续跑，不因此挡住启动。
/// </para>
/// </summary>
internal sealed class BackendJob : IDisposable
{
    private const int JobObjectExtendedLimitInformationClass = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x2000;

    private readonly IntPtr _handle;
    private bool _disposed;

    private BackendJob(IntPtr handle) => _handle = handle;

    /// <summary>创建一个「句柄关闭即杀进程」的 Job；失败返回 null。</summary>
    public static BackendJob? TryCreate()
    {
        var handle = CreateJobObject(IntPtr.Zero, null);
        if (handle == IntPtr.Zero)
        {
            return null;
        }

        var size = Marshal.SizeOf<JobObjectExtendedLimitInformation>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            var info = default(JobObjectExtendedLimitInformation);
            info.BasicLimitInformation.LimitFlags = JobObjectLimitKillOnJobClose;
            Marshal.StructureToPtr(info, buffer, fDeleteOld: false);

            if (!SetInformationJobObject(handle, JobObjectExtendedLimitInformationClass, buffer, (uint)size))
            {
                CloseHandle(handle);

                return null;
            }
        }
        catch
        {
            CloseHandle(handle);

            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        return new BackendJob(handle);
    }

    /// <summary>把一个已启动的进程放进 Job。</summary>
    public bool Assign(Process process)
    {
        try
        {
            return AssignProcessToJobObject(_handle, process.Handle);
        }
        catch
        {
            return false;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CloseHandle(_handle);
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObject(IntPtr jobAttributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint infoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }
}
