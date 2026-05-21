using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;

namespace LiteMonitor.src.SystemServices
{
    public static class BluetoothBatteryService
    {
        private const uint DIGCF_PRESENT = 0x00000002;
        private const uint DIGCF_ALLCLASSES = 0x00000004;

        private static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);

        private static readonly DEVPROPKEY DEVPKEY_Device_BatteryLevel = new()
        {
            fmtid = new Guid(0x104EA319, 0x6EE2, 0x4701, 0xBD, 0x47, 0x8D, 0xDB, 0xF4, 0x25, 0xBB, 0xE5),
            pid = 2
        };

        private static readonly DEVPROPKEY DEVPKEY_Device_FriendlyName = new()
        {
            fmtid = new Guid(0xa45c254e, 0xdf1c, 0x4efd, 0x80, 0x20, 0x67, 0xd1, 0x46, 0xa8, 0x50, 0xe0),
            pid = 14
        };

        private static readonly DEVPROPKEY DEVPKEY_Device_DeviceDesc = new()
        {
            fmtid = new Guid(0xa45c254e, 0xdf1c, 0x4efd, 0x80, 0x20, 0x67, 0xd1, 0x46, 0xa8, 0x50, 0xe0),
            pid = 2
        };

        private static readonly DEVPROPKEY DEVPKEY_Bluetooth_DeviceAddress = new()
        {
            fmtid = new Guid(0x2BD67D8B, 0x8BEB, 0x48D5, 0x87, 0xE0, 0x6C, 0xDA, 0x34, 0x28, 0x04, 0x0A),
            pid = 1
        };

        public static List<PeripheralBatteryDevice> EnumerateDevices()
        {
            var result = new List<PeripheralBatteryDevice>();
            IntPtr h = SetupDiGetClassDevsW(IntPtr.Zero, null, IntPtr.Zero, DIGCF_PRESENT | DIGCF_ALLCLASSES);
            if (h == IntPtr.Zero || h == INVALID_HANDLE_VALUE) return result;

            try
            {
                var data = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
                for (uint i = 0; SetupDiEnumDeviceInfo(h, i, ref data); i++)
                {
                    byte? level = ReadByteProperty(h, ref data, DEVPKEY_Device_BatteryLevel);
                    if (!level.HasValue || level.Value == 0xFF || level.Value > 100) continue;

                    string instanceId = GetDeviceInstanceId(h, ref data);
                    ulong? address = ReadBluetoothAddressProperty(h, ref data)
                        ?? ParseBluetoothAddress(instanceId);
                    if (!address.HasValue) continue;

                    if (!IsBluetoothDeviceConnected(address.Value)) continue;

                    string name = ReadStringProperty(h, ref data, DEVPKEY_Device_FriendlyName);
                    if (string.IsNullOrWhiteSpace(name))
                    {
                        name = ReadStringProperty(h, ref data, DEVPKEY_Device_DeviceDesc);
                    }

                    if (string.IsNullOrWhiteSpace(name)) name = "Bluetooth";
                    name = CleanName(name);
                    int percent = IsMchoseK99Identity(name, instanceId)
                        ? RoundMchoseOfficialPercent(level.Value)
                        : level.Value;

                    result.Add(new PeripheralBatteryDevice
                    {
                        Group = PeripheralBatteryGroup.Bluetooth,
                        Id = address.Value.ToString("X12", CultureInfo.InvariantCulture),
                        Name = name,
                        ShortName = ShortenName(name, "BT"),
                        Percent = percent,
                        IsCharging = false
                    });
                }
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(h);
            }

            return result
                .GroupBy(x => x.Id, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderByDescending(x => x.Percent).First())
                .ToList();
        }

        private static bool IsBluetoothDeviceConnected(ulong address)
        {
            if (TryPingBleDevice(address)) return true;
            if (TryGetClassicConnectionStatus(address, out bool connected) && connected) return true;
            return false;
        }

        private static bool TryPingBleDevice(ulong address)
        {
            BluetoothLEDevice? device = null;

            try
            {
                var deviceTask = BluetoothLEDevice.FromBluetoothAddressAsync(address).AsTask();
                if (!deviceTask.Wait(2000)) return false;
                device = deviceTask.Result;
                if (device == null) return false;

                var servicesTask = device.GetGattServicesAsync(BluetoothCacheMode.Uncached).AsTask();
                if (!servicesTask.Wait(3000)) return false;

                var result = servicesTask.Result;
                return result.Status == GattCommunicationStatus.Success &&
                       result.Services != null &&
                       result.Services.Count > 0;
            }
            catch
            {
                return false;
            }
            finally
            {
                try { device?.Dispose(); } catch { }
            }
        }

        private static bool TryGetClassicConnectionStatus(ulong address, out bool connected)
        {
            connected = false;
            BluetoothDevice? device = null;

            try
            {
                var task = BluetoothDevice.FromBluetoothAddressAsync(address).AsTask();
                if (!task.Wait(2000)) return false;
                device = task.Result;
                if (device == null) return false;

                connected = device.ConnectionStatus == BluetoothConnectionStatus.Connected;
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                try { device?.Dispose(); } catch { }
            }
        }

        private static byte? ReadByteProperty(IntPtr deviceInfoSet, ref SP_DEVINFO_DATA data, DEVPROPKEY key)
        {
            byte[] buffer = new byte[8];
            if (!TryReadProperty(deviceInfoSet, ref data, key, buffer, out uint required) || required == 0)
                return null;

            return buffer[0];
        }

        private static string ReadStringProperty(IntPtr deviceInfoSet, ref SP_DEVINFO_DATA data, DEVPROPKEY key)
        {
            byte[] buffer = new byte[1024];
            if (!TryReadProperty(deviceInfoSet, ref data, key, buffer, out uint required) || required == 0)
                return "";

            int count = (int)Math.Min(required, (uint)buffer.Length);
            return Encoding.Unicode.GetString(buffer, 0, count).TrimEnd('\0').Trim();
        }

        private static ulong? ReadBluetoothAddressProperty(IntPtr deviceInfoSet, ref SP_DEVINFO_DATA data)
        {
            byte[] buffer = new byte[128];
            if (!TryReadProperty(deviceInfoSet, ref data, DEVPKEY_Bluetooth_DeviceAddress, buffer, out uint required) || required == 0)
                return null;

            string text = Encoding.Unicode.GetString(buffer, 0, (int)Math.Min(required, (uint)buffer.Length))
                .TrimEnd('\0')
                .Trim();

            if (TryParseAddress(text, out ulong address)) return address;

            if (required >= 8)
            {
                try { return BitConverter.ToUInt64(buffer, 0); } catch { }
            }

            return null;
        }

        private static bool TryReadProperty(IntPtr deviceInfoSet, ref SP_DEVINFO_DATA data, DEVPROPKEY key, byte[] buffer, out uint required)
        {
            required = 0;
            uint propertyType;
            DEVPROPKEY localKey = key;
            return SetupDiGetDevicePropertyW(
                deviceInfoSet,
                ref data,
                ref localKey,
                out propertyType,
                buffer,
                (uint)buffer.Length,
                out required,
                0);
        }

        private static string GetDeviceInstanceId(IntPtr deviceInfoSet, ref SP_DEVINFO_DATA data)
        {
            var sb = new StringBuilder(512);
            return SetupDiGetDeviceInstanceIdW(deviceInfoSet, ref data, sb, (uint)sb.Capacity, out _)
                ? sb.ToString()
                : "";
        }

        private static ulong? ParseBluetoothAddress(string instanceId)
        {
            if (string.IsNullOrWhiteSpace(instanceId)) return null;

            var match = Regex.Match(instanceId, @"(?:DEV_|_)([0-9A-Fa-f]{12})(?:\\|&|_|$)");
            if (!match.Success)
            {
                match = Regex.Match(instanceId, @"([0-9A-Fa-f]{12})");
            }

            if (!match.Success) return null;
            return TryParseAddress(match.Groups[1].Value, out ulong address) ? address : null;
        }

        private static bool TryParseAddress(string value, out ulong address)
        {
            address = 0;
            if (string.IsNullOrWhiteSpace(value)) return false;

            string hex = Regex.Replace(value, "[^0-9A-Fa-f]", "");
            if (hex.Length < 12) return false;
            if (hex.Length > 12) hex = hex[^12..];

            return ulong.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out address);
        }

        private static string CleanName(string name)
        {
            name = name.Replace("\r", " ").Replace("\n", " ").Trim();
            while (name.Contains("  ", StringComparison.Ordinal)) name = name.Replace("  ", " ");
            return name;
        }

        private static bool IsMchoseK99Identity(string name, string instanceId)
        {
            return name.Contains("K99", StringComparison.OrdinalIgnoreCase) ||
                   name.Contains("MCHOSE", StringComparison.OrdinalIgnoreCase) ||
                   name.Contains("迈从", StringComparison.OrdinalIgnoreCase) ||
                   instanceId.Contains("VID_3837", StringComparison.OrdinalIgnoreCase) ||
                   instanceId.Contains("00023837", StringComparison.OrdinalIgnoreCase);
        }

        private static int RoundMchoseOfficialPercent(int percent)
        {
            int rounded = (int)(Math.Floor((percent + 5) / 10.0) * 10);
            return Math.Clamp(rounded, 0, 100);
        }

        private static string ShortenName(string name, string fallback)
        {
            if (string.IsNullOrWhiteSpace(name)) return fallback;
            name = CleanName(name);
            return name.Length <= 8 ? name : name[..8];
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DEVPROPKEY
        {
            public Guid fmtid;
            public uint pid;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SP_DEVINFO_DATA
        {
            public uint cbSize;
            public Guid ClassGuid;
            public uint DevInst;
            public IntPtr Reserved;
        }

        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr SetupDiGetClassDevsW(
            IntPtr ClassGuid,
            string? Enumerator,
            IntPtr hwndParent,
            uint Flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiEnumDeviceInfo(
            IntPtr DeviceInfoSet,
            uint MemberIndex,
            ref SP_DEVINFO_DATA DeviceInfoData);

        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool SetupDiGetDevicePropertyW(
            IntPtr DeviceInfoSet,
            ref SP_DEVINFO_DATA DeviceInfoData,
            ref DEVPROPKEY PropertyKey,
            out uint PropertyType,
            byte[] PropertyBuffer,
            uint PropertyBufferSize,
            out uint RequiredSize,
            uint Flags);

        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool SetupDiGetDeviceInstanceIdW(
            IntPtr DeviceInfoSet,
            ref SP_DEVINFO_DATA DeviceInfoData,
            StringBuilder DeviceInstanceId,
            uint DeviceInstanceIdSize,
            out uint RequiredSize);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiDestroyDeviceInfoList(IntPtr DeviceInfoSet);
    }
}
