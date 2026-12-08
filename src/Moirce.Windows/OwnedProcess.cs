using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace Moirce.Windows;

public sealed class OwnedProcess : IDisposable
{
    private readonly nint restrictedWinSta, fullWinSta;
    private readonly Dictionary<int, bool> appliedCursorAccess = [];
    private nint job, process;
    public int Id { get; private set; }

    public OwnedProcess(string executable, IEnumerable<string> arguments, string desktop, string? directory = null, bool isolateCursorAttributes = false)
    {
        var info = new ProcessInfo();
        nint attrList = 0, handleArrayMem = 0;
        try
        {
            job = WindowNative.Check(CreateJobObject(0, null));
            var limits = new Limits { Basic = new BasicLimits { Flags = 0x2000 } };
            WindowNative.Check(SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<Limits>()));

            string winStaName = WindowNative.ObjectName(WindowNative.GetProcessWindowStation());
            string desktopPath = winStaName + "\\" + desktop;
            string workDir = directory ?? Path.GetDirectoryName(Path.GetFullPath(executable))!;
            var command = new StringBuilder(string.Join(' ', new[] { executable }.Concat(arguments).Select(Quote)));

            if (isolateCursorAttributes)
            {
                // Strip WINSTA_WRITEATTRIBUTES (0x0010) in background mode so ClipCursor/cursor-attribute APIs fail in win32k.
                restrictedWinSta = WindowNative.OpenWindowStation(winStaName, true, 0x0002036F);
                fullWinSta = WindowNative.OpenWindowStation(winStaName, true, 0x0002037F);
            }

            if (restrictedWinSta != 0 && fullWinSta != 0)
            {
                attrList = AllocHandleListAttribute([restrictedWinSta, fullWinSta], out handleArrayMem);
                var startupEx = new StartupEx
                {
                    Startup = new Startup { Size = Marshal.SizeOf<StartupEx>(), Desktop = desktopPath },
                    AttributeList = attrList
                };
                WindowNative.Check(CreateProcessEx(executable, command, 0, 0, true, 0x08080004, 0, workDir, ref startupEx, out info));
            }
            else
            {
                var startup = new Startup { Size = Marshal.SizeOf<Startup>(), Desktop = desktopPath };
                WindowNative.Check(CreateProcess(executable, command, 0, 0, false, 0x08000004, 0, workDir, ref startup, out info));
            }

            process = info.Process; Id = info.Pid;
            if (!AssignProcessToJobObject(job, process))
            {
                int error = Marshal.GetLastWin32Error(); TerminateProcess(process, 2); throw new Win32Exception(error);
            }
            if (ResumeThread(info.Thread) == uint.MaxValue) throw new Win32Exception();
        }
        catch { Dispose(); throw; }
        finally
        {
            if (info.Thread != 0) CloseHandle(info.Thread);
            if (attrList != 0) { DeleteProcThreadAttributeList(attrList); Marshal.FreeHGlobal(attrList); }
            if (handleArrayMem != 0) Marshal.FreeHGlobal(handleArrayMem);
        }
    }

    /// <summary>
    /// Updates each process in the job to either block (<paramref name="allow"/> = false) or allow (<paramref name="allow"/> = true)
    /// <c>WINSTA_WRITEATTRIBUTES</c> operations such as <c>ClipCursor</c> via <c>SetProcessWindowStation</c>.
    /// </summary>
    public void SetCursorAttributesAllowed(bool allow, nint windowHandle = 0)
    {
        if (restrictedWinSta == 0 || fullWinSta == 0) return;
        nint targetStation = allow ? fullWinSta : restrictedWinSta;
        var pids = new HashSet<int>(GetProcessIds());
        if (windowHandle != 0)
        {
            WindowNative.GetWindowThreadProcessId(windowHandle, out uint windowPid);
            if (windowPid != 0) pids.Add((int)windowPid);
        }

        foreach (int pid in pids)
        {
            if (pid <= 0) continue;
            if (appliedCursorAccess.TryGetValue(pid, out bool current) && current == allow) continue;

            nint hProcess = OpenProcess(0x0010041A /* SYNCHRONIZE | QUERY_INFO | VM_READ | VM_OP | CREATE_THREAD */, false, (uint)pid);
            if (hProcess == 0) continue;
            try
            {
                nint setWsAddr = ResolveSetProcessWindowStation(hProcess);
                if (setWsAddr == 0) continue;
                nint thread = CreateRemoteThread(hProcess, 0, 0, setWsAddr, targetStation, 0, out _);
                if (thread == 0) continue;
                try
                {
                    if (WaitForSingleObject(thread, 500) == 0 && GetExitCodeThread(thread, out uint exitCode) && exitCode != 0)
                        appliedCursorAccess[pid] = allow;
                }
                finally { CloseHandle(thread); }
            }
            finally { CloseHandle(hProcess); }
        }
    }

    private static nint ResolveSetProcessWindowStation(nint hProcess)
    {
        if (!IsWow64Process2(hProcess, out ushort processMachine, out _)) return 0;
        if (processMachine == 0 || processMachine == 0x8664)
        {
            nint user32 = GetModuleHandle("user32.dll");
            return user32 != 0 ? GetProcAddress(user32, "SetProcessWindowStation") : 0;
        }
        if (processMachine == 0x014C)
        {
            nint user32Wow = FindModule32(hProcess, "user32.dll");
            return user32Wow != 0 ? FindExport(hProcess, user32Wow, "SetProcessWindowStation") : 0;
        }
        return 0;
    }

    private static nint FindModule32(nint hProcess, string moduleName)
    {
        nint[] modules = new nint[256];
        if (!EnumProcessModulesEx(hProcess, modules, (uint)(modules.Length * IntPtr.Size), out uint needed, 0x01 /* LIST_MODULES_32BIT */))
            return 0;
        int count = (int)Math.Min(modules.Length, needed / (uint)IntPtr.Size);
        var name = new StringBuilder(260);
        for (int i = 0; i < count; i++)
        {
            name.Clear();
            if (GetModuleBaseName(hProcess, modules[i], name, (uint)name.Capacity) > 0 &&
                string.Equals(name.ToString(), moduleName, StringComparison.OrdinalIgnoreCase))
                return modules[i];
        }
        return 0;
    }

    private static nint FindExport(nint hProcess, nint moduleBase, string exportName)
    {
        byte[] dos = new byte[64];
        if (!ReadMemory(hProcess, moduleBase, dos) || dos[0] != (byte)'M' || dos[1] != (byte)'Z') return 0;
        int eLfanew = BinaryPrimitives.ReadInt32LittleEndian(dos.AsSpan(0x3C, 4));
        if (eLfanew <= 0 || eLfanew > 0x1000) return 0;

        byte[] pe = new byte[144];
        if (!ReadMemory(hProcess, moduleBase + eLfanew, pe) || pe[0] != (byte)'P' || pe[1] != (byte)'E') return 0;
        ushort magic = BinaryPrimitives.ReadUInt16LittleEndian(pe.AsSpan(24, 2));
        int exportDirOffset = magic == 0x20B ? 24 + 112 : magic == 0x10B ? 24 + 96 : -1;
        if (exportDirOffset < 0) return 0;

        uint exportRva = BinaryPrimitives.ReadUInt32LittleEndian(pe.AsSpan(exportDirOffset, 4));
        if (exportRva == 0) return 0;

        byte[] expDir = new byte[40];
        if (!ReadMemory(hProcess, moduleBase + (nint)exportRva, expDir)) return 0;
        uint numNames = BinaryPrimitives.ReadUInt32LittleEndian(expDir.AsSpan(24, 4));
        uint addrFuncs = BinaryPrimitives.ReadUInt32LittleEndian(expDir.AsSpan(28, 4));
        uint addrNames = BinaryPrimitives.ReadUInt32LittleEndian(expDir.AsSpan(32, 4));
        uint addrOrdinals = BinaryPrimitives.ReadUInt32LittleEndian(expDir.AsSpan(36, 4));
        if (numNames == 0 || numNames > 16384) return 0;

        byte[] namesTable = new byte[numNames * 4];
        if (!ReadMemory(hProcess, moduleBase + (nint)addrNames, namesTable)) return 0;

        byte[] targetAscii = Encoding.ASCII.GetBytes(exportName);
        byte[] nameBuf = new byte[targetAscii.Length + 2];
        int low = 0, high = (int)numNames - 1;
        while (low <= high)
        {
            int mid = low + ((high - low) / 2);
            uint nameRva = BinaryPrimitives.ReadUInt32LittleEndian(namesTable.AsSpan(mid * 4, 4));
            if (!ReadMemory(hProcess, moduleBase + (nint)nameRva, nameBuf)) return 0;
            int cmp = CompareNullTerminatedAscii(nameBuf, targetAscii);
            if (cmp == 0)
            {
                byte[] ordBuf = new byte[2];
                byte[] fnBuf = new byte[4];
                if (!ReadMemory(hProcess, moduleBase + (nint)(addrOrdinals + (uint)mid * 2), ordBuf)) return 0;
                ushort ordinal = BinaryPrimitives.ReadUInt16LittleEndian(ordBuf);
                if (!ReadMemory(hProcess, moduleBase + (nint)(addrFuncs + (uint)ordinal * 4), fnBuf)) return 0;
                uint funcRva = BinaryPrimitives.ReadUInt32LittleEndian(fnBuf);
                return funcRva != 0 ? moduleBase + (nint)funcRva : 0;
            }
            if (cmp < 0) low = mid + 1; else high = mid - 1;
        }
        return 0;
    }

    private static int CompareNullTerminatedAscii(byte[] actual, byte[] target)
    {
        int len = Math.Min(actual.Length, target.Length);
        for (int i = 0; i < len; i++)
        {
            byte a = actual[i];
            if (a == 0) return -1;
            if (a != target[i]) return a < target[i] ? -1 : 1;
        }
        return actual.Length > target.Length && actual[target.Length] == 0 ? 0 : 1;
    }

    private static bool ReadMemory(nint hProcess, nint address, byte[] buffer) =>
        ReadProcessMemory(hProcess, address, buffer, (nuint)buffer.Length, out nuint read) && read == (nuint)buffer.Length;

    private static nint AllocHandleListAttribute(nint[] handles, out nint handleArrayMem)
    {
        nint listSize = 0;
        InitializeProcThreadAttributeList(0, 1, 0, ref listSize);
        nint attrList = Marshal.AllocHGlobal(listSize);
        try
        {
            WindowNative.Check(InitializeProcThreadAttributeList(attrList, 1, 0, ref listSize));
            handleArrayMem = Marshal.AllocHGlobal(handles.Length * IntPtr.Size);
            for (int i = 0; i < handles.Length; i++)
                Marshal.WriteIntPtr(handleArrayMem, i * IntPtr.Size, handles[i]);
            WindowNative.Check(UpdateProcThreadAttribute(attrList, 0, (nint)0x00020002 /* PROC_THREAD_ATTRIBUTE_HANDLE_LIST */,
                handleArrayMem, (nuint)(handles.Length * IntPtr.Size), 0, 0));
            return attrList;
        }
        catch { Marshal.FreeHGlobal(attrList); throw; }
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
        if (restrictedWinSta != 0) WindowNative.CloseWindowStation(restrictedWinSta);
        if (fullWinSta != 0) WindowNative.CloseWindowStation(fullWinSta);
    }

    /// <summary>Returns the current process IDs assigned to this job (including child processes).</summary>
    public unsafe IReadOnlyList<int> GetProcessIds()
    {
        nint currentJob = job;
        if (currentJob == 0) return [];
        int capacity = 32;
        while (capacity <= 4096)
        {
            int byteCount = 8 + capacity * IntPtr.Size;
            byte[] buffer = new byte[byteCount];
            fixed (byte* ptr = buffer)
            {
                if (QueryInformationJobObject(currentJob, 3, (nint)ptr, (uint)byteCount, out _))
                {
                    uint count = *(uint*)(ptr + 4);
                    var ids = new int[count];
                    nuint* pids = (nuint*)(ptr + 8);
                    for (uint i = 0; i < count; i++) ids[i] = (int)pids[i];
                    return ids;
                }
                if (Marshal.GetLastWin32Error() != 234) break;
                capacity *= 2;
            }
        }
        return Id != 0 ? [Id] : [];
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct Startup
    {
        public int Size; public string? Reserved, Desktop, Title;
        public int X, Y, Width, Height, Columns, Rows, Fill, Flags;
        public short Show, ReservedSize; public nint ReservedPtr, Input, Output, Error;
    }
    [StructLayout(LayoutKind.Sequential)] private struct StartupEx { public Startup Startup; public nint AttributeList; }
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
    [DllImport("kernel32", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessEx(string exe, StringBuilder args, nint processSecurity, nint threadSecurity,
        bool inherit, uint flags, nint environment, string directory, ref StartupEx startup, out ProcessInfo info);
    [DllImport("kernel32", SetLastError = true)] private static extern bool InitializeProcThreadAttributeList(nint list, int count, uint flags, ref nint size);
    [DllImport("kernel32", SetLastError = true)] private static extern bool UpdateProcThreadAttribute(nint list, uint flags, nint attr, nint value, nuint size, nint prev, nint retSize);
    [DllImport("kernel32")] private static extern void DeleteProcThreadAttributeList(nint list);
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint CreateJobObject(nint security, string? name);
    [DllImport("kernel32", SetLastError = true)] private static extern bool SetInformationJobObject(nint job, int kind, ref Limits limits, uint size);
    [DllImport("kernel32", SetLastError = true)] private static extern bool QueryInformationJobObject(nint job, int kind, nint info, uint size, out uint returned);
    [DllImport("kernel32", SetLastError = true)] private static extern bool AssignProcessToJobObject(nint job, nint process);
    [DllImport("kernel32", SetLastError = true)] private static extern uint ResumeThread(nint thread);
    [DllImport("kernel32", SetLastError = true)] private static extern nint OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32", SetLastError = true)] private static extern nint CreateRemoteThread(nint process, nint sa, nuint stack, nint start, nint param, uint flags, out uint tid);
    [DllImport("kernel32")] private static extern bool GetExitCodeThread(nint thread, out uint exitCode);
    [DllImport("kernel32", SetLastError = true)] private static extern bool IsWow64Process2(nint process, out ushort processMachine, out ushort nativeMachine);
    [DllImport("kernel32", SetLastError = true)] private static extern bool ReadProcessMemory(nint process, nint address, [Out] byte[] buffer, nuint size, out nuint read);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string name);
    [DllImport("kernel32", CharSet = CharSet.Ansi)] private static extern nint GetProcAddress(nint module, string name);
    [DllImport("psapi", SetLastError = true)] private static extern bool EnumProcessModulesEx(nint process, [Out] nint[] modules, uint cb, out uint needed, uint filterFlag);
    [DllImport("psapi", CharSet = CharSet.Unicode, SetLastError = true)] private static extern uint GetModuleBaseName(nint process, nint module, StringBuilder name, uint size);
    [DllImport("kernel32")] private static extern uint WaitForSingleObject(nint handle, uint timeout);
    [DllImport("kernel32")] private static extern bool TerminateProcess(nint handle, uint code);
    [DllImport("kernel32")] private static extern bool CloseHandle(nint handle);
}
