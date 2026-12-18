using HidSharp;

namespace ESDeckPC
{
    /// <summary>
    /// One connected ESDeck: its HID channel, firmware-update state and what
    /// FormM knows about it. FormM keeps one per board (keyed by the HID
    /// device path) -- with a single ESDeck there's just one, and everything
    /// behaves as before.
    /// </summary>
    internal sealed class DeviceSession
    {
        public DeviceSession(HidDevice device)
        {
            Device = device;
            Receiver = new HidReceiver();
            Ota = new OtaUploader(Receiver);
        }

        public HidDevice Device { get; }
        public HidReceiver Receiver { get; }
        public OtaUploader Ota { get; }

        /// <summary>Windows device path -- identifies the board while plugged in.</summary>
        public string Path => Device.DevicePath;

        /// <summary>USB serial: 12 hex digits (MAC) on current firmware,
        /// "000001" on older ones, "" if unreadable.</summary>
        public string Serial => Receiver.Serial;

        /// <summary>The name the device reported (HID page 0xF7); null until
        /// it answers -- older firmware never does.</summary>
        public string Name;

        /// <summary>Name queries sent so far (connect + retries, see
        /// FormM.timerHid_Tick); older firmware never answers, so it stops.</summary>
        public int NameQueries;

        /// <summary>Last mode the device reported; null = not known yet.</summary>
        public HidReceiver.EspMode? Mode;

        public bool OtaRunning;

        /// <summary>Storage Mode was requested from the PC: the HID device
        /// disappearing next is that, not an unplug (only changes the log).</summary>
        public bool StorageRequested;

        /// <summary>Last config list request sent to this device.</summary>
        public byte CfgSeq;

        /// <summary>Last theme list request sent to this device.</summary>
        public byte ThemeSeq;

        /// <summary>Last device log request sent to this device.</summary>
        public byte LogSeq;

        /// <summary>Canvas busy on another device: logged once per stay in
        /// Canvas mode, not for every page request.</summary>
        public bool CanvasRefusedLogged;

        /// <summary>What the log / menus call it: the device's own name, or
        /// the same default the firmware would show until it answers.</summary>
        public string Label
        {
            get
            {
                if (!string.IsNullOrEmpty(Name)) return Name;
                string sn = Serial;
                if (sn.Length == 12) return "ESDeck-" + sn.Substring(8);
                return "ESDeck";
            }
        }
    }
}
