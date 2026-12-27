using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Meridian.ProcessIsolation;

/// <summary>
/// Resource ceilings applied to a contained process tree. Windows Job Objects enforce all three
/// ceilings in the kernel. Other platforms retain recursive lifecycle containment and aggregate
/// observation, but cannot claim the same hard-limit guarantee through this component.
/// </summary>
public sealed record ContainedProcessLimits(
    long MaxAggregateMemoryBytes,
    TimeSpan MaxAggregateCpuTime,
    int MaxActiveProcesses,
    bool RequireHardLimits = false)
{
    public static ContainedProcessLimits None { get; } = new(0, TimeSpan.Zero, 0);

    internal bool HasResourceLimits =>
        MaxAggregateMemoryBytes > 0 || MaxAggregateCpuTime > TimeSpan.Zero || MaxActiveProcesses > 0;

    internal void Validate()
    {
        if (MaxAggregateMemoryBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(MaxAggregateMemoryBytes));
        if (MaxAggregateCpuTime < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(MaxAggregateCpuTime));
        if (MaxActiveProcesses < 0)
            throw new ArgumentOutOfRangeException(nameof(MaxActiveProcesses));
        if (RequireHardLimits && !OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException(
                "Hard contained-process memory, CPU, and process-count limits require Windows Job Objects.");
        }
    }
}

/// <summary>Aggregate resource observation for the root process and known descendants.</summary>
public readonly record struct ContainedProcessResourceSnapshot(
    long CurrentMemoryBytes,
    long PeakMemoryBytes,
    TimeSpan CpuTime,
    int ActiveProcessCount,
    bool HardLimitsApplied);

/// <summary>
/// Owns a child process and the smallest reusable containment boundary needed by
/// untrusted-workload clients. Windows children are assigned to a kill-on-close Job Object;
/// other platforms use the runtime's recursive process-tree termination support.
/// </summary>
/// <remarks>
/// This is process lifecycle containment, not an operating-system security sandbox. On
/// non-Windows platforms, and during the short Windows interval between start and Job
/// assignment, a deliberately escaping descendant can race containment.
/// </remarks>
public sealed class ContainedProcess : IAsyncDisposable, IDisposable
{
    private static readonly TimeSpan DefaultTerminationGrace = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Serializes child-process creation across the host. A child inherits every inheritable
    /// handle open at the moment it is forked, so a caller that creates inheritable handles for
    /// one child (for example anonymous protocol pipes) holds this lock from creating them until
    /// it has closed its local copies. Any other spawn that goes through this lock then cannot
    /// receive those handles. The lock is reentrant, so such a caller can still call
    /// <see cref="Start"/> while holding it.
    /// </summary>
    private static readonly Lock SpawnLock = new();
    private readonly SafeJobHandle? _windowsJob;
    private readonly bool _hardLimitsApplied;
    private int _terminationRequested;
    private bool _disposed;

    private ContainedProcess(Process process, SafeJobHandle? windowsJob, bool hardLimitsApplied)
    {
        Process = process;
        _windowsJob = windowsJob;
        _hardLimitsApplied = hardLimitsApplied;
    }

    /// <summary>The root child process.</summary>
    public Process Process { get; }

    /// <summary>
    /// Enters the process-wide spawn lock. Hold the returned scope from the moment inheritable
    /// handles meant for one child are created until the local copies of those handles are closed.
    /// Keep the region synchronous: the scope cannot cross an <c>await</c>.
    /// </summary>
    public static Lock.Scope EnterSpawnScope() => SpawnLock.EnterScope();

    /// <summary>
    /// Starts a child without shell interpretation and establishes platform containment.
    /// The executable path must already be absolute and resolved by the caller.
    /// </summary>
    public static ContainedProcess Start(
        ProcessStartInfo startInfo,
        ContainedProcessLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        limits ??= ContainedProcessLimits.None;
        limits.Validate();

        if (startInfo.UseShellExecute)
            throw new ArgumentException("Contained processes cannot use shell execution.", nameof(startInfo));
        if (!Path.IsPathFullyQualified(startInfo.FileName) || !File.Exists(startInfo.FileName))
        {
            throw new FileNotFoundException(
                "Contained process executable must be an existing absolute path.",
                startInfo.FileName);
        }
        if (!startInfo.RedirectStandardOutput || !startInfo.RedirectStandardError)
        {
            throw new ArgumentException(
                "Contained processes must redirect stdout and stderr so callers can bound both streams.",
                nameof(startInfo));
        }

        Process process;
        using (SpawnLock.EnterScope())
        {
            process = System.Diagnostics.Process.Start(startInfo)
                ?? throw new InvalidOperationException("The contained process could not be started.");
        }

        SafeJobHandle? job = null;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                job = WindowsJob.Create(limits);
                if (!WindowsJob.AssignProcessToJobObject(job, process.Handle))
                {
                    throw new Win32Exception(
                        Marshal.GetLastPInvokeError(),
                        $"Could not assign child process {process.Id} to its Windows Job Object.");
                }
            }

            return new ContainedProcess(
                process,
                job,
                hardLimitsApplied: OperatingSystem.IsWindows() && limits.HasResourceLimits);
        }
        catch
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Preserve the containment-establishment failure.
            }

            job?.Dispose();
            process.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Reads aggregate resource usage. Windows values come from the Job Object and therefore cover
    /// descendants. Linux values are summed from the root's <c>/proc</c> child tree. Other platforms
    /// fall back to the root process and report that hard limits were not applied.
    /// </summary>
    public ContainedProcessResourceSnapshot GetResourceSnapshot()
    {
        if (_windowsJob is not null && !_windowsJob.IsClosed && !_windowsJob.IsInvalid &&
            WindowsJob.TryReadResourceSnapshot(_windowsJob, _hardLimitsApplied, out var windowsSnapshot))
        {
            return windowsSnapshot;
        }

        if (OperatingSystem.IsLinux() &&
            LinuxProcessTree.TryReadResourceSnapshot(Process.Id, out var linuxSnapshot))
        {
            return linuxSnapshot;
        }

        try
        {
            Process.Refresh();
            return new ContainedProcessResourceSnapshot(
                Math.Max(0, Process.WorkingSet64),
                Math.Max(0, Process.PeakWorkingSet64),
                Process.TotalProcessorTime,
                Process.HasExited ? 0 : 1,
                _hardLimitsApplied);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            return new ContainedProcessResourceSnapshot(0, 0, TimeSpan.Zero, 0, _hardLimitsApplied);
        }
    }

    /// <summary>
    /// Describes what a resource observation measured, for limit diagnostics. On Linux it lists the
    /// resident memory of every process in the contained tree, so a tripped limit names the process
    /// that carried the reading. Other platforms report the aggregate snapshot only.
    /// </summary>
    public string DescribeResourceUsage()
    {
        if (OperatingSystem.IsLinux() && (_windowsJob is null || _windowsJob.IsInvalid))
        {
            var breakdown = new List<(int ProcessId, long ResidentBytes)>();
            if (LinuxProcessTree.TryReadResourceSnapshot(Process.Id, out var linuxSnapshot, breakdown))
            {
                var processes = string.Join(
                    ", ",
                    breakdown.Select(entry => string.Create(
                        CultureInfo.InvariantCulture,
                        $"pid {entry.ProcessId} = {entry.ResidentBytes}")));
                return string.Create(
                    CultureInfo.InvariantCulture,
                    $"{linuxSnapshot.ActiveProcessCount} process(es), {linuxSnapshot.CurrentMemoryBytes} bytes resident: {processes}");
            }
        }

        var snapshot = GetResourceSnapshot();
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{snapshot.ActiveProcessCount} process(es), current {snapshot.CurrentMemoryBytes} bytes, " +
            $"peak {snapshot.PeakMemoryBytes} bytes");
    }

    /// <summary>Requests termination of the complete contained child tree.</summary>
    public async Task TerminateAsync(TimeSpan? grace = null)
    {
        if (Interlocked.Exchange(ref _terminationRequested, 1) != 0)
        {
            await WaitForExitBestEffortAsync(grace ?? DefaultTerminationGrace).ConfigureAwait(false);
            return;
        }

        try
        {
            if (_windowsJob is not null && !_windowsJob.IsClosed && !_windowsJob.IsInvalid)
            {
                if (!WindowsJob.TerminateJobObject(_windowsJob, 1))
                {
                    var error = Marshal.GetLastPInvokeError();
                    if (!Process.HasExited)
                        throw new Win32Exception(error, "Could not terminate the Windows Job Object.");
                }
            }
            else if (!Process.HasExited)
            {
                Process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException) when (Process.HasExited)
        {
            // The process exited between observation and termination.
        }

        await WaitForExitBestEffortAsync(grace ?? DefaultTerminationGrace).ConfigureAwait(false);
    }

    private async Task WaitForExitBestEffortAsync(TimeSpan grace)
    {
        if (Process.HasExited)
            return;

        using var deadline = new CancellationTokenSource(grace);
        try
        {
            await Process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            if (!Process.HasExited)
            {
                try
                {
                    Process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException) when (Process.HasExited)
                {
                    // Already gone.
                }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        if (!Process.HasExited)
            TerminateAsync().GetAwaiter().GetResult();
        _windowsJob?.Dispose();
        Process.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        _disposed = true;
        if (!Process.HasExited)
            await TerminateAsync().ConfigureAwait(false);
        _windowsJob?.Dispose();
        Process.Dispose();
    }

    private static class WindowsJob
    {
        private const uint JobObjectLimitJobTime = 0x00000004;
        private const uint JobObjectLimitActiveProcess = 0x00000008;
        private const uint JobObjectLimitJobMemory = 0x00000200;
        private const uint JobObjectLimitKillOnJobClose = 0x00002000;
        private const int JobObjectBasicAccountingInformationClass = 1;
        private const int JobObjectExtendedLimitInformationClass = 9;
        private const int JobObjectMemoryUsageInformationClass = 28;

        public static SafeJobHandle Create(ContainedProcessLimits limits)
        {
            var handle = CreateJobObject(IntPtr.Zero, null);
            if (handle.IsInvalid)
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not create a Windows Job Object.");

            var limitFlags = JobObjectLimitKillOnJobClose;
            var information = new JobObjectExtendedLimitInformation
            {
                BasicLimitInformation = new JobObjectBasicLimitInformation
                {
                    LimitFlags = limitFlags
                }
            };

            if (limits.MaxAggregateMemoryBytes > 0)
            {
                information.JobMemoryLimit = checked((UIntPtr)(ulong)limits.MaxAggregateMemoryBytes);
                information.BasicLimitInformation.LimitFlags |= JobObjectLimitJobMemory;
            }
            if (limits.MaxAggregateCpuTime > TimeSpan.Zero)
            {
                information.BasicLimitInformation.PerJobUserTimeLimit = limits.MaxAggregateCpuTime.Ticks;
                information.BasicLimitInformation.LimitFlags |= JobObjectLimitJobTime;
            }
            if (limits.MaxActiveProcesses > 0)
            {
                information.BasicLimitInformation.ActiveProcessLimit = checked((uint)limits.MaxActiveProcesses);
                information.BasicLimitInformation.LimitFlags |= JobObjectLimitActiveProcess;
            }

            if (!SetInformationJobObject(
                    handle,
                    JobObjectExtendedLimitInformationClass,
                    ref information,
                    (uint)Marshal.SizeOf<JobObjectExtendedLimitInformation>()))
            {
                var error = Marshal.GetLastPInvokeError();
                handle.Dispose();
                throw new Win32Exception(error, "Could not configure kill-on-close Windows Job containment.");
            }

            return handle;
        }

        public static bool TryReadResourceSnapshot(
            SafeJobHandle job,
            bool hardLimitsApplied,
            out ContainedProcessResourceSnapshot snapshot)
        {
            snapshot = default;
            if (!QueryInformationJobObjectAccounting(
                    job,
                    JobObjectBasicAccountingInformationClass,
                    out var accounting,
                    (uint)Marshal.SizeOf<JobObjectBasicAccountingInformation>(),
                    out _))
            {
                return false;
            }

            long currentMemory = 0;
            long peakMemory = 0;
            if (QueryInformationJobObjectMemory(
                    job,
                    JobObjectMemoryUsageInformationClass,
                    out var memory,
                    (uint)Marshal.SizeOf<JobObjectMemoryUsageInformation>(),
                    out _))
            {
                currentMemory = SaturatingToInt64(memory.JobMemory);
                peakMemory = SaturatingToInt64(memory.PeakJobMemoryUsed);
            }
            else if (QueryInformationJobObjectExtended(
                         job,
                         JobObjectExtendedLimitInformationClass,
                         out var extended,
                         (uint)Marshal.SizeOf<JobObjectExtendedLimitInformation>(),
                         out _))
            {
                peakMemory = SaturatingToInt64(extended.PeakJobMemoryUsed.ToUInt64());
                currentMemory = peakMemory;
            }

            var cpuTicks = Math.Max(0, accounting.TotalUserTime) + Math.Max(0, accounting.TotalKernelTime);
            snapshot = new ContainedProcessResourceSnapshot(
                currentMemory,
                peakMemory,
                TimeSpan.FromTicks(cpuTicks),
                checked((int)accounting.ActiveProcesses),
                hardLimitsApplied);
            return true;
        }

        private static long SaturatingToInt64(ulong value)
            => value > long.MaxValue ? long.MaxValue : (long)value;

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool AssignProcessToJobObject(SafeJobHandle job, IntPtr process);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeJobHandle CreateJobObject(IntPtr jobAttributes, string? name);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetInformationJobObject(
            SafeJobHandle job,
            int informationClass,
            ref JobObjectExtendedLimitInformation information,
            uint informationLength);

        [DllImport("kernel32.dll", EntryPoint = "QueryInformationJobObject", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryInformationJobObjectAccounting(
            SafeJobHandle job,
            int informationClass,
            out JobObjectBasicAccountingInformation information,
            uint informationLength,
            out uint returnLength);

        [DllImport("kernel32.dll", EntryPoint = "QueryInformationJobObject", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryInformationJobObjectMemory(
            SafeJobHandle job,
            int informationClass,
            out JobObjectMemoryUsageInformation information,
            uint informationLength,
            out uint returnLength);

        [DllImport("kernel32.dll", EntryPoint = "QueryInformationJobObject", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryInformationJobObjectExtended(
            SafeJobHandle job,
            int informationClass,
            out JobObjectExtendedLimitInformation information,
            uint informationLength,
            out uint returnLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool TerminateJobObject(SafeJobHandle job, uint exitCode);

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
        private struct JobObjectBasicAccountingInformation
        {
            public long TotalUserTime;
            public long TotalKernelTime;
            public long ThisPeriodTotalUserTime;
            public long ThisPeriodTotalKernelTime;
            public uint TotalPageFaultCount;
            public uint TotalProcesses;
            public uint ActiveProcesses;
            public uint TotalTerminatedProcesses;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectMemoryUsageInformation
        {
            public ulong JobMemory;
            public ulong PeakJobMemoryUsed;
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

    /// <summary>
    /// Sums resident memory, CPU time, and live processes over a root's <c>/proc</c> child tree.
    /// </summary>
    /// <remarks>
    /// Linux starts children with <c>vfork</c>, and the kernel resumes the parent before the child
    /// has switched to its own address space: <c>exec_mmap</c> wakes the parent, then waits for the
    /// old address space's lock before installing the new one. Until then the child's
    /// <c>/proc/&lt;pid&gt;/stat</c> reports the parent's resident memory. A process that still shares
    /// its tree parent's address space (or, for the root, the caller's) is therefore counted as a
    /// live process with no resident memory of its own. A <c>fork</c> child has its own copy and is
    /// counted in full, so a forked descendant cannot hide memory this way.
    /// </remarks>
    internal static class LinuxProcessTree
    {
        private const int ClockTicksName = 2;
        private const int KcmpVm = 1;
        private static readonly long ClockTicksPerSecond = Math.Max(1, SysConf(ClockTicksName));

        public static bool TryReadResourceSnapshot(
            int rootProcessId,
            out ContainedProcessResourceSnapshot snapshot,
            List<(int ProcessId, long ResidentBytes)>? breakdown = null)
        {
            // Kernels without CONFIG_CHECKPOINT_RESTORE omit task/*/children. Build the
            // parent index once per sample instead of losing the entire sandbox below bwrap.
            Func<int, string?> children = ReadChildrenText;
            if (!File.Exists($"/proc/self/task/{Environment.ProcessId}/children"))
            {
                var index = IndexChildren();
                children = pid => index.TryGetValue(pid, out var ids) ? string.Join(' ', ids) : null;
            }

            return TryReadResourceSnapshot(
                rootProcessId,
                Environment.ProcessId,
                ReadStatText,
                children,
                SharesAddressSpace,
                Environment.SystemPageSize,
                out snapshot,
                breakdown);
        }

        private static Dictionary<int, List<int>> IndexChildren()
        {
            var index = new Dictionary<int, List<int>>();
            foreach (var directory in Directory.EnumerateDirectories("/proc"))
            {
                if (!int.TryParse(Path.GetFileName(directory), NumberStyles.None, CultureInfo.InvariantCulture, out var pid))
                    continue;

                var stat = ReadStatText(pid);
                if (stat is null)
                    continue;

                // The command name may itself contain spaces or parentheses. Fields after
                // the closing parenthesis start with the one-letter state and then PPID.
                var end = stat.LastIndexOf(')');
                if (end < 0 || end + 4 >= stat.Length)
                    continue;
                var fields = stat.AsSpan(end + 4);
                var separator = fields.IndexOf(' ');
                if (separator <= 0 || !int.TryParse(fields[..separator], NumberStyles.None, CultureInfo.InvariantCulture, out var parent))
                    continue;

                if (!index.TryGetValue(parent, out var ids))
                    index.Add(parent, ids = []);
                ids.Add(pid);
            }
            return index;
        }

        internal static bool TryReadResourceSnapshot(
            int rootProcessId,
            int observerProcessId,
            Func<int, string?> readStat,
            Func<int, string?> readChildren,
            Func<int, int, bool> sharesAddressSpace,
            long pageSize,
            out ContainedProcessResourceSnapshot snapshot,
            List<(int ProcessId, long ResidentBytes)>? breakdown = null)
        {
            snapshot = default;
            var pending = new Stack<(int ProcessId, int ParentProcessId)>();
            var visited = new HashSet<int>();
            pending.Push((rootProcessId, observerProcessId));
            long memory = 0;
            long cpuTicks = 0;
            var liveProcesses = 0;

            while (pending.Count > 0)
            {
                var (processId, parentProcessId) = pending.Pop();
                if (!visited.Add(processId))
                    continue;

                // Ask before reading: a child leaves its parent's address space once and never
                // returns, so after a "not shared" answer the stat read is the child's own memory.
                var sharesParentAddressSpace = sharesAddressSpace(parentProcessId, processId);
                if (TryParseStat(readStat(processId), out var residentPages, out var processCpuTicks))
                {
                    liveProcesses++;
                    var residentBytes = sharesParentAddressSpace
                        ? 0
                        : SaturatingMultiply(residentPages, pageSize);
                    breakdown?.Add((processId, residentBytes));
                    memory = SaturatingAdd(memory, residentBytes);
                    cpuTicks = SaturatingAdd(cpuTicks, processCpuTicks);
                }

                var children = readChildren(processId);
                if (children is null)
                    continue;

                foreach (var child in children.Split(
                             ' ',
                             StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (int.TryParse(child, NumberStyles.None, CultureInfo.InvariantCulture, out var childProcessId) &&
                        childProcessId > 0)
                    {
                        pending.Push((childProcessId, processId));
                    }
                }
            }

            // The root is always visited, so count only processes /proc still describes. When none
            // remain, report failure so the caller falls back to Process.HasExited (count 0).
            if (liveProcesses == 0)
                return false;

            var seconds = cpuTicks / (double)ClockTicksPerSecond;
            snapshot = new ContainedProcessResourceSnapshot(
                memory,
                memory,
                TimeSpan.FromSeconds(seconds),
                liveProcesses,
                HardLimitsApplied: false);
            return true;
        }

        /// <summary>
        /// Whether two processes use the same address space, from <c>kcmp(KCMP_VM)</c>. Any failure
        /// (unsupported architecture, kernel without kcmp, seccomp, exited process) answers false,
        /// which keeps the full resident reading.
        /// </summary>
        internal static bool SharesAddressSpace(int firstProcessId, int secondProcessId)
        {
            // Identity requires no cross-process comparison, even on kernels without kcmp.
            if (firstProcessId == secondProcessId)
                return firstProcessId > 0 && Directory.Exists($"/proc/{firstProcessId}");

            var kcmp = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.X64 => 312L,
                Architecture.Arm64 => 272L,
                _ => -1L,
            };
            if (kcmp < 0)
                return false;

            try
            {
                return Syscall(kcmp, firstProcessId, secondProcessId, KcmpVm, 0, 0) == 0;
            }
            catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
            {
                return false;
            }
        }

        private static string? ReadStatText(int processId)
        {
            try
            {
                return File.ReadAllText($"/proc/{processId}/stat");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        private static string? ReadChildrenText(int processId)
        {
            try
            {
                // Each task lists only its own children. A worker can launch a process on
                // any CLR thread, so looking at the thread-group leader alone undercounts.
                var children = new List<string>();
                foreach (var task in Directory.EnumerateDirectories($"/proc/{processId}/task"))
                {
                    try
                    {
                        var ids = File.ReadAllText(Path.Combine(task, "children"));
                        if (!string.IsNullOrWhiteSpace(ids))
                            children.Add(ids);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // A thread may exit independently of the rest of the process.
                    }
                }
                return string.Join(' ', children);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A child can exit while /proc is being sampled.
                return null;
            }
        }

        private static bool TryParseStat(string? stat, out long residentPages, out long cpuTicks)
        {
            residentPages = 0;
            cpuTicks = 0;
            if (stat is null)
                return false;

            var commandEnd = stat.LastIndexOf(')');
            if (commandEnd < 0 || commandEnd + 2 >= stat.Length)
                return false;

            var fields = stat[(commandEnd + 2)..]
                .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (fields.Length <= 21 ||
                !long.TryParse(fields[11], NumberStyles.Integer, CultureInfo.InvariantCulture, out var userTicks) ||
                !long.TryParse(fields[12], NumberStyles.Integer, CultureInfo.InvariantCulture, out var kernelTicks) ||
                !long.TryParse(fields[21], NumberStyles.Integer, CultureInfo.InvariantCulture, out residentPages))
            {
                return false;
            }

            residentPages = Math.Max(0, residentPages);
            cpuTicks = SaturatingAdd(Math.Max(0, userTicks), Math.Max(0, kernelTicks));
            return true;
        }

        private static long SaturatingMultiply(long left, long right)
        {
            if (left <= 0 || right <= 0)
                return 0;
            return left > long.MaxValue / right ? long.MaxValue : left * right;
        }

        private static long SaturatingAdd(long left, long right)
            => right > long.MaxValue - left ? long.MaxValue : left + right;

        [DllImport("libc", EntryPoint = "sysconf", SetLastError = true)]
        private static extern long SysConf(int name);

        [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
        private static extern long Syscall(long number, long first, long second, long type, long index1, long index2);
    }

    private sealed class SafeJobHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        private SafeJobHandle()
            : base(ownsHandle: true)
        {
        }

        protected override bool ReleaseHandle() => CloseHandle(handle);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr handle);
    }
}
