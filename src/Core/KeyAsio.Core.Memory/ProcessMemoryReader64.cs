using System.Buffers;
using System.ComponentModel;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace KeyAsio.Core.Memory;

/// <summary>
/// Pure 64-bit Win32 ReadProcessMemory reader (<c>PROCESS_VM_READ | PROCESS_QUERY_INFORMATION</c> only).
/// Zero injection, zero debugger attach, zero process suspension.
/// </summary>
public sealed class ProcessMemoryReader64 : IDisposable
{
    private const uint ProcessVmRead = 0x0010;
    private const uint ProcessQueryInformation = 0x0400;
    private const uint MemCommit = 0x1000;
    private const uint MemPrivate = 0x20000;
    private const uint PageReadWrite = 0x04;
    private const uint PageGuard = 0x100;

    // CoreCLR x64 object layouts:
    // Object header: [addr - 8] SyncBlock (8B), [addr + 0] MethodTable* (8B)
    // System.String: [addr + 0] MT (8B), [addr + 8] _stringLength (4B), [addr + 12] _firstChar (UTF-16LE)
    // SZArray (T[]): [addr + 0] MT (8B), [addr + 8] Length (4B + 4B pad), [addr + 16] elements...
    private const int StringLengthOffset = 8;
    private const int StringFirstCharOffset = 12;
    private const int ArrayLengthOffset = 8;
    private const int ArrayDataOffset = 16;

    private nint _handle;
    private bool _disposed;

    public int ProcessId { get; }
    public bool IsValid => !_disposed && _handle != 0;

    public ProcessMemoryReader64(int processId)
    {
        ProcessId = processId;
        _handle = OpenProcess(ProcessVmRead | ProcessQueryInformation, false, (uint)processId);
        if (_handle == 0)
        {
            var error = Marshal.GetLastWin32Error();
            throw new InvalidOperationException(
                $"OpenProcess failed for PID {processId} (Win32 error {error}).",
                new Win32Exception(error));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public unsafe bool ReadBytes(ulong address, Span<byte> buffer)
    {
        if (address < 0x10000 || _handle == 0 || buffer.IsEmpty)
            return false;

        fixed (byte* ptr = buffer)
        {
            return ReadProcessMemory(_handle, (nint)address, ptr, (nuint)buffer.Length, out var read)
                   && (int)read == buffer.Length;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public unsafe bool Read<T>(ulong address, out T value) where T : unmanaged
    {
        value = default;
        if (address < 0x10000 || _handle == 0)
            return false;

        fixed (T* ptr = &value)
        {
            var size = (nuint)sizeof(T);
            return ReadProcessMemory(_handle, (nint)address, ptr, size, out var read) && read == size;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ReadPointer(ulong address, out ulong pointer)
        => Read(address, out pointer);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ReadFieldPointer(ulong objAddr, int fieldOffset, out ulong pointer)
    {
        pointer = 0;
        if (objAddr < 0x10000 || fieldOffset < 0) return false;
        return Read(objAddr + (ulong)fieldOffset, out pointer);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ReadField<T>(ulong objAddr, int fieldOffset, out T value) where T : unmanaged
    {
        value = default;
        if (objAddr < 0x10000 || fieldOffset < 0) return false;
        return Read(objAddr + (ulong)fieldOffset, out value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ReadMethodTable(ulong objAddr, out ulong methodTable)
    {
        methodTable = 0;
        if (objAddr < 0x10000) return false;
        if (!Read(objAddr, out methodTable)) return false;
        // CoreCLR GC mark bit can temporarily set bit 0 on MT pointer during mark phase; mask it out.
        methodTable &= ~1UL;
        return methodTable >= 0x10000;
    }

    public bool ReadManagedString(ulong stringObjAddr, out string result, int maxChars = 4096)
    {
        result = string.Empty;
        if (stringObjAddr < 0x10000) return false;

        if (!Read<int>(stringObjAddr + StringLengthOffset, out var length))
            return false;

        if (length < 0 || length > maxChars)
            return false;

        if (length == 0)
            return true;

        int byteCount = length * 2;
        byte[]? rented = null;
        Span<byte> span = byteCount <= 512
            ? stackalloc byte[byteCount]
            : (rented = ArrayPool<byte>.Shared.Rent(byteCount)).AsSpan(0, byteCount);

        try
        {
            if (!ReadBytes(stringObjAddr + StringFirstCharOffset, span))
                return false;

            result = Encoding.Unicode.GetString(span);
            return true;
        }
        finally
        {
            if (rented != null)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public bool ReadManagedStringField(ulong objAddr, int fieldOffset, out string result, int maxChars = 4096)
    {
        result = string.Empty;
        if (!ReadFieldPointer(objAddr, fieldOffset, out var strPtr))
            return false;
        if (strPtr == 0)
            return true;
        return ReadManagedString(strPtr, out result, maxChars);
    }

    public bool ReadReferenceArray(ulong arrayObjAddr, List<ulong> output, int countLimit = 4096, int? explicitCount = null)
    {
        output.Clear();
        if (arrayObjAddr < 0x10000) return false;

        if (!Read<int>(arrayObjAddr + ArrayLengthOffset, out var arrayLength))
            return false;

        if (arrayLength < 0 || arrayLength > 1_000_000)
            return false;

        int count = explicitCount.HasValue ? Math.Min(explicitCount.Value, arrayLength) : arrayLength;
        count = Math.Min(count, countLimit);
        if (count <= 0)
            return true;

        int byteCount = count * sizeof(ulong);
        byte[]? rented = null;
        Span<byte> span = byteCount <= 1024
            ? stackalloc byte[byteCount]
            : (rented = ArrayPool<byte>.Shared.Rent(byteCount)).AsSpan(0, byteCount);

        try
        {
            if (!ReadBytes(arrayObjAddr + ArrayDataOffset, span))
                return false;

            var ulongs = MemoryMarshal.Cast<byte, ulong>(span);
            for (int i = 0; i < count; i++)
                output.Add(ulongs[i]);

            return true;
        }
        finally
        {
            if (rented != null)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public bool ReadStackTop(ulong stackObjAddr, int arrayFieldOffset, int sizeFieldOffset, out ulong topElement)
    {
        topElement = 0;
        if (stackObjAddr < 0x10000) return false;

        if (!ReadField<int>(stackObjAddr, sizeFieldOffset, out var size) || size <= 0 || size > 1024)
            return false;

        if (!ReadFieldPointer(stackObjAddr, arrayFieldOffset, out var arrayPtr) || arrayPtr < 0x10000)
            return false;

        if (!Read<int>(arrayPtr + ArrayLengthOffset, out var arrayLen) || size > arrayLen)
            return false;

        ulong elemAddr = arrayPtr + ArrayDataOffset + (ulong)(size - 1) * sizeof(ulong);
        return ReadPointer(elemAddr, out topElement);
    }

    /// <summary>
    /// Scans private committed read-write regions for 8-byte aligned occurrences of <paramref name="targetMethodTable"/>.
    /// Works identically on both stock CoreCLR GC and custom Satori GC without relying on ClrHeap.
    /// </summary>
    public unsafe List<ulong> ScanPrivateRwForMethodTable(ulong targetMethodTable, CancellationToken cancellationToken = default)
    {
        var results = new List<ulong>();
        if (_handle == 0 || targetMethodTable < 0x10000)
            return results;

        ulong addr = 0x10000;
        const ulong maxAddr = 0x00007FFFFFFFFFFF;
        byte[] buf = ArrayPool<byte>.Shared.Rent(4 * 1024 * 1024);

        try
        {
            while (addr < maxAddr && !cancellationToken.IsCancellationRequested)
            {
                if (VirtualQueryEx(_handle, (nint)addr, out var mbi, (nuint)sizeof(MemoryBasicInformation)) == 0)
                    break;

                ulong regionBase = (ulong)mbi.BaseAddress;
                ulong regionSize = (ulong)mbi.RegionSize;
                if (regionSize == 0)
                    break;
                addr = regionBase + regionSize;

                if (mbi.State != MemCommit ||
                    mbi.Type != MemPrivate ||
                    (mbi.Protect & PageReadWrite) == 0 ||
                    (mbi.Protect & PageGuard) != 0)
                {
                    continue;
                }

                ulong offset = 0;
                while (offset < regionSize && !cancellationToken.IsCancellationRequested)
                {
                    int chunk = (int)Math.Min((ulong)buf.Length, regionSize - offset);
                    if (ReadBytes(regionBase + offset, buf.AsSpan(0, chunk)))
                    {
                        var ulongs = MemoryMarshal.Cast<byte, ulong>(buf.AsSpan(0, chunk & ~7));
                        int i = 0;

                        if (Vector.IsHardwareAccelerated && ulongs.Length >= Vector<ulong>.Count)
                        {
                            int vecWidth = Vector<ulong>.Count;
                            int vecLimit = ulongs.Length - vecWidth;
                            var maskVec = new Vector<ulong>(~1UL);
                            var targetVec = new Vector<ulong>(targetMethodTable);

                            for (; i <= vecLimit; i += vecWidth)
                            {
                                var v = new Vector<ulong>(ulongs.Slice(i, vecWidth));
                                if (Vector.EqualsAny(Vector.BitwiseAnd(v, maskVec), targetVec))
                                {
                                    for (int j = 0; j < vecWidth; j++)
                                    {
                                        if ((ulongs[i + j] & ~1UL) == targetMethodTable)
                                        {
                                            results.Add(regionBase + offset + (ulong)((i + j) * 8));
                                        }
                                    }
                                }
                            }
                        }

                        for (; i < ulongs.Length; i++)
                        {
                            if ((ulongs[i] & ~1UL) == targetMethodTable)
                            {
                                results.Add(regionBase + offset + (ulong)(i * 8));
                            }
                        }
                    }

                    offset += (ulong)chunk;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }

        return results;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_handle != 0)
        {
            CloseHandle(_handle);
            _handle = 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public nint BaseAddress;
        public nint AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public nint RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern unsafe bool ReadProcessMemory(
        nint hProcess, nint lpBaseAddress, void* lpBuffer, nuint nSize, out nuint lpNumberOfBytesRead);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nuint VirtualQueryEx(
        nint hProcess, nint lpAddress, out MemoryBasicInformation lpBuffer, nuint dwLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint hObject);
}
