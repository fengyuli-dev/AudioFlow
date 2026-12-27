// Read-only Sony INZONE 2.4 GHz link detection for AudioFlow.
// The transceiver's USB audio endpoints stay present while the earbuds are off,
// so this queries ConnectStatus2Ghz on the vendor HID control channel instead.
// Public protocol description: https://github.com/penguinwokrs/openinzone/blob/main/docs/PROTOCOL.md

using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace AudioFlow
{
    internal static class InzoneHid
    {
        private const uint GenericRead = 0x80000000;
        private const uint GenericWrite = 0x40000000;
        private const uint OpenExisting = 3;
        private const uint FileFlagOverlapped = 0x40000000;
        private const uint DigcfPresent = 0x02;
        private const uint DigcfDeviceInterface = 0x10;
        private static int transaction = new Random().Next(1, 65534);

        [StructLayout(LayoutKind.Sequential)]
        private struct DeviceInterfaceData
        {
            public uint Size;
            public Guid ClassGuid;
            public uint Flags;
            public UIntPtr Reserved;
        }

        [DllImport("hid.dll")] private static extern void HidD_GetHidGuid(out Guid guid);
        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern IntPtr SetupDiGetClassDevs(ref Guid guid, IntPtr enumerator,
            IntPtr parent, uint flags);
        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr deviceInfo,
            ref Guid guid, uint index, ref DeviceInterfaceData data);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr set,
            ref DeviceInterfaceData data, IntPtr detail, uint detailSize,
            out uint requiredSize, IntPtr deviceInfo);
        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string path, uint access, uint share,
            IntPtr security, uint creation, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CancelIoEx(SafeFileHandle handle, IntPtr overlapped);

        private static string FindControlPath()
        {
            Guid guid;
            HidD_GetHidGuid(out guid);
            IntPtr set = SetupDiGetClassDevs(ref guid, IntPtr.Zero, IntPtr.Zero,
                DigcfPresent | DigcfDeviceInterface);
            if (set == new IntPtr(-1)) return null;
            try
            {
                for (uint index = 0; ; index++)
                {
                    DeviceInterfaceData data = new DeviceInterfaceData();
                    data.Size = (uint)Marshal.SizeOf(typeof(DeviceInterfaceData));
                    if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref guid, index, ref data)) break;
                    uint required;
                    SetupDiGetDeviceInterfaceDetail(set, ref data, IntPtr.Zero, 0, out required, IntPtr.Zero);
                    if (required < 6) continue;
                    IntPtr detail = Marshal.AllocHGlobal((int)required);
                    try
                    {
                        Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);
                        if (!SetupDiGetDeviceInterfaceDetail(set, ref data, detail, required,
                            out required, IntPtr.Zero)) continue;
                        string path = Marshal.PtrToStringUni(detail + 4);
                        if (path != null && path.IndexOf("vid_054c&pid_0ec2", StringComparison.OrdinalIgnoreCase) >= 0 &&
                            path.IndexOf("mi_05&col03", StringComparison.OrdinalIgnoreCase) >= 0)
                            return path;
                    }
                    finally { Marshal.FreeHGlobal(detail); }
                }
            }
            finally { SetupDiDestroyDeviceInfoList(set); }
            return null;
        }

        private static bool Wait(Task task, SafeFileHandle handle, int milliseconds)
        {
            try
            {
                if (task.Wait(milliseconds)) return true;
            }
            catch { return false; }
            CancelIoEx(handle, IntPtr.Zero);
            return false;
        }

        // Null means no reliable reply. The audio controller preserves its previous
        // state on an error rather than treating a transient HID failure as "off".
        public static bool? GetConnected()
        {
            string path = FindControlPath();
            if (path == null) return null;
            SafeFileHandle handle = CreateFile(path, GenericRead | GenericWrite, 3,
                IntPtr.Zero, OpenExisting, FileFlagOverlapped, IntPtr.Zero);
            if (handle.IsInvalid) { handle.Dispose(); return null; }
            try
            {
                using (FileStream stream = new FileStream(handle, FileAccess.ReadWrite, 64, true))
                {
                    ushort id = (ushort)Interlocked.Increment(ref transaction);
                    byte[] packet = new byte[12];
                    packet[0] = 0x01; packet[1] = 0x00; packet[2] = 0xFC; packet[3] = 0x08;
                    packet[4] = 0x96; packet[5] = 0xC3; packet[6] = 0x21;
                    packet[7] = 0x01; // ConnectStatus2Ghz
                    packet[8] = 0x01; // GET: this never changes a device setting
                    packet[9] = (byte)id; packet[10] = (byte)(id >> 8);
                    int checksum = 0;
                    for (int i = 4; i < 11; i++) checksum += packet[i];
                    packet[11] = (byte)checksum;
                    byte[] report = new byte[64];
                    report[0] = 0x02; report[1] = (byte)packet.Length;
                    Buffer.BlockCopy(packet, 0, report, 2, packet.Length);
                    if (!Wait(stream.WriteAsync(report, 0, report.Length), handle, 1000)) return null;
                    for (int attempt = 0; attempt < 6; attempt++)
                    {
                        byte[] input = new byte[64];
                        Task<int> read = stream.ReadAsync(input, 0, input.Length);
                        if (!Wait(read, handle, 1000)) return null;
                        int count = read.Result;
                        if (count >= 15 && input[0] == 0x02 && input[1] >= 13 &&
                            input[2] == 0x04 && input[9] == 0x01 && input[10] == 0x10 &&
                            input[11] == packet[9] && input[12] == packet[10])
                            return input[13] != 0;
                    }
                }
            }
            catch { }
            finally { if (!handle.IsClosed) handle.Dispose(); }
            return null;
        }
    }
}
