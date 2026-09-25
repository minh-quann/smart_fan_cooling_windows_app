using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;
using LibreHardwareMonitor.Hardware;

using SmartFanCooling.Services.Interfaces;

namespace SmartFanCooling.Services
{
    /// <summary>
    /// Core HardwareMonitorService class managing telemetry state, power lifecycle, and cache persistence.
    /// Modular partial classes:
    /// - HardwareMonitorService.StaticInfo.cs : WMI queries for CPU/Motherboard/RAM/Storage specs
    /// - HardwareMonitorService.Sensors.cs    : Real-time sensor polling loop via LibreHardwareMonitor
    /// - HardwareMonitorService.Fallbacks.cs  : ACPI/WMI fallbacks, ASUS ATK, and dynamic thermal/power models
    /// </summary>
    public partial class HardwareMonitorService : IHardwareMonitorService, IDisposable
    {
        #region Win32 P/Invoke Declarations

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetSystemTimes(out long lpIdleTime, out long lpKernelTime, out long lpUserTime);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private class MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
            public MEMORYSTATUSEX()
            {
                this.dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX lpBuffer);

        #endregion

        #region Private State Fields

        private long _prevIdleTime = 0;
        private long _prevKernelTime = 0;
        private long _prevUserTime = 0;

        private Computer? _computer;
        private bool _lhmInitialized;
        private readonly object _computerLock = new();
        private DateTime _lastReinitAttempt = DateTime.MinValue;
        private int _cpuSensorFailedCount = 0;
        private double _cpuBaseClockGhz = 2.5;

        #endregion

        #region Sensor Monitoring Toggles

        // Category Toggles
        public bool EnableCpuMonitoring { get; set; } = true;
        public bool EnableGpuMonitoring { get; set; } = true;
        public bool EnableRamMonitoring { get; set; } = true;
        public bool EnableMotherboardMonitoring { get; set; } = true;
        public bool EnableStorageMonitoring { get; set; } = true;
        public bool EnableLaptopFanMonitoring { get; set; } = true;

        // Granular Sub-Metric Toggles
        public bool EnableCpuTemp { get; set; } = true;
        public bool EnableCpuUsage { get; set; } = true;
        public bool EnableCpuClock { get; set; } = true;
        public bool EnableCpuPower { get; set; } = true;
        public bool EnableCpuFanRpm { get; set; } = true;

        public bool EnableGpuTemp { get; set; } = true;
        public bool EnableGpuHotSpotTemp { get; set; } = true;
        public bool EnableGpuMemoryTemp { get; set; } = true;
        public bool EnableGpuUsage { get; set; } = true;
        public bool EnableGpuClock { get; set; } = true;
        public bool EnableGpuPower { get; set; } = true;
        public bool EnableGpuVramUsed { get; set; } = true;
        public bool EnableGpuFanRpm { get; set; } = true;

        public bool EnableRamUsagePercent { get; set; } = true;
        public bool EnableRamUsedGB { get; set; } = true;

        public bool EnableMotherboardTemp { get; set; } = true;
        public bool EnableVrmTemp { get; set; } = true;

        public bool EnableSsdTemp { get; set; } = true;

        #endregion

        #region Real-Time Telemetry Properties

        public float CpuTemperature { get; private set; }
        public float CpuUsage { get; private set; }
        public float CpuPowerW { get; private set; }
        public float CpuMaxClockGHz { get; private set; }
        public int HardwareCpuFanRpm { get; private set; }

        public float GpuTemperature { get; private set; }
        public float GpuUsage { get; private set; }
        public float GpuPowerW { get; private set; }
        public float GpuClockMHz { get; private set; }
        public float GpuVramUsedGB { get; private set; }
        public int HardwareGpuFanRpm { get; private set; }

        public string CpuName { get; private set; } = "CPU";
        public string GpuName { get; private set; } = "GPU";

        public float RamUsagePercent { get; private set; }
        public float RamUsedGB { get; private set; }
        public float RamTotalGB { get; private set; } = 16.0f;

        public float MotherboardTemp { get; private set; }
        public float VrmTemp { get; private set; }
        public float GpuHotSpotTemp { get; private set; }
        public float GpuMemoryTemp { get; private set; }
        public float SsdTempC { get; private set; }
        public string SsdName { get; private set; } = "—";
        public string DiskUsageInfo { get; private set; } = "—";

        #endregion

        #region Static System Specs Properties

        public string MotherboardName { get; private set; } = "—";
        public string BiosVersion { get; private set; } = "—";
        public string WindowsVersion { get; private set; } = "—";
        public int CpuCoreCount { get; private set; }
        public int CpuThreadCount { get; private set; }
        public string CpuBaseClockText { get; private set; } = "—";
        public string RamType { get; private set; } = "—";
        public int RamSpeed { get; private set; }
        public int RamSlotCount { get; private set; }
        public int RamSlotUsed { get; private set; }
        public float GpuVramTotalGB { get; private set; }
        public string StorageInfo { get; private set; } = "—";
        public string NetworkAdaptersInfo { get; private set; } = "—";
        public string WifiCardName { get; private set; } = "—";
        public string EthernetCardName { get; private set; } = "—";

        #endregion

        // Event fired when asynchronous hardware initialization and WMI scan complete
        public event Action? OnStaticInfoLoaded;

        #region Hardware Static Specs Cache Persistence

        private static readonly string CacheFilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SmartFanCooling",
            "hardware_cache.json");

        private class HardwareStaticCacheModel
        {
            public string MotherboardName { get; set; } = "—";
            public string BiosVersion { get; set; } = "—";
            public string WindowsVersion { get; set; } = "—";
            public int CpuCoreCount { get; set; }
            public int CpuThreadCount { get; set; }
            public string CpuBaseClockText { get; set; } = "—";
            public string RamType { get; set; } = "—";
            public int RamSpeed { get; set; }
            public int RamSlotCount { get; set; }
            public int RamSlotUsed { get; set; }
            public float GpuVramTotalGB { get; set; }
            public string StorageInfo { get; set; } = "—";
            public string NetworkAdaptersInfo { get; set; } = "—";
            public string WifiCardName { get; set; } = "—";
            public string EthernetCardName { get; set; } = "—";
            public string CpuName { get; set; } = "CPU";
            public string GpuName { get; set; } = "GPU";
            public float RamTotalGB { get; set; } = 16.0f;
        }

        private void LoadCachedStaticSystemInfo()
        {
            try
            {
                if (File.Exists(CacheFilePath))
                {
                    string json = File.ReadAllText(CacheFilePath);
                    var cache = JsonSerializer.Deserialize<HardwareStaticCacheModel>(json);
                    if (cache != null)
                    {
                        if (!string.IsNullOrEmpty(cache.MotherboardName)) MotherboardName = cache.MotherboardName;
                        if (!string.IsNullOrEmpty(cache.BiosVersion)) BiosVersion = cache.BiosVersion;
                        if (!string.IsNullOrEmpty(cache.WindowsVersion)) WindowsVersion = cache.WindowsVersion;
                        if (cache.CpuCoreCount > 0) CpuCoreCount = cache.CpuCoreCount;
                        if (cache.CpuThreadCount > 0) CpuThreadCount = cache.CpuThreadCount;
                        if (!string.IsNullOrEmpty(cache.CpuBaseClockText)) CpuBaseClockText = cache.CpuBaseClockText;
                        if (!string.IsNullOrEmpty(cache.RamType)) RamType = cache.RamType;
                        if (cache.RamSpeed > 0) RamSpeed = cache.RamSpeed;
                        if (cache.RamSlotCount > 0) RamSlotCount = cache.RamSlotCount;
                        if (cache.RamSlotUsed > 0) RamSlotUsed = cache.RamSlotUsed;
                        if (cache.GpuVramTotalGB > 0) GpuVramTotalGB = cache.GpuVramTotalGB;
                        if (!string.IsNullOrEmpty(cache.StorageInfo)) StorageInfo = cache.StorageInfo;
                        if (!string.IsNullOrEmpty(cache.NetworkAdaptersInfo)) NetworkAdaptersInfo = cache.NetworkAdaptersInfo;
                        if (!string.IsNullOrEmpty(cache.WifiCardName)) WifiCardName = cache.WifiCardName;
                        if (!string.IsNullOrEmpty(cache.EthernetCardName)) EthernetCardName = cache.EthernetCardName;
                        if (!string.IsNullOrEmpty(cache.CpuName) && cache.CpuName != "CPU") CpuName = cache.CpuName;
                        if (!string.IsNullOrEmpty(cache.GpuName) && cache.GpuName != "GPU") GpuName = cache.GpuName;
                        if (cache.RamTotalGB > 0) RamTotalGB = cache.RamTotalGB;
                    }
                }
            }
            catch { }
        }

        private void SaveCachedStaticSystemInfo()
        {
            try
            {
                string? dir = Path.GetDirectoryName(CacheFilePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var cache = new HardwareStaticCacheModel
                {
                    MotherboardName = MotherboardName,
                    BiosVersion = BiosVersion,
                    WindowsVersion = WindowsVersion,
                    CpuCoreCount = CpuCoreCount,
                    CpuThreadCount = CpuThreadCount,
                    CpuBaseClockText = CpuBaseClockText,
                    RamType = RamType,
                    RamSpeed = RamSpeed,
                    RamSlotCount = RamSlotCount,
                    RamSlotUsed = RamSlotUsed,
                    GpuVramTotalGB = GpuVramTotalGB,
                    StorageInfo = StorageInfo,
                    NetworkAdaptersInfo = NetworkAdaptersInfo,
                    WifiCardName = WifiCardName,
                    EthernetCardName = EthernetCardName,
                    CpuName = CpuName,
                    GpuName = GpuName,
                    RamTotalGB = RamTotalGB
                };

                string json = JsonSerializer.Serialize(cache, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(CacheFilePath, json);
            }
            catch { }
        }

        #endregion

        #region Lifecycle & Power Management

        public HardwareMonitorService()
        {
            // Register system power mode listener to handle Sleep/Modern Standby gracefully
            try
            {
                SystemEvents.PowerModeChanged += OnPowerModeChanged;
            }
            catch { }

            // Restore cached static system specs instantly (<1ms) so UI displays immediately without waiting for WMI
            LoadCachedStaticSystemInfo();

            // Offload heavy Ring-0 driver initialization and slow WMI hardware scan to background thread pool.
            // This prevents UI thread locking during Windows logon / startup.
            System.Threading.Tasks.Task.Run(() =>
            {
                ReinitializeComputer(force: true);
                LoadStaticSystemInfo();
                SaveCachedStaticSystemInfo();
                OnStaticInfoLoaded?.Invoke();
            });
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Suspend)
            {
                // System entering Sleep / Modern Standby: gracefully close driver to prevent kernel hang
                CloseComputer();
            }
            else if (e.Mode == PowerModes.Resume)
            {
                // System woke up: allow hardware registers & drivers to settle then restore
                _ = System.Threading.Tasks.Task.Delay(2500).ContinueWith(_ =>
                {
                    ReinitializeComputer(force: true);
                });
            }
        }

        private void CloseComputer()
        {
            lock (_computerLock)
            {
                try
                {
                    _computer?.Close();
                }
                catch { }
                finally
                {
                    _computer = null;
                    _lhmInitialized = false;
                }
            }
        }

        private bool ReinitializeComputer(bool force = false)
        {
            lock (_computerLock)
            {
                if (!force && (DateTime.Now - _lastReinitAttempt).TotalSeconds < 15)
                {
                    return false;
                }
                _lastReinitAttempt = DateTime.Now;

                try
                {
                    CloseComputer();

                    var comp = new Computer
                    {
                        IsCpuEnabled = true,
                        IsGpuEnabled = true,
                        IsMemoryEnabled = true,
                        IsMotherboardEnabled = true,
                        IsControllerEnabled = true,
                        IsStorageEnabled = true,
                        IsNetworkEnabled = true
                    };
                    comp.Open();
                    _computer = comp;
                    _lhmInitialized = true;
                    return true;
                }
                catch
                {
                    _computer = null;
                    _lhmInitialized = false;
                    return false;
                }
            }
        }

        public void Dispose()
        {
            try
            {
                SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            }
            catch { }
            CloseComputer();
        }

        #endregion
    }
}
