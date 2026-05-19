using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using DeviceProgramming.Dfu;
using DeviceProgramming.FileFormat;
using DeviceProgramming.Memory;
using LibUsbDotNet;
using LibUsbDotNet.Info;
using LibUsbDotNet.Main;

namespace MissionPlanner.Utilities
{
    public class DFU
    {
        private static readonly Regex UsbIdRegex = new Regex
            (@"^(?<vid>[a-fA-F0-9]{1,4}):(?<pid>[a-fA-F0-9]{1,4})$", RegexOptions.Compiled);

        private static readonly Regex VersionRegex = new Regex
            (@"^(?<major>[0-9]{1,2})\.(?<minor>[0-9]{1,2})$", RegexOptions.Compiled);

        public static Action<int, string> Progress { get; set; } = (i, s) => { };
        public static string LastError { get; private set; } = "";

        static EventHandler<ProgressChangedEventArgs> printDownloadProgress = (obj, e) =>
        {
            Progress(e.ProgressPercentage, "Download progress");
            Console.WriteLine("Download progress: {0}%", e.ProgressPercentage);
        };
        static EventHandler<ErrorEventArgs> printDevError = (obj, e) =>
        {
            Progress(-1,
                String.Format("The DFU device reported the following error: {0}", e.GetException().Message));
            Console.Error.WriteLine("The DFU device reported the following error: {0}", e.GetException().Message);
        };

        public static bool Flash(string filePath, int BinMemOffset = 0, int vid = 0x0483, int pid = 0xDF11)
        {
            LastError = "";
            // version is optional, FF means forced update
            int vmajor = 0xFF, vminor = 0xFF;

            var fileExt = Path.GetExtension(filePath);
            var isDfuFile = Dfu.IsExtensionSupported(fileExt);

            LibUsbDfu.Device device = null;
            try
            {
                Version fileVer = new Version(vmajor, vminor);
                Dfu.FileContent dfuFileData = null;
                RawMemory memory = null;

                // find the matching file parser by extension
                if (isDfuFile)
                {
                    Progress(0, "Parsing DFU image...");
                    dfuFileData = Dfu.ParseFile(filePath);
                    Console.WriteLine("DFU image parsed successfully.");

                    // DFU file specifies VID, PID and version, so override any arguments
                    vid = dfuFileData.DeviceInfo.VendorId;
                    pid = dfuFileData.DeviceInfo.ProductId;
                    fileVer = dfuFileData.DeviceInfo.ProductVersion;
                }
                else if (IntelHex.IsExtensionSupported(fileExt))
                {
                    Progress(0, "Parsing Intel HEX image...");
                    memory = IntelHex.ParseFile(filePath);
                    Console.WriteLine("Intel HEX image parsed successfully.");
                }
                else if (SRecord.IsExtensionSupported(fileExt))
                {
                    Progress(0, "Parsing SRecord image...");
                    memory = SRecord.ParseFile(filePath);
                    Console.WriteLine("SRecord image parsed successfully.");
                }
                else if (BinMemOffset > 0)
                {
                    Progress(0, "Loading raw firmware image...");
                    memory = new RawMemory();
                    memory.TryAddSegment(new Segment((ulong)BinMemOffset, File.ReadAllBytes(filePath)));
                }
                else
                {
                    throw new ArgumentException("Image file format not recognized.");
                }

                if (!ReferenceEquals(memory, null) && IsStm32DfuDevice(vid, pid))
                {
                    var bundledResult = TryFlashWithBundledStm32Programmer(filePath, BinMemOffset);
                    if (bundledResult.HasValue)
                        return bundledResult.Value;
                }

                // find the DFU device
                if (vid == 0 && pid == 0)
                {
                    var registry = UsbDevice.AllDevices.FirstOrDefault();
                    if (registry == null)
                        throw new InvalidOperationException("No DFU device found. Put the board in DFU mode and reconnect USB.");

                    LibUsbDfu.Device.TryOpen(registry, out device);
                    if (device == null)
                        throw new InvalidOperationException("Unable to open DFU device.");

                    vid = device.Info.VendorId;
                    pid = device.Info.ProductId;
                }
                else
                {
                    Progress(0, String.Format("Looking for STM32 DFU device {0:X4}:{1:X4}...", vid, pid));
                    device = OpenFirstDfuDevice(vid, pid, TimeSpan.FromSeconds(15));
                }

                device.DeviceError += printDevError;

                if (isDfuFile)
                {
                    // verify protocol version
                    var descriptorVersion = device.DfuDescriptor.DfuVersion;
                    if (dfuFileData.DeviceInfo.DfuVersion != descriptorVersion)
                    {
                        throw new InvalidOperationException(String.Format("DFU file version {0} doesn't match device DFU version {1}",
                            dfuFileData.DeviceInfo.DfuVersion,
                            descriptorVersion));
                    }
                }

                // if the device is in normal application mode, reconfigure it
                if (device.InAppMode())
                {
                    bool skipUpdate = fileVer <= device.Info.ProductVersion;

                    // skip update when it's deemed unnecessary
                    if (skipUpdate)
                    {
                        Console.WriteLine("The device is already up-to-date (version {0}), skipping update (version {1}).",
                            device.Info.ProductVersion,
                            fileVer);
                        Progress(100, "The device is already up-to-date.");
                        return true;
                    }

                    Console.WriteLine("Device found in application mode, reconfiguring device to DFU mode...");
                    Progress(0, "Switching device to DFU mode...");
                    device.Reconfigure();

                    // in case the device detached, we must find the DFU mode device
                    if (!device.IsOpen())
                    {
                        // clean up old device first
                        device.DeviceError -= printDevError;
                        device.Dispose();
                        device = null;

                        Progress(0, "Waiting for device to re-enumerate in DFU mode...");
                        device = OpenFirstDfuDevice(vid, pid, TimeSpan.FromSeconds(15));
                        device.DeviceError += printDevError;
                    }
                }
                else
                {
                    Console.WriteLine("Device found in DFU mode.");
                    Progress(0, "Device found in DFU mode.");
                }

                // perform upgrade
                device.DownloadProgressChanged += printDownloadProgress;
                Progress(0, "Uploading firmware via DFU...");
                if (!ReferenceEquals(memory, null) && IsStm32DfuDevice(vid, pid))
                {
                    DownloadDfuSeMemory(device, memory);
                }
                else if (!DownloadFirmwareWithTimeout(device, isDfuFile, dfuFileData, memory, TimeSpan.FromMinutes(4)))
                {
                    device.DownloadProgressChanged -= printDownloadProgress;
                    device = null;
                    return false;
                }

                device.DownloadProgressChanged -= printDownloadProgress;

                Console.WriteLine("Download successful, manifesting update...");
                Progress(100, "Download successful, manifesting update...");
                if (!ManifestWithTimeout(device, TimeSpan.FromSeconds(20)))
                {
                    Progress(100, "Download complete. Replug the board if it does not reboot automatically.");
                    device = null;
                    return true;
                }

                // if the device detached, clean up
                if (!device.IsOpen())
                {
                    device.DeviceError -= printDevError;
                    device.Dispose();
                    device = null;
                }

                // TODO find device again to verify new version
                Console.WriteLine("The device has been successfully upgraded.");
                Progress(100, "The device has been successfully upgraded.");
                return true;
            }
            catch (Exception e)
            {
                Console.Error.WriteLine("Device Firmware Upgrade failed with exception: {0}.", e.ToString());
                //Environment.Exit(-1);
                LastError = e.ToString();
                Progress(-1, String.Format("Device Firmware Upgrade failed with exception: {0}.", LastError));
                return false;
            }
            finally
            {
                if (device != null)
                {
                    device.Dispose();
                }
            }
        }

        private static bool IsStm32DfuDevice(int vid, int pid)
        {
            return vid == 0x0483 && pid == 0xDF11;
        }

        private static string GetBundledStm32ProgrammerCli()
        {
            var cliPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Tools", "STM32CubeProgrammer", "bin",
                "STM32_Programmer_CLI.exe");
            return File.Exists(cliPath) ? cliPath : null;
        }

        private static bool? TryFlashWithBundledStm32Programmer(string filePath, int binMemOffset)
        {
            var cliPath = GetBundledStm32ProgrammerCli();
            if (String.IsNullOrEmpty(cliPath))
            {
                Progress(0, "Bundled STM32CubeProgrammer CLI was not found. Falling back to internal DFU.");
                return null;
            }

            var cliDir = Path.GetDirectoryName(cliPath);
            var arguments = binMemOffset > 0
                ? String.Format("-c port=USB1 -w \"{0}\" 0x{1:X8} -v", filePath, binMemOffset)
                : String.Format("-c port=USB1 -w \"{0}\" -v", filePath);

            Progress(0, "Uploading firmware with bundled STM32CubeProgrammer...");

            var startInfo = new ProcessStartInfo
            {
                FileName = cliPath,
                Arguments = arguments,
                WorkingDirectory = cliDir,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            var path = startInfo.EnvironmentVariables["PATH"];
            startInfo.EnvironmentVariables["PATH"] = cliDir + Path.PathSeparator + path;

            var output = new StringBuilder();
            var outputLock = new object();
            var lastLine = "";

            using (var process = new Process { StartInfo = startInfo })
            {
                DataReceivedEventHandler outputHandler = (sender, args) =>
                {
                    if (String.IsNullOrWhiteSpace(args.Data))
                        return;

                    var line = args.Data.Trim();
                    lock (outputLock)
                    {
                        lastLine = line;
                        output.AppendLine(line);
                    }

                    Console.WriteLine(line);
                    var percent = ParseProgressPercent(line);
                    if (percent.HasValue)
                        Progress(percent.Value, String.Format("STM32CubeProgrammer upload {0}%", percent.Value));
                    else
                        Progress(0, line);
                };

                process.OutputDataReceived += outputHandler;
                process.ErrorDataReceived += outputHandler;

                try
                {
                    process.Start();
                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();
                }
                catch (Exception ex)
                {
                    LastError = "Unable to start bundled STM32CubeProgrammer CLI: " + ex;
                    Progress(-1, LastError);
                    return false;
                }

                if (!process.WaitForExit((int) TimeSpan.FromMinutes(8).TotalMilliseconds))
                {
                    try
                    {
                        process.Kill();
                    }
                    catch
                    {
                    }

                    lock (outputLock)
                    {
                        LastError = "Bundled STM32CubeProgrammer timed out while uploading firmware." +
                                    Environment.NewLine + Environment.NewLine + output;
                    }

                    Progress(-1, "Bundled STM32CubeProgrammer timed out while uploading firmware.");
                    return false;
                }

                process.WaitForExit();

                if (process.ExitCode == 0)
                {
                    Progress(100, "Bundled STM32CubeProgrammer upload verified. Replug the board if it does not reboot automatically.");
                    return true;
                }

                lock (outputLock)
                {
                    LastError = String.Format(
                        "Bundled STM32CubeProgrammer failed with exit code {0}.{1}{1}Last line: {2}{1}{1}{3}",
                        process.ExitCode,
                        Environment.NewLine,
                        lastLine,
                        output);
                }

                Progress(-1, LastError);
                return false;
            }
        }

        private static int? ParseProgressPercent(string line)
        {
            var match = Regex.Match(line, @"(?<percent>\d{1,3})\s*%");
            if (!match.Success)
                return null;

            int percent;
            if (!int.TryParse(match.Groups["percent"].Value, out percent))
                return null;

            if (percent < 0 || percent > 100)
                return null;

            return percent;
        }

        private class DfuSeLayout
        {
            public byte AltSetting { get; set; }
            public string Name { get; set; }
            public ulong StartAddress { get; set; }
            public List<DfuSeBlock> Blocks { get; } = new List<DfuSeBlock>();
            public ulong EndAddress => Blocks.Count == 0 ? StartAddress : Blocks[Blocks.Count - 1].EndAddress;
        }

        private class DfuSeBlock
        {
            public ulong StartAddress { get; set; }
            public ulong Size { get; set; }
            public Permissions Permissions { get; set; }
            public ulong EndAddress => StartAddress + Size - 1;
        }

        private class DfuSeWritePlan
        {
            public DfuSeLayout Layout { get; set; }
            public Segment Segment { get; set; }
        }

        private static void DownloadDfuSeMemory(LibUsbDfu.Device device, RawMemory memory)
        {
            var layouts = GetDfuSeLayouts(device);
            var plans = memory.Segments.Select(segment => new DfuSeWritePlan
                {
                    Layout = FindDfuSeLayout(layouts, segment),
                    Segment = segment
                })
                .ToList();

            var eraseBlocks = plans.SelectMany(plan => GetOverlappingBlocks(plan.Layout, plan.Segment))
                .GroupBy(block => block.StartAddress)
                .Select(group => group.First())
                .OrderBy(block => block.StartAddress)
                .ToList();

            var totalDataBytes = plans.Sum(plan => plan.Segment.Length);
            var eraseCount = eraseBlocks.Count;
            var erasedCount = 0;
            var writtenBytes = 0;

            Progress(0, "Preparing STM32 DfuSe upload...");
            device.ResetToIdle();

            foreach (var planGroup in plans.GroupBy(plan => plan.Layout))
            {
                SetDfuSeAlternateSetting(device, planGroup.Key.AltSetting);

                foreach (var block in planGroup.SelectMany(plan => GetOverlappingBlocks(plan.Layout, plan.Segment))
                             .GroupBy(block => block.StartAddress)
                             .Select(group => group.First())
                             .OrderBy(block => block.StartAddress))
                {
                    if ((block.Permissions & Permissions.Eraseable) == 0)
                        continue;

                    erasedCount++;
                    var eraseProgress = eraseCount == 0 ? 0 : Math.Min(20, erasedCount * 20 / eraseCount);
                    Progress(eraseProgress,
                        String.Format("Erasing flash 0x{0:X8} ({1}/{2})...", block.StartAddress, erasedCount, eraseCount));
                    DfuSeErase(device, (uint)block.StartAddress);
                }

                foreach (var plan in planGroup.OrderBy(plan => plan.Segment.StartAddress))
                {
                    var segment = plan.Segment;

                    if (GetOverlappingBlocks(plan.Layout, segment).Any(block => (block.Permissions & Permissions.Writeable) == 0))
                        throw new InvalidOperationException(
                            String.Format("Cannot write readonly flash area 0x{0:X8}-0x{1:X8}.",
                                segment.StartAddress, segment.EndAddress));

                    Progress(20, String.Format("Setting write address 0x{0:X8}...", segment.StartAddress));
                    DfuSeSetAddress(device, (uint)segment.StartAddress);

                    ushort blockNumber = 2;
                    var offset = 0;
                    var transferSize = GetDfuTransferSize(device);

                    while (offset < segment.Length)
                    {
                        var chunkLength = Math.Min(transferSize, segment.Length - offset);
                        device.Dnload(blockNumber, segment.Data, offset, chunkLength);
                        WaitForDfuState(device, State.DnloadIdle,
                            String.Format("Writing flash 0x{0:X8}", segment.StartAddress + (ulong)offset),
                            TimeSpan.FromSeconds(20));

                        offset += chunkLength;
                        writtenBytes += chunkLength;

                        var writeProgress = totalDataBytes == 0 ? 100 : 20 + writtenBytes * 80 / totalDataBytes;
                        Progress(Math.Min(100, writeProgress),
                            String.Format("Writing firmware via DFU... {0}/{1} bytes", writtenBytes, totalDataBytes));

                        blockNumber++;
                        if (blockNumber != 0)
                            continue;

                        device.Abort();
                        VerifyDfuState(device.GetStatus(), State.Idle, "DFU block counter reset");
                        DfuSeSetAddress(device, (uint)(segment.StartAddress + (ulong)offset));
                        blockNumber = 2;
                    }

                    device.Abort();
                    VerifyDfuState(device.GetStatus(), State.Idle, "DFU write complete");
                }
            }

            Progress(100, "DFU firmware upload complete.");
        }

        private static List<DfuSeLayout> GetDfuSeLayouts(LibUsbDfu.Device device)
        {
            var configInfo = (UsbConfigInfo)device.GetPropertyOrFieldPrivate("ConfigInfo");
            var layouts = new List<DfuSeLayout>();

            for (var i = 0; i < configInfo.InterfaceInfoList.Count; i++)
            {
                var layout = TryParseDfuSeLayout((byte)i, configInfo.InterfaceInfoList[i].InterfaceString);
                if (layout != null)
                    layouts.Add(layout);
            }

            if (layouts.Count == 0)
                throw new InvalidOperationException("No STM32 DfuSe memory layout was found on this DFU device.");

            return layouts;
        }

        private static int GetDfuTransferSize(LibUsbDfu.Device device)
        {
            var transferSize = device.DfuDescriptor.TransferSize;
            if (transferSize <= 0)
                transferSize = 2048;

            return Math.Max(256, transferSize);
        }

        private static DfuSeLayout TryParseDfuSeLayout(byte altSetting, string layoutText)
        {
            if (String.IsNullOrWhiteSpace(layoutText))
                return null;

            layoutText = layoutText.Replace("\0", "").Trim();
            var match = Regex.Match(layoutText, @"^@(?<name>[^/]+)\s*/0x(?<address>[A-Fa-f0-9]{1,8})/(?<blocks>.+)$");
            if (!match.Success)
                return null;

            var layout = new DfuSeLayout
            {
                AltSetting = altSetting,
                Name = match.Groups["name"].Value.Trim(),
                StartAddress = Convert.ToUInt32(match.Groups["address"].Value, 16)
            };

            var address = layout.StartAddress;
            foreach (Match blockMatch in Regex.Matches(match.Groups["blocks"].Value,
                         @"(?<count>\d+)\*(?<size>\d+)\s*(?<unit>[KkMm ])(?<perm>[a-gA-G])"))
            {
                var count = int.Parse(blockMatch.Groups["count"].Value);
                var size = ulong.Parse(blockMatch.Groups["size"].Value);
                switch (blockMatch.Groups["unit"].Value[0])
                {
                    case 'K':
                    case 'k':
                        size <<= 10;
                        break;
                    case 'M':
                    case 'm':
                        size <<= 20;
                        break;
                }

                var permissions = (Permissions)(blockMatch.Groups["perm"].Value[0] & 7);
                for (var i = 0; i < count; i++)
                {
                    layout.Blocks.Add(new DfuSeBlock
                    {
                        StartAddress = address,
                        Size = size,
                        Permissions = permissions
                    });
                    address += size;
                }
            }

            if (layout.Blocks.Count == 0)
                throw new InvalidOperationException("Invalid STM32 DfuSe memory layout: " + layoutText);

            return layout;
        }

        private static DfuSeLayout FindDfuSeLayout(IEnumerable<DfuSeLayout> layouts, Segment segment)
        {
            var layout = layouts.FirstOrDefault(candidate =>
                segment.StartAddress >= candidate.StartAddress && segment.EndAddress <= candidate.EndAddress);

            if (layout == null)
                throw new ArgumentOutOfRangeException("segment",
                    String.Format("Firmware segment 0x{0:X8}-0x{1:X8} is outside DFU memory layout.",
                        segment.StartAddress, segment.EndAddress));

            return layout;
        }

        private static IEnumerable<DfuSeBlock> GetOverlappingBlocks(DfuSeLayout layout, Segment segment)
        {
            return layout.Blocks.Where(block =>
                block.StartAddress <= segment.EndAddress && block.EndAddress >= segment.StartAddress);
        }

        private static void SetDfuSeAlternateSetting(LibUsbDfu.Device device, byte altSetting)
        {
            var property = device.GetType().GetProperty("AlternateSetting",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            if (property == null)
                throw new InvalidOperationException("Unable to access DFU alternate setting.");

            property.SetValue(device, altSetting, null);
            Progress(-1, String.Format("Selected DFU memory alternate setting {0}.", altSetting));
        }

        private static void DfuSeSetAddress(LibUsbDfu.Device device, uint address)
        {
            device.Dnload(0, new byte[]
            {
                0x21,
                (byte)address,
                (byte)(address >> 8),
                (byte)(address >> 16),
                (byte)(address >> 24)
            });
            WaitForDfuState(device, State.DnloadIdle, String.Format("Setting address 0x{0:X8}", address),
                TimeSpan.FromSeconds(10));
        }

        private static void DfuSeErase(LibUsbDfu.Device device, uint address)
        {
            device.Dnload(0, new byte[]
            {
                0x41,
                (byte)address,
                (byte)(address >> 8),
                (byte)(address >> 16),
                (byte)(address >> 24)
            });
            WaitForDfuState(device, State.DnloadIdle, String.Format("Erasing flash 0x{0:X8}", address),
                TimeSpan.FromSeconds(60));
        }

        private static Status WaitForDfuState(LibUsbDfu.Device device, State expectedState, string operation,
            TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow.Add(timeout);
            var lastStatusUpdate = DateTime.MinValue;
            var status = device.GetStatus();

            while (status.State == State.DnloadBusy || status.State == State.DnloadSync)
            {
                if (DateTime.UtcNow > deadline)
                    throw new TimeoutException(operation + " timed out.");

                if ((DateTime.UtcNow - lastStatusUpdate).TotalSeconds >= 1)
                {
                    Progress(-1, operation + "...");
                    lastStatusUpdate = DateTime.UtcNow;
                }

                Thread.Sleep(Math.Max(10, Math.Min(status.PollTimeout, 1000)));
                status = device.GetStatus();
            }

            VerifyDfuState(status, expectedState, operation);
            return status;
        }

        private static void VerifyDfuState(Status status, State expectedState, string operation)
        {
            if (status.State == expectedState)
                return;

            if (status.State == State.Error)
                throw new InvalidOperationException(
                    String.Format("{0} failed: DFU error {1}.", operation, status.Error));

            throw new InvalidOperationException(
                String.Format("{0} failed: expected DFU state {1}, got {2}.", operation, expectedState, status.State));
        }

        private static bool DownloadFirmwareWithTimeout(LibUsbDfu.Device device, bool isDfuFile, Dfu.FileContent dfuFileData,
            RawMemory memory, TimeSpan timeout)
        {
            Exception downloadException = null;
            var completed = new ManualResetEventSlim(false);
            var start = DateTime.UtcNow;
            var deadline = start.Add(timeout);
            var disposeAfterTimeout = false;

            var thread = new Thread(() =>
            {
                try
                {
                    if (isDfuFile)
                    {
                        device.DownloadFirmware(dfuFileData);
                    }
                    else
                    {
                        device.DownloadFirmware(memory);
                    }
                }
                catch (Exception ex)
                {
                    downloadException = ex;
                }
                finally
                {
                    completed.Set();
                    if (disposeAfterTimeout)
                    {
                        try
                        {
                            device.Dispose();
                        }
                        catch
                        {
                        }
                    }
                }
            });

            thread.IsBackground = true;
            thread.Start();

            while (!completed.Wait(TimeSpan.FromSeconds(1)))
            {
                var elapsed = DateTime.UtcNow - start;
                Progress(-1, String.Format("Uploading firmware via DFU... {0:0}s elapsed", elapsed.TotalSeconds));

                if (DateTime.UtcNow < deadline)
                    continue;

                disposeAfterTimeout = true;
                try
                {
                    device.Dispose();
                }
                catch
                {
                }

                Progress(-1, "DFU upload timed out. Replug the board in DFU mode and try again.");
                return false;
            }

            if (downloadException != null)
                throw downloadException;

            return true;
        }

        private static LibUsbDfu.Device OpenFirstDfuDevice(int vid, int pid, TimeSpan timeout)
        {
            Exception lastException = null;
            var deadline = DateTime.UtcNow.Add(timeout);

            do
            {
                var registry = UsbDevice.AllDevices.FirstOrDefault(a => a.Vid == vid && a.Pid == pid);
                if (registry != null)
                {
                    try
                    {
                        var device = LibUsbDfu.Device.OpenFirst(UsbDevice.AllDevices, vid, pid);
                        if (device != null)
                            return device;
                    }
                    catch (Exception ex)
                    {
                        lastException = ex;
                    }
                }

                Thread.Sleep(250);
            } while (DateTime.UtcNow < deadline);

            if (lastException != null)
                throw new InvalidOperationException(
                    String.Format("Unable to open STM32 DFU device {0:X4}:{1:X4}. {2}", vid, pid, lastException.Message),
                    lastException);

            throw new InvalidOperationException(
                String.Format("No STM32 DFU device {0:X4}:{1:X4} found. Hold BOOT, plug in USB, and try again.", vid, pid));
        }

        private static bool ManifestWithTimeout(LibUsbDfu.Device device, TimeSpan timeout)
        {
            Exception manifestException = null;
            var completed = new ManualResetEventSlim(false);
            var disposeAfterTimeout = false;

            var thread = new Thread(() =>
            {
                try
                {
                    device.Manifest();
                }
                catch (Exception ex)
                {
                    manifestException = ex;
                }
                finally
                {
                    completed.Set();
                    if (disposeAfterTimeout)
                    {
                        try
                        {
                            device.Dispose();
                        }
                        catch
                        {
                        }
                    }
                }
            });

            thread.IsBackground = true;
            thread.Start();

            if (!completed.Wait(timeout))
            {
                disposeAfterTimeout = true;
                try
                {
                    device.Dispose();
                }
                catch
                {
                }

                return false;
            }

            if (manifestException != null)
                throw manifestException;

            return true;
        }

        /// <summary>
        /// Returned in flash order, needs int reversal
        /// </summary>
        /// <param name="vid"></param>
        /// <param name="pid"></param>
        /// <returns></returns>
        public static byte[] GetSN(int vid = 0x0483, int pid = 0xDF11)
        {
            var UDID_START = 0x1FF1E800;

            LibUsbDfu.Device device = null;

            // find the DFU device
            if (vid == 0 && pid == 0)
                LibUsbDfu.Device.TryOpen(UsbDevice.AllDevices.First(), out device);
            else
                device = LibUsbDfu.Device.OpenFirst(UsbDevice.AllDevices, vid, pid);

            device.DeviceError += printDevError;
            ((UsbConfigInfo)device.GetPropertyOrFieldPrivate("ConfigInfo")).InterfaceInfoList.ForEach(a => Console.WriteLine(a.InterfaceString));

            device.Abort();
            device.ResetToIdle();
            device.Dnload((ushort)0, new byte[5]
            {
                (byte) 33,
                (byte) UDID_START,
                (byte) (UDID_START >> 8),
                (byte) (UDID_START >> 16),
                (byte) (UDID_START >> 24)
            });
            var status = device.GetStatus();
            for (status = device.GetStatus(); status.State == State.DnloadBusy; status = device.GetStatus())
                Thread.Sleep(status.PollTimeout);
            device.Abort();
            //Address = ((wBlockNum – 2) × wTransferSize) +Address_Pointer, where:
            //– wTransferSize is the length of the requested data buffer.
            var sn = device.Upload(2, (uint)1024);

            device.Close();

            Array.Resize(ref sn, 12);

            return sn;
        }
    }
}
