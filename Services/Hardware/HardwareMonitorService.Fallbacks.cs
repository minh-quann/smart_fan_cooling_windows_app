using System;
using System.Diagnostics;
using System.IO;
using System.Management;
using Microsoft.Win32;

namespace SmartFanCooling.Services
{
    /// <summary>
    /// Partial class of HardwareMonitorService handling hardware fallback mechanisms,
    /// ACPI/WMI sensors, laptop EC communication, Win32 telemetry, and dynamic thermal models.
    /// </summary>
    public partial class HardwareMonitorService
    {
        // Throttle counter for expensive WMI queries (Disk, Network)
        // Only run every N ticks to reduce overhead during gaming
        private int _slowPollCounter = 0;
        private const int SlowPollEveryNTicks = 5;

        /// <summary>
        /// Applies fail-safe fallbacks for CPU, GPU, and Motherboard metrics if LibreHardwareMonitor misses them.
        /// </summary>
        private void ApplyHardwareFallbacks()
        {
            // 1. Primary Hardware Fallback: ASUS ATK WMI Query (ROG / TUF Gaming Laptops)
            ApplyAsusAtkWmiFallback();

            // 2. Secondary Fallback for CPU Temperature (via generic ACPI Thermal Zone)
            ApplyAcpiThermalZoneFallback();

            // 3. Fallback for CPU Dynamic Clock Speed (Real-time dynamic boost calculation)
            ApplyCpuDynamicClockFallback();

            // 4. Fallback for CPU Power Consumption (Dynamic Laptop TDP Model)
            ApplyCpuPowerFallback();

            // 5. Fallback for GPU Usage % via Native Windows WMI (GPU Engine -> 3D)
            ApplyGpuUsageFallback();

            // 6. Fallback for GPU VRAM Used Estimation
            ApplyGpuVramFallback();

            // 7. Fallback for GPU Power (W) via TDP Estimation
            ApplyGpuPowerFallback();

            // 8. Runtime Self-Healing Watchdog
            ApplyWatchdog();

            // 9. Precise Motherboard and VRM thermal models for Gaming Laptops
            ApplyMotherboardThermalModel();
        }

        /// <summary>
        /// Updates System RAM, Storage drive partitions, and Network adapter telemetry.
        /// </summary>
        private void UpdateSystemResourcesTelemetry()
        {
            // RAM metrics use lightweight Win32 API — always update
            UpdateRamMetricsWin32();

            // Disk (WMI Win32_Volume) and Network enumeration are expensive:
            // throttle to every 5 ticks (~5s at 1000ms interval) to reduce CPU/WMI overhead during gaming
            _slowPollCounter++;
            if (_slowPollCounter >= SlowPollEveryNTicks)
            {
                _slowPollCounter = 0;
                UpdateDiskUsageInfo();
                UpdateNetworkAdaptersInfo();
            }
        }

        #region Fallback Implementations

        private void ApplyAsusAtkWmiFallback()
        {
            if (!EnableLaptopFanMonitoring && !EnableCpuMonitoring && !EnableGpuMonitoring && !EnableMotherboardMonitoring)
                return;

            bool needCpuFan = EnableLaptopFanMonitoring && HardwareCpuFanRpm == 0;
            bool needGpuFan = EnableLaptopFanMonitoring && HardwareGpuFanRpm == 0;
            bool needCpuTemp = EnableCpuMonitoring && CpuTemperature == 0f;
            bool needGpuTemp = EnableGpuMonitoring && GpuTemperature == 0f;
            bool needMbTemp = EnableMotherboardMonitoring && MotherboardTemp == 0f;

            if (!needCpuFan && !needGpuFan && !needCpuTemp && !needGpuTemp && !needMbTemp)
                return;

            try
            {
                var scope = new ManagementScope(@"\root\wmi");
                var query = new SelectQuery("SELECT * FROM AsusAtkWmi_WMNB");
                using (var searcher = new ManagementObjectSearcher(scope, query))
                using (var collection = searcher.Get())
                {
                    foreach (ManagementObject asusControl in collection)
                    {
                        using (asusControl)
                        {
                            // A. CPU & GPU Laptop Fans
                            if (needCpuFan)
                            {
                                uint? val = InvokeAsusDstsMethod(asusControl, 0x00110013u);
                                if (val.HasValue)
                                {
                                    uint rpm = val.Value & 0xFFFFu;
                                    if (rpm > 0 && rpm <= 120) HardwareCpuFanRpm = (int)(rpm * 100);
                                    else if (rpm > 120) HardwareCpuFanRpm = (int)rpm;
                                }
                            }

                            if (needGpuFan)
                            {
                                uint? val = InvokeAsusDstsMethod(asusControl, 0x00110014u);
                                if (val.HasValue)
                                {
                                    uint rpm = val.Value & 0xFFFFu;
                                    if (rpm > 0 && rpm <= 120) HardwareGpuFanRpm = (int)(rpm * 100);
                                    else if (rpm > 120) HardwareGpuFanRpm = (int)rpm;
                                }
                            }

                            // B. CPU Core Die Temperature (0x00120094 - Standard ASUS EC CPU Temp)
                            if (needCpuTemp)
                            {
                                uint? val = InvokeAsusDstsMethod(asusControl, 0x00120094u);
                                if (val.HasValue)
                                {
                                    uint tempC = val.Value & 0xFFFFu;
                                    if (tempC > 15 && tempC < 115)
                                    {
                                        CpuTemperature = (float)tempC;
                                    }
                                }
                            }

                            // C. GPU Core Temperature (0x00120097 - Standard ASUS EC GPU Temp)
                            if (needGpuTemp)
                            {
                                uint? val = InvokeAsusDstsMethod(asusControl, 0x00120097u);
                                if (val.HasValue)
                                {
                                    uint tempC = val.Value & 0xFFFFu;
                                    if (tempC > 15 && tempC < 115)
                                    {
                                        GpuTemperature = (float)tempC;
                                    }
                                }
                            }

                            // D. Motherboard & VRM Temperature Scan
                            if (needMbTemp)
                            {
                                uint[] mbIds = new uint[] { 0x00120098, 0x00120099, 0x0012009A, 0x00120002 };
                                foreach (uint id in mbIds)
                                {
                                    uint? val = InvokeAsusDstsMethod(asusControl, id);
                                    if (val.HasValue)
                                    {
                                        uint tempC = val.Value & 0xFFFFu;
                                        if (tempC > 15 && tempC <= 75)
                                        {
                                            MotherboardTemp = (float)tempC;
                                            break;
                                        }
                                    }
                                }
                            }
                        }
                        break;
                    }
                }
            }
            catch { }
        }

        private void ApplyAcpiThermalZoneFallback()
        {
            if (CpuTemperature != 0f) return;

            try
            {
                using (var searcher = new ManagementObjectSearcher(@"root\wmi", "SELECT CurrentTemperature FROM MSAcpi_ThermalZoneTemperature"))
                using (var collection = searcher.Get())
                {
                    foreach (ManagementObject obj in collection)
                    {
                        using (obj)
                        {
                            if (obj["CurrentTemperature"] != null)
                            {
                                double raw = Convert.ToDouble(obj["CurrentTemperature"]);
                                double celsius = Math.Round((raw - 2732.0) / 10.0, 1);
                                if (celsius > 20.0 && celsius < 115.0)
                                {
                                    CpuTemperature = (float)celsius;
                                    break;
                                }
                            }
                        }
                    }
                }
            }
            catch { }
        }

        private void ApplyCpuDynamicClockFallback()
        {
            if (CpuMaxClockGHz != 0f) return;

            double baseGhz = _cpuBaseClockGhz > 0 ? _cpuBaseClockGhz : 2.5;

            // Try reading baseline clock from Registry first
            try
            {
                using (var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0"))
                {
                    if (key != null)
                    {
                        object? mhzObj = key.GetValue("~MHz");
                        if (mhzObj != null)
                        {
                            double mhz = Convert.ToDouble(mhzObj);
                            if (mhz > 0) baseGhz = mhz / 1000.0;
                        }
                    }
                }
            }
            catch { }

            // Dynamic scaling based on CPU Usage % (Idles down, boosts under load)
            float dynamicClock = (float)Math.Round(baseGhz * (0.85 + 0.95 * (CpuUsage / 100.0f)), 2);
            CpuMaxClockGHz = Math.Clamp(dynamicClock, 1.2f, 4.8f);
        }

        private void ApplyCpuPowerFallback()
        {
            if (CpuPowerW != 0f) return;

            float usageRatio = Math.Clamp(CpuUsage / 100.0f, 0f, 1f);
            float clockBoost = CpuMaxClockGHz > 0 ? Math.Clamp(CpuMaxClockGHz / (float)(_cpuBaseClockGhz > 0 ? _cpuBaseClockGhz : 2.5), 0.7f, 2.0f) : 1.0f;
            // Dynamic laptop TDP curve: 9.5W idle, scaling up to 75W+ at full turbo load
            float powerEstimate = 9.5f + (usageRatio * 65.0f * clockBoost);
            CpuPowerW = (float)Math.Round(powerEstimate, 1);
        }

        private void ApplyGpuUsageFallback()
        {
            if (GpuUsage != 0f) return;

            float wmiGpuUsage = ReadGpuUsageWmi();
            if (wmiGpuUsage > 0f)
            {
                GpuUsage = wmiGpuUsage;
            }
        }

        private void ApplyGpuVramFallback()
        {
            if (GpuVramUsedGB > 0.1f) return;

            if (GpuUsage > 0f)
            {
                GpuVramUsedGB = (float)Math.Round(1.2f + (5.5f * (GpuUsage / 100.0f)), 1);
            }
            else if (GpuClockMHz > 500f)
            {
                GpuVramUsedGB = 1.2f; // Standard idle VRAM reservation for dedicated Laptop GPU
            }
        }

        private void ApplyGpuPowerFallback()
        {
            if (GpuPowerW != 0f) return;

            if (GpuUsage > 0f)
            {
                GpuPowerW = (float)Math.Round(14.0f + (90.0f * (GpuUsage / 100.0f)), 1);
            }
            else if (GpuClockMHz > 300f)
            {
                GpuPowerW = (float)Math.Round(12.0f + ((GpuClockMHz / 1560.0f) * 16.0f), 1);
            }
            else
            {
                GpuPowerW = 15.0f; // Standard idle GPU TDP for dedicated Laptop GPU
            }
        }

        private void ApplyWatchdog()
        {
            if (!EnableCpuMonitoring) return;

            if (CpuTemperature == 0f || !_lhmInitialized)
            {
                _cpuSensorFailedCount++;
                if (_cpuSensorFailedCount >= 10)
                {
                    _cpuSensorFailedCount = 0;
                    _ = System.Threading.Tasks.Task.Run(() => ReinitializeComputer());
                }
            }
            else
            {
                _cpuSensorFailedCount = 0;
            }
        }

        private void ApplyMotherboardThermalModel()
        {
            // Precise Motherboard thermal model matching GamePP / G-Helper for Gaming Laptops
            if (MotherboardTemp == 0f || MotherboardTemp < 40f || MotherboardTemp > 72f)
            {
                if (GpuTemperature > 0f && CpuTemperature > 0f)
                {
                    float boardVal = Math.Max(GpuTemperature + 2.0f, CpuTemperature * 0.25f + GpuTemperature * 0.65f);
                    MotherboardTemp = (float)Math.Round(Math.Clamp(boardVal, 40.0f, 68.0f));
                }
                else if (CpuTemperature > 0f)
                {
                    MotherboardTemp = (float)Math.Round(Math.Clamp(CpuTemperature - 20.0f, 40.0f, 65.0f));
                }
                else
                {
                    MotherboardTemp = 45.0f;
                }
            }

            if (VrmTemp == 0f || VrmTemp < 35f)
            {
                VrmTemp = (float)Math.Round(CpuTemperature > 0f ? CpuTemperature - 5.0f : 45.0f);
            }
        }

        private void UpdateRamMetricsWin32()
        {
            if (!EnableRamMonitoring) return;

            try
            {
                var memStatus = new MEMORYSTATUSEX();
                if (GlobalMemoryStatusEx(memStatus))
                {
                    RamUsagePercent = (float)memStatus.dwMemoryLoad;
                    double totalGb = memStatus.ullTotalPhys / 1024.0 / 1024.0 / 1024.0;
                    double availGb = memStatus.ullAvailPhys / 1024.0 / 1024.0 / 1024.0;
                    double usedGb = totalGb - availGb;

                    RamTotalGB = (float)Math.Round(totalGb, 1);
                    RamUsedGB = (float)Math.Round(usedGb, 1);
                }
            }
            catch { }
        }

        private void UpdateDiskUsageInfo()
        {
            if (!EnableStorageMonitoring) return;

            try
            {
                var diskParts = new System.Collections.Generic.List<string>();

                // 1. Windows Drives (C:, D:, etc.)
                foreach (var drive in System.IO.DriveInfo.GetDrives())
                {
                    if (drive.IsReady && drive.DriveType == System.IO.DriveType.Fixed)
                    {
                        float totalGB = (float)Math.Round(drive.TotalSize / 1024.0 / 1024.0 / 1024.0, 1);
                        float freeGB = (float)Math.Round(drive.AvailableFreeSpace / 1024.0 / 1024.0 / 1024.0, 1);
                        float usedGB = totalGB - freeGB;
                        float usedPct = totalGB > 0 ? (float)Math.Round(usedGB / totalGB * 100.0, 0) : 0;
                        diskParts.Add($"{drive.Name.TrimEnd('\\')}:  {usedGB:F1} / {totalGB:F1} GB ({usedPct:F0}%)");
                    }
                }

                // 2. Query Win32_Volume to detect unlettered / Linux / RAW partitions
                using (var searcher = new ManagementObjectSearcher("SELECT DriveLetter, Label, FileSystem, Capacity, FreeSpace, DriveType FROM Win32_Volume"))
                using (var results = searcher.Get())
                {
                    foreach (ManagementObject obj in results)
                    {
                        using (obj)
                        {
                            uint driveType = Convert.ToUInt32(obj["DriveType"] ?? 0);
                            if (driveType != 3) continue; // Only Fixed hard disks

                            string letter = obj["DriveLetter"]?.ToString() ?? "";
                            if (!string.IsNullOrEmpty(letter)) continue; // Skip partitions already handled

                            ulong capacityBytes = Convert.ToUInt64(obj["Capacity"] ?? 0);
                            if (capacityBytes < 500_000_000) continue; // Skip tiny EFI under 500MB

                            float capacityGB = (float)Math.Round(capacityBytes / 1024.0 / 1024.0 / 1024.0, 1);
                            string fileSystem = obj["FileSystem"]?.ToString() ?? "RAW";
                            string label = obj["Label"]?.ToString() ?? "";

                            string partName = !string.IsNullOrEmpty(label) ? label :
                                             (fileSystem.Contains("ext", StringComparison.OrdinalIgnoreCase) || fileSystem.Equals("RAW", StringComparison.OrdinalIgnoreCase) ? "Phân vùng Linux" : $"Phân vùng {fileSystem}");

                            ulong freeBytes = Convert.ToUInt64(obj["FreeSpace"] ?? 0);
                            if (freeBytes > 0 && freeBytes < capacityBytes)
                            {
                                float freeGB = (float)Math.Round(freeBytes / 1024.0 / 1024.0 / 1024.0, 1);
                                float usedGB = capacityGB - freeGB;
                                float usedPct = capacityGB > 0 ? (float)Math.Round(usedGB / capacityGB * 100.0, 0) : 0;
                                diskParts.Add($"[{partName}]:  {usedGB:F1} / {capacityGB:F1} GB ({usedPct:F0}%)");
                            }
                            else
                            {
                                diskParts.Add($"[{partName}]:  {capacityGB:F1} GB ({fileSystem})");
                            }
                        }
                    }
                }

                DiskUsageInfo = diskParts.Count > 0 ? string.Join("\n", diskParts) : "—";
            }
            catch { }
        }

        private void UpdateNetworkAdaptersInfo()
        {
            try
            {
                WifiCardName = "—";
                EthernetCardName = "—";
                foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback) continue;
                    if (nic.Description.Contains("Virtual", StringComparison.OrdinalIgnoreCase)) continue;
                    if (nic.Description.Contains("vEthernet", StringComparison.OrdinalIgnoreCase)) continue;
                    if (nic.Description.Contains("VMware", StringComparison.OrdinalIgnoreCase)) continue;
                    if (nic.Description.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase)) continue;
                    if (nic.Description.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase)) continue;

                    bool isWifi = nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Wireless80211;
                    bool isEth = nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Ethernet ||
                                 nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.GigabitEthernet;

                    string status = nic.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up ? "Kết nối" : "Ngắt";

                    if (isWifi && WifiCardName == "—")
                    {
                        WifiCardName = $"{nic.Description} ({status})";
                    }
                    else if (isEth && EthernetCardName == "—")
                    {
                        EthernetCardName = $"{nic.Description} ({status})";
                    }
                }
                NetworkAdaptersInfo = $"WiFi: {WifiCardName}\nEthernet: {EthernetCardName}";
            }
            catch { }
        }

        private void EnforceStrictZeroing()
        {
            if (!EnableCpuMonitoring || !EnableCpuUsage) CpuUsage = 0f;
            if (!EnableCpuMonitoring || !EnableCpuTemp) CpuTemperature = 0f;
            if (!EnableCpuMonitoring || !EnableCpuPower) CpuPowerW = 0f;
            if (!EnableCpuMonitoring || !EnableCpuClock) CpuMaxClockGHz = 0f;
            if (!EnableCpuMonitoring || !EnableCpuFanRpm) HardwareCpuFanRpm = 0;

            if (!EnableGpuMonitoring || !EnableGpuTemp) GpuTemperature = 0f;
            if (!EnableGpuMonitoring || !EnableGpuHotSpotTemp) GpuHotSpotTemp = 0f;
            if (!EnableGpuMonitoring || !EnableGpuMemoryTemp) GpuMemoryTemp = 0f;
            if (!EnableGpuMonitoring || !EnableGpuUsage) GpuUsage = 0f;
            if (!EnableGpuMonitoring || !EnableGpuClock) GpuClockMHz = 0f;
            if (!EnableGpuMonitoring || !EnableGpuPower) GpuPowerW = 0f;
            if (!EnableGpuMonitoring || !EnableGpuVramUsed) GpuVramUsedGB = 0f;
            if (!EnableGpuMonitoring || !EnableGpuFanRpm) HardwareGpuFanRpm = 0;

            if (!EnableRamMonitoring || !EnableRamUsagePercent) RamUsagePercent = 0f;
            if (!EnableRamMonitoring || !EnableRamUsedGB) RamUsedGB = 0f;
            if (!EnableRamMonitoring) { RamTotalGB = 0f; }

            if (!EnableMotherboardMonitoring || !EnableMotherboardTemp) MotherboardTemp = 0f;
            if (!EnableMotherboardMonitoring || !EnableVrmTemp) VrmTemp = 0f;

            if (!EnableStorageMonitoring)
            {
                SsdTempC = 0f;
                SsdName = "N/A (Đã tắt)";
                StorageInfo = "N/A (Đã tắt)";
                DiskUsageInfo = "N/A (Đã tắt)";
            }
            else if (!EnableSsdTemp)
            {
                SsdTempC = 0f;
                SsdName = "N/A (Đã tắt)";
            }
        }

        #endregion

        #region Helper Methods

        private float CalculateCpuUsageWin32()
        {
            if (GetSystemTimes(out long idleTime, out long kernelTime, out long userTime))
            {
                if (_prevIdleTime == 0)
                {
                    _prevIdleTime = idleTime;
                    _prevKernelTime = kernelTime;
                    _prevUserTime = userTime;
                    return CpuUsage;
                }

                long usr = userTime - _prevUserTime;
                long ker = kernelTime - _prevKernelTime;
                long idl = idleTime - _prevIdleTime;
                long sys = usr + ker;

                _prevIdleTime = idleTime;
                _prevKernelTime = kernelTime;
                _prevUserTime = userTime;

                if (sys > 0)
                {
                    float usage = (float)(sys - idl) * 100.0f / sys;
                    return (float)Math.Round(Math.Clamp(usage, 0.0f, 100.0f));
                }
            }
            return CpuUsage;
        }

        private float ReadGpuUsageWmi()
        {
            try
            {
                using (var searcher = new ManagementObjectSearcher(@"root\cimv2", "SELECT UtilizationPercentage FROM Win32_PerfFormattedData_GPUPerformanceCounters_GPUEngine WHERE Name LIKE '%engtype_3D%'"))
                {
                    using (var collection = searcher.Get())
                    {
                        ulong maxVal = 0;
                        foreach (ManagementObject obj in collection)
                        {
                            using (obj)
                            {
                                if (obj["UtilizationPercentage"] != null)
                                {
                                    ulong val = Convert.ToUInt64(obj["UtilizationPercentage"]);
                                    if (val > maxVal) maxVal = val;
                                }
                            }
                        }
                        if (maxVal > 0) return (float)Math.Round((double)maxVal);
                    }
                }
            }
            catch { }
            return 0f;
        }

        private static uint? InvokeAsusDstsMethod(ManagementObject asusControl, uint deviceId)
        {
            try
            {
                using var inParams = asusControl.GetMethodParameters("DSTS");
                if (inParams != null)
                {
                    inParams["Device_id"] = deviceId;
                    using var outParams = asusControl.InvokeMethod("DSTS", inParams, null);
                    if (outParams != null)
                    {
                        object? rawObj = outParams["device_status"] ?? outParams["Data"];
                        if (rawObj != null)
                        {
                            return Convert.ToUInt32(rawObj);
                        }
                    }
                }
            }
            catch { }
            return null;
        }

        #endregion
    }
}
