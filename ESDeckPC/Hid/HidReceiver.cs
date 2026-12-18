using System;
using System.Collections.Generic;
using System.Text;
using HidSharp;
using System.Threading;
using System.Threading.Tasks;

public class HidReceiver : IHidSink
{
    // Mirrors ui_mode_t in ESDeck's ui_settings.h (0=deck, 1=monitor, 2=media, 3=touchpad, 4=canvas, 5=mix)
    public enum EspMode { Deck = 0, Monitor = 1, Media = 2, Touchpad = 3, Canvas = 4, Mix = 5 }

    // The current mode's config files on the ESP's SD card (page=0xF8, one
    // report per file), see HID_SYS_CMD_CFG_* in ESDeck's usb_hid.h.
    public sealed class EspConfigList
    {
        public byte Seq;
        public EspMode Mode;
        public List<string> Names = new List<string>();
        public int Active = -1;   // index into Names of the config in use, -1 = none
    }

    private const int VendorId = 0x303A;
    // 0x4005: composite firmware (vendor HID + USB keyboard/mouse);
    // 0x4004: older vendor-only firmware. Both accepted.
    private static readonly int[] ProductIds = { 0x4005, 0x4004 };

    // The vendor interface is the one with the 64-byte feature report
    // (65 incl. report ID). The keyboard/mouse interface of the composite
    // firmware has a 1-byte feature report and is owned by Windows anyway.
    private const int VendorFeatureLen = 65;

    /// <summary>
    /// Finds the ESDeck vendor HID interface, or null. A composite device
    /// shows up as several HID devices with the same VID/PID, so picking
    /// by VID/PID alone could land on the keyboard/mouse one.
    /// </summary>
    public static HidDevice FindVendorDevice()
    {
        var all = FindVendorDevices();
        return all.Count > 0 ? all[0] : null;
    }

    /// <summary>
    /// Every connected ESDeck's vendor HID interface (one per board). Same
    /// filter as FindVendorDevice; the order is whatever Windows enumerates.
    /// </summary>
    public static List<HidDevice> FindVendorDevices()
    {
        var list = new List<HidDevice>();
        foreach (var d in DeviceList.Local.GetHidDevices(VendorId))
        {
            if (Array.IndexOf(ProductIds, d.ProductID) < 0) continue;
            try
            {
                // Exactly the vendor feature report: the Precision Touchpad
                // interface (fw 0x0102+) has a bigger one (256-byte blob).
                if (d.GetMaxFeatureReportLength() == VendorFeatureLen)
                    list.Add(d);
            }
            catch
            {
                // descriptor not readable (interface owned by the OS) -- skip
            }
        }
        return list;
    }

    /// <summary>USB serial number string, or "" if it can't be read.
    /// Firmware with the MAC serial: 12 hex digits; older firmware: "000001".</summary>
    public static string ReadSerial(HidDevice d)
    {
        try { return d.GetSerialNumber() ?? ""; }
        catch { return ""; }
    }

    // The device this receiver has open (null before Open()).
    public string DevicePath => _device?.DevicePath;
    public string Serial { get; private set; } = "";

    private HidDevice _device;
    private HidStream _stream;
    private CancellationTokenSource _cts;

    // Fires when a whole Deck action has arrived (page=0xFB, chunked):
    // the pressed button as UTF-8 JSON text (label + action fields), see
    // HID_ACTION_* in ESDeck's usb_hid.h. Invoked on the read thread.
    public event Action<string> OnActionReceived;

    // Fires for firmware-update status reports (page=0xFA): status byte +
    // uint32 value, see OtaUploader. Invoked on the read thread.
    public event Action<byte, uint> OnOtaStatus;

    // Fires when ESP sends monitor control: subscribe (0x01) or unsubscribe (0x02)
    public event Action<byte> OnMonitorControl;

    // Fires when ESP sends media control (page=0xFE): subscribe (0x01) or
    // unsubscribe (0x02) -- independent namespace from monitor's page=0xFF.
    public event Action<byte> OnMediaControl;

    // Fires when ESP sends a seek request (page=0xFE, btn=0x06) with the
    // target position in milliseconds.
    public event Action<uint> OnMediaSeek;

    // Fires when ESP replies to a mode query with its current UI mode
    public event Action<EspMode> OnModeReport;

    // What the ESP can do right now, from the same mode reply ([2..3]
    // uint16 LE, see usb_hid_set_avail_query_cb in ESDeck's usb_hid.h):
    // bit n = UI mode n, bit 8 = Storage Mode. 0 = not reported (older
    // firmware): everything counts as available. Updated before OnModeReport.
    private const int AvailStorage = 1 << 8;
    private volatile int _availMask;

    public bool ModeAvailable(EspMode mode)
    {
        int m = _availMask;
        return m == 0 || (m & (1 << (int)mode)) != 0;
    }

    public bool StorageAvailable
    {
        get
        {
            int m = _availMask;
            return m == 0 || (m & AvailStorage) != 0;
        }
    }

    // Fires for Touchpad mode reports (page=0xFD), raw buffer + length as
    // read. Invoked synchronously on the read thread (low latency); the
    // buffer is reused by the next Read(), so handlers must not keep it.
    public event Action<byte[], int> OnTouchpadReport;

    // Fires for mini-keyboard reports (page=0xFC), same contract as
    // OnTouchpadReport (read thread, buffer reused after return).
    public event Action<byte[], int> OnKeyboardReport;

    // Fires when a whole config list (SendConfigListRequest) has arrived.
    // A list with a lost entry is dropped (the caller times out). Invoked on
    // the read thread.
    public event Action<EspConfigList> OnConfigList;

    // Fires when a whole device log (SendLogDumpRequest) has arrived: seq,
    // the log bytes (UTF-8 text, "\n" lines), and whether the device's
    // 64KB buffer had already wrapped (oldest lines gone). Read thread.
    public event Action<byte, byte[], bool> OnDeviceLog;

    // Same for the side icon theme list (SendThemeListRequest, page=0xF6).
    // Active = -1 means Default (no theme). Invoked on the read thread.
    public event Action<EspConfigList> OnThemeList;

    // Fires for Canvas mode events (page=0xF9: page request, touch, leave,
    // config list / select),
    // same contract as OnTouchpadReport. See CanvasLink.
    public event Action<byte[], int> OnCanvasReport;

    public bool Open() => Open(FindVendorDevice());

    /// <summary>Opens one specific ESDeck (from FindVendorDevices).</summary>
    public bool Open(HidDevice device)
    {
        _device = device;
        if (_device == null) return false;
        Serial = ReadSerial(_device);

        try
        {
            _stream = _device.Open();
            _stream.ReadTimeout = 1000;
            System.Diagnostics.Debug.WriteLine(
                $"opened, max input={_device.GetMaxInputReportLength()}" +
                $" max feature={_device.GetMaxFeatureReportLength()}");
            return true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"open error: {ex.Message}");
            return false;
        }
    }

    public void StartListening()
    {
        _cts = new CancellationTokenSource();
        Task.Run(() => ReadLoop(_cts.Token));
    }

    // ------------------------------------------------------------------
    // Ask the ESP which UI mode it is in: CMD 0x05 on the vendor channel
    // ([0] Report ID 0x00, [1] 0x05, rest unused). The reply comes back as a
    // page=0xFF mode report -> OnModeReport. Not tied to any one mode, so it
    // lives here next to that reply (it used to be in MonitorSender).
    // ------------------------------------------------------------------
    public bool SendModeQuery()
    {
        var report = new byte[65];
        report[0] = 0x00;
        report[1] = 0x05;
        return WriteReport(report);
    }

    // ------------------------------------------------------------------
    // Switch the ESP's UI mode: CMD 0x0F (HID_SYS_CMD_MODE), [2] = mode --
    // same numbers as the mode reply. The ESP reports its mode afterwards.
    // ------------------------------------------------------------------
    public bool SendMode(EspMode mode)
    {
        var report = new byte[65];
        report[0] = 0x00;
        report[1] = 0x0F;
        report[2] = (byte)mode;
        return WriteReport(report);
    }

    // ------------------------------------------------------------------
    // Ask for the current mode's config list: CMD 0x10 (HID_SYS_CMD_CFG_LIST),
    // [2] = seq. Answered with page=0xF8 reports -> OnConfigList.
    // ------------------------------------------------------------------
    public bool SendConfigListRequest(byte seq)
    {
        var report = new byte[65];
        report[0] = 0x00;
        report[1] = 0x10;
        report[2] = seq;
        return WriteReport(report);
    }

    // Longest config name SendConfigSelect can carry (UTF-8 bytes, NUL not counted).
    public const int ConfigNameMaxBytes = 61;

    // ------------------------------------------------------------------
    // Make a config the mode's active one: CMD 0x11 (HID_SYS_CMD_CFG_SELECT),
    // [2] = mode, [3..] = file name, NUL-terminated. The ESP ignores it unless
    // it's still in that mode and the file is in its list.
    // ------------------------------------------------------------------
    public bool SendConfigSelect(EspMode mode, string name)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(name ?? "");
        if (bytes.Length == 0 || bytes.Length > ConfigNameMaxBytes) return false;
        var report = new byte[65];
        report[0] = 0x00;
        report[1] = 0x11;
        report[2] = (byte)mode;
        Buffer.BlockCopy(bytes, 0, report, 3, bytes.Length);
        return WriteReport(report);
    }

    // ------------------------------------------------------------------
    // Ask for the side icon themes on the ESP's SD card, with the current
    // mode's one flagged: CMD 0x15 (HID_SYS_CMD_THEME_LIST), [2] = seq.
    // Answered with page=0xF6 reports -> OnThemeList. Older firmware
    // doesn't answer.
    // ------------------------------------------------------------------
    public bool SendThemeListRequest(byte seq)
    {
        var report = new byte[65];
        report[0] = 0x00;
        report[1] = 0x15;
        report[2] = seq;
        return WriteReport(report);
    }

    // ------------------------------------------------------------------
    // Make a theme the mode's side icon theme: CMD 0x16
    // (HID_SYS_CMD_THEME_SELECT), [2] = mode, [3..] = theme name,
    // NUL-terminated; empty = Default. The ESP ignores it unless it's still
    // in that mode and the theme is on its SD card.
    // ------------------------------------------------------------------
    public bool SendThemeSelect(EspMode mode, string name)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(name ?? "");
        if (bytes.Length > ConfigNameMaxBytes) return false;
        var report = new byte[65];
        report[0] = 0x00;
        report[1] = 0x16;
        report[2] = (byte)mode;
        Buffer.BlockCopy(bytes, 0, report, 3, bytes.Length);
        return WriteReport(report);
    }

    // ------------------------------------------------------------------
    // Ask for the device log (its 64KB ring buffer): CMD 0x17
    // (HID_SYS_CMD_LOG_DUMP), [2] = seq. Answered with page=0xF5 reports ->
    // OnDeviceLog. Older firmware doesn't answer.
    // ------------------------------------------------------------------
    public bool SendLogDumpRequest(byte seq)
    {
        var report = new byte[65];
        report[0] = 0x00;
        report[1] = 0x17;
        report[2] = seq;
        return WriteReport(report);
    }

    // ------------------------------------------------------------------
    // Switch the ESP to USB Mass Storage: CMD 0x0E (HID_SYS_CMD_STORAGE),
    // no payload. One-way -- the HID device disappears, the SD card shows
    // up as a drive, and the ESP restarts when that drive is ejected
    // (EsDeckDrive.Eject).
    // ------------------------------------------------------------------
    public bool SendStorageMode()
    {
        var report = new byte[65];
        report[0] = 0x00;
        report[1] = 0x0E;
        return WriteReport(report);
    }

    // ------------------------------------------------------------------
    // Device identity (several ESDecks on one PC), see HID_SYS_CMD_NAME_*
    // in ESDeck's usb_hid.h:
    //   0x12 name query, 0x13 rename ([2..] name, NUL-terminated, ASCII,
    //   <= 16 chars), 0x14 identify (name shown full screen on the device).
    // Query and rename are answered with a page=0xF7 report -> OnDeviceName.
    // Older firmware ignores all three (no reply).
    // ------------------------------------------------------------------
    public const int DeviceNameMax = 16;

    public bool SendNameQuery()
    {
        var report = new byte[65];
        report[0] = 0x00;
        report[1] = 0x12;
        return WriteReport(report);
    }

    public bool SendName(string name)
    {
        if (!IsValidDeviceName(name)) return false;
        byte[] bytes = Encoding.ASCII.GetBytes(name);
        var report = new byte[65];
        report[0] = 0x00;
        report[1] = 0x13;
        Buffer.BlockCopy(bytes, 0, report, 2, bytes.Length);
        return WriteReport(report);
    }

    public bool SendIdentify()
    {
        var report = new byte[65];
        report[0] = 0x00;
        report[1] = 0x14;
        return WriteReport(report);
    }

    /// <summary>Same rule as the firmware (dev_info_name_valid): printable
    /// ASCII, 1..16 chars, no leading / trailing space.</summary>
    public static bool IsValidDeviceName(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > DeviceNameMax) return false;
        if (name[0] == ' ' || name[name.Length - 1] == ' ') return false;
        foreach (char c in name)
            if (c < 0x20 || c > 0x7E) return false;
        return true;
    }

    // Fires for page=0xF7: (accepted, name, serial). accepted is false when
    // a rename was rejected -- name is then the one still in use. Read thread.
    public event Action<bool, string, string> OnDeviceName;

    private static string ReadCString(byte[] buf, int offset, int max, int len)
    {
        int end = offset;
        int limit = Math.Min(offset + max, len);
        while (end < limit && buf[end] != 0) end++;
        return end > offset ? Encoding.ASCII.GetString(buf, offset, end - offset) : "";
    }

    public void Stop()
    {
        _cts?.Cancel();
        _stream?.Close();
    }

    // ------------------------------------------------------------------
    // Send a Feature report to the device via SetReport (Control transfer).
    // report[0] must be the HID Report ID (0x00 when no Report IDs used).
    // The buffer is automatically padded or trimmed to match the device's
    // declared max feature report length so the HID driver accepts it.
    // Returns true on success.
    // ------------------------------------------------------------------

    public bool WriteReport(byte[] report)
    {
        if (_stream == null) return false;
        try
        {
            int required = _device.GetMaxFeatureReportLength();
            byte[] buf = report;
            if (report.Length != required)
            {
                buf = new byte[required];
                Buffer.BlockCopy(report, 0, buf, 0,
                                 Math.Min(report.Length, required));
            }
            _stream.SetFeature(buf);
            return true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"SetFeature error: {ex.Message}");
            return false;
        }
    }

    // ------------------------------------------------------------------
    // Deck action reassembly (page 0xFB). Chunk layout after HidSharp's
    // report-ID byte [0]:
    //   [1] 0xFB  [2] msg_id  [3] seq  [4] flags (1=first, 2=last)
    //   [5..6] total length (uint16 LE)  [7..] data
    // The bytes are only decoded once the whole message is in: a UTF-8
    // character (e.g. a Chinese path) can be split across two chunks.
    // Read thread only, no locking needed.
    // ------------------------------------------------------------------

    private const byte ActionPage = 0xFB;
    private const byte ActionFlagFirst = 0x01;
    private const byte ActionFlagLast = 0x02;
    private const int ActionHeaderLen = 7;      // incl. report ID byte
    private const int ActionMaxLen = 4096;      // HID_ACTION_MAX_LEN

    private byte[] _actBuf;
    private int _actLen;
    private int _actGot;
    private byte _actId;
    private byte _actNextSeq;
    private bool _actActive;

    private void HandleActionChunk(byte[] buf, int len)
    {
        if (len <= ActionHeaderLen) return;

        byte id = buf[2];
        byte seq = buf[3];
        byte flags = buf[4];
        int total = buf[5] | (buf[6] << 8);

        if ((flags & ActionFlagFirst) != 0)
        {
            // A new message always restarts -- an unfinished older one is dropped.
            _actActive = false;
            if (total <= 0 || total > ActionMaxLen || seq != 0) return;
            _actBuf = new byte[total];
            _actLen = total;
            _actGot = 0;
            _actId = id;
            _actNextSeq = 0;
            _actActive = true;
        }

        if (!_actActive || id != _actId || seq != _actNextSeq || total != _actLen)
        {
            _actActive = false;   // lost / out-of-order chunk: give up on this message
            return;
        }

        int n = Math.Min(len - ActionHeaderLen, _actLen - _actGot);
        Buffer.BlockCopy(buf, ActionHeaderLen, _actBuf, _actGot, n);
        _actGot += n;
        _actNextSeq++;

        if (_actGot < _actLen && (flags & ActionFlagLast) == 0) return;

        _actActive = false;
        if (_actGot == _actLen && (flags & ActionFlagLast) != 0)
            OnActionReceived?.Invoke(Encoding.UTF8.GetString(_actBuf, 0, _actLen));
    }

    // ------------------------------------------------------------------
    // Config list entry (page=0xF8) and theme list entry (page=0xF6), same
    // layout: [2] seq, [3] mode, [4] index, [5] total, [6] flags (0x01 = in
    // use), [7..] name, NUL-terminated. total = 0: empty list (one entry,
    // empty name). Read thread only.
    // ------------------------------------------------------------------
    private const byte ConfigPage = 0xF8;
    private const byte ThemePage = 0xF6;

    // ------------------------------------------------------------------
    // Device log chunk (page=0xF5): [2] seq, [3] flags (0x01 first,
    // 0x02 last, 0x04 older lines dropped), [4] n, [5 .. 5+n) log bytes.
    // Read thread only.
    // ------------------------------------------------------------------
    private const byte LogPage = 0xF5;
    private System.IO.MemoryStream _logRx;
    private byte _logSeq;
    private bool _logDropped;

    private void HandleLogChunk(byte[] buf, int len)
    {
        if (len < 5) return;
        byte seq = buf[2], flags = buf[3];
        if ((flags & 0x01) != 0)
        {
            _logRx = new System.IO.MemoryStream();
            _logSeq = seq;
            _logDropped = (flags & 0x04) != 0;
        }
        else if (_logRx == null || _logSeq != seq)
            return;   // missed the start of this dump

        int n = Math.Min(buf[4], len - 5);
        if (n > 0) _logRx.Write(buf, 5, n);
        if ((flags & 0x02) == 0) return;

        var data = _logRx.ToArray();
        _logRx = null;
        OnDeviceLog?.Invoke(seq, data, _logDropped);
    }

    private sealed class ListRx
    {
        public EspConfigList List;   // list being received, null = none
        public int Total;
    }
    private readonly ListRx _cfgRx = new ListRx();
    private readonly ListRx _themeRx = new ListRx();

    private static void HandleListEntry(byte[] buf, int len, ListRx rx, Action<EspConfigList> done)
    {
        if (len < 8) return;
        byte seq = buf[2], index = buf[4], total = buf[5], flags = buf[6];

        if (index == 0)
        {
            rx.List = new EspConfigList { Seq = seq, Mode = (EspMode)buf[3] };
            rx.Total = total;
        }
        else if (rx.List == null || rx.List.Seq != seq || rx.List.Names.Count != index)
        {
            rx.List = null;   // an entry got lost: drop this list
            return;
        }

        if (rx.Total > 0)
        {
            int end = 7;
            while (end < len && buf[end] != 0) end++;
            if ((flags & 0x01) != 0) rx.List.Active = rx.List.Names.Count;
            rx.List.Names.Add(Encoding.UTF8.GetString(buf, 7, end - 7));
        }

        if (rx.Total == 0 || rx.List.Names.Count >= rx.Total)
        {
            var list = rx.List;
            rx.List = null;
            done?.Invoke(list);
        }
    }

    // ------------------------------------------------------------------
    // Read loop
    // ------------------------------------------------------------------

    private void ReadLoop(CancellationToken token)
    {
        var buf = new byte[65];
        while (!token.IsCancellationRequested)
        {
            try
            {
                int len = _stream.Read(buf, 0, buf.Length);
                if (len < 3) continue;

                byte page = buf[1];
                byte btn = buf[2];

                if (page == 0xFF)
                {
                    const byte BTN_SUBSCRIBE = 0x01;
                    const byte BTN_UNSUBSCRIBE = 0x02;
                    const byte BTN_MODE_DECK = 0x03;
                    const byte BTN_MODE_MONITOR = 0x04;
                    const byte BTN_MODE_MEDIA = 0x05;
                    const byte BTN_MODE_TOUCHPAD = 0x06;
                    const byte BTN_MODE_CANVAS = 0x07;
                    const byte BTN_MODE_MIX = 0x08;

                    if (btn == BTN_MODE_DECK || btn == BTN_MODE_MONITOR || btn == BTN_MODE_MEDIA ||
                        btn == BTN_MODE_TOUCHPAD || btn == BTN_MODE_CANVAS || btn == BTN_MODE_MIX)
                    {
                        EspMode mode = btn == BTN_MODE_MONITOR  ? EspMode.Monitor
                                     : btn == BTN_MODE_MEDIA    ? EspMode.Media
                                     : btn == BTN_MODE_TOUCHPAD ? EspMode.Touchpad
                                     : btn == BTN_MODE_CANVAS   ? EspMode.Canvas
                                     : btn == BTN_MODE_MIX      ? EspMode.Mix
                                     : EspMode.Deck;
                        _availMask = len >= 5 ? (buf[3] | (buf[4] << 8)) : 0;
                        OnModeReport?.Invoke(mode);
                    }
                    else
                        OnMonitorControl?.Invoke(btn);
                }
                else if (page == 0xFD)
                {
                    OnTouchpadReport?.Invoke(buf, len);
                }
                else if (page == 0xFC)
                {
                    OnKeyboardReport?.Invoke(buf, len);
                }
                else if (page == 0xF9)
                {
                    OnCanvasReport?.Invoke(buf, len);
                }
                else if (page == ConfigPage)
                {
                    HandleListEntry(buf, len, _cfgRx, OnConfigList);
                }
                else if (page == ThemePage)
                {
                    HandleListEntry(buf, len, _themeRx, OnThemeList);
                }
                else if (page == LogPage)
                {
                    HandleLogChunk(buf, len);
                }
                else if (page == 0xFE)
                {
                    const byte BTN_SEEK = 0x06;

                    if (btn == BTN_SEEK && len >= 7)
                    {
                        uint positionMs = (uint)(buf[3] | (buf[4] << 8) | (buf[5] << 16) | (buf[6] << 24));
                        OnMediaSeek?.Invoke(positionMs);
                    }
                    else
                    {
                        OnMediaControl?.Invoke(btn);
                    }
                }
                else if (page == 0xF7)
                {
                    // [2] status, [3..19] name, [20..32] serial (offsets +1
                    // for HidSharp's report-ID byte, see HID_DEV_* in usb_hid.h)
                    string name = ReadCString(buf, 3, 17, len);
                    string serial = ReadCString(buf, 20, 13, len);
                    OnDeviceName?.Invoke(btn == 0x00, name, serial);
                }
                else if (page == ActionPage)
                {
                    HandleActionChunk(buf, len);
                }
                else if (page == 0xFA && len >= 7)
                {
                    uint value = (uint)(buf[3] | (buf[4] << 8) | (buf[5] << 16) | (buf[6] << 24));
                    OnOtaStatus?.Invoke(btn, value);
                }
            }
            catch (TimeoutException)
            {
                continue;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"read error: {ex.Message}");
                break;
            }
        }
    }
}