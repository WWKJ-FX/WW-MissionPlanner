using MissionPlanner.ArduPilot;
using MissionPlanner.Utilities;
using System;
using System.Collections.Generic;
using System.Linq;
using Xamarin.Forms;
using Xamarin.Forms.Xaml;
using DeviceInfo = MissionPlanner.ArduPilot.DeviceInfo;

namespace MissionPlanner.test
{
    [XamlCompilation(XamlCompilationOptions.Compile)]
    public partial class FirmwareSelection : ContentPage, IClose
    {
        public FirmwareSelection(List<APFirmware.FirmwareInfo> fwitems, ArduPilot.DeviceInfo? item = null)
        {
            InitializeComponent();

            DevInfo = item;
            FWList = fwitems;

            OnSelectedIndexChanged(null, null);

            if (DevInfo.HasValue)
            {
                platform.SelectedItem = DevInfo.Value.board?.Replace("-BL", "");

                mavtype.IsVisible = false;
                lbltype.IsVisible = false;

                USBID.IsVisible = false;
                lblusbid.IsVisible = false;

                bootloader_str.IsVisible = false;
                lblbootloaderid.IsVisible = false;

                board_id.IsVisible = false;
                lblboardid.IsVisible = false;

                if (versiontype.Items.Count == 2)
                {
                    versiontype.IsVisible = false;
                    lblversiontype.IsVisible = false;
                }

                //if (format.Items.Count == 2)
                {
                    format.IsVisible = false;
                    lblformat.IsVisible = false;
                }

                if (version.Items.Count == 2)
                {
                    version.IsVisible = false;
                    lblversion.IsVisible = false;
                }
            }
            this.HeightRequest = Button.Y + Button.Height + 20;
        }

        public DeviceInfo? DevInfo { get; set; } = null;
        private readonly Dictionary<string, string> _firmwareResultUrls = new Dictionary<string, string>();

        private void OnSelectedIndexChanged(object sender, EventArgs e)
        {
            var FWList = this.FWList;

            if (board_id.SelectedItem != null && (string) board_id.SelectedItem != "Ignore")
            {
                FWList = FWList.Where(a => a.BoardId.ToString() == (string)board_id.SelectedItem);
            }

            if (mavtype.SelectedItem != null &&(string)  mavtype.SelectedItem != "Ignore")
            {
                FWList = FWList.Where(a => a.MavType == (string)mavtype.SelectedItem);
            }

            if (versiontype.SelectedItem != null && (string) versiontype.SelectedItem != "Ignore")
            {
                FWList = FWList.Where(a => a.MavFirmwareVersionType == (string)versiontype.SelectedItem);
            }

            if (format.SelectedItem != null && (string) format.SelectedItem != "Ignore")
            {
                //FWList = FWList.Where(a => a.Format == (string) format.SelectedItem);
            }

            if (platform.SelectedItem != null &&(string) platform.SelectedItem != "Ignore")
            {
                FWList = FWList.Where(a => String.Equals(a.Platform, (string)platform.SelectedItem,
                    StringComparison.OrdinalIgnoreCase));
            }

            if (version.SelectedItem != null &&(string)  version.SelectedItem != "Ignore")
            {
                FWList = FWList.Where(a => a.MavFirmwareVersion?.ToString() == (string)version.SelectedItem);
            }

            if (USBID.SelectedItem != null && (string) USBID.SelectedItem != "Ignore")
            {
                FWList = FWList.Where(a => a.Usbid.Any(b => b.Contains((string)USBID.SelectedItem)));
            }

            if (bootloader_str.SelectedItem != null &&(string)  bootloader_str.SelectedItem != "Ignore")
            {
                FWList = FWList.Where(a => a.BootloaderStr.Any(b => b.Contains((string)bootloader_str.SelectedItem)));
            }

            Result.Items.Clear();
            _firmwareResultUrls.Clear();
            if (FWList.Count() < 100)
            {
                foreach (var firmware in FWList)
                {
                    var label = FirmwareResultLabel(firmware);
                    Result.Items.Add(label);
                    _firmwareResultUrls[label] = firmware.Url.AbsoluteUri;
                }

                if (FWList.Count() == 1)
                    Result.SelectedIndex = 0;
            }
            else
            {
                Result.Items.Add("To many options - apply more filters - " + FWList.Count());
                Result.SelectedIndex = 0;
            }

            if (FWList.Count() == 0)
            {
                Result.Items.Add("No options to show");
                Result.SelectedIndex = 0;
                return;
            }


            PopulatePicker(lblboardid, board_id,
                FWList.Select(a => a.BoardId.ToString()).Distinct().OrderBy(a => int.Parse(a)));

            PopulatePicker(lbltype, mavtype, FWList.Select(a => a.MavType.ToString()).Distinct().OrderBy(a => a));

            PopulatePicker(lblversiontype, versiontype,
                FWList.Select(a => a.MavFirmwareVersionType.ToString()).Distinct().OrderBy(a => a));

            PopulatePicker(lblformat, format, FWList.Select(a => a.Format.ToString()).Distinct().OrderBy(a => a));

            PopulatePicker(lblplatform, platform, FWList.Select(a => a.Platform.ToString()).Distinct(),
                PrioritizeWwkjValues);

            PopulatePicker(lblversion, version,
                FWList.Select(a => a.MavFirmwareVersion.ToString()).Distinct().OrderBy(a => a));

            PopulatePicker(lblusbid, USBID,
                FWList.Where(a => a.Usbid?.Length > 0).SelectMany(a => a.Usbid, (info, s) => s).Distinct()
                    .OrderBy(a => a));

            PopulatePicker(lblbootloaderid, bootloader_str,
                FWList.Where(a => a.BootloaderStr?.Length > 0)
                    .SelectMany(info => info.BootloaderStr, (info, s) => s)
                    .Distinct().OrderBy(a => a));
        }

        public IEnumerable<APFirmware.FirmwareInfo> FWList { get; set; }

        private string FirmwareResultLabel(APFirmware.FirmwareInfo firmware)
        {
            var label = firmware.DisplayName;
            if (String.IsNullOrWhiteSpace(label))
                return firmware.Url.AbsoluteUri;

            if (_firmwareResultUrls.ContainsKey(label))
                return $"{label} - {firmware.Url.AbsoluteUri}";

            return label;
        }

        private IEnumerable<string> PrioritizeWwkjValues(IEnumerable<string> list)
        {
            return list.Where(a => !String.IsNullOrWhiteSpace(a))
                .Distinct()
                .OrderBy(a => IsWwkjValue(a) ? 0 : 1)
                .ThenBy(a => a);
        }

        private bool IsWwkjValue(string value)
        {
            return value.IndexOf("WFG100", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   value.IndexOf("WFG120", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   value.IndexOf("WWKJ", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private void PopulatePicker(Label label, Picker picker, IEnumerable<string> list,
            Func<IEnumerable<string>, IEnumerable<string>> sorter = null)
        {
            Console.WriteLine("PopulatePicker " + picker.Title + " " + picker.SelectedItem);
            try
            {
                if (!picker.IsVisible)
                {
                    picker.SelectedItem = null;
                    return;
                }

                if (picker.SelectedItem == null)
                {
                    var pick = (sorter ?? (values => values.OrderBy(a => a)))(list).ToList();
                    pick.Add("Ignore");
                    try
                    {
                        picker.ItemsSource = pick;
                    }
                    catch
                    {
                        picker.ItemsSource.Clear();
                        picker.ItemsSource = pick;
                    }
                }

                // select it if its the only item (and Ignore)
                if (list.Count() == 1 && picker.SelectedIndex == -1)
                {
                    //picker.SelectedIndex = 0;
                }

                if (picker.SelectedItem != null && (string)picker.SelectedItem == "Ignore")
                    picker.SelectedItem = null;
            }
            catch
            {
            }
        }

        private void Result_OnSelectedIndexChanged(object sender, EventArgs e)
        {

        }

        private void Button_OnClicked(object sender, EventArgs e)
        {
            if (Result.SelectedItem == null)
            {
                return;
            }

            var selectedItem = Result.SelectedItem.ToString();
            FinalResult = _firmwareResultUrls.TryGetValue(selectedItem, out var firmwareUrl)
                ? firmwareUrl
                : selectedItem;

            CloseAction?.Invoke();
        }

        public string FinalResult { get; set; }

        public Action CloseAction { get; set; }
    }

    public interface IClose
    {
        Action CloseAction { get; set; }
    }
}
