using System;
using System.Collections.Generic;
using System.Linq;
using Windows.Devices.Power;
using Windows.Gaming.Input;
using WindowsBatteryStatus = Windows.System.Power.BatteryStatus;

namespace LiteMonitor.src.SystemServices
{
    public static class WirelessBatteryService
    {
        public static List<PeripheralBatteryDevice> EnumerateDevices()
        {
            var devices = new List<PeripheralBatteryDevice>();
            List<HidDeviceInfo> hidDevices;

            try { hidDevices = HidBatteryHelpers.Enumerate(); }
            catch { hidDevices = new List<HidDeviceInfo>(); }

            try { devices.AddRange(EnumerateMchoseKeyboards(hidDevices)); } catch { }
            try { devices.AddRange(EnumerateLogitechDevices(hidDevices)); } catch { }
            try { devices.AddRange(EnumerateFlydigiGamepads(hidDevices)); } catch { }
            try { devices.AddRange(EnumerateXboxGamepads(hidDevices)); } catch { }

            return devices
                .Where(d => d.Percent >= 0 && d.Percent <= 100)
                .GroupBy(d => d.Id, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderByDescending(x => x.Percent).First())
                .ToList();
        }

        private static IEnumerable<PeripheralBatteryDevice> EnumerateMchoseKeyboards(List<HidDeviceInfo> hidDevices)
        {
            foreach (var dev in hidDevices)
            {
                if (dev.VendorId != 0x3837 || dev.ProductId != 0x3033) continue;
                if (dev.UsagePage != 0xFF31) continue;
                if (dev.InputReportLength < 64 || dev.OutputReportLength < 64) continue;

                var request = new byte[dev.OutputReportLength];
                int p = dev.OutputReportLength >= 65 ? 1 : 0;
                if (p + 5 >= request.Length) continue;

                request[p + 0] = 0x55;
                request[p + 1] = 0x05;
                request[p + 2] = 0x00;
                request[p + 3] = 0x38;
                request[p + 4] = 0x38;

                var response = HidBatteryHelpers.Exchange(dev, request, IsMchoseResponse, 700);
                if (response == null) continue;

                int offset = response.Length > 1 && response[0] != 0xAA && response[1] == 0xAA ? 1 : 0;
                if (offset + 40 >= response.Length) continue;

                byte raw = response[offset + 40];
                int percent = raw & 0x7F;
                if (percent > 100) continue;
                int displayPercent = RoundMchoseOfficialPercent(percent);

                yield return new PeripheralBatteryDevice
                {
                    Group = PeripheralBatteryGroup.Wireless,
                    Id = HidBatteryHelpers.StableId("MCHOSE_K99", dev.Path),
                    Name = "迈从 K99 V3",
                    ShortName = "K99",
                    Percent = displayPercent,
                    IsCharging = (raw & 0x80) != 0
                };
            }
        }

        private static int RoundMchoseOfficialPercent(int percent)
        {
            int rounded = (int)(Math.Floor((percent + 5) / 10.0) * 10);
            return Math.Clamp(rounded, 0, 100);
        }

        private static bool IsMchoseResponse(byte[] buffer, int count)
        {
            int p = count > 1 && buffer[0] != 0xAA && buffer[1] == 0xAA ? 1 : 0;
            return p + 40 < count &&
                   buffer[p] == 0xAA &&
                   buffer[p + 1] == 0x05 &&
                   buffer[p + 2] == 0x00 &&
                   buffer[p + 4] == 0x38;
        }

        private static IEnumerable<PeripheralBatteryDevice> EnumerateFlydigiGamepads(List<HidDeviceInfo> hidDevices)
        {
            foreach (var dev in hidDevices)
            {
                if (dev.VendorId != 0x37D7) continue;
                if (dev.InputReportLength < 32 || dev.OutputReportLength < 6) continue;

                var request = new byte[dev.OutputReportLength];
                request[0] = 0x03;
                request[1] = 0x5A;
                request[2] = 0xA5;
                request[3] = 0x01;
                request[4] = 0x02;
                request[5] = 0x00;

                var response = HidBatteryHelpers.Exchange(dev, request, IsFlydigiResponse, 1200);
                if (response == null) continue;

                int offset = FindMagicOffset(response, 0x5A, 0xA5);
                if (offset < 0 || offset + 11 >= response.Length) continue;

                byte battery = response[offset + 11];
                int status = (battery >> 4) & 0x0F;
                int level = battery & 0x0F;
                if (level > 5) continue;

                float percent = status == 2 ? 100 : level * 20f;
                if (status is not (0 or 1 or 2)) continue;

                yield return new PeripheralBatteryDevice
                {
                    Group = PeripheralBatteryGroup.Wireless,
                    Id = HidBatteryHelpers.StableId("FLYDIGI", dev.Path),
                    Name = "飞智手柄",
                    ShortName = "飞智",
                    Percent = percent,
                    IsCharging = status is 1 or 2
                };
            }
        }

        private static bool IsFlydigiResponse(byte[] buffer, int count)
        {
            int offset = FindMagicOffset(buffer, 0x5A, 0xA5);
            return offset >= 0 &&
                   offset + 11 < count &&
                   buffer[offset + 2] == 0x01;
        }

        private static IEnumerable<PeripheralBatteryDevice> EnumerateLogitechDevices(List<HidDeviceInfo> hidDevices)
        {
            foreach (var dev in hidDevices)
            {
                if (dev.VendorId != 0x046D) continue;
                if (dev.InputReportLength != 20 || dev.OutputReportLength != 20) continue;

                for (byte devIndex = 1; devIndex <= 6; devIndex++)
                {
                    byte featureIndex = QueryLogitechFeatureIndex(dev, devIndex, 0x1004);
                    bool unifiedBattery = featureIndex != 0;

                    if (featureIndex == 0)
                    {
                        featureIndex = QueryLogitechFeatureIndex(dev, devIndex, 0x1000);
                    }

                    if (featureIndex == 0) continue;

                    if (!TryQueryLogitechStatus(dev, devIndex, featureIndex, unifiedBattery, out int percent, out bool charging))
                        continue;

                    yield return new PeripheralBatteryDevice
                    {
                        Group = PeripheralBatteryGroup.Wireless,
                        Id = "LOGI_D" + devIndex,
                        Name = "罗技无线设备",
                        ShortName = "罗技",
                        Percent = percent,
                        IsCharging = charging
                    };
                }
            }
        }

        private static byte QueryLogitechFeatureIndex(HidDeviceInfo dev, byte devIndex, ushort featureId)
        {
            byte swid = 0x0A;
            var request = new byte[7];
            request[0] = 0x10;
            request[1] = devIndex;
            request[2] = 0x00;
            request[3] = swid;
            request[4] = (byte)(featureId >> 8);
            request[5] = (byte)(featureId & 0xFF);
            request[6] = 0x00;

            var response = HidBatteryHelpers.Exchange(
                dev,
                request,
                (buffer, count) => IsLogitechMatch(buffer, count, devIndex, 0x00, swid),
                800);

            if (response == null || response.Length < 5) return 0;
            return response[4];
        }

        private static bool TryQueryLogitechStatus(HidDeviceInfo dev, byte devIndex, byte featureIndex, bool unifiedBattery, out int percent, out bool charging)
        {
            percent = 0;
            charging = false;

            byte swid = unifiedBattery ? (byte)0x1A : (byte)0x0A;
            var request = new byte[7];
            request[0] = 0x10;
            request[1] = devIndex;
            request[2] = featureIndex;
            request[3] = swid;

            var response = HidBatteryHelpers.Exchange(
                dev,
                request,
                (buffer, count) => IsLogitechMatch(buffer, count, devIndex, featureIndex, swid),
                800);

            if (response == null || response.Length < 7) return false;

            percent = Math.Clamp((int)response[4], 0, 100);
            byte status = response[6];
            charging = unifiedBattery ? status is 1 or 2 or 3 : status is 1 or 2;

            return true;
        }

        private static bool IsLogitechMatch(byte[] buffer, int count, byte devIndex, byte featureIndex, byte swid)
        {
            if (count < 5) return false;
            if (buffer[0] is not (0x10 or 0x11)) return false;
            if (buffer[1] != devIndex) return false;

            if ((buffer[2] == 0x8F || buffer[2] == 0xFF) && count >= 6)
                return false;

            return buffer[2] == featureIndex && buffer[3] == swid;
        }

        private static IEnumerable<PeripheralBatteryDevice> EnumerateXboxGamepads(List<HidDeviceInfo> hidDevices)
        {
            int expectedXboxCount = CountLikelyXboxHidDevices(hidDevices);
            bool hasKnownCustomGamepad = hidDevices.Any(d => d.VendorId == 0x37D7);
            if (expectedXboxCount == 0 && hasKnownCustomGamepad) yield break;

            var gamepads = Gamepad.Gamepads;
            var seenReports = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int emitted = 0;

            for (int i = 0; i < gamepads.Count; i++)
            {
                BatteryReport? report = null;
                try { report = gamepads[i].TryGetBatteryReport(); } catch { }
                if (report is not BatteryReport batteryReport || batteryReport.Status == WindowsBatteryStatus.NotPresent) continue;

                int? remaining = batteryReport.RemainingCapacityInMilliwattHours;
                int? full = batteryReport.FullChargeCapacityInMilliwattHours;
                int? design = batteryReport.DesignCapacityInMilliwattHours;
                int denominator = full.GetValueOrDefault() > 0
                    ? full.Value
                    : design.GetValueOrDefault();

                if (!remaining.HasValue || denominator <= 0) continue;

                float percent = Math.Clamp((remaining.Value * 100f) / denominator, 0f, 100f);
                string reportSignature = GetXboxReportSignature(batteryReport, percent);
                if (!seenReports.Add(reportSignature)) continue;
                if (expectedXboxCount > 0 && emitted >= expectedXboxCount) yield break;

                emitted++;

                yield return new PeripheralBatteryDevice
                {
                    Group = PeripheralBatteryGroup.Wireless,
                    Id = HidBatteryHelpers.StableId("XBOX", reportSignature),
                    Name = "Xbox 手柄",
                    ShortName = "Xbox",
                    Percent = percent,
                    IsCharging = batteryReport.Status is WindowsBatteryStatus.Charging or WindowsBatteryStatus.Idle
                };
            }
        }

        private static int CountLikelyXboxHidDevices(List<HidDeviceInfo> hidDevices)
        {
            return hidDevices
                .Where(d => d.VendorId == 0x045E && (d.InputReportLength > 0 || d.OutputReportLength > 0))
                .Select(d => GetHidInstanceIdentity(d.Path))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count();
        }

        private static string GetHidInstanceIdentity(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";

            int guidStart = path.IndexOf("#{", StringComparison.Ordinal);
            return guidStart > 0 ? path.Substring(0, guidStart) : path;
        }

        private static string GetXboxReportSignature(BatteryReport report, float percent)
        {
            return string.Join("|",
                report.Status,
                report.RemainingCapacityInMilliwattHours?.ToString() ?? "",
                report.FullChargeCapacityInMilliwattHours?.ToString() ?? "",
                report.DesignCapacityInMilliwattHours?.ToString() ?? "",
                Math.Round(percent).ToString());
        }

        private static int FindMagicOffset(byte[] buffer, byte first, byte second)
        {
            if (buffer.Length >= 2 && buffer[0] == first && buffer[1] == second) return 0;
            if (buffer.Length >= 3 && buffer[1] == first && buffer[2] == second) return 1;
            return -1;
        }
    }
}
