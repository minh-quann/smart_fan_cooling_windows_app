using System;
using System.Management;
using Microsoft.Win32;

namespace SmartFanCooling.Services
{
    /// <summary>
    /// Partial class of HardwareMonitorService handling static system specifications and hardware info queries via WMI & Registry.
    /// </summary>
    public partial class HardwareMonitorService
    {
        /// <summary>
        /// Load static system information via WMI queries (called once asynchronously at startup).
        /// Queries: Win32_BaseBoard, Win32_BIOS, Win32_OperatingSystem, Win32_Processor,
        /// Win32_PhysicalMemory, Win32_VideoController, Win32_DiskDrive.
        /// </summary>
        private void LoadStaticSystemInfo()
        {
            try
            {
                // Motherboard
                using (var searcher = new ManagementObjectSearcher("SELECT Manufacturer, Product FROM Win32_BaseBoard"))
                using (var results = searcher.Get())
                {
                    foreach (ManagementObject obj in results)
                    {
                        using (obj)
                        {
                            string mfr = obj["Manufacturer"]?.ToString() ?? "";
                            string product = obj["Product"]?.ToString() ?? "";
                            MotherboardName = $"{mfr} {product}".Trim();
                        }
                        break;
                    }
                }

                // BIOS
                using (var searcher = new ManagementObjectSearcher("SELECT SMBIOSBIOSVersion FROM Win32_BIOS"))
                using (var results = searcher.Get())
                {
                    foreach (ManagementObject obj in results)
                    {
                        using (obj)
                        {
                            BiosVersion = obj["SMBIOSBIOSVersion"]?.ToString() ?? "—";
                        }
                        break;
                    }
                }

                // Windows Version
                using (var searcher = new ManagementObjectSearcher("SELECT Caption, Version, BuildNumber FROM Win32_OperatingSystem"))
                using (var results = searcher.Get())
                {
                    foreach (ManagementObject obj in results)
                    {
                        using (obj)
                        {
                            string caption = obj["Caption"]?.ToString() ?? "Windows";
                            string build = obj["BuildNumber"]?.ToString() ?? "";
                            WindowsVersion = $"{caption} (Build {build})";
                        }
                        break;
                    }
                }

                // CPU Cores & Threads & Base Clock
                using (var searcher = new ManagementObjectSearcher("SELECT NumberOfCores, NumberOfLogicalProcessors, MaxClockSpeed FROM Win32_Processor"))
                using (var results = searcher.Get())
                {
                    foreach (ManagementObject obj in results)
                    {
                        using (obj)
                        {
                            CpuCoreCount = Convert.ToInt32(obj["NumberOfCores"] ?? 0);
                            CpuThreadCount = Convert.ToInt32(obj["NumberOfLogicalProcessors"] ?? 0);
                            int maxMhz = Convert.ToInt32(obj["MaxClockSpeed"] ?? 0);
                            if (maxMhz > 0)
                            {
                                _cpuBaseClockGhz = maxMhz / 1000.0;
                                CpuBaseClockText = $"{_cpuBaseClockGhz:F2} GHz";
                            }
                        }
                        break;
                    }
                }

                // RAM Type, Speed, Slots
                int slotUsed = 0;
                int totalSlots = 0;
                int ramSpeedMax = 0;
                string ramTypeStr = "DDR";
                using (var searcher = new ManagementObjectSearcher("SELECT Capacity, Speed, SMBIOSMemoryType, MemoryType FROM Win32_PhysicalMemory"))
                using (var results = searcher.Get())
                {
                    foreach (ManagementObject obj in results)
                    {
                        using (obj)
                        {
                            slotUsed++;
                            int speed = Convert.ToInt32(obj["Speed"] ?? 0);
                            if (speed > ramSpeedMax) ramSpeedMax = speed;

                            // SMBIOSMemoryType: 26=DDR4, 34=DDR5, 24=DDR3
                            int smbiosType = Convert.ToInt32(obj["SMBIOSMemoryType"] ?? 0);
                            ramTypeStr = smbiosType switch
                            {
                                20 => "DDR",
                                21 => "DDR2",
                                24 => "DDR3",
                                26 => "DDR4",
                                34 => "DDR5",
                                _ => ramTypeStr
                            };
                        }
                    }
                }

                // Total memory slots (including empty ones)
                try
                {
                    using (var searcher = new ManagementObjectSearcher("SELECT MemoryDevices FROM Win32_PhysicalMemoryArray"))
                    using (var results = searcher.Get())
                    {
                        foreach (ManagementObject obj in results)
                        {
                            using (obj)
                            {
                                totalSlots += Convert.ToInt32(obj["MemoryDevices"] ?? 0);
                            }
                        }
                    }
                }
                catch { totalSlots = slotUsed; }

                RamType = ramTypeStr;
                RamSpeed = ramSpeedMax;
                RamSlotUsed = slotUsed;
                RamSlotCount = totalSlots > 0 ? totalSlots : slotUsed;

                // GPU VRAM Total — Win32_VideoController.AdapterRAM is uint32 (max 4GB overflow bug!)
                // Solution: Read 64-bit qwMemorySize from Windows Registry (exact for >4GB GPUs like RTX 3070 Ti 8GB)
                try
                {
                    using (var displayKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\ControlSet001\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}"))
                    {
                        if (displayKey != null)
                        {
                            foreach (string subKeyName in displayKey.GetSubKeyNames())
                            {
                                try
                                {
                                    using (var subKey = displayKey.OpenSubKey(subKeyName))
                                    {
                                        if (subKey == null) continue;
                                        string? driverDesc = subKey.GetValue("DriverDesc")?.ToString();
                                        if (string.IsNullOrEmpty(driverDesc)) continue;

                                        // Skip Microsoft Basic Display Adapter
                                        if (driverDesc.Contains("Basic Display", StringComparison.OrdinalIgnoreCase)) continue;

                                        // Read 64-bit qwMemorySize
                                        object? vramObj = subKey.GetValue("HardwareInformation.qwMemorySize");
                                        if (vramObj != null)
                                        {
                                            ulong vramBytes = Convert.ToUInt64(vramObj);
                                            if (vramBytes > 0)
                                            {
                                                float vramGB = (float)Math.Round(vramBytes / 1024.0 / 1024.0 / 1024.0, 1);
                                                if (vramGB > GpuVramTotalGB) GpuVramTotalGB = vramGB;
                                            }
                                        }
                                    }
                                }
                                catch { continue; }
                            }
                        }
                    }
                }
                catch { }

                // Storage (list all physical drives with model & size)
                var driveInfos = new System.Collections.Generic.List<string>();
                using (var searcher = new ManagementObjectSearcher("SELECT Model, Size, MediaType, InterfaceType FROM Win32_DiskDrive"))
                using (var results = searcher.Get())
                {
                    foreach (ManagementObject obj in results)
                    {
                        using (obj)
                        {
                            string model = obj["Model"]?.ToString() ?? "Disk";
                            long sizeBytes = Convert.ToInt64(obj["Size"] ?? 0);
                            float sizeGB = (float)Math.Round(sizeBytes / 1024.0 / 1024.0 / 1024.0, 0);
                            string mediaType = obj["MediaType"]?.ToString() ?? "";
                            string interfaceType = obj["InterfaceType"]?.ToString() ?? "";

                            // NVMe drives: InterfaceType = "SCSI", MediaType = "Fixed hard disk media"
                            // SATA SSDs: InterfaceType = "IDE" or "SCSI", MediaType = "Fixed hard disk media"
                            // Actual HDDs: InterfaceType = "IDE", model usually contains "HDD" or known HDD brands
                            bool isHdd = mediaType.Contains("hard disk", StringComparison.OrdinalIgnoreCase) &&
                                         !model.Contains("SSD", StringComparison.OrdinalIgnoreCase) &&
                                         !model.Contains("NVMe", StringComparison.OrdinalIgnoreCase) &&
                                         !model.Contains("MTFD", StringComparison.OrdinalIgnoreCase) && // Micron NVMe
                                         !model.Contains("Micron", StringComparison.OrdinalIgnoreCase) &&
                                         !model.Contains("Samsung", StringComparison.OrdinalIgnoreCase) &&
                                         !model.Contains("SK hynix", StringComparison.OrdinalIgnoreCase) &&
                                         !model.Contains("WD_BLACK", StringComparison.OrdinalIgnoreCase) &&
                                         !model.Contains("INTEL SSD", StringComparison.OrdinalIgnoreCase) &&
                                         !model.Contains("Sabrent", StringComparison.OrdinalIgnoreCase) &&
                                         !model.Contains("Kingston", StringComparison.OrdinalIgnoreCase) &&
                                         !model.Contains("ADATA", StringComparison.OrdinalIgnoreCase) &&
                                         !model.Contains("Crucial", StringComparison.OrdinalIgnoreCase) &&
                                         !interfaceType.Equals("SCSI", StringComparison.OrdinalIgnoreCase); // NVMe uses SCSI interface

                            string typeLabel = isHdd ? "HDD" : "NVMe SSD";
                            // Distinguish SATA SSD vs NVMe SSD
                            if (!isHdd && interfaceType.Equals("IDE", StringComparison.OrdinalIgnoreCase))
                            {
                                typeLabel = "SATA SSD";
                            }

                            driveInfos.Add($"{model} ({sizeGB:F0} GB, {typeLabel})");
                        }
                    }
                }
                StorageInfo = driveInfos.Count > 0 ? string.Join(" | ", driveInfos) : "—";
            }
            catch { }
        }
    }
}
