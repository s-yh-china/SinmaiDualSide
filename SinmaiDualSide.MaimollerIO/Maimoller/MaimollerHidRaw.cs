// Derived from AquaMai MaimollerIO (Copyright 2024 MuNET Team, Apache-2.0);
// modified by violetc (2026) with non-blocking CancelIoEx read cancellation.

using System.Runtime.InteropServices;
using HidLibrary;

namespace SinmaiDualSide.MaimollerIO;

internal static class MaimollerHidRaw
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadFile(IntPtr hFile, byte[] lpBuffer, uint nNumberOfBytesToRead, out uint lpNumberOfBytesRead, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(IntPtr hFile, byte[] lpBuffer, uint nNumberOfBytesToWrite, out uint lpNumberOfBytesWritten, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CancelIoEx(IntPtr hFile, IntPtr lpOverlapped);

    internal static void CancelRead(HidDevice device)
    {
        if (device == null || !device.IsOpen) return;
        try
        {
            var handle = device.ReadHandle;
            if (handle != IntPtr.Zero && handle != new IntPtr(-1))
                CancelIoEx(handle, IntPtr.Zero);
        }
        catch { /* ignore on teardown */ }
    }

    internal static bool Read(HidDevice device, byte[] buffer, out int bytesRead)
    {
        bytesRead = 0;
        if (!device.IsOpen) return false;
        var success = ReadFile(device.ReadHandle, buffer, (uint)buffer.Length, out var read, IntPtr.Zero);
        bytesRead = (int)read;
        return success && bytesRead > 0;
    }

    internal static bool Write(HidDevice device, byte[] buffer) =>
        device.IsOpen && WriteFile(device.WriteHandle, buffer, (uint)buffer.Length, out _, IntPtr.Zero);
}