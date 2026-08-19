using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using log4net;
using MissionPlanner.Utilities;

namespace MissionPlanner.ArduPilot
{
    public class APFirmware
    {
        private static readonly ILog log =
            LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        private const string WwkjWfg100ArduPilotManifestUrl =
            "https://wwkj-fx.github.io/wfg100-firmware-index/ap/manifest.json.gz";
        private const string WwkjWfg120ArduPilotManifestUrl =
            "https://wwkj-fx.github.io/wfg120-firmware-index/ap/manifest.json.gz";
        private const string WwkjArduPilotManifestEnvironmentVariable = "WWKJ_ARDUPILOT_MANIFEST_URL";
        private const string WwkjWfg100Platform = "WFG100";
        private const string WwkjWfg100FirmwareUrl =
            "https://wwkj-fx.github.io/wfg100-firmware-index/firmware/ArduCopter-WFG100-4.6.3.apj";
        private const long WwkjWfg100BoardId = 2047;
        private const string WwkjWfg120Platform = "WFG120";
        private const long WwkjWfg120BoardId = 253;
        private static readonly HashSet<string> AppendedManifestUrls =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        static APFirmware()
        {
            // bg get list
            Task.Run(() => GetList());
        }
        public class FirmwareInfo
        {
            [JsonProperty("board_id", NullValueHandling = NullValueHandling.Ignore)]
            public long BoardId { get; set; }

            [JsonProperty("mav-type")] public string MavType { get; set; }

            [JsonProperty("mav-firmware-version-minor", NullValueHandling = NullValueHandling.Ignore)]
            public long MavFirmwareVersionMinor { get; set; }

            [JsonProperty("format")] public string Format { get; set; }

            [JsonProperty("url")] public Uri Url { get; set; }

            [JsonProperty("mav-firmware-version-type")]
            public string MavFirmwareVersionType { get; set; }

            [JsonProperty("mav-firmware-version-patch", NullValueHandling = NullValueHandling.Ignore)]
            public long MavFirmwareVersionPatch { get; set; }

            [JsonProperty("mav-autopilot")] public string MavAutopilot { get; set; }

            [JsonProperty("vehicletype")] public string VehicleType { get; set; }

            [JsonProperty("USBID", NullValueHandling = NullValueHandling.Ignore)]
            public string[] Usbid { get; set; } = new string[0];

            [JsonProperty("platform")] public string Platform { get; set; }

            [JsonProperty("mav-firmware-version", NullValueHandling = NullValueHandling.Ignore)]
            public Version MavFirmwareVersion { get; set; }

            [JsonProperty("bootloader_str", NullValueHandling = NullValueHandling.Ignore)]
            public string[] BootloaderStr { get; set; } = new string[0];

            [JsonProperty("git-sha")] public string GitSha { get; set; }

            [JsonProperty("mav-firmware-version-major", NullValueHandling = NullValueHandling.Ignore)]
            public long MavFirmwareVersionMajor { get; set; }

            [JsonProperty("mav-firmware-version-str", NullValueHandling = NullValueHandling.Ignore)]
            public string MavFirmwareVersionStr { get; set; }            

            [JsonProperty("latest")] public long Latest { get; set; }

            [JsonProperty("firmware-name", NullValueHandling = NullValueHandling.Ignore)]
            public string FirmwareName { get; set; }

            [JsonProperty("brand_name", NullValueHandling = NullValueHandling.Ignore)]
            public string BrandName { get; set; }

            [JsonIgnore]
            public string DisplayName
            {
                get
                {
                    var boardName = String.IsNullOrWhiteSpace(BrandName) ? Platform : BrandName;
                    var version = String.IsNullOrWhiteSpace(MavFirmwareVersionStr)
                        ? MavFirmwareVersion?.ToString()
                        : MavFirmwareVersionStr;
                    return String.Join(" ", new[] {boardName, MavType, version, MavFirmwareVersionType, Format}
                        .Where(a => !String.IsNullOrWhiteSpace(a)));
                }
            }
        }

        public class ManifestRoot
        {
            [JsonProperty("firmware")] public FirmwareInfo[] Firmware { get; set; }

            [JsonProperty("format-version")] public Version FormatVersion { get; set; }
        }

        // from generate_manifest.py - with map
        public enum RELEASE_TYPES
        {
            BETA, // beta
            DEV, // latest
            OFFICIAL // stable
        }

        public enum MAV_TYPE
        {
            ANTENNA_TRACKER,
            Copter,
            HELICOPTER,
            FIXED_WING,
            GROUND_ROVER,
            SUBMARINE
        }

        private static readonly object getListlock = new object();

        public static void GetList(string url = "https://firmware.ardupilot.org/manifest.json.gz", bool force = false)
        {
            lock (getListlock)
            {
                if (force == false && Manifest != null)
                {
                    EnsureWwkjManifestLoaded();
                    return;
                }

                try
                {
                    log.Info(url);

                    var client = new HttpClient();

                    if (!String.IsNullOrEmpty(Settings.Instance.UserAgent))
                        client.DefaultRequestHeaders.Add("User-Agent", Settings.Instance.UserAgent);

                    var manifestgz = client.GetByteArrayAsync(url).GetAwaiter().GetResult();
                    var mssrc = new MemoryStream(manifestgz);
                    var msdest = new MemoryStream();
                    GZipStream gz = new GZipStream(mssrc, CompressionMode.Decompress);
                    gz.CopyTo(msdest);
                    msdest.Position = 0;
                    var manifest = new StreamReader(msdest).ReadToEnd();

                    Manifest = JsonConvert.DeserializeObject<ManifestRoot>(manifest);
                    AppendedManifestUrls.Clear();

                    log.Info(Manifest.Firmware?.Length);

                    APFirmware.GetListAppend("https://raw.githubusercontent.com/CubePilot/periph-manifest/main/manifest.json");
                    EnsureWwkjManifestLoaded();
                }
                catch (Exception ex)
                {
                    log.Error(ex);
                    EnsureWwkjManifestLoaded();
                }
            }
        }

        private static IEnumerable<string> GetExtraManifestUrls()
        {
            var overrideUrl = Environment.GetEnvironmentVariable(WwkjArduPilotManifestEnvironmentVariable);
            if (!String.IsNullOrWhiteSpace(overrideUrl))
                yield return overrideUrl;

            yield return WwkjWfg100ArduPilotManifestUrl;
            yield return WwkjWfg120ArduPilotManifestUrl;
        }

        private static void EnsureWwkjManifestLoaded()
        {
            foreach (var extraManifestUrl in GetExtraManifestUrls())
                APFirmware.GetListAppend(extraManifestUrl);

            AddWwkjWfg100FallbackIfMissing();
            AddWwkjWfg120FallbackIfMissing();
        }

        private static void AddWwkjWfg100FallbackIfMissing()
        {
            EnsureManifestInitialized();

            if (Manifest.Firmware?.Any(IsWwkjWfg100Firmware) == true)
                return;

            AddWwkjFallbackFirmware(new[]
            {
                CreateWwkjFallbackFirmware(WwkjWfg100Platform, "WWKJ WFG100", WwkjWfg100BoardId,
                    MAV_TYPE.Copter.ToString(), "Copter", "ArduCopter", "dbd7f704c5f9",
                    new[] {"0x1209/0x5740", "0x1209/0x5741"}, WwkjWfg100FirmwareUrl)
            });
            log.Info("Added WWKJ WFG100 fallback firmware entry");
        }

        private static void AddWwkjWfg120FallbackIfMissing()
        {
            EnsureManifestInitialized();

            if (Manifest.Firmware?.Any(IsWwkjWfg120Firmware) == true)
                return;

            const string baseUrl = "https://wwkj-fx.github.io/wfg120-firmware-index/firmware/";
            var usbids = new[] {"0x1209/0x5741"};

            AddWwkjFallbackFirmware(new[]
            {
                CreateWwkjFallbackFirmware(WwkjWfg120Platform, "WWKJ WFG120", WwkjWfg120BoardId,
                    MAV_TYPE.Copter.ToString(), "Copter", "ArduCopter", "b370e05a", usbids,
                    baseUrl + "WFG120-Copter-4.6.3-V4.apj"),
                CreateWwkjFallbackFirmware(WwkjWfg120Platform, "WWKJ WFG120", WwkjWfg120BoardId,
                    MAV_TYPE.FIXED_WING.ToString(), "Plane", "ArduPlane", "b370e05a", usbids,
                    baseUrl + "WFG120-Plane-4.6.3-V4.apj"),
                CreateWwkjFallbackFirmware(WwkjWfg120Platform, "WWKJ WFG120", WwkjWfg120BoardId,
                    MAV_TYPE.GROUND_ROVER.ToString(), "Rover", "ArduRover", "b370e05a", usbids,
                    baseUrl + "WFG120-Rover-4.6.3-V4.apj"),
                CreateWwkjFallbackFirmware(WwkjWfg120Platform, "WWKJ WFG120", WwkjWfg120BoardId,
                    MAV_TYPE.ANTENNA_TRACKER.ToString(), "AntennaTracker", "AntennaTracker", "b370e05a", usbids,
                    baseUrl + "WFG120-Tracker-4.6.3-V4.apj")
            });
            log.Info("Added WWKJ WFG120 fallback firmware entries");
        }

        private static FirmwareInfo CreateWwkjFallbackFirmware(string platform, string brandName, long boardId,
            string mavType, string vehicleType, string firmwareName, string gitSha, string[] usbids, string url)
        {
            return new FirmwareInfo
            {
                Platform = platform,
                BrandName = brandName,
                BoardId = boardId,
                MavType = mavType,
                MavAutopilot = "ARDUPILOTMEGA",
                VehicleType = vehicleType,
                Format = "apj",
                MavFirmwareVersionType = RELEASE_TYPES.OFFICIAL.ToString(),
                MavFirmwareVersion = new Version(4, 6, 3),
                MavFirmwareVersionStr = "4.6.3",
                MavFirmwareVersionMajor = 4,
                MavFirmwareVersionMinor = 6,
                MavFirmwareVersionPatch = 3,
                Latest = 1,
                FirmwareName = firmwareName,
                GitSha = gitSha,
                Usbid = usbids,
                BootloaderStr = new[] {platform, platform + "-BL"},
                Url = new Uri(url)
            };
        }

        private static void AddWwkjFallbackFirmware(IEnumerable<FirmwareInfo> firmware)
        {
            EnsureManifestInitialized();

            Manifest.Firmware = (Manifest.Firmware ?? new FirmwareInfo[0]).Concat(firmware).ToArray();
        }

        private static void EnsureManifestInitialized()
        {
            if (Manifest == null)
                Manifest = new ManifestRoot {FormatVersion = new Version(1, 0, 0), Firmware = new FirmwareInfo[0]};
        }

        public static List<FirmwareInfo> GetWwkjWfg100Firmware(RELEASE_TYPES? reltype = null)
        {
            GetList();

            var ans = (Manifest?.Firmware ?? new FirmwareInfo[0]).Where(IsWwkjWfg100Firmware);

            if (reltype.HasValue)
                ans = ans.Where(a => a.MavFirmwareVersionType == reltype.Value.ToString());

            return ans.OrderByDescending(a => a.MavFirmwareVersion)
                .ThenByDescending(a => a.Latest)
                .ThenBy(a => a.Format)
                .ToList();
        }

        public static bool IsWwkjWfg100Firmware(FirmwareInfo firmware)
        {
            return IsWwkjFirmware(firmware, WwkjWfg100Platform, WwkjWfg100BoardId);
        }

        public static List<FirmwareInfo> GetWwkjWfg120Firmware(RELEASE_TYPES? reltype = null)
        {
            GetList();

            var ans = (Manifest?.Firmware ?? new FirmwareInfo[0]).Where(IsWwkjWfg120Firmware);

            if (reltype.HasValue)
                ans = ans.Where(a => a.MavFirmwareVersionType == reltype.Value.ToString());

            return ans.OrderByDescending(a => a.MavFirmwareVersion)
                .ThenByDescending(a => a.Latest)
                .ThenBy(a => a.MavType)
                .ThenBy(a => a.Format)
                .ToList();
        }

        public static bool IsWwkjWfg120Firmware(FirmwareInfo firmware)
        {
            return IsWwkjFirmware(firmware, WwkjWfg120Platform, WwkjWfg120BoardId);
        }

        private static bool IsWwkjFirmware(FirmwareInfo firmware, string platform, long boardId)
        {
            if (firmware == null)
                return false;

            return String.Equals(firmware.Platform, platform, StringComparison.OrdinalIgnoreCase) ||
                   firmware.BoardId == boardId ||
                   (firmware.BootloaderStr ?? new string[0]).Any(a =>
                       String.Equals(a, platform, StringComparison.OrdinalIgnoreCase) ||
                       String.Equals(a, platform + "-BL", StringComparison.OrdinalIgnoreCase));
        }

        public static void GetListAppend(string url, bool force = false)
        {
            lock (getListlock)
            {
                try
                {
                    if (!force && AppendedManifestUrls.Contains(url))
                        return;

                    log.Info(url);

                    var client = new HttpClient();

                    if (!String.IsNullOrEmpty(Settings.Instance.UserAgent))
                        client.DefaultRequestHeaders.Add("User-Agent", Settings.Instance.UserAgent);

                    var manifestgz = client.GetByteArrayAsync(url).GetAwaiter().GetResult();
                    var mssrc = new MemoryStream(manifestgz);
                    var msdest = new MemoryStream();
                    if (url.EndsWith(".gz"))
                    {
                        GZipStream gz = new GZipStream(mssrc, CompressionMode.Decompress);
                        gz.CopyTo(msdest);
                        msdest.Position = 0;
                    }
                    else
                    {
                        mssrc.CopyTo(msdest);
                        msdest.Position = 0;
                    }
                    var manifest = new StreamReader(msdest).ReadToEnd();

                    var Manifest2 = JsonConvert.DeserializeObject<ManifestRoot>(manifest);
                    if (Manifest2?.Firmware == null)
                        return;

                    if (Manifest?.Firmware == null)
                    {
                        Manifest = Manifest2;
                        AppendedManifestUrls.Add(url);
                        log.Info(Manifest.Firmware?.Length);
                        return;
                    }

                    var list = Manifest.Firmware.ToList();
                    list.AddRange(Manifest2.Firmware);
                    Manifest.Firmware = list.GroupBy(FirmwareKey).Select(a => a.Last()).ToArray();
                    AppendedManifestUrls.Add(url);

                    log.Info(Manifest.Firmware?.Length);
                }
                catch (Exception ex)
                {
                    log.Error(ex);
                }
            }
        }

        private static string FirmwareKey(FirmwareInfo firmware)
        {
            return String.Join("|", new[]
            {
                firmware.Platform,
                firmware.BoardId.ToString(),
                firmware.MavType,
                firmware.MavFirmwareVersionType,
                firmware.Format,
                firmware.Url?.AbsoluteUri
            });
        }

        public static ManifestRoot Manifest { get; set; }

        public static long[] GetBoardID(DeviceInfo device, bool boardidcheck = true)
        {
            GetList();

            log.Info("device: "+device.ToJSON());

            // match the board description
            var ans = Manifest.Firmware.Where(a => (
                a.Platform?.ToLower() == device.board?.ToLower() ||
                a.Platform?.ToLower().Replace("primary", "secondary") == device.board?.ToLower() ||
                a.Platform?.ToLower() == device.board?.Replace("-BL", "secondary").ToLower() ||
                a.Platform?.ToLower() == device.board?.Replace("-BL", "primary").ToLower() ||
                a.Platform?.ToLower() == device.board?.ToLower() + "primary" ||
                a.Platform?.ToLower() == device.board?.ToLower() + "secondary" ||
                a.BootloaderStr.Any(b => b?.ToLower() == device.board?.ToLower())));

            if (boardidcheck)
                ans = ans.Where(a => a.BoardId != 0);

            if (ans.Any())
            {
                return ans.Select(a => a.BoardId).Distinct().ToArray();
            }

            if (device.hardwareid == null)
                return null;

            // match the vid/pid
            Regex vidpid = new Regex("VID_([0-9a-f]+)&PID_([0-9a-f]+)&", RegexOptions.IgnoreCase);

            if (vidpid.IsMatch(device.hardwareid))
            {
                var match = vidpid.Match(device.hardwareid);
                var lookfor = String.Format("0x{0}/0x{1}", match.Groups[1].Value, match.Groups[2].Value);

                var vidandusbdesc = Manifest.Firmware.Where(a => a.Usbid.Any(b => b.ToLower().Contains(lookfor.ToLower())) && a.BoardId != 0);

                if (vidandusbdesc.Any())
                {
                    return vidandusbdesc.Select(a => a.BoardId).Distinct().ToArray();
                }
            }

            return null;
        }

        public static List<FirmwareInfo> GetOptions(DeviceInfo device, RELEASE_TYPES? reltype = null, MAV_TYPE? mav_type = null)
        {
            GetList();

            log.Info("device: "+device.ToJSON());

            // match the board description
            var ans = Manifest.Firmware.Where(a => (
                a.Platform?.ToLower() == device.board?.ToLower() ||
                a.BootloaderStr.Any(b => b?.ToLower() == device.board?.ToLower())) && a.BoardId != 0);

            // ignore platform
            ans = Manifest.Firmware;

            if (reltype.HasValue)
                ans = ans.Where(a => a.MavFirmwareVersionType == reltype.Value.ToString());

            if (mav_type.HasValue)
                ans = ans.Where(a => a.MavType == mav_type.Value.ToString());

            // "0x26AC/0x0011"
            //USB\VID_2DAE&PID_1011&REV_0200

            // match the vid/pid
            Regex vidpid = new Regex("VID_([0-9a-f]+)&PID_([0-9a-f]+)&", RegexOptions.IgnoreCase);

            if (vidpid.IsMatch(device.hardwareid))
            {
                var match = vidpid.Match(device.hardwareid);
                var lookfor = String.Format("0x{0}/0x{1}", match.Groups[1].Value, match.Groups[2].Value);

                var vidandusbdesc = ans.Where(a => a.Usbid.Any(b => b.ToLower().Contains(lookfor.ToLower())));

                if (vidandusbdesc.Count() == 0)
                    return ans.ToList();

                return vidandusbdesc.ToList();
            }

            return ans.ToList();
        }

        public static List<FirmwareInfo> GetRelease(RELEASE_TYPES reltype)
        {
            GetList();

            var ans = Manifest.Firmware.Where(a => a.MavFirmwareVersionType == reltype.ToString());

            ans = ans.GroupBy(b => b.MavType)
                .SelectMany(a =>
                    a.Where(b => a.Key == b.MavType && b.MavFirmwareVersion == a.Max(c => c.MavFirmwareVersion)).OrderBy(b=>b.Format));
            /*
                         ans = ans.GroupBy(b => b.MavType).Select(a =>
                a.Where(b => a.Key == b.MavType && b.MavFirmwareVersion == a.Max(c => c.MavFirmwareVersion))
                    .FirstOrDefault());
             */

            return ans.ToList();
        }

        public static List<FirmwareInfo> GetReleaseNewest(RELEASE_TYPES reltype)
        {
            // get max version for each mavtype
            return GetRelease(reltype).GroupBy(b => b.MavType).Select(a =>
                a.Where(b => a.Key == b.MavType && b.MavFirmwareVersion == a.Max(c => c.MavFirmwareVersion))
                    .FirstOrDefault()).ToList();
        }


        public static void Test()
        {
            GetList();

            var cb = Manifest.Firmware.Where(a => a.Platform == "CubeBlack")
                .Where(a => a.MavFirmwareVersionType == "OFFICIAL");

            var vid = Manifest.Firmware.Where(a => a.Usbid.Any(b => b.ToLower().Contains("ac")))
                .Where(a => a.MavFirmwareVersionType == "OFFICIAL");

            var bl = Manifest.Firmware.Where(a => a.BootloaderStr.Any(b => b.ToLower().Contains("cubeblack")))
                .Where(a => a.MavFirmwareVersionType == "OFFICIAL");

            var bid = Manifest.Firmware.Where(a => a.BoardId == 9)
                .Where(a => a.MavFirmwareVersionType == "OFFICIAL");


            var vidandusbdesc = Manifest.Firmware
                .Where(a => a.Usbid.Any(b => b.ToLower().Contains("26ac")))
                .Where(a => a.BootloaderStr.Any(c => c.ToLower().Contains("fmuv3") || c.ToLower().Contains("fmuv3-bl")))
                .Where(a => a.MavFirmwareVersionType == "OFFICIAL");

            var vidandusbdesc1 = Manifest.Firmware
                .Where(a => a.Usbid.Any(b => b.ToLower().Contains("26ac")))
                .Where(a => a.BootloaderStr.Any(c => c.ToLower().Contains("fmuv3") || c.ToLower().Contains("fmuv3-bl")))
                .Where(a => a.MavFirmwareVersionType == "DEV");

            var vidandusbdesc2 = Manifest.Firmware
                .Where(a => a.Usbid.Any(b => b.ToLower().Contains("26ac")))
                .Where(a => a.BootloaderStr.Any(c => c.ToLower().Contains("fmuv3") || c.ToLower().Contains("fmuv3-bl")))
                .Where(a => a.MavFirmwareVersionType == "BETA");
        }
        
    }
}
