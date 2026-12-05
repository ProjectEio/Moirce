using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace Moirce.Windows;

public sealed class OwnedProcess : IDisposable
{
    private nint job, process;
    public int Id { get; private set; }
    public OwnedProcess(string executable, IEnumerable<string> arguments, string desktop, string? directory = null)
    {
        var info = new ProcessInfo();
        try
        {
            job = WindowNative.Check(CreateJobObject(0, null));
            var limits = new Limits { Basic = new BasicLimits { Flags = 0x2000 } };
            WindowNative.Check(SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<Limits>()));
            var startup = new Startup { Size = Marshal.SizeOf<Startup>(),
                Desktop = WindowNative.ObjectName(WindowNative.GetProcessWindowStation()) + "\\" + desktop };
            var command = new StringBuilder(string.Join(' ', new[] { executable }.Concat(arguments).Select(Quote)));
            WindowNative.Check(CreateProcess(executable, command, 0, 0, false, 0x08000004, 0,
                directory ?? Path.GetDirectoryName(Path.GetFullPath(executable))!, ref startup, out info));
            process = info.Process; Id = info.Pid;
            if (!AssignProcessToJobObject(job, process))
            {
                int error = Marshal.GetLastWin32Error(); TerminateProcess(process, 2); throw new Win32Exception(error);
            }
            if (ResumeThread(info.Thread) == uint.MaxValue) throw new Win32Exception();
        }
        catch { Dispose(); throw; }
        finally { if (info.Thread != 0) CloseHandle(info.Thread); }
    }
    private static string Quote(string value)
    {
        var text = new StringBuilder("\""); int slashes = 0;
        foreach (char c in value)
        {
            if (c == '\\') { slashes++; continue; }
            text.Append('\\', c == '"' ? slashes * 2 + 1 : slashes); text.Append(c); slashes = 0;
        }
        return text.Append('\\', slashes * 2).Append('"').ToString();
    }
    public void Dispose()
    {
        if (job != 0) { CloseHandle(job); job = 0; }
        if (process != 0) { WaitForSingleObject(process, 2000); CloseHandle(process); process = 0; }
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct Startup
    {
        public int Size; public string? Reserved, Desktop, Title;
        public int X, Y, Width, Height, Columns, Rows, Fill, Flags;
        public short Show, ReservedSize; public nint ReservedPtr, Input, Output, Error;
    }
    [StructLayout(LayoutKind.Sequential)] private struct ProcessInfo { public nint Process, Thread; public int Pid, Tid; }
    [StructLayout(LayoutKind.Sequential)] private struct BasicLimits
    {
        public long ProcessTime, JobTime; public uint Flags;
        public nuint MinWorkingSet, MaxWorkingSet; public uint ProcessLimit;
        public nuint Affinity; public uint Priority, Scheduling;
    }
    [StructLayout(LayoutKind.Sequential)] private struct Limits
    {
        public BasicLimits Basic;
        public ulong Reads, Writes, Other, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }
    [DllImport("kernel32", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcess(string exe, StringBuilder args, nint processSecurity, nint threadSecurity,
        bool inherit, uint flags, nint environment, string directory, ref Startup startup, out ProcessInfo info);
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint CreateJobObject(nint security, string? name);
    [DllImport("kernel32", SetLastError = true)] private static extern bool SetInformationJobObject(nint job, int kind, ref Limits limits, uint size);
    [DllImport("kernel32", SetLastError = true)] private static extern bool AssignProcessToJobObject(nint job, nint process);
    [DllImport("kernel32", SetLastError = true)] private static extern uint ResumeThread(nint thread);
    [DllImport("kernel32")] private static extern uint WaitForSingleObject(nint handle, uint timeout);
    [DllImport("kernel32")] private static extern bool TerminateProcess(nint handle, uint code);
    [DllImport("kernel32")] private static extern bool CloseHandle(nint handle);
}
