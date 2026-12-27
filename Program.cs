// PHN16S-71-98RF Refresh Rate Enabler.
// Double-click "PHN16S-71-98RF Refresh Rate Enabler.exe" for the window.
//
//   "PHN16S-71-98RF Refresh Rate Enabler.exe" --stage --force
//   "PHN16S-71-98RF Refresh Rate Enabler.exe" --stage --force --restart
//   "PHN16S-71-98RF Refresh Rate Enabler.exe" --revert --restart
//
// --stage writes 60, 75, 100, 120, 144, and 165 Hz on the GPU driving the panel.
// Intel gets an EDID override. NVIDIA gets NvCplApi timings. 240 Hz stays preferred.
// --restart reloads the display driver. Press F8 within 15 seconds if the panel stays black.

using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Windows;
using Microsoft.Win32;

public static class Program
{
    internal static readonly int[] StagedRates = { 60, 75, 100, 120, 144, 165 };

    [STAThread]
    public static int Main(string[] args)
    {
        bool revert = Has(args, "--revert");
        bool force = Has(args, "--force");
        bool stage = Has(args, "--stage");
        bool restart = Has(args, "--restart");
        bool restoreHdr = Has(args, "--restore-hdr") || Has(args, "--hdr");
        bool applyVrrFloor = Has(args, "--vrr-floor");

        if (Has(args, "--help") || Has(args, "-h"))
        {
            EnsureConsole();
            WriteHelp();
            return 0;
        }

        if (args.Length == 0)
        {
            if (!IsAdmin() && RelaunchElevated(args, wait: false) != null)
                return 0;
            var app = new Application();
            app.Run(new MainWindow());
            return 0;
        }

        EnsureConsole();
        if ((stage || revert || restart || restoreHdr) && !IsAdmin())
        {
            ProbeLog.Line("Administrator approval is required.");
            int? elevated = RelaunchElevated(args, wait: true);
            if (elevated == null)
            {
                ProbeLog.Line("The approval was declined. Nothing was changed.");
                return 1;
            }
            return elevated.Value;
        }

        if (revert && stage)
        {
            ProbeLog.Line("Use --revert or --stage, not both.");
            return 1;
        }

        var monitor = MonitorLocator.FindInternal();
        if (monitor == null)
        {
            ProbeLog.Line("No active internal monitor with an EDID was found.");
            return 1;
        }

        ProbeLog.Line(monitor.DeviceString);
        ProbeLog.Line("  device    " + monitor.DeviceName);
        ProbeLog.Line("  id        " + monitor.DeviceId);
        ProbeLog.Line("  registry  " + monitor.RegistryPath);
        ProbeLog.Line("  current   " + monitor.CurrentWidth + "x" + monitor.CurrentHeight + " @ " + monitor.CurrentHz + " Hz");
        ProbeLog.Line("  modes     " + (monitor.Modes.Count == 0 ? "(none listed)" : string.Join(", ", monitor.Modes.Select(m => m + " Hz"))));

        var signal = CcdSignal.ReadActive();
        if (signal != null)
        {
            ProbeLog.Line("  signal    " + signal.Describe());
            ProbeLog.Line("  output    " + signal.Output);
        }


        byte[] edid = monitor.ReadEdid();
        var parsed = PanelEdid.Parse(edid);
        if (parsed.Error != null)
        {
            ProbeLog.Line(parsed.Error);
            return 1;
        }

        ProbeLog.Line("");
        ProbeLog.Line(parsed.Identity);
        foreach (string line in parsed.Report)
            ProbeLog.Line(line);

        if (signal != null)
            ProbeLog.Line(parsed.Compare(signal));

        ProbeLog.Line("");
        ProbeLog.Line("Candidates at " + parsed.PixelClockKhz + " kHz, horizontal total " + parsed.HorizontalTotal);
        var built = new List<byte[]>();
        foreach (int hz in StagedRates)
        {
            if (!parsed.TryBuild(hz, out byte[] descriptor, out string detail))
            {
                ProbeLog.Line("  " + hz + " Hz  " + detail);
                return 1;
            }
            built.Add(descriptor);
            ProbeLog.Line("  " + hz + " Hz  " + detail);
        }

        if (!PanelEdid.ExtensionChecksumsValid(built))
        {
            ProbeLog.Line("Combined extension checksum failed.");
            return 1;
        }

        ProbeLog.Line("");
        ProbeLog.Line(parsed.MethodAWarning(60));
        ProbeLog.Line("");
        ProbeLog.Line("The adaptive-sync floor is " + parsed.AdaptiveMinHz + " Hz and the static range is "
            + parsed.RangeMinHz + "–" + parsed.RangeMaxHz + " Hz. 40 Hz is below both, and the active mode is "
            + monitor.CurrentHz + " Hz.");
        ProbeLog.Line("60, 75, 100, 120, 144, and 165 Hz keep this pixel clock and lengthen the frame with vertical blanking.");
        ProbeLog.Line("The GPU driving the panel is " + ActiveGpu(monitor) + ". Only that GPU is changed.");

        if (restoreHdr)
        {
            int hdrResult = RestoreHdrCertification(monitor);
            if (hdrResult != 0)
                return hdrResult;
            if (!stage && !revert && !restart)
                return 0;
        }

        if (revert)
        {
            int reverted = Revert(monitor);
            if (reverted != 0 || !restart)
                return reverted;
            return Restart(monitor);
        }

        if (stage)
        {
            foreach (int hz in StagedRates)
            {
                if (!force && (hz < parsed.AdaptiveMinHz || hz > parsed.RangeMaxHz))
                {
                    ProbeLog.Line("");
                    ProbeLog.Line(hz + " Hz is outside " + parsed.AdaptiveMinHz + "–" + parsed.RangeMaxHz + " Hz. Re-run with --force to stage it anyway.");
                    return 1;
                }
            }

            int staged = Stage(monitor, edid, StagedRates, built, force, applyVrrFloor);
            if (staged != 0 || !restart)
                return staged;
            return Restart(monitor);
        }

        if (restart)
            return Restart(monitor);

        ProbeLog.Line("");
        ProbeLog.Line("No override written.");
        ProbeLog.Line("Double-click \"PHN16S-71-98RF Refresh Rate Enabler.exe\", or run it with --stage --force --restart");
        ProbeLog.Line("If the panel stays black after a restart, press F8.");
        return 0;
    }

    internal static int Stage(MonitorInfo monitor, byte[] edid, IReadOnlyList<int> rates, IReadOnlyList<byte[]> descriptors, bool force, bool applyVrrFloor = false)
    {
        ProbeLog.Line("");
        if (!IsAdmin())
        {
            ProbeLog.Line("Staging needs an elevated process. Nothing was written.");
            return 1;
        }

        if (rates.Count != descriptors.Count || rates.Count == 0)
        {
            ProbeLog.Line("No timings to stage.");
            return 1;
        }

        bool nvidia = IsNvidiaActive(monitor);
        string targetGpu = nvidia ? "NVIDIA" : "Intel";
        ProbeLog.Line(targetGpu + " is driving the panel. Staging the EDID override after the original 240 Hz block.");

        IReadOnlyList<string> paths = nvidia ? NvidiaPaths(monitor) : IntelPaths(monitor);
        if (paths.Count == 0 && !nvidia)
            paths = PanelPaths(monitor);
        if (paths.Count == 0)
        {
            ProbeLog.Line("No " + targetGpu + " panel EDID path was found, so no override was written.");
            return 1;
        }

        if (!force && paths.Any(OverrideExists))
        {
            ProbeLog.Line("EDID_OVERRIDE already exists for " + targetGpu + ". Nothing was written. Re-run with --force to replace it, or remove it first.");
            return 1;
        }

        bool wroteOverride = false;
        foreach (string path in paths)
        {
            byte[] instanceEdid = ReadEdidAt(path);
            if (instanceEdid.Length < 256)
            {
                ProbeLog.Line(AdapterLabel(path) + " EDID is too short. Skipped.");
                continue;
            }

            try
            {
                byte[] block0, block1;
                byte[][] extras;
                bool isNvidiaPath = string.Equals(AdapterLabel(path), "NVIDIA", StringComparison.Ordinal);
                PanelEdid.BuildOverride(instanceEdid, descriptors, out block0, out block1, out extras, patchNvidiaAdaptiveSync: isNvidiaPath);
                PanelEdid.ValidateOverrideBlocks(block0, block1, extras);
                WriteBlocks(path, block0, block1, extras);
                wroteOverride = true;
                ProbeLog.Line("Staged " + AdapterLabel(path) + " (" + path + ").");
            }
            catch (Exception ex)
            {
                ProbeLog.Line(AdapterLabel(path) + " was not staged.");
                ProbeLog.Line(ex.ToString());
                return 1;
            }
        }

        if (!wroteOverride)
        {
            ProbeLog.Line("No " + targetGpu + " panel EDID was found, so no override was written.");
            return 1;
        }

        // On NVIDIA, eDP panel timings are loaded purely via the 512-byte (4-block) EDID override on driver reload.
        // VrrNBFMinOverride is optional and disabled by default because setting 240*20833 forces 60/75 Hz onto the 240 Hz raster.
        if (nvidia && applyVrrFloor)
            EnableNvidia240HzVrrFloor();
        else if (nvidia)
            ProbeLog.Line("NVIDIA VrrNBFMinOverride left at driver default (pass --vrr-floor to force 48 Hz floor override).");

        ProbeLog.Line("Staged " + string.Join(", ", rates) + " Hz for " + targetGpu + " after the original 240 Hz block.");
        for (int i = 0; i < rates.Count; i++)
            ProbeLog.Line("  " + rates[i] + " Hz vertical total " + PanelEdid.ReadVerticalTotal(descriptors[i]));
        ProbeLog.Line("The 240 Hz timing is still the preferred mode. Restart the display driver to load these modes.");
        return 0;
    }

    internal static int Revert(MonitorInfo monitor)
    {
        ProbeLog.Line("");
        if (!IsAdmin())
        {
            ProbeLog.Line("Removing the override needs an elevated process. Nothing was changed.");
            return 1;
        }

        ProbeLog.Line("Removing staged EDID overrides...");
        bool removed = false;
        var paths = PanelPaths(monitor);

        foreach (string path in paths)
        {
            if (!OverrideExists(path))
                continue;
            DeleteOverride(path);
            removed = true;
            ProbeLog.Line("Removed the " + AdapterLabel(path) + " override (" + path + ").");
        }
        if (!removed)
            ProbeLog.Line("No EDID_OVERRIDE key found.");

        RestoreNvidiaVrrFloor();
        RestoreHdrCertificationBackup(monitor);

        ProbeLog.Line("Restart the display driver to load the original 240 Hz panel timing.");
        return 0;
    }

    private static readonly string[] TrueBlack500Guids = new string[]
    {
        "3B6DAA9E-3794-4D85-897E-93AE990D275D", // VESA DisplayHDR True Black 500 (CTS 1.2 Table 1)
        "86413F8C-0CDB-4D49-81F7-06BB64A8FED1", // VESA DisplayHDR True Black 500 (CTS 1.1 Table 1)
        "E7E7349F-EF0A-4EF7-A561-C8F633F27463"  // VESA DisplayHDR True Black 500 (CTS 1.2 Table 2)
    };

    internal static int RestoreHdrCertification(MonitorInfo? monitor)
    {
        ProbeLog.Line("");
        if (!IsAdmin())
        {
            ProbeLog.Line("Restoring HDR certification needs an elevated process. Nothing was written.");
            return 1;
        }

        ProbeLog.Line("Restoring VESA DisplayHDR True Black 500 certification...");

        int written = 0;
        int failures = 0;

        // 1. Enable DisplayHDR feature set in GraphicsDrivers
        try
        {
            using var featureKey = Registry.LocalMachine.CreateSubKey(@"SYSTEM\CurrentControlSet\Control\GraphicsDrivers\FeatureSetUsage");
            if (featureKey != null)
            {
                BackupAndSetRegistryValue(featureKey, "DisplayHDR", 1, RegistryValueKind.DWord);
            }
        }
        catch (Exception ex)
        {
            failures++;
            ProbeLog.Line("Warning: Could not set FeatureSetUsage\\DisplayHDR: " + ex.Message);
        }

        // 2 & 3. Target only the internal panel's Enum\DISPLAY\...\Device Parameters and its linked Monitor Class driver key.
        // dxgkrnl.sys reads DisplayHdrLevel from Control\Class\{4d36e96e-e325-11ce-bfc1-08002be10318}\XXXX.
        const string monitorClassPrefix = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e96e-e325-11ce-bfc1-08002be10318}\";
        var deviceParamPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (monitor != null)
        {
            foreach (string path in PanelPaths(monitor))
                deviceParamPaths.Add(path);
        }
        else
        {
            try
            {
                using var enumDisplayKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\DISPLAY");
                if (enumDisplayKey != null)
                {
                    foreach (string monId in new[] { "SDC41AB", "SDC4179", "SAM100A" })
                    {
                        using var monKey = enumDisplayKey.OpenSubKey(monId);
                        if (monKey == null) continue;
                        foreach (string inst in monKey.GetSubKeyNames())
                            deviceParamPaths.Add(@"SYSTEM\CurrentControlSet\Enum\DISPLAY\" + monId + @"\" + inst + @"\Device Parameters");
                    }
                }
            }
            catch (Exception ex)
            {
                ProbeLog.Line("Warning: Could not enumerate Enum\\DISPLAY: " + ex.Message);
            }
        }

        var classSubkeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var monitorInstanceIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string paramPath in deviceParamPaths)
        {
            try
            {
                using var paramKey = Registry.LocalMachine.CreateSubKey(paramPath);
                if (paramKey != null)
                {
                    BackupAndSetRegistryValue(paramKey, "DisplayHdrLevel", TrueBlack500Guids, RegistryValueKind.MultiString);
                    BackupAndSetRegistryValue(paramKey, "DisplayHdrLevelNotified", 1, RegistryValueKind.DWord);
                    written++;
                    ProbeLog.Line("  Updated device certification in " + paramPath);
                }

                const string suffix = @"\Device Parameters";
                if (paramPath.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    string devPath = paramPath[..^suffix.Length];
                    const string enumPrefix = @"SYSTEM\CurrentControlSet\Enum\";
                    if (devPath.StartsWith(enumPrefix, StringComparison.OrdinalIgnoreCase))
                        monitorInstanceIds.Add(devPath[enumPrefix.Length..]);
                    using var devKey = Registry.LocalMachine.OpenSubKey(devPath);
                    if (devKey?.GetValue("Driver") is string driverVal && !string.IsNullOrWhiteSpace(driverVal))
                        classSubkeys.Add(driverVal.Trim());
                }
            }
            catch (Exception ex)
            {
                failures++;
                ProbeLog.Line("  Warning: Could not update " + paramPath + ": " + ex.Message);
            }
        }

        foreach (string driverRel in classSubkeys)
        {
            try
            {
                string fullClassPath = @"SYSTEM\CurrentControlSet\Control\Class\" + driverRel;
                if (!fullClassPath.StartsWith(monitorClassPrefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                using var subKey = Registry.LocalMachine.CreateSubKey(fullClassPath);
                if (subKey != null)
                {
                    BackupAndSetRegistryValue(subKey, "DisplayHdrLevel", TrueBlack500Guids, RegistryValueKind.MultiString);
                    BackupAndSetRegistryValue(subKey, "DisplayHdrLevelNotified", 1, RegistryValueKind.DWord);
                    written++;
                    ProbeLog.Line("  Updated driver certification in Class\\" + driverRel);
                }
            }
            catch (Exception ex)
            {
                failures++;
                ProbeLog.Line("  Warning: Could not update Class\\" + driverRel + ": " + ex.Message);
            }
        }

        // 4. Identify verified internal OLED panel MonitorDataStore subkeys
        var targetSubkeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "SDC41AB0_00_07E7_FE",
            "SDC41AB0_00_07E7_FC",
            "SDC41790_00_07E7_FE",
            "SDC41790_00_07E7_FC",
            "SAM100A0_00_07E7_FE",
            "SAM100A0_00_07E7_FC"
        };

        string? activeMdsId = QueryActiveMonitorDataStoreId();
        if (!string.IsNullOrEmpty(activeMdsId) && IsInternalPanelMdsId(activeMdsId))
            targetSubkeys.Add(activeMdsId);

        const string mdsPath = @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers\MonitorDataStore";
        try
        {
            using var mdsKey = Registry.LocalMachine.OpenSubKey(mdsPath);
            if (mdsKey != null)
            {
                foreach (string subName in mdsKey.GetSubKeyNames())
                {
                    if (IsInternalPanelMdsId(subName))
                        targetSubkeys.Add(subName);
                }
            }
        }
        catch (Exception ex)
        {
            ProbeLog.Line("Warning: Could not enumerate MonitorDataStore: " + ex.Message);
        }

        foreach (string subName in targetSubkeys)
        {
            try
            {
                using var key = Registry.LocalMachine.CreateSubKey(mdsPath + @"\" + subName);
                if (key != null)
                {
                    BackupAndSetRegistryValue(key, "DisplayHdrLevel", TrueBlack500Guids, RegistryValueKind.MultiString);
                    BackupAndSetRegistryValue(key, "AutoColorManagementSupported", 1, RegistryValueKind.DWord);
                    BackupAndSetRegistryValue(key, "HDREnabled", 1, RegistryValueKind.DWord);
                    BackupAndSetRegistryValue(key, "DisplayHdrLevelNotified", 1, RegistryValueKind.DWord);
                    written++;
                    ProbeLog.Line("  Updated certification in MonitorDataStore\\" + subName);
                }
            }
            catch (Exception ex)
            {
                failures++;
                ProbeLog.Line("  Failed to update MonitorDataStore\\" + subName + ": " + ex.Message);
            }
        }

        // 5. Trigger monitor PnP refresh only on the internal panel instances so dxgkrnl re-evaluates certification
        if (monitorInstanceIds.Count > 0)
        {
            try
            {
                string refreshMsg = DriverRestart.RestartMonitors(monitorInstanceIds);
                ProbeLog.Line("PnP status: " + refreshMsg);
            }
            catch (Exception ex)
            {
                ProbeLog.Line("Warning: Could not refresh monitor devices: " + ex.Message);
            }
        }
        else
        {
            ProbeLog.Line("Warning: No internal panel instance IDs resolved; skipped PnP monitor refresh.");
        }

        if (written > 0 && failures == 0)
        {
            ProbeLog.Line("Restored VESA DisplayHDR True Black 500 certification across " + written + " registry location(s).");
            ProbeLog.Line("Restart the display driver or reopen Windows Display Settings to view the certification badge.");
            return 0;
        }
        if (written > 0)
        {
            ProbeLog.Line($"Partially restored VESA DisplayHDR True Black 500 certification ({written} succeeded, {failures} failed).");
            ProbeLog.Line("Restart the display driver or reopen Windows Display Settings to view the certification badge.");
            return 0;
        }

        ProbeLog.Line("Failed to write HDR certification.");
        return 1;
    }

    private static string? QueryActiveMonitorDataStoreId()
    {
        try
        {
            if (Native.GetDisplayConfigBufferSizes(2, out uint numPath, out uint numMode) != 0 || numPath == 0)
                return null;

            var paths = new Native.PathInfo[numPath];
            var modes = new Native.ModeInfo[numMode];
            if (Native.QueryDisplayConfig(2, ref numPath, paths, ref numMode, modes, IntPtr.Zero) != 0)
                return null;

            for (int i = 0; i < numPath; i++)
            {
                var packet = new Native.MonitorDataStoreDeviceInfo
                {
                    header = new Native.DeviceInfoHeader
                    {
                        type = unchecked((int)0xfffffff9),
                        size = Marshal.SizeOf<Native.MonitorDataStoreDeviceInfo>(),
                        adapterId = paths[i].Target.adapterId,
                        id = paths[i].Target.id
                    }
                };
                if (Native.DisplayConfigGetDeviceInfo(ref packet) == 0 && !string.IsNullOrWhiteSpace(packet.monitorId))
                {
                    return packet.monitorId.Trim();
                }
            }
        }
        catch
        {
            // Fallback to static list and registry enumeration
        }
        return null;
    }

    internal static string ActiveGpu(MonitorInfo monitor)
        => IsNvidiaActive(monitor) ? "NVIDIA" : "Intel";

    /// <summary>Windows' active primary-display adapter, matching PreySense's DisplayManager.GetPrimaryDisplayGpuName().</summary>
    internal static string? GetPrimaryDisplayGpuName()
        => GetPrimaryDisplayAdapter().Name;

    private static (string? Name, string? DeviceId) GetPrimaryDisplayAdapter()
    {
        for (uint index = 0; ; index++)
        {
            var device = new Native.DisplayDevice { cb = Marshal.SizeOf<Native.DisplayDevice>() };
            if (!Native.EnumDisplayDevices(null, index, ref device, 0))
                return (null, null);
            // DISPLAY_DEVICE_ATTACHED_TO_DESKTOP | DISPLAY_DEVICE_PRIMARY_DEVICE
            if ((device.StateFlags & 5) == 5)
            {
                string? name = string.IsNullOrWhiteSpace(device.DeviceString) ? null : device.DeviceString.Trim();
                string? id = string.IsNullOrWhiteSpace(device.DeviceID) ? null : device.DeviceID.Trim();
                return (name, id);
            }
        }
    }

    private static bool? ClassifyGpuAdapter(string? adapterName, string? adapterId)
    {
        if (!string.IsNullOrWhiteSpace(adapterId))
        {
            if (adapterId.Contains("VEN_10DE", StringComparison.OrdinalIgnoreCase))
                return true;
            if (adapterId.Contains("VEN_8086", StringComparison.OrdinalIgnoreCase))
                return false;
        }
        if (!string.IsNullOrWhiteSpace(adapterName))
        {
            if (adapterName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase))
                return true;
            if (adapterName.Contains("Intel", StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return null;
    }

    private static bool IsNvidiaActive(MonitorInfo monitor)
    {
        var (primaryName, primaryId) = GetPrimaryDisplayAdapter();
        string? activeName = monitor.IsPrimary ? (primaryName ?? monitor.Adapter) : monitor.Adapter;
        string? activeId = monitor.IsPrimary ? (primaryId ?? monitor.AdapterId) : monitor.AdapterId;

        if (ClassifyGpuAdapter(activeName, activeId) is bool byAdapter)
            return byAdapter;

        if (NvidiaPanelTiming.TryGetDdsActiveMux(out bool ddsNvidia))
            return ddsNvidia;

        if (DriverRestart.IsDiscreteGpuOnlyDisplay())
            return true;

        return string.Equals(AdapterLabel(monitor.RegistryPath), "NVIDIA", StringComparison.Ordinal);
    }

    internal static int Restart(MonitorInfo monitor)
    {
        ProbeLog.Line("");
        if (!IsAdmin())
        {
            ProbeLog.Line("Restarting the driver needs an elevated process.");
            return 1;
        }

        bool nvidia = IsNvidiaActive(monitor);

        ProbeLog.Line("Restarting the display driver. The screen will go black for a few seconds.");
        ProbeLog.Line("Press F8 within 15 seconds if the panel stays black.");
        string outcome = DriverRestart.Restart(monitor);
        ProbeLog.Line(outcome);
        if (nvidia && outcome.StartsWith("Restarted", StringComparison.Ordinal))
        {
            Thread.Sleep(2000);
            CcdSignal.TryNormalizeStaticRefreshRate(maxAttempts: 10, delayMs: 500);
        }
        return outcome.StartsWith("Restarted", StringComparison.Ordinal) ? 0 : 1;
    }

    internal static bool OverrideExists(MonitorInfo monitor)
    {
        bool nvidia = IsNvidiaActive(monitor);
        var paths = nvidia ? NvidiaPaths(monitor) : IntelPaths(monitor);
        if (paths.Count == 0 && !nvidia)
            paths = PanelPaths(monitor);
        return paths.Any(OverrideExists);
    }

    internal static bool IntelOverrideExists(MonitorInfo monitor)
        => IntelPaths(monitor).Any(OverrideExists);

    internal static bool NvidiaOverrideExists(MonitorInfo monitor)
        => NvidiaPaths(monitor).Any(OverrideExists);

    internal static Dictionary<string, Dictionary<string, byte[]>> ReadOverrides(MonitorInfo monitor)
    {
        var saved = new Dictionary<string, Dictionary<string, byte[]>>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in PanelPaths(monitor))
        {
            Dictionary<string, byte[]>? values = ReadOverride(path);
            if (values != null)
                saved[path] = values;
        }
        return saved;
    }

    internal static void RestoreOverrides(Dictionary<string, Dictionary<string, byte[]>> saved)
    {
        foreach (var entry in saved)
        {
            WriteOverride(entry.Key, entry.Value);
        }
    }

    internal static void DeleteOverrides(MonitorInfo monitor)
    {
        foreach (string path in PanelPaths(monitor))
            DeleteOverride(path);
    }

    private static bool OverrideExists(string path)
    {
        using RegistryKey key = OpenParameters(path, writable: false);
        return key.GetSubKeyNames().Contains("EDID_OVERRIDE", StringComparer.OrdinalIgnoreCase);
    }

    private static Dictionary<string, byte[]>? ReadOverride(string path)
    {
        if (!OverrideExists(path))
            return null;
        using RegistryKey key = OpenParameters(path, writable: false);
        using RegistryKey over = key.OpenSubKey("EDID_OVERRIDE")!;
        var values = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in over.GetValueNames())
        {
            if (over.GetValue(name) is byte[] data)
                values[name] = data;
        }
        return values;
    }

    private static void WriteOverride(string path, IReadOnlyDictionary<string, byte[]> values)
    {
        using RegistryKey key = OpenParameters(path, writable: true);
        using RegistryKey over = key.CreateSubKey("EDID_OVERRIDE");
        foreach (var pair in values)
            over.SetValue(pair.Key, pair.Value, RegistryValueKind.Binary);
    }

    private static void DeleteOverride(string path)
    {
        using RegistryKey key = OpenParameters(path, writable: true);
        if (key.GetSubKeyNames().Contains("EDID_OVERRIDE", StringComparer.OrdinalIgnoreCase))
            key.DeleteSubKeyTree("EDID_OVERRIDE");
    }

    private static void WriteBlocks(string path, byte[] block0, byte[] block1, byte[][] extras)
    {
        PanelEdid.ValidateOverrideBlocks(block0, block1, extras);
        using RegistryKey key = OpenParameters(path, writable: true);
        Dictionary<string, byte[]>? backup = null;
        using (RegistryKey? existing = key.OpenSubKey("EDID_OVERRIDE"))
        {
            if (existing != null)
            {
                backup = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
                foreach (string name in existing.GetValueNames())
                {
                    if (existing.GetValue(name) is byte[] data)
                        backup[name] = data;
                }
                key.DeleteSubKeyTree("EDID_OVERRIDE");
            }
        }

        try
        {
            using (RegistryKey over = key.CreateSubKey("EDID_OVERRIDE"))
            {
                over.SetValue("0", block0, RegistryValueKind.Binary);
                over.SetValue("1", block1, RegistryValueKind.Binary);
                for (int i = 0; i < extras.Length; i++)
                    over.SetValue((i + 2).ToString(), extras[i], RegistryValueKind.Binary);
            }

            // Read back and validate every written block before returning.
            using RegistryKey? verify = key.OpenSubKey("EDID_OVERRIDE", writable: false);
            if (verify == null)
                throw new InvalidOperationException("EDID_OVERRIDE key missing after write.");

            if (verify.GetValue("0") is not byte[] rb0 || !rb0.SequenceEqual(block0))
                throw new InvalidOperationException("EDID_OVERRIDE block 0 read-back verification failed.");
            if (verify.GetValue("1") is not byte[] rb1 || !rb1.SequenceEqual(block1))
                throw new InvalidOperationException("EDID_OVERRIDE block 1 read-back verification failed.");
            var rbExtras = new byte[extras.Length][];
            for (int i = 0; i < extras.Length; i++)
            {
                if (verify.GetValue((i + 2).ToString()) is not byte[] rbe || !rbe.SequenceEqual(extras[i]))
                    throw new InvalidOperationException($"EDID_OVERRIDE block {i + 2} read-back verification failed.");
                rbExtras[i] = rbe;
            }
            PanelEdid.ValidateOverrideBlocks(rb0, rb1, rbExtras);
        }
        catch
        {
            if (key.OpenSubKey("EDID_OVERRIDE") != null)
                key.DeleteSubKeyTree("EDID_OVERRIDE");
            if (backup != null)
            {
                using RegistryKey restored = key.CreateSubKey("EDID_OVERRIDE");
                foreach (var pair in backup)
                    restored.SetValue(pair.Key, pair.Value, RegistryValueKind.Binary);
            }
            throw;
        }
    }

    private static IReadOnlyList<string> PanelPaths(MonitorInfo monitor)
        => monitor.RegistryPaths.Count > 0 ? monitor.RegistryPaths : new[] { monitor.RegistryPath };

    private static IReadOnlyList<string> IntelPaths(MonitorInfo monitor)
        => PanelPaths(monitor).Where(path => string.Equals(AdapterLabel(path), "Intel", StringComparison.Ordinal)).ToList();

    private static IReadOnlyList<string> NvidiaPaths(MonitorInfo monitor)
        => PanelPaths(monitor).Where(path => string.Equals(AdapterLabel(path), "NVIDIA", StringComparison.Ordinal)).ToList();

    private const string DisplayClassGuid = @"{4d36e968-e325-11ce-bfc1-08002be10318}";
    private const string DisplayClassPath = @"SYSTEM\CurrentControlSet\Control\Class\" + DisplayClassGuid;
    // NVIDIA's notebook VRR floor override is a REG_SZ list of "refreshHz*framePeriodUs" pairs.
    // 1,000,000 / 48 Hz = 20,833.33 us. The driver accepts whole microseconds.
    private const string NvidiaVrrFloorValueName = "VrrNBFMinOverride";
    private const string NvidiaVrrFloorBackupValueName = "VrrNBFMinOverride_PreDRR";
    private const string NvidiaVrrFloorBackupExistsValueName = "VrrNBFMinOverride_PreDRR_Exists";
    private const string Nvidia240HzVrrFloor = "240*20833";

    internal static List<string> FindNvidiaDriverClassKeys()
    {
        var list = new List<string>();
        using RegistryKey? classKey = Registry.LocalMachine.OpenSubKey(DisplayClassPath, writable: false);
        if (classKey == null)
            return list;

        foreach (string subName in classKey.GetSubKeyNames())
        {
            if (!int.TryParse(subName, out _))
                continue;

            using RegistryKey? subKey = classKey.OpenSubKey(subName, writable: false);
            if (subKey == null)
                continue;

            string desc = subKey.GetValue("DriverDesc") as string ?? "";
            string provider = subKey.GetValue("ProviderName") as string ?? "";
            string matchId = subKey.GetValue("MatchingDeviceId") as string ?? "";
            bool isNvidia = matchId.Contains("VEN_10DE", StringComparison.OrdinalIgnoreCase)
                         || provider.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)
                         || desc.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase);
            if (isNvidia)
                list.Add(DisplayClassPath + @"\" + subName);
        }
        return list;
    }

    internal static bool IsInternalPanelMdsId(string id)
        => id.StartsWith("SDC41AB", StringComparison.OrdinalIgnoreCase)
        || id.StartsWith("SDC4179", StringComparison.OrdinalIgnoreCase)
        || id.StartsWith("SAM100A", StringComparison.OrdinalIgnoreCase);

    private const string HdrBackupSuffix = "_PreEnabler";
    private const string HdrBackupExistsSuffix = "_PreEnabler_Exists";

    internal static void BackupAndSetRegistryValue(RegistryKey key, string name, object value, RegistryValueKind kind)
    {
        string existsName = name + HdrBackupExistsSuffix;
        if (key.GetValue(existsName) == null)
        {
            object? current = key.GetValue(name);
            key.SetValue(existsName, current == null ? 0 : 1, RegistryValueKind.DWord);
            if (current != null)
            {
                RegistryValueKind currentKind = key.GetValueKind(name);
                key.SetValue(name + HdrBackupSuffix, current, currentKind);
            }
        }
        key.SetValue(name, value, kind);
    }

    internal static bool RestoreRegistryValue(RegistryKey key, string name)
    {
        string existsName = name + HdrBackupExistsSuffix;
        string backupName = name + HdrBackupSuffix;
        if (key.GetValue(existsName) is not int existed)
            return false;

        if (existed == 0)
        {
            key.DeleteValue(name, throwOnMissingValue: false);
        }
        else
        {
            object? original = key.GetValue(backupName);
            if (original != null)
                key.SetValue(name, original, key.GetValueKind(backupName));
        }

        key.DeleteValue(backupName, throwOnMissingValue: false);
        key.DeleteValue(existsName, throwOnMissingValue: false);
        return true;
    }

    private static void RestoreHdrCertificationBackup(MonitorInfo? monitor)
    {
        int restored = 0;
        try
        {
            using var featureKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\GraphicsDrivers\FeatureSetUsage", writable: true);
            if (featureKey != null && RestoreRegistryValue(featureKey, "DisplayHDR"))
                restored++;
        }
        catch (Exception ex)
        {
            ProbeLog.Line("Warning: Could not restore FeatureSetUsage\\DisplayHDR: " + ex.Message);
        }

        var deviceParamPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (monitor != null)
        {
            foreach (string path in PanelPaths(monitor))
                deviceParamPaths.Add(path);
        }

        foreach (string paramPath in deviceParamPaths)
        {
            try
            {
                using var paramKey = Registry.LocalMachine.OpenSubKey(paramPath, writable: true);
                if (paramKey != null)
                {
                    if (RestoreRegistryValue(paramKey, "DisplayHdrLevel")) restored++;
                    if (RestoreRegistryValue(paramKey, "DisplayHdrLevelNotified")) restored++;
                }

                const string suffix = @"\Device Parameters";
                if (paramPath.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    string devPath = paramPath[..^suffix.Length];
                    using var devKey = Registry.LocalMachine.OpenSubKey(devPath);
                    if (devKey?.GetValue("Driver") is string driverRel && !string.IsNullOrWhiteSpace(driverRel))
                    {
                        using var classKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\" + driverRel.Trim(), writable: true);
                        if (classKey != null)
                        {
                            if (RestoreRegistryValue(classKey, "DisplayHdrLevel")) restored++;
                            if (RestoreRegistryValue(classKey, "DisplayHdrLevelNotified")) restored++;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                ProbeLog.Line("Warning: Could not restore HDR values at " + paramPath + ": " + ex.Message);
            }
        }

        const string mdsPath = @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers\MonitorDataStore";
        try
        {
            using var mdsRoot = Registry.LocalMachine.OpenSubKey(mdsPath, writable: false);
            if (mdsRoot != null)
            {
                foreach (string subName in mdsRoot.GetSubKeyNames())
                {
                    if (!IsInternalPanelMdsId(subName))
                        continue;
                    using var subKey = mdsRoot.OpenSubKey(subName, writable: true);
                    if (subKey == null) continue;
                    foreach (string valName in new[] { "DisplayHdrLevel", "AutoColorManagementSupported", "HDREnabled", "DisplayHdrLevelNotified" })
                    {
                        if (RestoreRegistryValue(subKey, valName))
                            restored++;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            ProbeLog.Line("Warning: Could not restore MonitorDataStore HDR values: " + ex.Message);
        }

        if (restored > 0)
            ProbeLog.Line($"Restored {restored} backed-up HDR registry value(s).");
    }

    private static void EnableNvidia240HzVrrFloor()
    {
        foreach (string keyPath in FindNvidiaDriverClassKeys())
        {
            try
            {
                using RegistryKey? key = Registry.LocalMachine.OpenSubKey(keyPath, writable: true);
                if (key == null)
                    continue;

                object? current = key.GetValue(NvidiaVrrFloorValueName);
                if (key.GetValue(NvidiaVrrFloorBackupExistsValueName) == null)
                {
                    key.SetValue(NvidiaVrrFloorBackupExistsValueName, current == null ? 0 : 1, RegistryValueKind.DWord);
                    if (current is string currentValue)
                        key.SetValue(NvidiaVrrFloorBackupValueName, currentValue, RegistryValueKind.String);
                }

                string[] entries = (current as string ?? "")
                    .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Where(entry => !entry.StartsWith("240*", StringComparison.OrdinalIgnoreCase))
                    .Append(Nvidia240HzVrrFloor)
                    .ToArray();

                if (entries.Length > 4)
                {
                    ProbeLog.Line("NVIDIA " + NvidiaVrrFloorValueName + " already has four refresh entries; left it unchanged.");
                    continue;
                }

                string configured = string.Join(';', entries);
                key.SetValue(NvidiaVrrFloorValueName, configured, RegistryValueKind.String);
                ProbeLog.Line("Set NVIDIA 240 Hz VRR floor override to 48 Hz (" + NvidiaVrrFloorValueName + " = " + configured + ").");
            }
            catch (Exception ex)
            {
                ProbeLog.Line("Failed to configure NVIDIA 240 Hz VRR floor at " + keyPath + ": " + ex.Message);
            }
        }
    }

    private static void RestoreNvidiaVrrFloor()
    {
        foreach (string keyPath in FindNvidiaDriverClassKeys())
        {
            try
            {
                using RegistryKey? key = Registry.LocalMachine.OpenSubKey(keyPath, writable: true);
                if (key == null)
                    continue;

                if (key.GetValue(NvidiaVrrFloorBackupExistsValueName) is not int existed)
                    continue;

                if (existed == 0)
                    key.DeleteValue(NvidiaVrrFloorValueName, throwOnMissingValue: false);
                else if (key.GetValue(NvidiaVrrFloorBackupValueName) is string original)
                    key.SetValue(NvidiaVrrFloorValueName, original, RegistryValueKind.String);

                key.DeleteValue(NvidiaVrrFloorBackupValueName, throwOnMissingValue: false);
                key.DeleteValue(NvidiaVrrFloorBackupExistsValueName, throwOnMissingValue: false);
                ProbeLog.Line("Restored NVIDIA " + NvidiaVrrFloorValueName + ".");
            }
            catch (Exception ex)
            {
                ProbeLog.Line("Failed to restore NVIDIA VRR floor at " + keyPath + ": " + ex.Message);
            }
        }
    }

    private static byte[] ReadEdidAt(string path)
    {
        using RegistryKey key = OpenParameters(path, writable: false);
        if (key.GetValue("EDID") is byte[] edid && edid.Length >= 128)
            return edid;
        throw new InvalidOperationException("EDID at " + path + " is missing.");
    }

    internal static string AdapterLabel(string parameterPath)
    {
        (string? pnpDeviceId, string instance) = ExtractPnpDeviceId(parameterPath);
        if (pnpDeviceId != null && TryGetParentDeviceId(pnpDeviceId) is string parentId)
        {
            if (parentId.Contains("VEN_10DE", StringComparison.OrdinalIgnoreCase))
                return "NVIDIA";
            if (parentId.Contains("VEN_8086", StringComparison.OrdinalIgnoreCase))
                return "Intel";
        }

        if (ClassifyInstanceViaPciRegistry(instance) is string pciVendor)
            return pciVendor;

        using RegistryKey? nvidia = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\DISPLAY\NVD0000\" + instance);
        return nvidia != null ? "NVIDIA" : "Unknown";
    }

    private static (string? DeviceId, string Instance) ExtractPnpDeviceId(string parameterPath)
    {
        string path = parameterPath;
        const string regPrefix = @"\Registry\Machine\";
        if (path.StartsWith(regPrefix, StringComparison.OrdinalIgnoreCase))
            path = path[regPrefix.Length..];
        const string enumPrefix = @"SYSTEM\CurrentControlSet\Enum\";
        if (path.StartsWith(enumPrefix, StringComparison.OrdinalIgnoreCase))
            path = path[enumPrefix.Length..];
        const string paramSuffix = @"\Device Parameters";
        if (path.EndsWith(paramSuffix, StringComparison.OrdinalIgnoreCase))
            path = path[..^paramSuffix.Length];

        string[] parts = path.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        string instance = parts.Length >= 1 ? parts[^1] : parameterPath;
        string? deviceId = parts.Length >= 3 ? string.Join('\\', parts.Take(3)) : null;
        return (deviceId, instance);
    }

    private static string? TryGetParentDeviceId(string deviceInstanceId)
    {
        if (Native.CM_Locate_DevNodeW(out uint devInst, deviceInstanceId, 0) != 0
            && Native.CM_Locate_DevNodeW(out devInst, deviceInstanceId, Native.CmLocateDevnodePhantom) != 0)
        {
            return null;
        }
        if (Native.CM_Get_Parent(out uint parentInst, devInst, 0) != 0)
            return null;
        char[] buffer = new char[512];
        if (Native.CM_Get_Device_IDW(parentInst, buffer, (uint)buffer.Length, 0) != 0)
            return null;
        int end = Array.IndexOf(buffer, '\0');
        return end >= 0 ? new string(buffer, 0, end) : new string(buffer);
    }

    private static string? ClassifyInstanceViaPciRegistry(string instance)
    {
        if (string.IsNullOrWhiteSpace(instance))
            return null;

        using RegistryKey? pciKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\PCI");
        if (pciKey == null)
            return null;

        foreach (string deviceKeyName in pciKey.GetSubKeyNames())
        {
            bool isNvidia = deviceKeyName.Contains("VEN_10DE", StringComparison.OrdinalIgnoreCase);
            bool isIntel = deviceKeyName.Contains("VEN_8086", StringComparison.OrdinalIgnoreCase);
            if (!isNvidia && !isIntel)
                continue;

            using RegistryKey? deviceKey = pciKey.OpenSubKey(deviceKeyName);
            if (deviceKey == null)
                continue;

            foreach (string pciInstanceName in deviceKey.GetSubKeyNames())
            {
                using RegistryKey? instKey = deviceKey.OpenSubKey(pciInstanceName);
                if (instKey?.GetValue("ParentIdPrefix") is not string prefix || string.IsNullOrWhiteSpace(prefix))
                    continue;
                if (instance.Equals(prefix, StringComparison.OrdinalIgnoreCase)
                    || instance.StartsWith(prefix + "&", StringComparison.OrdinalIgnoreCase))
                {
                    return isNvidia ? "NVIDIA" : "Intel";
                }
            }
        }
        return null;
    }

    private static RegistryKey OpenParameters(string path, bool writable)
    {
        const string prefix = @"\Registry\Machine\";
        if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            path = path[prefix.Length..];
        RegistryKey? key = Registry.LocalMachine.OpenSubKey(path, writable);
        if (key == null)
            throw new InvalidOperationException("Could not open " + path);
        return key;
    }

    internal static bool IsAdmin()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static bool Has(string[] args, string flag)
        => args.Any(a => string.Equals(a, flag, StringComparison.OrdinalIgnoreCase));



    private static void WriteHelp()
    {
        ProbeLog.Line("PHN16S-71-98RF Refresh Rate Enabler");
        ProbeLog.Line("  (no args)       open the window");
        ProbeLog.Line("  --stage         write 60, 75, 100, 120, 144, and 165 Hz");
        ProbeLog.Line("  --restore-hdr   restore VESA DisplayHDR True Black 500 certification");
        ProbeLog.Line("  --force         replace an existing override");
        ProbeLog.Line("  --revert        remove the Intel EDID override");
        ProbeLog.Line("NVIDIA timings are removed by a clean install from the NVIDIA app.");
        ProbeLog.Line("  --restart       restart the display driver");
        ProbeLog.Line("Press F8 within 15 seconds of a restart if the panel stays black.");
    }

    private static void EnsureConsole()
    {
        if (!AttachConsole(AttachParentProcess))
            AllocConsole();
        Console.SetOut(new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true });
        Console.SetError(new StreamWriter(Console.OpenStandardError()) { AutoFlush = true });
    }

    private static int? RelaunchElevated(string[] args, bool wait)
    {
        try
        {
            string arguments = string.Join(" ", args.Select(Quote));
            var start = new ProcessStartInfo
            {
                FileName = Environment.ProcessPath ?? "",
                UseShellExecute = true,
                Verb = "runas",
                Arguments = arguments
            };
            Process? process = Process.Start(start);
            if (process == null)
                return null;
            if (!wait)
                return 0;
            process.WaitForExit();
            return process.ExitCode;
        }
        catch
        {
            return null;
        }
    }

    private static string Quote(string value)
        => value.Contains(' ') ? "\"" + value + "\"" : value;

    private const int AttachParentProcess = -1;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AllocConsole();
}

internal static class ProbeLog
{
    public static Action<string>? Sink;

    public static void Line(string text)
    {
        Console.WriteLine(text);
        Sink?.Invoke(text);
    }
}

internal sealed class MonitorInfo
{
    public string DeviceName { get; init; } = "";
    public string DeviceString { get; init; } = "";
    public string Adapter { get; init; } = "";
    public string AdapterId { get; init; } = "";
    public bool IsPrimary { get; init; } = true;
    public string DeviceId { get; init; } = "";
    public string RegistryPath { get; init; } = "";
    public List<string> RegistryPaths { get; init; } = new();
    public int CurrentWidth { get; init; }
    public int CurrentHeight { get; init; }
    public int CurrentHz { get; init; }
    public List<int> Modes { get; init; } = new();

    public byte[] ReadEdid()
    {
        using RegistryKey key = Open();
        if (key.GetValue("EDID") is byte[] edid && edid.Length >= 256)
            return edid;
        throw new InvalidOperationException("EDID at " + RegistryPath + " is missing or shorter than 256 bytes.");
    }

    private RegistryKey Open()
    {
        string path = RegistryPath;
        const string prefix = @"\Registry\Machine\";
        if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            path = path[prefix.Length..];
        return Registry.LocalMachine.OpenSubKey(path)
            ?? throw new InvalidOperationException("Could not open " + path);
    }
}

internal static class MonitorLocator
{
    private const uint EddGetDeviceInterfaceName = 0x1;

    private sealed record Candidate(
        Native.DisplayDevice Adapter,
        Native.DisplayDevice Monitor,
        string InterfaceId,
        List<string> RegistryPaths,
        int Priority);

    public static MonitorInfo? FindInternal()
    {
        CcdSignal? signal = CcdSignal.ReadActive();
        string? ccdActiveInstance = ExtractInstanceFromInterfacePath(signal?.TargetDevicePath);
        Candidate? best = null;

        var device = new Native.DisplayDevice { cb = Marshal.SizeOf<Native.DisplayDevice>() };
        for (uint index = 0; Native.EnumDisplayDevices(null, index, ref device, 0); index++)
        {
            bool attached = (device.StateFlags & 0x1) != 0;
            bool primary = (device.StateFlags & 0x4) != 0;
            if (attached)
            {
                for (uint monIndex = 0; ; monIndex++)
                {
                    var monitor = new Native.DisplayDevice { cb = Marshal.SizeOf<Native.DisplayDevice>() };
                    if (!Native.EnumDisplayDevices(device.DeviceName, monIndex, ref monitor, 0))
                        break;
                    if ((monitor.StateFlags & 0x1) == 0)
                        continue;

                    var monitorIface = new Native.DisplayDevice { cb = Marshal.SizeOf<Native.DisplayDevice>() };
                    string ifaceId = Native.EnumDisplayDevices(device.DeviceName, monIndex, ref monitorIface, EddGetDeviceInterfaceName)
                        ? monitorIface.DeviceID
                        : "";

                    string? activeInstance = ExtractInstanceFromInterfacePath(ifaceId) ?? ccdActiveInstance;
                    List<string> registryPaths = FindEdidParameters(monitor.DeviceID, ifaceId, activeInstance);
                    if (registryPaths.Count == 0)
                        continue;

                    int priority = 0;
                    if (signal != null && signal.IsInternal)
                    {
                        if (!string.IsNullOrEmpty(signal.TargetDevicePath)
                            && string.Equals(ifaceId, signal.TargetDevicePath, StringComparison.OrdinalIgnoreCase))
                        {
                            priority = 3;
                        }
                        else if (!string.IsNullOrEmpty(signal.SourceGdiName)
                            && string.Equals(device.DeviceName, signal.SourceGdiName, StringComparison.OrdinalIgnoreCase))
                        {
                            priority = 2;
                        }
                    }
                    if (priority == 0 && primary)
                        priority = 1;

                    if (best == null || priority > best.Priority)
                        best = new Candidate(device, monitor, ifaceId, registryPaths, priority);
                }
            }
            device = new Native.DisplayDevice { cb = Marshal.SizeOf<Native.DisplayDevice>() };
        }

        if (best == null)
        {
            device = new Native.DisplayDevice { cb = Marshal.SizeOf<Native.DisplayDevice>() };
            for (uint index = 0; Native.EnumDisplayDevices(null, index, ref device, 0); index++)
            {
                for (uint monIndex = 0; ; monIndex++)
                {
                    var monitor = new Native.DisplayDevice { cb = Marshal.SizeOf<Native.DisplayDevice>() };
                    if (!Native.EnumDisplayDevices(device.DeviceName, monIndex, ref monitor, 0))
                        break;
                    var monitorIface = new Native.DisplayDevice { cb = Marshal.SizeOf<Native.DisplayDevice>() };
                    string ifaceId = Native.EnumDisplayDevices(device.DeviceName, monIndex, ref monitorIface, EddGetDeviceInterfaceName)
                        ? monitorIface.DeviceID
                        : "";
                    string? activeInstance = ExtractInstanceFromInterfacePath(ifaceId) ?? ccdActiveInstance;
                    List<string> registryPaths = FindEdidParameters(monitor.DeviceID, ifaceId, activeInstance);
                    if (registryPaths.Count == 0)
                        continue;
                    if (monitor.DeviceID.Contains("SDC41AB", StringComparison.OrdinalIgnoreCase) ||
                        monitor.DeviceID.Contains("SDC4179", StringComparison.OrdinalIgnoreCase) ||
                        monitor.DeviceID.Contains("SAM100A", StringComparison.OrdinalIgnoreCase))
                    {
                        best = new Candidate(device, monitor, ifaceId, registryPaths, 1);
                        break;
                    }
                }
                if (best != null) break;
                device = new Native.DisplayDevice { cb = Marshal.SizeOf<Native.DisplayDevice>() };
            }
        }

        if (best == null)
            return null;

        var mode = new Native.DevMode { dmSize = (short)Marshal.SizeOf<Native.DevMode>() };
        Native.EnumDisplaySettings(best.Adapter.DeviceName, Native.EnumCurrentSettings, ref mode);
        var rates = new SortedSet<int>();
        var listed = new Native.DevMode { dmSize = (short)Marshal.SizeOf<Native.DevMode>() };
        for (int i = 0; Native.EnumDisplaySettings(best.Adapter.DeviceName, i, ref listed); i++)
        {
            if (listed.dmPelsWidth == mode.dmPelsWidth && listed.dmPelsHeight == mode.dmPelsHeight && listed.dmDisplayFrequency > 0)
                rates.Add(listed.dmDisplayFrequency);
        }

        return new MonitorInfo
        {
            DeviceName = best.Adapter.DeviceName,
            Adapter = best.Adapter.DeviceString.Trim(),
            AdapterId = best.Adapter.DeviceID.Trim(),
            IsPrimary = (best.Adapter.StateFlags & 0x4) != 0,
            DeviceString = string.IsNullOrWhiteSpace(best.Monitor.DeviceString) ? best.Adapter.DeviceString.Trim() : best.Monitor.DeviceString.Trim(),
            DeviceId = best.Monitor.DeviceID,
            RegistryPath = best.RegistryPaths[0],
            RegistryPaths = best.RegistryPaths,
            CurrentWidth = mode.dmPelsWidth,
            CurrentHeight = mode.dmPelsHeight,
            CurrentHz = mode.dmDisplayFrequency,
            Modes = rates.ToList()
        };
    }

    public static bool SwitchRefreshRate(string deviceName, int targetHz)
    {
        try
        {
            var current = new Native.DevMode { dmSize = (short)Marshal.SizeOf<Native.DevMode>() };
            if (!Native.EnumDisplaySettings(deviceName, Native.EnumCurrentSettings, ref current))
                return false;

            if (current.dmDisplayFrequency == targetHz)
                return true;

            var listed = new Native.DevMode { dmSize = (short)Marshal.SizeOf<Native.DevMode>() };
            for (int i = 0; Native.EnumDisplaySettings(deviceName, i, ref listed); i++)
            {
                if (listed.dmPelsWidth == current.dmPelsWidth &&
                    listed.dmPelsHeight == current.dmPelsHeight &&
                    listed.dmBitsPerPel == current.dmBitsPerPel &&
                    listed.dmDisplayFrequency == targetHz)
                {
                    int rc = Native.ChangeDisplaySettingsEx(deviceName, ref listed, 0, 0x01 /* CDS_UPDATEREGISTRY */, 0);
                    if (rc == 0)
                        return true;
                    rc = Native.ChangeDisplaySettingsEx(deviceName, ref listed, 0, 0, 0);
                    return rc == 0;
                }
            }
        }
        catch
        {
        }
        return false;
    }

    private static string? ExtractInstanceFromInterfacePath(string? interfacePath)
    {
        if (string.IsNullOrWhiteSpace(interfacePath))
            return null;
        string[] parts = interfacePath.Split('#', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 3 ? parts[2] : null;
    }

    private static List<string> FindEdidParameters(string deviceId, string? interfacePath, string? activeInstance)
    {
        var paths = new List<string>();
        string? model = null;
        string[] parts = deviceId.Split('\\');
        if (parts.Length >= 2 && parts[1].Length > 0)
            model = parts[1];
        else if (!string.IsNullOrWhiteSpace(interfacePath))
        {
            string[] ifaceParts = interfacePath.Split('#', StringSplitOptions.RemoveEmptyEntries);
            if (ifaceParts.Length >= 2 && ifaceParts[1].Length > 0)
                model = ifaceParts[1];
        }

        if (string.IsNullOrEmpty(model))
            return paths;

        using RegistryKey? modelKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\DISPLAY\" + model);
        if (modelKey == null)
            return paths;

        foreach (string instance in modelKey.GetSubKeyNames())
        {
            using RegistryKey? parameters = modelKey.OpenSubKey(instance + @"\Device Parameters");
            if (parameters?.GetValue("EDID") is byte[] edid && edid.Length >= 256)
            {
                string fullPath = @"SYSTEM\CurrentControlSet\Enum\DISPLAY\" + model + @"\" + instance + @"\Device Parameters";
                if (!string.IsNullOrEmpty(activeInstance) && instance.Equals(activeInstance, StringComparison.OrdinalIgnoreCase))
                    paths.Insert(0, fullPath);
                else
                    paths.Add(fullPath);
            }
        }
        return paths;
    }
}

internal sealed class CcdSignal
{
    public ulong PixelClockHz { get; init; }
    public uint HActive { get; init; }
    public uint VActive { get; init; }
    public uint HTotal { get; init; }
    public uint VTotal { get; init; }
    public double RefreshHz { get; init; }
    public uint TargetId { get; init; }
    public string Output { get; init; } = "";
    public bool IsInternal { get; init; }
    public string SourceGdiName { get; init; } = "";
    public string TargetDevicePath { get; init; } = "";

    public string Describe()
    {
        double hKhz = HTotal == 0 ? 0 : PixelClockHz / (double)HTotal / 1000.0;
        return PixelClockHz + " Hz pixel clock, " + HActive + "x" + VActive
            + " active, " + HTotal + "x" + VTotal + " total, "
            + hKhz.ToString("0.000") + " kHz horizontal, "
            + RefreshHz.ToString("0.000") + " Hz";
    }

    public static string DescribeAllTargets()
    {
        if (!TryQueryActiveConfig(out _, out Native.ModeInfo[] modes, out _, out uint modeCount))
            return "unavailable";

        var parts = new List<string>();
        for (int i = 0; i < modeCount; i++)
        {
            if (modes[i].infoType != Native.ModeInfoTypeTarget)
                continue;
            var video = modes[i].mode.targetMode.video;
            parts.Add(video.pixelRate + " Hz, " + video.totalSize.cx + "x" + video.totalSize.cy);
        }
        return parts.Count == 0 ? "no target" : string.Join("; ", parts);
    }

    public static CcdSignal? ReadActive()
    {
        if (!TryQueryActiveConfig(out Native.PathInfo[] paths, out Native.ModeInfo[] modes, out uint pathCount, out uint modeCount)
            || pathCount < 1)
        {
            return null;
        }

        int selectedIndex = -1;
        for (int i = 0; i < pathCount; i++)
        {
            uint modeIdx = paths[i].Target.modeInfoIdx;
            if (modeIdx >= modeCount || modes[modeIdx].infoType != Native.ModeInfoTypeTarget)
                continue;
            if (selectedIndex < 0)
                selectedIndex = i;
            if (IsInternalTechnology(paths[i].Target.outputTechnology))
            {
                selectedIndex = i;
                break;
            }
        }

        if (selectedIndex < 0)
            return null;

        var path = paths[selectedIndex];
        var video = modes[path.Target.modeInfoIdx].mode.targetMode.video;
        double refresh = video.vSyncFreq.Denominator == 0
            ? 0
            : video.vSyncFreq.Numerator / (double)video.vSyncFreq.Denominator;
        bool isInternal = IsInternalTechnology(path.Target.outputTechnology);
        string output = isInternal ? "internal panel" : "technology " + path.Target.outputTechnology;

        string sourceGdi = "";
        var srcName = new Native.SourceDeviceName
        {
            header = new Native.DeviceInfoHeader
            {
                type = Native.DeviceInfoGetSourceName,
                size = Marshal.SizeOf<Native.SourceDeviceName>(),
                adapterId = path.Source.adapterId,
                id = path.Source.id
            }
        };
        if (Native.DisplayConfigGetDeviceInfo(ref srcName) == 0 && srcName.viewGdiDeviceName != null)
            sourceGdi = srcName.viewGdiDeviceName.TrimEnd('\0');

        string targetPath = "";
        var targetName = new Native.TargetDeviceName
        {
            header = new Native.DeviceInfoHeader
            {
                type = Native.DeviceInfoGetTargetName,
                size = Marshal.SizeOf<Native.TargetDeviceName>(),
                adapterId = path.Target.adapterId,
                id = path.Target.id
            }
        };
        if (Native.DisplayConfigGetDeviceInfo(ref targetName) == 0 && targetName.monitorDevicePath != null)
            targetPath = targetName.monitorDevicePath.TrimEnd('\0');

        return new CcdSignal
        {
            PixelClockHz = video.pixelRate,
            HActive = video.activeSize.cx,
            VActive = video.activeSize.cy,
            HTotal = video.totalSize.cx,
            VTotal = video.totalSize.cy,
            RefreshHz = refresh,
            TargetId = path.Target.id,
            Output = output,
            IsInternal = isInternal,
            SourceGdiName = sourceGdi,
            TargetDevicePath = targetPath
        };
    }

    private static bool IsInternalTechnology(uint tech)
        => tech is 0x80000000u or 11u or 10u or 6u;

    private static bool TryQueryActiveConfig(out Native.PathInfo[] paths, out Native.ModeInfo[] modes, out uint pathCount, out uint modeCount)
    {
        paths = Array.Empty<Native.PathInfo>();
        modes = Array.Empty<Native.ModeInfo>();
        pathCount = 0;
        modeCount = 0;

        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (Native.GetDisplayConfigBufferSizes(Native.QdcOnlyActivePaths, out pathCount, out modeCount) != 0)
                return false;
            paths = new Native.PathInfo[pathCount];
            modes = new Native.ModeInfo[modeCount];
            int rc = Native.QueryDisplayConfig(Native.QdcOnlyActivePaths, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero);
            if (rc == 0)
                return true;
            if (rc != 122) // ERROR_INSUFFICIENT_BUFFER
                return false;
        }
        return false;
    }

    internal static bool TryNormalizeStaticRefreshRate(int maxAttempts = 1, int delayMs = 0)
    {
        int attempts = Math.Max(1, maxAttempts);
        for (int attempt = 1; attempt <= attempts; attempt++)
        {
            try
            {
                if (!TryQueryActiveConfig(out var paths, out var modes, out uint pathCount, out uint modeCount) || pathCount == 0)
                {
                    if (attempt < attempts && delayMs > 0)
                        Thread.Sleep(delayMs);
                    continue;
                }

                int selectedIndex = -1;
                for (int i = 0; i < pathCount; i++)
                {
                    if (IsInternalTechnology(paths[i].Target.outputTechnology))
                    {
                        selectedIndex = i;
                        break;
                    }
                }
                if (selectedIndex < 0)
                    selectedIndex = 0;

                ref var path = ref paths[selectedIndex];
                if ((path.flags & Native.DisplayConfigPathBoostRefreshRate) != 0)
                    return true;

                uint targetIndex = path.Target.modeInfoIdx;
                if (targetIndex >= modeCount || modes[targetIndex].infoType != Native.ModeInfoTypeTarget)
                    return false;

                var sync = modes[targetIndex].mode.targetMode.video.vSyncFreq;
                if (sync.Denominator == 0)
                    return false;
                if (path.Target.refreshRate.Numerator == sync.Numerator
                    && path.Target.refreshRate.Denominator == sync.Denominator)
                    return true;

                double targetHz = (double)path.Target.refreshRate.Numerator / path.Target.refreshRate.Denominator;
                double modeHz = (double)sync.Numerator / sync.Denominator;
                if (Math.Abs(targetHz - modeHz) > 0.5)
                    return false;

                path.Target.refreshRate.Numerator = sync.Numerator;
                path.Target.refreshRate.Denominator = sync.Denominator;

                uint flags = Native.SdcApply | Native.SdcUseSuppliedDisplayConfig | Native.SdcAllowChanges
                    | Native.SdcSaveToDatabase | Native.SdcVirtualRefreshRateAware;
                int rc = Native.SetDisplayConfig(pathCount, paths, modeCount, modes, flags);
                if (rc != 0)
                {
                    flags = Native.SdcApply | Native.SdcUseSuppliedDisplayConfig | Native.SdcAllowChanges
                        | Native.SdcVirtualRefreshRateAware;
                    rc = Native.SetDisplayConfig(pathCount, paths, modeCount, modes, flags);
                    if (rc != 0)
                    {
                        flags = Native.SdcApply | Native.SdcUseSuppliedDisplayConfig | Native.SdcAllowChanges;
                        rc = Native.SetDisplayConfig(pathCount, paths, modeCount, modes, flags);
                    }
                }

                if (rc == 0)
                {
                    ProbeLog.Line($"Normalized static display timing in CCD to {sync.Numerator}/{sync.Denominator}.");
                    return true;
                }
                if (attempt == attempts)
                    ProbeLog.Line($"CCD static normalization SetDisplayConfig returned rc={rc}.");
            }
            catch (Exception ex)
            {
                if (attempt == attempts)
                    ProbeLog.Line($"CCD static refresh rate normalization encountered error: {ex.Message}");
            }

            if (attempt < attempts && delayMs > 0)
                Thread.Sleep(delayMs);
        }
        return false;
    }
}

internal sealed class PanelEdid
{
    public string Identity { get; init; } = "";
    public string? Error { get; init; }
    public List<string> Report { get; init; } = new();
    public int PixelClockKhz { get; init; }
    public int HorizontalTotal { get; init; }
    public int VerticalTotal { get; init; }
    public int HActive { get; init; }
    public int VActive { get; init; }
    public int HBlank { get; init; }
    public int HFront { get; init; }
    public int HSync { get; init; }
    public int VFront { get; init; }
    public int VSync { get; init; }
    public int VBack { get; init; }
    public bool HSyncPositive { get; init; }
    public bool VSyncPositive { get; init; }
    public byte Options { get; init; }
    public int RangeMinHz { get; init; }
    public int RangeMaxHz { get; init; }
    public int AdaptiveMinHz { get; init; }
    public int AdaptiveMaxHz { get; init; }
    public byte[] NativeDescriptor { get; init; } = Array.Empty<byte>();

    public string Compare(CcdSignal signal)
    {
        bool clock = (ulong)PixelClockKhz * 1000UL == signal.PixelClockHz;
        bool size = HActive == signal.HActive && VActive == signal.VActive
            && HorizontalTotal == signal.HTotal && VerticalTotal == signal.VTotal;
        return size && clock
            ? "Native Type VII timing matches the active signal."
            : "Native Type VII timing does not match the active signal.";
    }

    public string MethodAWarning(int hz)
    {
        double nativeHz = (PixelClockKhz * 1000.0) / (HorizontalTotal * (double)VerticalTotal);
        double scaledKhz = PixelClockKhz * (hz / nativeHz);
        double hKhz = scaledKhz / HorizontalTotal;
        return "Keeping the native " + HorizontalTotal + "x" + VerticalTotal + " totals at " + hz
            + " Hz would need a " + scaledKhz.ToString("0") + " kHz pixel clock ("
            + hKhz.ToString("0.0") + " kHz horizontal). The range descriptor allows "
            + (PixelClockKhz / HorizontalTotal).ToString("0") + " kHz horizontal, so that candidate stays unused.";
    }

    public static int ReadVerticalTotal(byte[] descriptor)
    {
        int vActive = 1 + descriptor[12] + (descriptor[13] << 8);
        int vBlank = 1 + descriptor[14] + (descriptor[15] << 8);
        return vActive + vBlank;
    }

    public bool TryBuild(int hz, out byte[] descriptor, out string detail)
    {
        descriptor = Array.Empty<byte>();
        if (HActive == 0 || HorizontalTotal == 0 || PixelClockKhz == 0)
        {
            detail = "native timing is missing";
            return false;
        }

        double exact = (PixelClockKhz * 1000.0) / (HorizontalTotal * (double)hz);
        int vTotal = (int)Math.Round(exact);
        double actual = (PixelClockKhz * 1000.0) / (HorizontalTotal * (double)vTotal);
        int vBlank = vTotal - VActive;
        int vFront = vBlank - VSync - VBack;
        if (vFront < 1 || vFront > 32768 || vBlank < 1 || vBlank > 65535)
        {
            detail = "vertical blank " + vBlank + " does not fit in a Type VII descriptor";
            return false;
        }

        bool insideStatic = hz >= RangeMinHz && hz <= RangeMaxHz;
        bool insideAdaptive = hz >= AdaptiveMinHz && hz <= AdaptiveMaxHz;
        string range = insideAdaptive
            ? "inside the adaptive-sync range"
            : insideStatic
                ? "inside the static range, below the adaptive-sync floor"
                : "outside the declared range";

        descriptor = (byte[])NativeDescriptor.Clone();
        WriteClock(descriptor, PixelClockKhz);
        descriptor[3] = (byte)(Options & 0x7F);
        Write16(descriptor, 12, VActive);
        Write16(descriptor, 14, vBlank);
        Write15(descriptor, 16, vFront, VSyncPositive);
        Write16(descriptor, 18, VSync);

        double drawn = 100.0 * VActive / vTotal;
        detail = "vertical total " + vTotal + ", blank " + vBlank
            + ", front porch " + vFront + ", sync " + VSync + ", back porch " + VBack
            + ", actual " + actual.ToString("0.0000") + " Hz, image drawn for " + drawn.ToString("0.0")
            + "% of the frame, " + range;
        return true;
    }

    public static PanelEdid Parse(byte[] edid)
    {
        var report = new List<string>();
        if (edid.Length < 256 || edid[0] != 0x00 || edid[1] != 0xFF)
            return new PanelEdid { Error = "EDID header is not valid." };

        if (BlockChecksum(edid, 0) != edid[127])
            report.Add("  base checksum does not match");
        if (BlockChecksum(edid, 128) != edid[255])
            report.Add("  extension checksum does not match");

        int mfg = (edid[8] << 8) | edid[9];
        char c1 = (char)('A' + ((mfg >> 10) & 0x1F) - 1);
        char c2 = (char)('A' + ((mfg >> 5) & 0x1F) - 1);
        char c3 = (char)('A' + (mfg & 0x1F) - 1);
        int product = edid[10] | (edid[11] << 8);
        string name = ReadDescriptorString(edid, 0xFE) ?? ReadDescriptorString(edid, 0xFC) ?? "";
        string identity = $"{c1}{c2}{c3} {product:X4}  {name}".Trim();

        int rangeMin = 0, rangeMax = 0, hMin = 0, hMax = 0, maxClockMhz = 0;
        for (int offset = 54; offset <= 108; offset += 18)
        {
            if (edid[offset] != 0 || edid[offset + 1] != 0 || edid[offset + 3] != 0xFD)
                continue;
            int flags = edid[offset + 4];
            rangeMin = edid[offset + 5] + ((flags & 0x01) != 0 ? 255 : 0);
            rangeMax = edid[offset + 6] + ((flags & 0x02) != 0 ? 255 : 0);
            hMin = edid[offset + 7] + ((flags & 0x04) != 0 ? 255 : 0);
            hMax = edid[offset + 8] + ((flags & 0x08) != 0 ? 255 : 0);
            maxClockMhz = edid[offset + 9] * 10;
        }

        report.Add("  range     " + rangeMin + "–" + rangeMax + " Hz, horizontal " + hMin + "–" + hMax
            + " kHz, max pixel clock " + maxClockMhz + " MHz");

        if (edid[128] != 0x70)
            return Fail(identity, report, "Extension is not DisplayID.");

        int length = edid[128 + 2];
        int checksumLength = length + 5;
        int sum = 0;
        for (int i = 0; i < checksumLength; i++)
            sum += edid[128 + 1 + i];
        if ((sum & 0xFF) != 0)
            report.Add("  DisplayID checksum does not match");

        int adaptiveMin = 0, adaptiveMax = 0;
        byte[]? native = null;
        int offsetBlock = 128 + 5;
        int remaining = length;
        while (remaining >= 3)
        {
            int tag = edid[offsetBlock];
            int payload = edid[offsetBlock + 2];
            if (tag == 0 && payload == 0)
                break;
            if (payload + 3 > remaining)
                break;

            if (tag == 0x22 && payload >= 20 && native == null)
            {
                native = new byte[20];
                Buffer.BlockCopy(edid, offsetBlock + 3, native, 0, 20);
                report.Add("  type VII  " + Describe(native));
            }
            else if (tag == 0x2B && payload >= 6)
            {
                byte[] p = edid;
                int o = offsetBlock + 3;
                adaptiveMin = p[o + 2];
                adaptiveMax = p[o + 3] | ((p[o + 4] & 0x03) << 8);
                report.Add("  adaptive  " + adaptiveMin + "–" + adaptiveMax + " Hz");
            }
            else
            {
                report.Add("  block     0x" + tag.ToString("X2") + " length " + payload);
            }

            offsetBlock += payload + 3;
            remaining -= payload + 3;
        }

        if (native == null)
            return Fail(identity, report, "No Type VII detailed timing in the EDID.");

        Decode(native, out int clock, out int hAct, out int hBl, out int hFp, out int hSw, out bool hPos,
            out int vAct, out int vBl, out int vFp, out int vSw, out bool vPos, out byte options);
        int vBp = vBl - vFp - vSw;

        return new PanelEdid
        {
            Identity = identity,
            Report = report,
            PixelClockKhz = clock,
            HorizontalTotal = hAct + hBl,
            VerticalTotal = vAct + vBl,
            HActive = hAct,
            VActive = vAct,
            HBlank = hBl,
            HFront = hFp,
            HSync = hSw,
            VFront = vFp,
            VSync = vSw,
            VBack = vBp,
            HSyncPositive = hPos,
            VSyncPositive = vPos,
            Options = options,
            RangeMinHz = rangeMin,
            RangeMaxHz = rangeMax,
            AdaptiveMinHz = adaptiveMin,
            AdaptiveMaxHz = adaptiveMax,
            NativeDescriptor = native
        };
    }

    public static bool ExtensionChecksumsValid(IReadOnlyList<byte[]> descriptors)
    {
        if (descriptors.Count == 0)
            return false;
        for (int i = 0; i < descriptors.Count; i += 5)
        {
            byte[][] chunk = descriptors.Skip(i).Take(5).ToArray();
            byte[] block = BuildExtension(chunk);
            int checksumAt = block[2] == 121 ? 126 : block[2] + 5;
            int displayIdSum = 0;
            for (int n = 1; n <= checksumAt; n++)
                displayIdSum += block[n];
            int edidSum = 0;
            for (int n = 0; n < 128; n++)
                edidSum += block[n];
            if ((displayIdSum & 0xFF) != 0 || (edidSum & 0xFF) != 0 || block[5] != 0x22 || block[7] != 20 * chunk.Length)
                return false;
        }
        return true;
    }

    public static void BuildOverride(byte[] sourceEdid, IReadOnlyList<byte[]> added, out byte[] block0, out byte[] block1, out byte[][] extras, bool patchNvidiaAdaptiveSync = false)
    {
        if (sourceEdid.Length < 256)
            throw new InvalidOperationException("EDID is shorter than 256 bytes.");

        var preferred = new List<byte[]>();
        var others = new List<byte[]>();
        CollectDisplayId(sourceEdid, preferred, others);
        if (preferred.Count == 0)
            throw new InvalidOperationException("The panel EDID has no preferred Type VII timing.");

        var addedTimings = new List<byte[]>();
        foreach (byte[] descriptor in added)
        {
            if (descriptor.Length != 20)
                throw new ArgumentException("Type VII descriptor must be 20 bytes.");
            if (preferred.Any(existing => existing.SequenceEqual(descriptor)))
                continue;
            if (addedTimings.Any(existing => existing.SequenceEqual(descriptor)))
                continue;
            addedTimings.Add(descriptor);
        }

        // NVIDIA's GPU-only switch asks the dGPU for a mode list before the panel is moved.
        // Replacing the first DisplayID block makes that list empty, SetDisplayConfig returns
        // ERROR_BAD_CONFIGURATION, and the NVIDIA app snaps back to Auto. Keep the original
        // 240 Hz block first. The extra rates stay in the following extension blocks.
        var primary = new List<byte[]>();
        void Take(byte tag)
        {
            byte[]? block = others.FirstOrDefault(item => item[0] == tag);
            if (block != null)
            {
                if (tag == 0x2B && patchNvidiaAdaptiveSync)
                    block = PatchNvidiaAdaptiveSyncRange(block);
                primary.Add(block);
            }
        }
        Take(0x20);
        Take(0x21);
        Take(0x26);
        primary.Add(TypeViiBlock(preferred));
        Take(0x81);
        Take(0x2B);
        foreach (byte[] block in others)
        {
            if (block[0] is not (0x20 or 0x21 or 0x26 or 0x81 or 0x2B))
                primary.Add(block);
        }

        var chunks = new List<byte[][]>();
        for (int i = 0; i < addedTimings.Count; i += 5)
            chunks.Add(addedTimings.Skip(i).Take(5).ToArray());

        byte productType = sourceEdid.Length > 131 ? sourceEdid[131] : (byte)0;
        block1 = FinishSection(primary, productType, chunks.Count);
        extras = new byte[chunks.Count][];
        for (int i = 0; i < chunks.Count; i++)
            extras[i] = BuildExtension(chunks[i], chunks.Count - 1 - i);
        block0 = new byte[128];
        Buffer.BlockCopy(sourceEdid, 0, block0, 0, 128);
        block0[126] = (byte)(1 + chunks.Count);
        block0[127] = BlockChecksum(block0, 0);
        ValidateOverrideBlocks(block0, block1, extras);
    }

    public static void ValidateOverrideBlocks(byte[] block0, byte[] block1, byte[][] extras)
    {
        if (block0.Length != 128 || block1.Length != 128 || extras.Length == 0)
            throw new InvalidOperationException("EDID override block dimensions are invalid.");
        if (block0[126] != 1 + extras.Length)
            throw new InvalidOperationException("EDID override extension count mismatch.");
        if (!EdidChecksumValid(block0) || !EdidChecksumValid(block1) || !DisplayIdChecksumValid(block1))
            throw new InvalidOperationException("EDID override checksum failed.");
        foreach (byte[] extra in extras)
        {
            if (extra.Length != 128 || !EdidChecksumValid(extra) || !DisplayIdChecksumValid(extra))
                throw new InvalidOperationException("EDID override checksum failed.");
        }
    }

    public static byte[] EncodeDtd(int width, int height, int pclkKhz, int hfp, int hsw, int hbp, int vfp, int vsw, int vbp, bool hpos = false, bool vpos = false)
    {
        var dtd = new byte[18];
        int pclk10k = (int)Math.Round(pclkKhz / 10.0);
        dtd[0] = (byte)(pclk10k & 0xFF);
        dtd[1] = (byte)((pclk10k >> 8) & 0xFF);

        int hBlank = hfp + hsw + hbp;
        dtd[2] = (byte)(width & 0xFF);
        dtd[3] = (byte)(hBlank & 0xFF);
        dtd[4] = (byte)(((width >> 8) & 0x0F) << 4 | ((hBlank >> 8) & 0x0F));

        int vBlank = vfp + vsw + vbp;
        dtd[5] = (byte)(height & 0xFF);
        dtd[6] = (byte)(vBlank & 0xFF);
        dtd[7] = (byte)(((height >> 8) & 0x0F) << 4 | ((vBlank >> 8) & 0x0F));

        dtd[8] = (byte)(hfp & 0xFF);
        dtd[9] = (byte)(hsw & 0xFF);
        dtd[10] = (byte)(((vfp & 0x0F) << 4) | (vsw & 0x0F));
        dtd[11] = (byte)((((hfp >> 8) & 0x03) << 6) | (((hsw >> 8) & 0x03) << 4) | (((vfp >> 4) & 0x03) << 2) | ((vsw >> 4) & 0x03));

        int hSizeMm = 344;
        int vSizeMm = 215;
        dtd[12] = (byte)(hSizeMm & 0xFF);
        dtd[13] = (byte)(vSizeMm & 0xFF);
        dtd[14] = (byte)(((hSizeMm >> 8) & 0x0F) << 4 | ((vSizeMm >> 8) & 0x0F));

        dtd[15] = 0;
        dtd[16] = 0;
        byte flags = 0x18;
        if (vpos) flags |= 0x04;
        if (hpos) flags |= 0x02;
        dtd[17] = flags;
        return dtd;
    }

    public static byte[] BuildCta861Block(IReadOnlyList<byte[]> dtds)
    {
        var block = new byte[128];
        block[0] = 0x02; // Tag: CTA-861
        block[1] = 0x03; // Revision 3
        block[2] = 0x04; // DTD offset
        block[3] = 0x00; // Flags
        int offset = 4;
        foreach (byte[] dtd in dtds)
        {
            if (offset + 18 > 127)
                break;
            Buffer.BlockCopy(dtd, 0, block, offset, 18);
            offset += 18;
        }
        block[127] = BlockChecksum(block, 0);
        return block;
    }

    private static void CollectDisplayId(byte[] edid, List<byte[]> timings, List<byte[]> others)
    {
        int extensions = Math.Min(edid[126], (edid.Length / 128) - 1);
        for (int extension = 1; extension <= extensions; extension++)
        {
            int origin = extension * 128;
            if (origin + 128 > edid.Length || edid[origin] != 0x70)
                continue;

            int length = edid[origin + 2];
            int offset = origin + 5;
            int end = Math.Min(offset + length, origin + 127);
            while (offset + 3 <= end)
            {
                int payload = edid[offset + 2];
                if (edid[offset] == 0 && payload == 0)
                    break;
                if (offset + 3 + payload > end)
                    break;

                if (edid[offset] == 0x22)
                {
                    int count = payload / 20;
                    for (int i = 0; i < count; i++)
                    {
                        var descriptor = new byte[20];
                        Buffer.BlockCopy(edid, offset + 3 + (i * 20), descriptor, 0, 20);
                        if ((descriptor[3] & 0x80) != 0 && timings.All(existing => !existing.SequenceEqual(descriptor)))
                            timings.Add(descriptor);
                    }
                }
                else
                {
                    var raw = new byte[payload + 3];
                    Buffer.BlockCopy(edid, offset, raw, 0, raw.Length);
                    if (others.All(existing => !existing.SequenceEqual(raw)))
                        others.Add(raw);
                }

                offset += payload + 3;
            }
        }
    }

    private static byte[] TypeViiBlock(IReadOnlyList<byte[]> descriptors)
    {
        if (descriptors.Count < 1 || descriptors.Count > 5)
            throw new InvalidOperationException("The first DisplayID block can hold 1 to 5 Type VII timings.");

        var block = new byte[3 + (20 * descriptors.Count)];
        block[0] = 0x22;
        block[1] = 0x00;
        block[2] = (byte)(20 * descriptors.Count);
        int offset = 3;
        foreach (byte[] descriptor in descriptors)
        {
            Buffer.BlockCopy(descriptor, 0, block, offset, 20);
            offset += 20;
        }
        return block;
    }

    private static byte[] PatchNvidiaAdaptiveSyncRange(byte[] block)
    {
        if (block.Length < 9 || block[0] != 0x2B || block[2] < 6)
            return block;

        // NVIDIA needs the panel's full 48–240 Hz range advertised for the Windows DRR option.
        byte[] patched = (byte[])block.Clone();
        patched[5] = 48;
        patched[6] = 240;
        patched[7] &= 0xFC;
        return patched;
    }

    private static byte[] FinishSection(List<byte[]> blocks, byte productType, int extensionCount)
    {
        int length = blocks.Sum(block => block.Length);
        if (length > 121)
            throw new InvalidOperationException("DisplayID section is " + length + " bytes.");

        var section = new byte[128];
        section[0] = 0x70;
        section[1] = 0x20;
        section[2] = 121; // VESA DisplayID v2.0 in EDID extension block must have section length 121 (0x79)
        section[3] = productType;
        section[4] = (byte)extensionCount;
        int offset = 5;
        foreach (byte[] block in blocks)
        {
            Buffer.BlockCopy(block, 0, section, offset, block.Length);
            offset += block.Length;
        }

        // Remaining bytes from offset to 125 are 0x00 padding (default in new byte[128])
        // DisplayID checksum is at byte 126 (sum of bytes 1..126 must be 0 mod 256)
        int sum = 0;
        for (int i = 1; i < 126; i++)
            sum += section[i];
        section[126] = (byte)((256 - (sum & 0xFF)) & 0xFF);
        section[127] = BlockChecksum(section, 0);
        return section;
    }

    private static bool EdidChecksumValid(byte[] block)
    {
        int sum = 0;
        for (int i = 0; i < 128; i++)
            sum += block[i];
        return (sum & 0xFF) == 0;
    }

    private static bool DisplayIdChecksumValid(byte[] block)
    {
        if (block.Length < 128 || block[0] != 0x70)
            return false;
        int checksumAt = block[2] == 121 ? 126 : block[2] + 5;
        if (checksumAt > 126)
            return false;
        int sum = 0;
        for (int i = 1; i <= checksumAt; i++)
            sum += block[i];
        return (sum & 0xFF) == 0;
    }

    public static byte[] BuildExtension(IReadOnlyList<byte[]> descriptors, int followingSections = 0)
    {
        if (descriptors.Count < 1 || descriptors.Count > 5)
            throw new ArgumentException("A DisplayID extension can hold 1 to 5 Type VII timings.");

        var block = new byte[128];
        block[0] = 0x70;
        block[1] = 0x20;
        block[2] = 121; // VESA DisplayID v2.0 in EDID extension block must have section length 121 (0x79)
        block[3] = 0x00;
        block[4] = (byte)followingSections;
        block[5] = 0x22;
        block[6] = 0x00;
        block[7] = (byte)(20 * descriptors.Count);
        int offset = 8;
        foreach (byte[] descriptor in descriptors)
        {
            if (descriptor.Length != 20)
                throw new ArgumentException("Type VII descriptor must be 20 bytes.");
            Buffer.BlockCopy(descriptor, 0, block, offset, 20);
            offset += 20;
        }

        int sum = 0;
        for (int i = 1; i < 126; i++)
            sum += block[i];
        block[126] = (byte)((256 - (sum & 0xFF)) & 0xFF);
        block[127] = BlockChecksum(block, 0);
        return block;
    }

    public static byte BlockChecksum(byte[] data, int offset)
    {
        int sum = 0;
        for (int i = 0; i < 127; i++)
            sum += data[offset + i];
        return (byte)((256 - (sum & 0xFF)) & 0xFF);
    }

    private static PanelEdid Fail(string identity, List<string> report, string error)
    {
        report.Add("  " + error);
        return new PanelEdid { Identity = identity, Error = error, Report = report };
    }

    private static string? ReadDescriptorString(byte[] edid, byte tag)
    {
        for (int offset = 54; offset <= 108; offset += 18)
        {
            if (edid[offset] != 0 || edid[offset + 1] != 0 || edid[offset + 3] != tag)
                continue;
            return System.Text.Encoding.ASCII.GetString(edid, offset + 5, 13).Trim('\0', '\n', '\r', ' ');
        }
        return null;
    }

    private static string Describe(byte[] d)
    {
        Decode(d, out int clock, out int hAct, out int hBl, out int hFp, out int hSw, out bool hPos,
            out int vAct, out int vBl, out int vFp, out int vSw, out bool vPos, out byte options);
        int hTot = hAct + hBl;
        int vTot = vAct + vBl;
        double hz = hTot == 0 || vTot == 0 ? 0 : (clock * 1000.0) / (hTot * (double)vTot);
        string preferred = (options & 0x80) != 0 ? ", preferred" : "";
        return clock + " kHz, " + hAct + "x" + vAct
            + ", horizontal " + hFp + "+" + hSw + "+" + (hBl - hFp - hSw)
            + (hPos ? " +" : " -")
            + ", vertical " + vFp + "+" + vSw + "+" + (vBl - vFp - vSw)
            + (vPos ? " +" : " -")
            + ", total " + hTot + "x" + vTot
            + ", " + hz.ToString("0.000") + " Hz" + preferred;
    }

    private static void Decode(byte[] x, out int clock, out int hAct, out int hBl, out int hFp, out int hSw, out bool hPos,
        out int vAct, out int vBl, out int vFp, out int vSw, out bool vPos, out byte options)
    {
        clock = 1 + x[0] + (x[1] << 8) + (x[2] << 16);
        options = x[3];
        hAct = 1 + x[4] + (x[5] << 8);
        hBl = 1 + x[6] + (x[7] << 8);
        hFp = 1 + x[8] + ((x[9] & 0x7F) << 8);
        hSw = 1 + x[10] + (x[11] << 8);
        hPos = (x[9] & 0x80) != 0;
        vAct = 1 + x[12] + (x[13] << 8);
        vBl = 1 + x[14] + (x[15] << 8);
        vFp = 1 + x[16] + ((x[17] & 0x7F) << 8);
        vSw = 1 + x[18] + (x[19] << 8);
        vPos = (x[17] & 0x80) != 0;
    }

    private static void WriteClock(byte[] d, int khz)
    {
        int stored = khz - 1;
        d[0] = (byte)stored;
        d[1] = (byte)(stored >> 8);
        d[2] = (byte)(stored >> 16);
    }

    private static void Write16(byte[] d, int offset, int value)
    {
        int stored = value - 1;
        d[offset] = (byte)stored;
        d[offset + 1] = (byte)(stored >> 8);
    }

    private static void Write15(byte[] d, int offset, int value, bool positive)
    {
        int stored = value - 1;
        d[offset] = (byte)stored;
        d[offset + 1] = (byte)((stored >> 8) & 0x7F);
        if (positive)
            d[offset + 1] |= 0x80;
    }
}

internal static class Native
{
    public const int EnumCurrentSettings = -1;
    public const uint QdcOnlyActivePaths = 2;
    public const int ModeInfoTypeTarget = 2;
    public const int DeviceInfoGetSourceName = 1;
    public const int DeviceInfoGetTargetName = 2;
    public const uint CmLocateDevnodePhantom = 1;
    public const uint SdcApply = 0x00000080;
    public const uint SdcUseSuppliedDisplayConfig = 0x00000020;
    public const uint SdcAllowChanges = 0x00000400;
    public const uint SdcSaveToDatabase = 0x00000200;
    public const uint SdcVirtualRefreshRateAware = 0x00020000;
    public const uint DisplayConfigPathBoostRefreshRate = 0x00000010;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct DisplayDevice
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceKey;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public short dmSpecVersion;
        public short dmDriverVersion;
        public short dmSize;
        public short dmDriverExtra;
        public int dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public int dmDisplayOrientation;
        public int dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel;
        public int dmPelsWidth;
        public int dmPelsHeight;
        public int dmDisplayFlags;
        public int dmDisplayFrequency;
        public int dmICMMethod;
        public int dmICMIntent;
        public int dmMediaType;
        public int dmDitherType;
        public int dmReserved1;
        public int dmReserved2;
        public int dmPanningWidth;
        public int dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool EnumDisplayDevices(string? lpDevice, uint iDevNum, ref DisplayDevice lpDisplayDevice, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool EnumDisplaySettings(string? deviceName, int modeNum, ref DevMode devMode);

    [DllImport("user32.dll", EntryPoint = "ChangeDisplaySettingsExW", CharSet = CharSet.Unicode)]
    public static extern int ChangeDisplaySettingsEx(string? deviceName, ref DevMode devMode, nint hwnd, int flags, nint param);

    [DllImport("kernel32.dll", EntryPoint = "LoadLibraryW", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern nint LoadLibrary(string path);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool FreeLibrary(nint module);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    public static extern nint GetProcAddress(nint module, string name);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    public static extern uint CM_Locate_DevNodeW(out uint pdnDevInst, string pDeviceID, uint ulFlags);

    [DllImport("cfgmgr32.dll")]
    public static extern uint CM_Get_Parent(out uint pdnDevInst, uint dnDevInst, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    public static extern uint CM_Get_Device_IDW(uint dnDevInst, [Out] char[] buffer, uint bufferLen, uint ulFlags);

    [StructLayout(LayoutKind.Sequential)]
    public struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Rational
    {
        public uint Numerator;
        public uint Denominator;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PathSource
    {
        public Luid adapterId;
        public uint id;
        public uint modeInfoIdx;
        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PathTarget
    {
        public Luid adapterId;
        public uint id;
        public uint modeInfoIdx;
        public uint outputTechnology;
        public uint rotation;
        public uint scaling;
        public Rational refreshRate;
        public uint scanLineOrdering;
        public int targetAvailable;
        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PathInfo
    {
        public PathSource Source;
        public PathTarget Target;
        public uint flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Region
    {
        public uint cx;
        public uint cy;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct VideoSignal
    {
        public ulong pixelRate;
        public Rational hSyncFreq;
        public Rational vSyncFreq;
        public Region activeSize;
        public Region totalSize;
        public uint videoStandard;
        public uint scanLineOrdering;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct TargetMode
    {
        public VideoSignal video;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SourceMode
    {
        public uint width;
        public uint height;
        public uint pixelFormat;
        public int x;
        public int y;
    }

    [StructLayout(LayoutKind.Explicit)]
    public struct ModeUnion
    {
        [FieldOffset(0)]
        public TargetMode targetMode;
        [FieldOffset(0)]
        public SourceMode sourceMode;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ModeInfo
    {
        public int infoType;
        public uint id;
        public Luid adapterId;
        public ModeUnion mode;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DeviceInfoHeader
    {
        public int type;
        public int size;
        public Luid adapterId;
        public uint id;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct SourceDeviceName
    {
        public DeviceInfoHeader header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string viewGdiDeviceName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct TargetDeviceName
    {
        public DeviceInfoHeader header;
        public uint flags;
        public uint outputTechnology;
        public ushort edidManufactureId;
        public ushort edidProductCodeId;
        public uint connectorInstance;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string monitorFriendlyDeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string monitorDevicePath;
    }

    [DllImport("user32.dll")]
    public static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

    [DllImport("user32.dll")]
    public static extern int QueryDisplayConfig(
        uint flags,
        ref uint numPathArrayElements,
        [Out] PathInfo[] pathArray,
        ref uint numModeInfoArrayElements,
        [Out] ModeInfo[] modeInfoArray,
        IntPtr currentTopologyId);

    [DllImport("user32.dll")]
    public static extern int SetDisplayConfig(
        uint numPathArrayElements,
        [In] PathInfo[] pathArray,
        uint numModeInfoArrayElements,
        [In] ModeInfo[] modeInfoArray,
        uint flags);

    [DllImport("user32.dll")]
    public static extern int DisplayConfigGetDeviceInfo(ref SourceDeviceName requestPacket);

    [DllImport("user32.dll")]
    public static extern int DisplayConfigGetDeviceInfo(ref TargetDeviceName requestPacket);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct MonitorDataStoreDeviceInfo
    {
        public DeviceInfoHeader header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 458)]
        public string monitorId;
        public ulong certificationFlags;
    }

    [DllImport("user32.dll")]
    public static extern int DisplayConfigGetDeviceInfo(ref MonitorDataStoreDeviceInfo requestPacket);
}
