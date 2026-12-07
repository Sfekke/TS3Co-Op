using System;
using System.Runtime.InteropServices;

namespace TS3CoOp.Bridge
{
    /// <summary>The Windows functions we need to read another process's memory.</summary>
    internal static class Win32
    {
        public const uint PROCESS_QUERY_INFORMATION = 0x0400; // allowed to ask about its memory layout
        public const uint PROCESS_VM_READ = 0x0010; // allowed to read its memory
        public const uint MEM_COMMIT = 0x1000; // region is actually in use
        public const uint PAGE_READWRITE = 0x04;   // normal data memory, like our byte[]
        public const uint PAGE_EXECUTE_READWRITE = 0x40;
        public const uint PAGE_GUARD = 0x100;  // reading this would trip a guard, skip it
        public const uint PROCESS_VM_WRITE = 0x0020;
        public const uint PROCESS_VM_OPERATION = 0x0008;

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool WriteProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, byte[] lpBuffer, IntPtr nSize, out IntPtr lpNumberOfBytesWritten);
        // Describes one block of memory. Field order and sizes must match Windows exactly.

        [StructLayout(LayoutKind.Sequential)]
        public struct MEMORY_BASIC_INFORMATION
        {
            public IntPtr BaseAddress;
            public IntPtr AllocationBase;
            public uint AllocationProtect;
            public IntPtr RegionSize;
            public uint State;
            public uint Protect;
            public uint Type;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr OpenProcess(uint access, bool inheritHandle, int processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr VirtualQueryEx(IntPtr process, IntPtr address,
            out MEMORY_BASIC_INFORMATION info, IntPtr length);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool ReadProcessMemory(IntPtr process, IntPtr address,
            byte[] buffer, IntPtr size, out IntPtr bytesRead);
    }
}