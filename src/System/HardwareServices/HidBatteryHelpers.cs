using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using HidSharp;
using Microsoft.Win32.SafeHandles;

namespace LiteMonitor.src.SystemServices
{
    internal sealed class HidDeviceInfo
    {
        public string Path { get; init; } = "";
        public ushort VendorId { get; init; }
        public ushort ProductId { get; init; }
        public ushort UsagePage { get; init; }
        public ushort Usage { get; init; }
        public ushort InputReportLength { get; init; }
        public ushort OutputReportLength { get; init; }
        public string ProductName { get; init; } = "";
    }

    internal static class HidBatteryHelpers
    {
        public static List<HidDeviceInfo> Enumerate()
        {
            var result = new List<HidDeviceInfo>();

            HidD_GetHidGuid(out Guid hidGuid);
            IntPtr set = SetupDiGetClassDevsW(ref hidGuid, null, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
            if (set == IntPtr.Zero || set == new IntPtr(-1)) return result;

            try
            {
                var iface = new SP_DEVICE_INTERFACE_DATA
                {
                    cbSize = (uint)Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>()
                };

                for (uint index = 0; SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref hidGuid, index, ref iface); index++)
                {
                    string path = GetDevicePath(set, ref iface);
                    if (string.IsNullOrEmpty(path)) continue;

                    var info = ReadDeviceInfo(path);
                    if (info != null) result.Add(info);
                }
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(set);
            }

            return result;
        }

        public static byte[]? Exchange(HidDeviceInfo device, byte[] request, Func<byte[], int, bool> isMatch, int timeoutMs, int writeTimeoutMs = 500)
        {
            if (device.InputReportLength == 0 || device.OutputReportLength == 0) return null;

            var hid = FindHidSharpDevice(device);
            if (hid == null) return null;
            if (!hid.TryOpen(out HidStream stream)) return null;

            using (stream)
            {
                int outLen;
                int inLen;
                try
                {
                    outLen = hid.GetMaxOutputReportLength();
                    inLen = hid.GetMaxInputReportLength();
                }
                catch
                {
                    outLen = device.OutputReportLength;
                    inLen = device.InputReportLength;
                }

                if (outLen <= 0 || inLen <= 0) return null;

                stream.WriteTimeout = writeTimeoutMs;
                stream.ReadTimeout = Math.Min(250, Math.Max(50, timeoutMs));

                var outBuffer = NormalizeOutputReport(request, outLen);
                if (!TryWriteReport(stream, outBuffer))
                {
                    if (!TryBuildHidppLongReport(request, outLen, out var longReport)) return null;
                    if (!TryWriteReport(stream, longReport)) return null;
                }

                DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
                var readBuffer = new byte[inLen];

                while (DateTime.UtcNow < deadline)
                {
                    int read;
                    try { read = stream.Read(readBuffer); }
                    catch (TimeoutException) { continue; }
                    catch { return null; }

                    if (read > 0 && isMatch(readBuffer, read))
                    {
                        var matched = new byte[read];
                        Array.Copy(readBuffer, matched, read);
                        return matched;
                    }

                    readBuffer = new byte[inLen];
                }
            }

            return null;
        }

        private static byte[] NormalizeOutputReport(byte[] request, int maxOutputLength)
        {
            if (request.Length <= maxOutputLength) return request.ToArray();

            var buffer = new byte[maxOutputLength];
            Array.Copy(request, buffer, buffer.Length);
            return buffer;
        }

        private static bool TryWriteReport(HidStream stream, byte[] report)
        {
            try
            {
                stream.Write(report);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryBuildHidppLongReport(byte[] shortReport, int maxOutputLength, out byte[] longReport)
        {
            longReport = Array.Empty<byte>();
            if (shortReport.Length != 7 || shortReport[0] != 0x10 || maxOutputLength < 20) return false;

            longReport = new byte[maxOutputLength];
            longReport[0] = 0x11;
            Array.Copy(shortReport, 1, longReport, 1, shortReport.Length - 1);
            return true;
        }

        private static HidDevice? FindHidSharpDevice(HidDeviceInfo device)
        {
            try
            {
                return DeviceList.Local.GetHidDevices()
                    .FirstOrDefault(x =>
                        x.VendorID == device.VendorId &&
                        x.ProductID == device.ProductId &&
                        string.Equals(x.DevicePath, device.Path, StringComparison.OrdinalIgnoreCase));
            }
            catch
            {
                return null;
            }
        }

        public static string StableId(string prefix, string path, int extra = 0)
        {
            unchecked
            {
                uint hash = 2166136261;
                string input = prefix + "|" + extra + "|" + path.ToUpperInvariant();
                foreach (char c in input)
                {
                    hash ^= c;
                    hash *= 16777619;
                }
                return prefix + "_" + hash.ToString("X8");
            }
        }

        private static string GetDevicePath(IntPtr set, ref SP_DEVICE_INTERFACE_DATA iface)
        {
            SetupDiGetDeviceInterfaceDetailW(set, ref iface, IntPtr.Zero, 0, out uint required, IntPtr.Zero);
            if (required == 0) return "";

            IntPtr detail = Marshal.AllocHGlobal((int)required);
            try
            {
                Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);
                if (!SetupDiGetDeviceInterfaceDetailW(set, ref iface, detail, required, out _, IntPtr.Zero))
                    return "";

                return Marshal.PtrToStringUni(detail + 4) ?? "";
            }
            finally
            {
                Marshal.FreeHGlobal(detail);
            }
        }

        private static HidDeviceInfo? ReadDeviceInfo(string path)
        {
            using var handle = Open(path, 0, 0);
            if (handle.IsInvalid) return null;

            var attributes = new HIDD_ATTRIBUTES { Size = Marshal.SizeOf<HIDD_ATTRIBUTES>() };
            if (!HidD_GetAttributes(handle, ref attributes)) return null;

            if (!HidD_GetPreparsedData(handle, out IntPtr preparsed)) return null;
            try
            {
                if (HidP_GetCaps(preparsed, out HIDP_CAPS caps) != HIDP_STATUS_SUCCESS)
                    return null;

                return new HidDeviceInfo
                {
                    Path = path,
                    VendorId = attributes.VendorID,
                    ProductId = attributes.ProductID,
                    UsagePage = caps.UsagePage,
                    Usage = caps.Usage,
                    InputReportLength = caps.InputReportByteLength,
                    OutputReportLength = caps.OutputReportByteLength,
                    ProductName = ReadProductString(handle)
                };
            }
            finally
            {
                HidD_FreePreparsedData(preparsed);
            }
        }

        private static string ReadProductString(SafeFileHandle handle)
        {
            byte[] buffer = new byte[256];
            try
            {
                if (!HidD_GetProductString(handle, buffer, buffer.Length)) return "";
                return Encoding.Unicode.GetString(buffer).TrimEnd('\0').Trim();
            }
            catch
            {
                return "";
            }
        }

        private static SafeFileHandle Open(string path, uint desiredAccess, uint flags)
        {
            return CreateFileW(
                path,
                desiredAccess,
                FILE_SHARE_READ | FILE_SHARE_WRITE,
                IntPtr.Zero,
                OPEN_EXISTING,
                flags,
                IntPtr.Zero);
        }

        private const uint DIGCF_PRESENT = 0x00000002;
        private const uint DIGCF_DEVICEINTERFACE = 0x00000010;
        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint FILE_SHARE_READ = 0x00000001;
        private const uint FILE_SHARE_WRITE = 0x00000002;
        private const uint OPEN_EXISTING = 3;
        private const uint FILE_FLAG_OVERLAPPED = 0x40000000;
        private const int HIDP_STATUS_SUCCESS = 0x00110000;

        [StructLayout(LayoutKind.Sequential)]
        private struct SP_DEVICE_INTERFACE_DATA
        {
            public uint cbSize;
            public Guid InterfaceClassGuid;
            public uint Flags;
            public IntPtr Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HIDD_ATTRIBUTES
        {
            public int Size;
            public ushort VendorID;
            public ushort ProductID;
            public ushort VersionNumber;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HIDP_CAPS
        {
            public ushort Usage;
            public ushort UsagePage;
            public ushort InputReportByteLength;
            public ushort OutputReportByteLength;
            public ushort FeatureReportByteLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
            public ushort[] Reserved;
            public ushort NumberLinkCollectionNodes;
            public ushort NumberInputButtonCaps;
            public ushort NumberInputValueCaps;
            public ushort NumberInputDataIndices;
            public ushort NumberOutputButtonCaps;
            public ushort NumberOutputValueCaps;
            public ushort NumberOutputDataIndices;
            public ushort NumberFeatureButtonCaps;
            public ushort NumberFeatureValueCaps;
            public ushort NumberFeatureDataIndices;
        }

        [DllImport("hid.dll")]
        private static extern void HidD_GetHidGuid(out Guid HidGuid);

        [DllImport("hid.dll", SetLastError = true)]
        private static extern bool HidD_GetAttributes(SafeFileHandle HidDeviceObject, ref HIDD_ATTRIBUTES Attributes);

        [DllImport("hid.dll", SetLastError = true)]
        private static extern bool HidD_GetPreparsedData(SafeFileHandle HidDeviceObject, out IntPtr PreparsedData);

        [DllImport("hid.dll", SetLastError = true)]
        private static extern bool HidD_FreePreparsedData(IntPtr PreparsedData);

        [DllImport("hid.dll", SetLastError = true)]
        private static extern int HidP_GetCaps(IntPtr PreparsedData, out HIDP_CAPS Capabilities);

        [DllImport("hid.dll", SetLastError = true)]
        private static extern bool HidD_GetProductString(SafeFileHandle HidDeviceObject, byte[] Buffer, int BufferLength);

        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr SetupDiGetClassDevsW(
            ref Guid ClassGuid,
            string? Enumerator,
            IntPtr hwndParent,
            uint Flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiEnumDeviceInterfaces(
            IntPtr DeviceInfoSet,
            IntPtr DeviceInfoData,
            ref Guid InterfaceClassGuid,
            uint MemberIndex,
            ref SP_DEVICE_INTERFACE_DATA DeviceInterfaceData);

        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool SetupDiGetDeviceInterfaceDetailW(
            IntPtr DeviceInfoSet,
            ref SP_DEVICE_INTERFACE_DATA DeviceInterfaceData,
            IntPtr DeviceInterfaceDetailData,
            uint DeviceInterfaceDetailDataSize,
            out uint RequiredSize,
            IntPtr DeviceInfoData);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiDestroyDeviceInfoList(IntPtr DeviceInfoSet);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern SafeFileHandle CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);
    }
}
