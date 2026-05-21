using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LiteMonitor.src.Core;
using RuntimeInfoService = LiteMonitor.src.SystemServices.InfoService.InfoService;

namespace LiteMonitor.src.SystemServices
{
    public enum PeripheralBatteryGroup
    {
        Wireless,
        Bluetooth
    }

    public sealed class PeripheralBatteryDevice
    {
        public PeripheralBatteryGroup Group { get; init; }
        public string Id { get; init; } = "";
        public string Name { get; init; } = "";
        public string ShortName { get; init; } = "";
        public float Percent { get; init; }
        public bool IsCharging { get; init; }

        public string Key => Group == PeripheralBatteryGroup.Bluetooth
            ? PeripheralBatteryMonitor.BluetoothKeyPrefix + Id
            : PeripheralBatteryMonitor.WirelessKeyPrefix + Id;
    }

    public sealed class PeripheralBatteryMonitor : IDisposable
    {
        public const string WirelessKeyPrefix = "DASH.WL_";
        public const string BluetoothKeyPrefix = "DASH.BT_";
        public const string WirelessMonitorKey = "DASH.WL";
        public const string BluetoothMonitorKey = "DASH.BT";
        public const string WirelessGroupKey = "WL";
        public const string BluetoothGroupKey = "BT";

        private const int ScanIntervalMs = 60_000;

        private static readonly PeripheralBatteryMonitor _instance = new();
        public static PeripheralBatteryMonitor Instance => _instance;

        private readonly object _sync = new();
        private readonly HashSet<string> _onlineKeys = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _knownKeys = new(StringComparer.OrdinalIgnoreCase);

        private Settings? _settings;
        private CancellationTokenSource? _cts;
        private Task? _loopTask;
        private int _refreshing;
        private int _layoutDirty;
        private bool _started;

        private PeripheralBatteryMonitor() { }

        public bool ConsumeLayoutDirty() => Interlocked.Exchange(ref _layoutDirty, 0) != 0;

        public static bool IsPeripheralKey(string key)
        {
            return key.StartsWith(WirelessKeyPrefix, StringComparison.OrdinalIgnoreCase) ||
                   key.StartsWith(BluetoothKeyPrefix, StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsPeripheralGroupKey(string key)
        {
            return key.Equals(WirelessMonitorKey, StringComparison.OrdinalIgnoreCase) ||
                   key.Equals(BluetoothMonitorKey, StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsWirelessKey(string key) =>
            key.StartsWith(WirelessKeyPrefix, StringComparison.OrdinalIgnoreCase);

        public static bool IsBluetoothKey(string key) =>
            key.StartsWith(BluetoothKeyPrefix, StringComparison.OrdinalIgnoreCase);

        public bool ShouldDisplay(string key, bool forTaskbar = false)
        {
            if (IsPeripheralGroupKey(key)) return false;
            if (!IsPeripheralKey(key)) return true;

            lock (_sync)
            {
                if (!_onlineKeys.Contains(key)) return false;
            }

            var settings = _settings ?? Settings.Load();
            return IsGroupEnabled(settings, key, forTaskbar);
        }

        public void Start(Settings settings)
        {
            if (_started) return;
            _started = true;
            _settings = settings;

            EnsureGroupItems(settings, saveIfChanged: true);
            RestoreKnownItems(settings);

            _cts = new CancellationTokenSource();
            _loopTask = Task.Run(() => RunLoopAsync(_cts.Token));
        }

        public void Stop()
        {
            try { _cts?.Cancel(); } catch { }
            try { _loopTask?.Wait(1000); } catch { }
            _cts?.Dispose();
            _cts = null;
            _loopTask = null;
            _started = false;
        }

        public Task RefreshNowAsync()
        {
            return RefreshInternalAsync(_cts?.Token ?? CancellationToken.None);
        }

        private async Task RunLoopAsync(CancellationToken ct)
        {
            await RefreshInternalAsync(ct).ConfigureAwait(false);

            while (!ct.IsCancellationRequested)
            {
                try { await Task.Delay(ScanIntervalMs, ct).ConfigureAwait(false); }
                catch (TaskCanceledException) { break; }

                await RefreshInternalAsync(ct).ConfigureAwait(false);
            }
        }

        private async Task RefreshInternalAsync(CancellationToken ct)
        {
            if (Interlocked.Exchange(ref _refreshing, 1) == 1) return;

            try
            {
                var devices = await Task.Run(() => ScanDevices(), ct).ConfigureAwait(false);
                ApplySnapshot(devices);
            }
            catch
            {
                // External device scans must never destabilize the main monitor.
            }
            finally
            {
                Interlocked.Exchange(ref _refreshing, 0);
            }
        }

        private static List<PeripheralBatteryDevice> ScanDevices()
        {
            var list = new List<PeripheralBatteryDevice>();

            try { list.AddRange(WirelessBatteryService.EnumerateDevices()); } catch { }
            try { list.AddRange(BluetoothBatteryService.EnumerateDevices()); } catch { }

            return list
                .Where(d => !string.IsNullOrWhiteSpace(d.Id) && d.Percent >= 0 && d.Percent <= 100)
                .GroupBy(d => d.Key, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderByDescending(x => x.Percent).First())
                .ToList();
        }

        private void ApplySnapshot(List<PeripheralBatteryDevice> devices)
        {
            var settings = _settings ?? Settings.Load();
            bool itemsChanged = false;
            var newOnline = new HashSet<string>(devices.Select(d => d.Key), StringComparer.OrdinalIgnoreCase);

            foreach (var device in devices)
            {
                InjectRuntimeValues(settings, device);
            }

            lock (_sync)
            {
                if (!_onlineKeys.SetEquals(newOnline))
                {
                    _onlineKeys.Clear();
                    foreach (string key in newOnline) _onlineKeys.Add(key);
                    Interlocked.Exchange(ref _layoutDirty, 1);
                }
            }

            lock (settings.MonitorItems)
            {
                foreach (var device in devices)
                {
                    var item = settings.MonitorItems.FirstOrDefault(x =>
                        x.Key.Equals(device.Key, StringComparison.OrdinalIgnoreCase));

                    if (item == null)
                    {
                        item = CreateMonitorItem(settings, device);
                        settings.MonitorItems.Add(item);
                        itemsChanged = true;
                    }
                    else
                    {
                        if (string.IsNullOrEmpty(item.UserLabel))
                        {
                            item.UserLabel = device.Name;
                            itemsChanged = true;
                        }

                        if (string.IsNullOrEmpty(item.TaskbarLabel))
                        {
                            item.TaskbarLabel = device.ShortName;
                            itemsChanged = true;
                        }

                    }

                    lock (_sync) _knownKeys.Add(device.Key);
                }

                if (NormalizePeripheralBatteryOrder(settings))
                {
                    itemsChanged = true;
                }

                if (itemsChanged)
                {
                    settings.MonitorItems = settings.MonitorItems
                        .OrderBy(x => x.SortIndex)
                        .ToList();
                }
            }

            if (itemsChanged)
            {
                settings.Save();
                Interlocked.Exchange(ref _layoutDirty, 1);
            }
        }

        private static MonitorItemConfig CreateMonitorItem(Settings settings, PeripheralBatteryDevice device)
        {
            int sortBase = device.Group == PeripheralBatteryGroup.Bluetooth ? 560 : 540;
            int sortIndex = NextSortIndex(settings, device.Group, sortBase);
            int taskbarSortIndex = settings.MonitorItems.Count > 0
                ? settings.MonitorItems.Max(x => x.TaskbarSortIndex) + 1
                : sortIndex;

            return new MonitorItemConfig
            {
                Key = device.Key,
                UserLabel = device.Name,
                TaskbarLabel = device.ShortName,
                UnitPanel = null,
                UnitTaskbar = null,
                VisibleInPanel = true,
                VisibleInTaskbar = false,
                SortIndex = sortIndex,
                TaskbarSortIndex = taskbarSortIndex
            };
        }

        private static int NextSortIndex(Settings settings, PeripheralBatteryGroup group, int fallback)
        {
            string prefix = group == PeripheralBatteryGroup.Bluetooth ? BluetoothKeyPrefix : WirelessKeyPrefix;
            string rootKey = group == PeripheralBatteryGroup.Bluetooth ? BluetoothMonitorKey : WirelessMonitorKey;
            var peers = settings.MonitorItems
                .Where(x => x.Key.Equals(rootKey, StringComparison.OrdinalIgnoreCase) ||
                            x.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (peers.Count > 0)
            {
                int next = peers.Max(x => x.SortIndex) + 1;
                while (settings.MonitorItems.Any(x => x.SortIndex == next)) next++;
                return next;
            }

            int maxBatterySort = settings.MonitorItems
                .Where(x => x.Key.StartsWith("BAT.", StringComparison.OrdinalIgnoreCase))
                .Select(x => x.SortIndex)
                .DefaultIfEmpty(fallback - 1)
                .Max();

            int candidate = Math.Max(fallback, maxBatterySort + 1);
            while (settings.MonitorItems.Any(x => x.SortIndex == candidate)) candidate++;
            return candidate;
        }

        private static void InjectRuntimeValues(Settings settings, PeripheralBatteryDevice device)
        {
            string itemKey = device.Key;
            string dashKey = itemKey.Substring("DASH.".Length);
            string value = Math.Round(device.Percent)
                .ToString("0", CultureInfo.InvariantCulture);
            string unit = device.IsCharging ? "%⚡" : "%";

            RuntimeInfoService.Instance.InjectValue(dashKey, value);
            RuntimeInfoService.Instance.InjectValue(itemKey + ".Unit", unit);
            RuntimeInfoService.Instance.InjectValue(dashKey + ".Unit", unit);
            RuntimeInfoService.Instance.InjectValue(dashKey + ".Color", GetColorState(settings, device));
            RuntimeInfoService.Instance.InjectValue("PROP.Label." + itemKey, device.Name);
            RuntimeInfoService.Instance.InjectValue("PROP.ShortLabel." + itemKey, device.ShortName);
        }

        private static string GetColorState(Settings settings, PeripheralBatteryDevice device)
        {
            var range = device.Group == PeripheralBatteryGroup.Bluetooth
                ? settings.Thresholds.BatteryBluetooth
                : settings.Thresholds.BatteryWireless;

            double warn = range.Warn;
            double crit = range.Crit;

            if (warn <= crit)
            {
                warn = Math.Max(crit + 1, 40);
            }

            if (device.Percent <= crit) return "2";
            if (device.Percent <= warn) return "1";
            return "0";
        }

        private void RestoreKnownItems(Settings settings)
        {
            lock (_sync)
            {
                _knownKeys.Clear();
                foreach (var item in settings.MonitorItems.Where(x => IsPeripheralKey(x.Key)))
                {
                    _knownKeys.Add(item.Key);
                }
            }
        }

        private static bool IsGroupEnabled(Settings settings, string deviceKey, bool forTaskbar)
        {
            string rootKey = IsBluetoothKey(deviceKey) ? BluetoothMonitorKey : WirelessMonitorKey;
            var root = settings.MonitorItems.FirstOrDefault(x =>
                x.Key.Equals(rootKey, StringComparison.OrdinalIgnoreCase));

            if (root == null) return true;
            return forTaskbar ? root.VisibleInTaskbar : root.VisibleInPanel;
        }

        private static void EnsureGroupItems(Settings settings, bool saveIfChanged)
        {
            if (settings.MonitorItems == null) return;

            bool changed = false;
            lock (settings.MonitorItems)
            {
                if (!settings.MonitorItems.Any(x => x.Key.Equals(WirelessMonitorKey, StringComparison.OrdinalIgnoreCase)))
                {
                    settings.MonitorItems.Add(CreateGroupItem(WirelessMonitorKey, 540, 540));
                    changed = true;
                }

                if (!settings.MonitorItems.Any(x => x.Key.Equals(BluetoothMonitorKey, StringComparison.OrdinalIgnoreCase)))
                {
                    settings.MonitorItems.Add(CreateGroupItem(BluetoothMonitorKey, 560, 560));
                    changed = true;
                }

                if (NormalizePeripheralBatteryOrder(settings))
                {
                    changed = true;
                }

                if (changed)
                {
                    settings.MonitorItems = settings.MonitorItems
                        .OrderBy(x => x.SortIndex)
                        .ToList();
                }
            }

            if (changed && saveIfChanged)
            {
                settings.Save();
            }
        }

        private static MonitorItemConfig CreateGroupItem(string key, int sortIndex, int taskbarSortIndex)
        {
            return new MonitorItemConfig
            {
                Key = key,
                VisibleInPanel = true,
                VisibleInTaskbar = false,
                SortIndex = sortIndex,
                TaskbarSortIndex = taskbarSortIndex
            };
        }

        private static bool NormalizePeripheralBatteryOrder(Settings settings)
        {
            var orderedItems = settings.MonitorItems
                .OrderBy(x => x.SortIndex)
                .ToList();
            var bluetoothItems = orderedItems
                .Where(x => IsBluetoothGroupOrDeviceKey(x.Key))
                .ToList();

            if (!orderedItems.Any(x => IsWirelessGroupOrDeviceKey(x.Key)) || bluetoothItems.Count == 0)
                return false;

            var desiredItems = orderedItems
                .Where(x => !IsBluetoothGroupOrDeviceKey(x.Key))
                .ToList();

            int insertIndex = desiredItems.FindLastIndex(x => IsWirelessGroupOrDeviceKey(x.Key));
            if (insertIndex < 0) return false;

            desiredItems.InsertRange(insertIndex + 1, bluetoothItems);
            if (orderedItems.Select(x => x.Key).SequenceEqual(desiredItems.Select(x => x.Key)))
            {
                return false;
            }

            int nextSortIndex = orderedItems.Count > 0 ? orderedItems.Min(x => x.SortIndex) : 0;
            foreach (var item in desiredItems)
            {
                item.SortIndex = nextSortIndex++;
            }

            return true;
        }

        private static bool IsWirelessGroupOrDeviceKey(string key)
        {
            return key.Equals(WirelessMonitorKey, StringComparison.OrdinalIgnoreCase) ||
                   key.StartsWith(WirelessKeyPrefix, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsBluetoothGroupOrDeviceKey(string key)
        {
            return key.Equals(BluetoothMonitorKey, StringComparison.OrdinalIgnoreCase) ||
                   key.StartsWith(BluetoothKeyPrefix, StringComparison.OrdinalIgnoreCase);
        }

        public void Dispose() => Stop();
    }
}
