namespace Meridian.LifecycleSupervisor;

/// <summary>Names the cause that a host exit code encodes, where the platform defines one.</summary>
internal static class HostExitDescription
{
    /// <returns>A short cause, or <c>null</c> for an ordinary application exit code.</returns>
    public static string? For(int exitCode)
        => OperatingSystem.IsWindows() ? ForWindows(exitCode) : ForUnix(exitCode);

    // An unhandled fault ends a Windows process with its NTSTATUS or exception code.
    internal static string? ForWindows(int exitCode)
    {
        var status = unchecked((uint)exitCode);
        var name = status switch
        {
            0xC0000005 => "access violation",
            0xC0000017 => "out of memory",
            0xC00000FD => "stack overflow",
            0xC000013A => "terminated by Ctrl+C or console close",
            0xC0000135 => "required DLL not found",
            0xC0000142 => "DLL initialization failed",
            0xC0000374 => "heap corruption",
            0xC0000409 => "fail-fast or stack buffer overrun",
            0xE0434352 => "unhandled .NET exception",
            0x80131506 => "fatal .NET runtime error",
            0x80131623 => "Environment.FailFast",
            _ => null
        };
        return name is not null ? $"0x{status:X8} {name}"
            : status >= 0x80000000 && exitCode != -1 ? $"0x{status:X8}"
            : null;
    }

    // .NET reports a process that died from signal N as exit code 128 + N.
    internal static string? ForUnix(int exitCode)
        => (exitCode - 128) switch
        {
            1 => "SIGHUP",
            2 => "SIGINT",
            3 => "SIGQUIT",
            4 => "SIGILL",
            6 => "SIGABRT",
            7 when OperatingSystem.IsLinux() => "SIGBUS",
            8 => "SIGFPE",
            9 => "SIGKILL",
            11 => "SIGSEGV",
            13 => "SIGPIPE",
            15 => "SIGTERM",
            > 0 and <= 64 and var signal => $"signal {signal}",
            _ => null
        };
}
