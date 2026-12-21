using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace FMOpenEditor.Core.Memory;

/// <summary>Reads and writes the memory of a running process through the Win32 API.</summary>
[SupportedOSPlatform("windows")]
public sealed class ProcessMemory : IMemoryAccess, IRemoteAllocator, IDisposable
{
    private const uint ProcessCreateThread = 0x0002;
    private const uint ProcessVmRead = 0x0010;
    private const uint ProcessVmWrite = 0x0020;
    private const uint ProcessVmOperation = 0x0008;
    private const uint ProcessQueryInformation = 0x0400;

    private const uint MemCommit = 0x1000;
    private const uint MemReserve = 0x2000;
    private const uint MemRelease = 0x8000;
    private const uint PageExecuteReadWrite = 0x40;
    private const uint PageGuard = 0x100;
    private const uint PageNoAccess = 0x01;
    private const uint WritableMask = 0x04 | 0x08 | 0x40 | 0x80; // READWRITE, WRITECOPY, EXECUTE_READWRITE, EXECUTE_WRITECOPY

    private readonly nint _handle;
    private readonly bool _canCreateThread;

    public int ProcessId { get; }

    public ProcessMemory(int processId)
    {
        ProcessId = processId;
        var baseAccess = ProcessVmRead | ProcessVmWrite | ProcessVmOperation | ProcessQueryInformation;
        _handle = OpenProcess(baseAccess | ProcessCreateThread, false, processId);
        if (_handle != 0)
        {
            _canCreateThread = true;
        }
        else
        {
            _handle = OpenProcess(baseAccess, false, processId);
            if (_handle == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), $"Could not open process {processId}.");
        }
    }

    public unsafe bool Read(nint address, Span<byte> buffer)
    {
        fixed (byte* p = buffer)
        {
            return ReadProcessMemory(_handle, address, (nint)p, buffer.Length, out var read) && read == buffer.Length;
        }
    }

    public unsafe bool Write(nint address, ReadOnlySpan<byte> data)
    {
        fixed (byte* p = data)
        {
            return WriteProcessMemory(_handle, address, (nint)p, data.Length, out var written) && written == data.Length;
        }
    }

    public IEnumerable<MemoryRegion> Regions()
    {
        nint address = 0;
        var size = Marshal.SizeOf<MemoryBasicInformation>();
        while (VirtualQueryEx(_handle, address, out var info, size) == size)
        {
            if (info.State == MemCommit && (info.Protect & (PageGuard | PageNoAccess)) == 0 && info.Protect != 0)
            {
                yield return new MemoryRegion(info.BaseAddress, (long)info.RegionSize, (info.Protect & WritableMask) != 0);
            }
            var next = info.BaseAddress + (nint)info.RegionSize;
            if (next <= address) break;
            address = next;
        }
    }

    public void Dispose() => CloseHandle(_handle);

    public nint AllocateViaFunction(nint funcAddr, nint arg0, nuint size)
    {
        if (!_canCreateThread)
            throw new InvalidOperationException("Process handle does not have PROCESS_CREATE_THREAD permission.");

        const nuint pageSize = 128;
        var page = VirtualAllocEx(_handle, 0, pageSize, MemCommit | MemReserve, PageExecuteReadWrite);
        if (page == 0)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "VirtualAllocEx failed for remote allocator stub.");

        var threadDone = false;
        try
        {
            var outAddr = page + 0x60;
            // x64 stub (54 bytes): calls funcAddr(arg0, size) and writes rax to outAddr.
            Span<byte> stub = stackalloc byte[64];
            var o = 0;
            stub[o++] = 0x48; stub[o++] = 0x83; stub[o++] = 0xEC; stub[o++] = 0x28; // sub rsp, 0x28
            stub[o++] = 0x48; stub[o++] = 0xB9;                                     // mov rcx, arg0
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(stub.Slice(o, 8), arg0); o += 8;
            stub[o++] = 0x48; stub[o++] = 0xBA;                                     // mov rdx, size
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(stub.Slice(o, 8), size); o += 8;
            stub[o++] = 0x48; stub[o++] = 0xB8;                                     // mov rax, funcAddr
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(stub.Slice(o, 8), funcAddr); o += 8;
            stub[o++] = 0xFF; stub[o++] = 0xD0;                                     // call rax
            stub[o++] = 0x48; stub[o++] = 0xB9;                                     // mov rcx, outAddr
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(stub.Slice(o, 8), outAddr); o += 8;
            stub[o++] = 0x48; stub[o++] = 0x89; stub[o++] = 0x01;                   // mov [rcx], rax
            stub[o++] = 0x48; stub[o++] = 0x83; stub[o++] = 0xC4; stub[o++] = 0x28; // add rsp, 0x28
            stub[o++] = 0xC3;                                                       // ret

            this.WriteChecked(page, stub[..o]);
            Span<byte> zero = stackalloc byte[8];
            zero.Clear();
            this.WriteChecked(outAddr, zero);

            var thread = CreateRemoteThread(_handle, 0, 0, page, 0, 0, out _);
            if (thread == 0)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateRemoteThread failed for remote allocator call.");
            try
            {
                var wait = WaitForSingleObject(thread, 5000);
                if (wait != 0)
                    throw new TimeoutException($"Remote allocator thread did not finish cleanly (wait={wait}).");
                threadDone = true;
            }
            finally
            {
                CloseHandle(thread);
            }

            return this.ReadPointer(outAddr);
        }
        finally
        {
            // Only release the stub page once we know the thread has exited.
            if (threadDone) VirtualFreeEx(_handle, page, 0, MemRelease);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public nint BaseAddress;
        public nint AllocationBase;
        public uint AllocationProtect;
        public uint PartitionId;
        public nuint RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint access, bool inherit, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(nint process, nint address, nint buffer, nint size, out nint read);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteProcessMemory(nint process, nint address, nint buffer, nint size, out nint written);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int VirtualQueryEx(nint process, nint address, out MemoryBasicInformation info, int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint VirtualAllocEx(nint process, nint address, nuint size, uint allocationType, uint protect);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualFreeEx(nint process, nint address, nuint size, uint freeType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateRemoteThread(nint process, nint attrs, nuint stackSize, nint startAddress, nint param, uint flags, out uint threadId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(nint handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint handle);
}
