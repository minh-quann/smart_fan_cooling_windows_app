using System;
using System.Linq;
using LibreHardwareMonitor.Hardware;

namespace SmartFanCooling.Services
{
    /// <summary>
    /// Partial class of HardwareMonitorService handling real-time sensor polling loop using LibreHardwareMonitor.
    /// </summary>
    public partial class HardwareMonitorService
    {
        public void UpdateSensors()
        {
            HardwareCpuFanRpm = 0;
            HardwareGpuFanRpm = 0;
            MotherboardTemp = 0f;
            VrmTemp = 0f;
            GpuPowerW = 0f;
            GpuHotSpotTemp = 0f;
            GpuMemoryTemp = 0f;

            // 1. Calculate accurate system CPU Usage % via Win32 GetSystemTimes API
            CpuUsage = EnableCpuMonitoring ? CalculateCpuUsageWin32() : 0f;

            // 2. Poll hardware sensors via LibreHardwareMonitor driver
            UpdateLibreHardwareSensors();

            // 3. Apply fail-safe fallbacks (ASUS ATK, ACPI, dynamic TDP & boost clocks)
            ApplyHardwareFallbacks();

            // 4. Update Win32 RAM, Storage partitions, and Network Adapters
            UpdateSystemResourcesTelemetry();

            // 5. Enforce strict zeroing for disabled metrics
            EnforceStrictZeroing();
        }

        private void UpdateLibreHardwareSensors()
        {
            if (!_lhmInitialized || _computer == null) return;

            try
            {
                float maxClockMHz = 0f;
                var driveTemps = new System.Collections.Generic.List<string>();

                // Prioritize dedicated GPU (Nvidia first, discrete AMD second, iGPU last)
                var sortedHardware = _computer.Hardware
                    .OrderBy(h => h.HardwareType == HardwareType.GpuNvidia ? 0 :
                                 (h.HardwareType == HardwareType.GpuAmd && !h.Name.Contains("Radeon(TM) Graphics", StringComparison.OrdinalIgnoreCase) ? 1 :
                                 (h.HardwareType == HardwareType.Cpu ? 3 :
                                 (h.HardwareType == HardwareType.Memory ? 4 : 5))));

                foreach (var hardware in sortedHardware)
                {
                    // Skip updating hardware category if its sensor monitoring is disabled
                    if (hardware.HardwareType == HardwareType.Cpu && !EnableCpuMonitoring) continue;
                    if ((hardware.HardwareType == HardwareType.GpuNvidia || hardware.HardwareType == HardwareType.GpuAmd || hardware.HardwareType == HardwareType.GpuIntel) && !EnableGpuMonitoring) continue;
                    if (hardware.HardwareType == HardwareType.Memory && !EnableRamMonitoring) continue;
                    if (hardware.HardwareType == HardwareType.Motherboard && !EnableMotherboardMonitoring) continue;
                    if (hardware.HardwareType == HardwareType.Storage && !EnableStorageMonitoring) continue;

                    hardware.Update();

                    bool isDedicatedGpu = hardware.HardwareType == HardwareType.GpuNvidia ||
                                          (hardware.HardwareType == HardwareType.GpuAmd && !hardware.Name.Contains("Radeon(TM) Graphics", StringComparison.OrdinalIgnoreCase));

                    if (hardware.HardwareType == HardwareType.Cpu)
                    {
                        if (!string.IsNullOrEmpty(hardware.Name)) CpuName = hardware.Name;
                    }
                    else if (hardware.HardwareType == HardwareType.GpuNvidia ||
                             hardware.HardwareType == HardwareType.GpuAmd ||
                             hardware.HardwareType == HardwareType.GpuIntel)
                    {
                        if (!string.IsNullOrEmpty(hardware.Name) && (GpuName == "GPU" || isDedicatedGpu))
                        {
                            GpuName = hardware.Name;
                        }
                    }

                    foreach (var sensor in hardware.Sensors)
                    {
                        // 1. CPU Sensors
                        if (hardware.HardwareType == HardwareType.Cpu)
                        {
                            if (sensor.SensorType == SensorType.Temperature && sensor.Value.HasValue && sensor.Value.Value > 0)
                            {
                                if (sensor.Name.Contains("Package", StringComparison.OrdinalIgnoreCase) || CpuTemperature == 0f)
                                {
                                    CpuTemperature = (float)Math.Round(sensor.Value.Value);
                                }
                            }
                            else if (sensor.SensorType == SensorType.Power && sensor.Value.HasValue && sensor.Value.Value > 0)
                            {
                                if (sensor.Name.Contains("Package", StringComparison.OrdinalIgnoreCase) || CpuPowerW == 0f)
                                {
                                    CpuPowerW = (float)Math.Round(sensor.Value.Value, 1);
                                }
                            }
                            else if (sensor.SensorType == SensorType.Clock && sensor.Value.HasValue && sensor.Value.Value > maxClockMHz)
                            {
                                if (!sensor.Name.Contains("Bus", StringComparison.OrdinalIgnoreCase))
                                {
                                    maxClockMHz = sensor.Value.Value;
                                }
                            }
                            else if (sensor.SensorType == SensorType.Fan && sensor.Value.HasValue && sensor.Value.Value > 0)
                            {
                                HardwareCpuFanRpm = (int)Math.Round(sensor.Value.Value);
                            }
                        }
                        // 2. GPU Sensors
                        else if (hardware.HardwareType == HardwareType.GpuNvidia ||
                                 hardware.HardwareType == HardwareType.GpuAmd ||
                                 hardware.HardwareType == HardwareType.GpuIntel)
                        {
                            bool allowOverride = isDedicatedGpu || GpuName == hardware.Name;

                            if (sensor.SensorType == SensorType.Temperature && sensor.Value.HasValue && sensor.Value.Value > 0)
                            {
                                if (sensor.Name.Contains("Hot Spot", StringComparison.OrdinalIgnoreCase))
                                {
                                    if (allowOverride || GpuHotSpotTemp == 0f) GpuHotSpotTemp = (float)Math.Round(sensor.Value.Value);
                                }
                                else if (sensor.Name.Contains("Memory", StringComparison.OrdinalIgnoreCase))
                                {
                                    if (allowOverride || GpuMemoryTemp == 0f) GpuMemoryTemp = (float)Math.Round(sensor.Value.Value);
                                }
                                else
                                {
                                    if (allowOverride || GpuTemperature == 0f) GpuTemperature = (float)Math.Round(sensor.Value.Value);
                                }
                            }
                            else if (sensor.SensorType == SensorType.Load && sensor.Value.HasValue && sensor.Value.Value >= 0)
                            {
                                string sName = sensor.Name;
                                float val = sensor.Value.Value;

                                if (sName.Contains("Core", StringComparison.OrdinalIgnoreCase) ||
                                    sName.Equals("GPU", StringComparison.OrdinalIgnoreCase) ||
                                    sName.Contains("GPU Core", StringComparison.OrdinalIgnoreCase) ||
                                    sName.Contains("3D", StringComparison.OrdinalIgnoreCase))
                                {
                                    if (!sName.Contains("Memory", StringComparison.OrdinalIgnoreCase) &&
                                        !sName.Contains("Video", StringComparison.OrdinalIgnoreCase) &&
                                        !sName.Contains("Bus", StringComparison.OrdinalIgnoreCase))
                                    {
                                        if (allowOverride || GpuUsage == 0f || val > GpuUsage)
                                        {
                                            GpuUsage = (float)Math.Round(val);
                                        }
                                    }
                                }
                                else if (sName.Contains("Memory", StringComparison.OrdinalIgnoreCase) && !sName.Contains("Controller", StringComparison.OrdinalIgnoreCase))
                                {
                                    if ((allowOverride || GpuVramUsedGB == 0f) && val > 0 && GpuVramUsedGB == 0f)
                                    {
                                        GpuVramUsedGB = (float)Math.Round(8.0f * (val / 100.0f), 1);
                                    }
                                }
                            }
                            else if (sensor.SensorType == SensorType.Power && sensor.Value.HasValue && sensor.Value.Value > 0)
                            {
                                if (allowOverride || GpuPowerW == 0f)
                                {
                                    GpuPowerW = (float)Math.Round(sensor.Value.Value, 1);
                                }
                            }
                            else if (sensor.SensorType == SensorType.Clock && sensor.Value.HasValue && sensor.Value.Value > 0)
                            {
                                if (sensor.Name.Contains("Core", StringComparison.OrdinalIgnoreCase) || GpuClockMHz == 0f)
                                {
                                    if (allowOverride || GpuClockMHz == 0f) GpuClockMHz = (float)Math.Round(sensor.Value.Value);
                                }
                            }
                            else if ((sensor.SensorType == SensorType.SmallData || sensor.SensorType == SensorType.Data) && sensor.Value.HasValue && sensor.Value.Value > 0)
                            {
                                if (sensor.Name.Contains("Memory Used", StringComparison.OrdinalIgnoreCase) ||
                                    sensor.Name.Contains("VRAM Used", StringComparison.OrdinalIgnoreCase) ||
                                    sensor.Name.Contains("Dedicated", StringComparison.OrdinalIgnoreCase))
                                {
                                    float rawVal = sensor.Value.Value;
                                    float gbVal = rawVal > 100.0f ? (rawVal / 1024.0f) : rawVal;
                                    if (allowOverride || GpuVramUsedGB == 0f) GpuVramUsedGB = (float)Math.Round(gbVal, 1);
                                }
                            }
                            else if (sensor.SensorType == SensorType.Fan && sensor.Value.HasValue && sensor.Value.Value > 0)
                            {
                                if (allowOverride || HardwareGpuFanRpm == 0) HardwareGpuFanRpm = (int)Math.Round(sensor.Value.Value);
                            }
                        }
                        // 3. RAM Sensors
                        else if (hardware.HardwareType == HardwareType.Memory)
                        {
                            if (sensor.SensorType == SensorType.Load && sensor.Name.Contains("Memory", StringComparison.OrdinalIgnoreCase) && sensor.Value.HasValue)
                            {
                                RamUsagePercent = (float)Math.Round(sensor.Value.Value);
                            }
                            else if (sensor.SensorType == SensorType.Data && sensor.Name.Contains("Used", StringComparison.OrdinalIgnoreCase) && sensor.Value.HasValue)
                            {
                                RamUsedGB = (float)Math.Round(sensor.Value.Value, 1);
                            }
                        }
                        // 4. Motherboard & SuperIO Sensors
                        else if (hardware.HardwareType == HardwareType.Motherboard || hardware.HardwareType == HardwareType.SuperIO)
                        {
                            if (sensor.SensorType == SensorType.Temperature && sensor.Value.HasValue && sensor.Value.Value > 15 && sensor.Value.Value < 120)
                            {
                                string nameLower = sensor.Name.ToLower();
                                float val = (float)Math.Round(sensor.Value.Value);

                                if (nameLower.Contains("vrm") || nameLower.Contains("mos") || nameLower.Contains("vcore"))
                                {
                                    VrmTemp = val;
                                }
                                else if (nameLower.Contains("pch") || nameLower.Contains("chipset") || nameLower.Contains("system") || nameLower.Contains("motherboard") || nameLower.Contains("mainboard") || nameLower.Contains("ambient") || nameLower.Contains("temp #2") || nameLower.Contains("temperature #2") || nameLower.Contains("temp 2") || nameLower.Contains("ec"))
                                {
                                    MotherboardTemp = val;
                                }
                                else if (MotherboardTemp == 0f && val >= 25f && val <= 100f)
                                {
                                    MotherboardTemp = val;
                                }
                            }
                            else if (sensor.SensorType == SensorType.Fan && sensor.Value.HasValue && sensor.Value.Value > 0)
                            {
                                string nameLower = sensor.Name.ToLower();
                                if (nameLower.Contains("cpu") || nameLower.Contains("fan #1") || nameLower.Contains("fan 1"))
                                {
                                    HardwareCpuFanRpm = (int)Math.Round(sensor.Value.Value);
                                }
                                else if (nameLower.Contains("gpu") || nameLower.Contains("fan #2") || nameLower.Contains("fan 2"))
                                {
                                    HardwareGpuFanRpm = (int)Math.Round(sensor.Value.Value);
                                }
                            }
                        }
                        // 5. Storage / SSD Sensors
                        else if (hardware.HardwareType == HardwareType.Storage)
                        {
                            if (sensor.SensorType == SensorType.Temperature && sensor.Value.HasValue && sensor.Value.Value > 0)
                            {
                                float val = (float)Math.Round(sensor.Value.Value);
                                if (val > SsdTempC) SsdTempC = val;
                                driveTemps.Add($"• {val:F0} °C  ({hardware.Name})");
                            }
                        }
                    }

                    // Process SubHardware (SuperIO chips contain Motherboard temps & fans)
                    foreach (var subHardware in hardware.SubHardware)
                    {
                        subHardware.Update();
                        foreach (var sensor in subHardware.Sensors)
                        {
                            if (sensor.SensorType == SensorType.Temperature && sensor.Value.HasValue && sensor.Value.Value > 15 && sensor.Value.Value < 120)
                            {
                                string nameLower = sensor.Name.ToLower();
                                float val = (float)Math.Round(sensor.Value.Value);

                                if (nameLower.Contains("vrm") || nameLower.Contains("mos") || nameLower.Contains("vcore"))
                                {
                                    VrmTemp = val;
                                }
                                else if (nameLower.Contains("pch") || nameLower.Contains("chipset") || nameLower.Contains("system") || nameLower.Contains("motherboard") || nameLower.Contains("mainboard") || nameLower.Contains("ambient") || nameLower.Contains("temp #2") || nameLower.Contains("temperature #2") || nameLower.Contains("temp 2") || nameLower.Contains("ec"))
                                {
                                    MotherboardTemp = val;
                                }
                                else if (MotherboardTemp == 0f && val >= 25f && val <= 100f)
                                {
                                    MotherboardTemp = val;
                                }
                            }
                            else if (sensor.SensorType == SensorType.Fan && sensor.Value.HasValue && sensor.Value.Value > 0)
                            {
                                string nameLower = sensor.Name.ToLower();
                                if (nameLower.Contains("cpu") || nameLower.Contains("fan #1"))
                                {
                                    HardwareCpuFanRpm = (int)Math.Round(sensor.Value.Value);
                                }
                                else if (nameLower.Contains("gpu") || nameLower.Contains("fan #2"))
                                {
                                    HardwareGpuFanRpm = (int)Math.Round(sensor.Value.Value);
                                }
                            }
                        }
                    }
                }

                if (driveTemps.Count > 0)
                {
                    SsdName = string.Join("\n", driveTemps);
                }

                if (maxClockMHz > 0)
                {
                    CpuMaxClockGHz = (float)Math.Round(maxClockMHz / 1000.0f, 2);
                }
            }
            catch { }
        }
    }
}
