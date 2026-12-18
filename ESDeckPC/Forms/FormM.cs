using ESDeckPC.Properties;
using HidSharp;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace ESDeckPC
{
    public partial class FormM : Form
    {
        // Log colours, one per category so a glance tells them apart (txtLog's
        // background is #141414). Errors from FormM itself are LogError.
        private static readonly Color LogHidOk     = Color.LimeGreen;       // HID connected
        private static readonly Color LogError     = Color.OrangeRed;       // HID disconnected, failed actions
        private static readonly Color LogDeck      = Color.Khaki;           // Deck actions, Deck mode
        private static readonly Color LogTouchpad  = Color.WhiteSmoke;      // Touchpad mode
        private static readonly Color LogMonitor   = Color.CornflowerBlue;  // Monitor mode (+ mode query)
        private static readonly Color LogMedia     = Color.MediumPurple;    // the ESP's Media mode
        private static readonly Color LogNowPlaying= Color.Plum;            // what the PC itself is playing
        private static readonly Color LogAudio     = Color.SkyBlue;         // PC audio capture
        private static readonly Color LogCanvas    = Color.Turquoise;       // Canvas mode / pages
        private static readonly Color LogOta       = Color.Orange;          // firmware update
        private static readonly Color LogStorage   = Color.Tan;             // Storage Mode switch / eject
        private static readonly Color LogDiscord   = Color.LightSlateGray;  // Discord RPC
        private static readonly Color LogMisc      = Color.Gray;            // unknown commands / modes

        // One per connected ESDeck (DeviceSession.cs). Several boards can be
        // plugged in at once; with one, everything behaves as before.
        private readonly List<DeviceSession> _sessions = new List<DeviceSession>();

        // Shared senders feed every ESDeck that subscribed (HidFanout), so the
        // sensors / media session are read once however many devices listen.
        private readonly HidFanout _monitorSubs = new HidFanout();
        private readonly HidFanout _mediaSubs = new HidFanout();
        // Canvas renders for one ESDeck at a time (one WebView2): the first one
        // in Canvas mode owns it until it leaves / disconnects.
        private readonly HidSwitch _canvasTarget = new HidSwitch();
        private DeviceSession _canvasOwner;

        // Names seen this run, by USB serial: a board in Storage Mode has no
        // HID to ask, but its card should still be listed under its name.
        private readonly Dictionary<string, string> _nameBySerial =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private MonitorSender _monitor;
        private NowPlayingWatcher _nowPlaying;
        private NowPlayingSender _nowPlayingSender;
        private NowPlayingImageSender _nowPlayingImageSender;
        private AudioLevelWatcher _audioLevel;
        private AudioLevelSender _audioLevelSender;
        private readonly TouchpadInput _touchpad = new TouchpadInput();
        private readonly KeyboardInput _keyboard = new KeyboardInput();
        private bool _forceClose = false;
        private ToolStripDropDownButton _tsMenuDevice;          // Device menu, rebuilt on open (BuildDeviceItems)
        private readonly List<ToolStripItem> _trayDeviceItems = new List<ToolStripItem>();   // same, in the tray menu
        private ToolStripMenuItem _trayCanvas;                  // tray device items go right above this
        private DeviceSession _cfgPendingSession;     // device whose config list is awaited; null = none
        private ToolStripMenuItem _cfgPendingMenu;    // Config menu waiting for that list; null = none
        private readonly System.Windows.Forms.Timer _cfgTimeout = new System.Windows.Forms.Timer { Interval = 1500 };
        // Global hotkeys (Hotkeys... on the toolbar), kept in the user settings.
        private GlobalHotkeys _hotkeys;
        private List<HotkeyBinding> _hotkeyList = new List<HotkeyBinding>();
        private List<HotkeyBinding> _hotkeyFailed = new List<HotkeyBinding>();

        // Device > Save Log...: the device whose log is being read; null = none
        private DeviceSession _logPendingSession;
        private readonly System.Windows.Forms.Timer _logTimeout = new System.Windows.Forms.Timer { Interval = 10000 };   // 64KB takes ~2 s

        private DeviceSession _themePendingSession;   // device whose theme list is awaited; null = none
        private ToolStripMenuItem _themePendingMenu;  // Theme menu waiting for that list; null = none
        private readonly System.Windows.Forms.Timer _themeTimeout = new System.Windows.Forms.Timer { Interval = 1500 };
        private Icon _trayIconOn;    // normal app icon
        private Icon _trayIconOff;   // grayed copy, shown while ESDeck isn't connected
        private CanvasLink _canvas;
        private FormCanvasWindow _canvasWindow;

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr,
                                                        ref int attrValue, int attrSize);
        private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;

        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
        private static extern int SetWindowTheme(IntPtr hwnd, string pszSubAppName, string pszSubIdList);

        // Log box scrollbar: dark instead of the default white one (same
        // trick as FormMediaEditor's settings panel). Windows 10 1809+.
        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            SetWindowTheme(txtLog.Handle, "DarkMode_Explorer", null);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int value = 1;
            DwmSetWindowAttribute(this.Handle, DWMWA_USE_IMMERSIVE_DARK_MODE,
                                  ref value, sizeof(int));
        }

        public FormM()
        {
            InitializeComponent();

            // Device: per-ESDeck items (firmware update, mode, config, name),
            // rebuilt every time it opens -- see BuildDeviceItems.
            _tsMenuDevice = new ToolStripDropDownButton("Device")
            {
                ShowDropDownArrow = false,
                ForeColor = Color.FromArgb(220, 220, 220),
            };
            _tsMenuDevice.DropDown.Opening += (s, e) => RebuildToolbarDevice();
            toolStrip.Items.Insert(toolStrip.Items.IndexOf(tsSep1), _tsMenuDevice);

            var tsBtnHotkeys = new ToolStripButton("Hotkeys")
            {
                ForeColor = Color.FromArgb(220, 220, 220),
            };
            tsBtnHotkeys.Click += (s, e) => EditHotkeys();
            toolStrip.Items.Insert(toolStrip.Items.IndexOf(tsSep1), tsBtnHotkeys);

            // Modes: every mode's editor in one menu (the designer's
            // Deck / Monitor / Media / TouchPad buttons are folded in here),
            // plus Canvas, which is set up entirely on the PC.
            var tsMenuModes = new ToolStripDropDownButton("Modes")
            {
                ShowDropDownArrow = false,
                ForeColor = Color.FromArgb(220, 220, 220),
            };
            void foldIn(ToolStripDropDownButton oldBtn, ToolStripMenuItem edit, string text)
            {
                edit.Text = text;
                tsMenuModes.DropDownItems.Add(edit);   // moves it out of the old button
                toolStrip.Items.Remove(oldBtn);
            }
            foldIn(tsMenuDeck, tsMenuDeckEdit, "Deck Editor...");
            foldIn(tsMenuMonitor, tsMenuMonitorEdit, "Monitor Editor...");
            foldIn(tsMenuMeida, tsMenuMediaEdit, "Media Editor...");
            foldIn(tsMenuTouchpad, tsMenuTouchpadEdit, "Touchpad Editor...");
            tsMenuModes.DropDownItems.Add("Mix Editor...", null, (s, e) => SingleWindow.Show(() => new FormMixEditor()));
            tsMenuModes.DropDownItems.Add("Canvas Editor...", null, (s, e) => SingleWindow.Show(() => new FormCanvasEditor(_canvas?.Bridge)));
            tsMenuModes.DropDownItems.Add(new ToolStripSeparator());
            tsMenuModes.DropDownItems.Add("Canvas Window...", null, (s, e) => ShowCanvasWindow());
            tsMenuModes.DropDownItems.Add(new ToolStripSeparator());   // page-making tools below
            tsMenuModes.DropDownItems.Add("Open Canvas Folder", null, (s, e) =>
            {
                CanvasPaths.Ensure();
                Process.Start("explorer.exe", $"\"{CanvasPaths.Root}\"");
            });
            tsMenuModes.DropDownItems.Add("Canvas DevTools", null, (s, e) => _canvas.OpenDevTools());
            toolStrip.Items.Insert(0, tsMenuModes);

            var darkRenderer = new DarkToolStripRenderer(new DarkColorTable());
            ToolStripManager.Renderer = darkRenderer;
            toolStrip.Renderer = darkRenderer;

            foreach (ToolStripItem item in toolStrip.Items)
            {
                if (item is ToolStripDropDownButton btn)
                {
                    btn.DropDown.Renderer = darkRenderer;
                    btn.DropDown.Opening += (s, e) =>
                    {
                        if (s is ToolStripDropDown dd)
                            dd.Renderer = darkRenderer;
                    };
                    foreach (ToolStripItem sub in btn.DropDownItems)
                        sub.ForeColor = Color.FromArgb(220, 220, 220);
                }
            }

            trayMenu.Renderer = darkRenderer;
            foreach (ToolStripItem item in trayMenu.Items)
                item.ForeColor = Color.FromArgb(220, 220, 220);

            Icon = Resources.playstation;

            // Canvas mode: HTML pages rendered here, shown on the ESP that
            // owns Canvas (_canvasTarget, see CanvasClaim).
            _canvas = new CanvasLink(_canvasTarget, this);
            _canvas.OnLog += msg => AppendLog(msg, LogCanvas);
            _cfgTimeout.Tick += ConfigTimeout_Tick;
            _themeTimeout.Tick += ThemeTimeout_Tick;
            _logTimeout.Tick += LogTimeout_Tick;

            _monitor = new MonitorSender(_monitorSubs);
            _monitor.OnLog += msg => AppendLog(msg, LogMonitor);

            // Media mode Now Playing: watches Windows Media Session locally,
            // sender pushes position/duration/playing to the ESP over HID
            // (CMD_NOWPLAYING_PROGRESS=0x06) while the ESP is on the Media
            // page (subscribe/unsubscribe via OnMediaControl below).
            // Title/artist are not part of this protocol yet -- see
            // doc/ESDeck_Media模式開發筆記.md 第 4 節.
            _nowPlaying = new NowPlayingWatcher();
            _nowPlaying.OnLog += msg => AppendLog(msg, LogNowPlaying);   // the PC's own playback (also feeds Canvas)
            _nowPlaying.Start();
            _canvas.Bridge.Attach(_monitor, _nowPlaying);   // esdeck.stats() / esdeck.media() for Canvas pages

            _nowPlayingSender = new NowPlayingSender(_mediaSubs, _nowPlaying);
            _nowPlayingSender.OnLog += msg => AppendLog(msg, LogMedia);

            // Cover art + PC-rendered title/artist strip (CJK text, no
            // on-device font) -- sent on track change only, not a fixed
            // cadence like the senders above. Shares the same Subscribe()/
            // Unsubscribe() gating as Now Playing (see MediaSubscribe).
            _nowPlayingImageSender = new NowPlayingImageSender(_mediaSubs, _nowPlaying);
            _nowPlayingImageSender.OnLog += msg => AppendLog(msg, LogMedia);

            // Send immediately on a real state change (play/pause/seek/
            // track change -- from the ESP's own buttons or anything else)
            // instead of waiting out the rest of the 1s cycle, so the ESP's
            // icon updates promptly rather than up to ~1s late.
            _nowPlaying.OnStateChanged += () => _nowPlayingSender.Nudge();

            // Media mode audio visualization: WASAPI loopback volume level,
            // sent to the ESP sidebar VU-meter bar (CMD_AUDIO_LEVEL=0x07)
            // while the ESP is on the Media page, same subscribe channel as
            // Now Playing. Single-value "簡單版" only -- see
            // doc/ESDeck_Media模式開發筆記.md 第 5 節.
            _audioLevel = new AudioLevelWatcher();
            _audioLevel.OnLog += msg => AppendLog(msg, LogAudio);
            _audioLevel.Start();

            _audioLevelSender = new AudioLevelSender(_mediaSubs, _audioLevel);
            _audioLevelSender.OnLog += msg => AppendLog(msg, LogMedia);   // part of the ESP's Media mode

            tsBtnClearLog.Click += tsBtnClearLog_Click;

            // Tray: icon shows the connection (gray = no ESDeck connected);
            // the Device menu's items are repeated here, rebuilt on open.
            _trayIconOn  = this.Icon ?? SystemIcons.Application;
            _trayIconOff = MakeGrayIcon(_trayIconOn);
            trayMenu.Opening += (s, e) => RebuildTrayDevice();
            _trayCanvas = new ToolStripMenuItem("Canvas Window")
            {
                ForeColor = Color.FromArgb(220, 220, 220),
            };
            _trayCanvas.Click += (s, e) => ShowCanvasWindow();
            trayMenu.Items.Insert(trayMenu.Items.IndexOf(trayMenuSep), _trayCanvas);
            RebuildToolbarDevice();
            RebuildTrayDevice();
            UpdateHidStatus();

            _hotkeys = new GlobalHotkeys();
            _hotkeys.Pressed += RunHotkey;
            ApplyHotkeys(HotkeyBinding.Load());

            DiscordRpcClient.Instance.ConnectionChanged +=
                connected => SetDiscordStatus(connected);
            DiscordRpcClient.Instance.LogMessage +=
                msg => AppendLog(msg, LogDiscord);
            _ = DiscordRpcClient.Instance.ConnectAsync();
        }

        // ------------------------------------------------------------------
        // HID poll timer -- every ESDeck plugged in gets its own session.
        // Boards are told apart by their HID device path while connected;
        // the USB serial (MAC) and the name only label them.
        // ------------------------------------------------------------------

        private void timerHid_Tick(object sender, EventArgs e)
        {
            var devices = HidReceiver.FindVendorDevices();
            var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in devices) present.Add(d.DevicePath);

            foreach (var s in _sessions.ToArray())
                if (!present.Contains(s.Path))
                    RemoveSession(s);

            foreach (var s in _sessions)
            {
                /* Background time correction, independent of mode/subscribe
                 * state — the ESP free-runs its own clock between syncs
                 * (sys_clock.c) but this keeps it honest even outside
                 * Monitor mode, which already gets its own once-a-second
                 * stream from MonitorSender's worker loop while subscribed. */
                _monitor.SendTimeNow(s.Receiver);

                // Name reply lost (the device was busy right after connect):
                // ask again, a few times -- older firmware never answers.
                if (s.Name == null && !s.OtaRunning && s.NameQueries < NameQueryMax)
                {
                    s.NameQueries++;
                    s.Receiver.SendNameQuery();
                }
            }

            foreach (var d in devices)
            {
                if (_sessions.Exists(x => string.Equals(x.Path, d.DevicePath, StringComparison.OrdinalIgnoreCase)))
                    continue;
                AddSession(d);   // open failed: tried again next tick
            }
        }

        private const int NameQueryMax = 3;   // connect + 2 retries on the poll tick

        private void AddSession(HidDevice device)
        {
            var s = new DeviceSession(device);
            if (!s.Receiver.Open(device)) return;

            var r = s.Receiver;
            r.OnActionReceived += json => OnActionReceived(s, json);
            r.OnOtaStatus += s.Ota.HandleStatus;
            s.Ota.OnLog += msg => Log(s, msg, LogOta);
            int lastLoggedPct = -10;
            s.Ota.OnProgress += pct =>
            {
                if (pct >= lastLoggedPct + 10 || pct == 100)
                {
                    lastLoggedPct = pct - pct % 10;
                    Log(s, $"OTA: {pct}%", LogOta);
                }
                if (pct == 0) lastLoggedPct = 0;
            };
            r.OnMonitorControl += cmd => OnMonitorControl(s, cmd);
            r.OnMediaControl += cmd => OnMediaControl(s, cmd);
            r.OnMediaSeek += ms => OnMediaSeek(s, ms);
            r.OnModeReport += mode => OnModeReport(s, mode);
            r.OnConfigList += list => OnConfigList(s, list);
            r.OnThemeList += list => OnThemeList(s, list);
            r.OnDeviceLog += (seq, data, dropped) => OnDeviceLog(s, seq, data, dropped);
            r.OnDeviceName += (ok, name, serial) => OnDeviceName(s, ok, name);
            // Touchpad mode: handled on the HID read thread, no UI hop.
            r.OnTouchpadReport += _touchpad.Process;
            // Mini keyboard: same, VK-based SendInput so the IME works.
            r.OnKeyboardReport += _keyboard.Process;
            r.OnCanvasReport += (buf, len) => OnCanvasReport(s, buf, len);

            r.StartListening();
            _sessions.Add(s);

            string sn = string.IsNullOrEmpty(s.Serial) ? "?" : s.Serial;
            Log(s, $"HID connected (S/N {sn})", LogHidOk);
            UpdateHidStatus();

            /* Send current time immediately on connect so the ESP has a
             * valid clock right away; the poll tick keeps correcting it. */
            _monitor.SendTimeNow(r);

            /* Query ESP for current mode — reply arrives via OnModeReport.
             * Name query: older firmware doesn't answer (Label falls back). */
            r.SendModeQuery();
            r.SendNameQuery();
            s.NameQueries = 1;
            Log(s, "HID: sent mode / name query", LogMisc);
        }

        private void RemoveSession(DeviceSession s)
        {
            MonitorUnsubscribe(s);
            MediaUnsubscribe(s);
            s.Receiver.Stop();
            if (_canvasOwner == s)
            {
                _canvas.OnDisconnected();
                CanvasRelease(s);
            }
            _touchpad.ReleaseAll();   // unplugged mid-drag: don't leave a button held
            _keyboard.ReleaseAll();   // ...or a key / modifier
            if (_cfgPendingSession == s)
            {
                _cfgPendingSession = null;
                _cfgPendingMenu = null;
                _cfgTimeout.Stop();
            }
            if (_logPendingSession == s)
            {
                _logPendingSession = null;
                _logTimeout.Stop();
            }
            if (_themePendingSession == s)
            {
                _themePendingSession = null;
                _themePendingMenu = null;
                _themeTimeout.Stop();
            }
            _sessions.Remove(s);
            if (s.StorageRequested)
                Log(s, "Storage: entered Storage Mode", LogStorage);
            else
                Log(s, "HID disconnected", LogError);
            UpdateHidStatus();
        }

        private void UpdateHidStatus()
        {
            int n = _sessions.Count;
            ssLblHid.Text = n == 0 ? "HID: Disconnected"
                          : n == 1 ? "HID: Connected"
                          : $"HID: {n} connected";
            ssLblHid.ForeColor = n == 0 ? Color.Red : Color.Green;
            SetTrayConnected(n);
        }

        // ------------------------------------------------------------------
        // Monitor / Media subscriptions: shared senders, per-device membership
        // ------------------------------------------------------------------

        private void MonitorSubscribe(DeviceSession s)
        {
            _monitorSubs.Add(s.Receiver);
            _monitor.Subscribe();   // no-op if already running for another device
        }

        private void MonitorUnsubscribe(DeviceSession s)
        {
            if (_monitorSubs.Remove(s.Receiver) && _monitorSubs.Count == 0)
                _monitor.Unsubscribe();
        }

        private void MediaSubscribe(DeviceSession s)
        {
            _mediaSubs.Add(s.Receiver);
            _nowPlayingSender.Subscribe();
            _audioLevelSender.Subscribe();
            _nowPlayingImageSender.Subscribe();   // (re)sends the current cover / info to every subscriber
        }

        private void MediaUnsubscribe(DeviceSession s)
        {
            if (_mediaSubs.Remove(s.Receiver) && _mediaSubs.Count == 0)
            {
                _nowPlayingSender.Unsubscribe();
                _audioLevelSender.Unsubscribe();
                _nowPlayingImageSender.Unsubscribe();
            }
        }

        // ------------------------------------------------------------------
        // Canvas ownership: one ESDeck at a time. UI thread only.
        // ------------------------------------------------------------------

        private bool CanvasClaim(DeviceSession s)
        {
            if (_canvasOwner == s) return true;
            if (_canvasOwner != null)
            {
                if (!s.CanvasRefusedLogged)
                {
                    s.CanvasRefusedLogged = true;
                    Log(s, $"Canvas: in use by {_canvasOwner.Label}, not shown here", LogError);
                }
                return false;
            }
            _canvasOwner = s;
            _canvasTarget.Target = s.Receiver;
            s.CanvasRefusedLogged = false;
            return true;
        }

        /// <summary>s stops using Canvas (caller has already deactivated
        /// CanvasLink). Another device waiting in Canvas mode gets it: a
        /// mode query makes it ask for its page again (REQ_SYNC).</summary>
        private void CanvasRelease(DeviceSession s)
        {
            if (_canvasOwner != s) return;
            _canvasOwner = null;
            _canvasTarget.Target = null;

            foreach (var other in _sessions)
            {
                if (other == s || other.Mode != HidReceiver.EspMode.Canvas || other.OtaRunning) continue;
                other.CanvasRefusedLogged = false;
                other.Receiver.SendModeQuery();
                break;
            }
        }

        /// <summary>s switched to another mode / is busy: if it had Canvas, let it go.</summary>
        private void CanvasLeave(DeviceSession s, string why)
        {
            if (_canvasOwner != s) return;
            _canvas.Deactivate(why);
            CanvasRelease(s);
        }

        private void OnCanvasReport(DeviceSession s, byte[] buf, int len)
        {
            // Read thread; the buffer is reused after return. Ownership is
            // decided on the UI thread, then CanvasLink takes it from there.
            var copy = new byte[len];
            Buffer.BlockCopy(buf, 0, copy, 0, len);
            this.BeginInvoke((Action)(() =>
            {
                if (!_sessions.Contains(s) || s.OtaRunning) return;
                if (CanvasClaim(s)) _canvas.HandleReport(copy, len);
            }));
        }

        // ------------------------------------------------------------------
        // Deck action (fired from the HID read thread). The ESP carries the
        // deck config and sends the pressed button as JSON -- label +
        // action fields -- so nothing is looked up on the PC side.
        // ------------------------------------------------------------------

        private void OnActionReceived(DeviceSession s, string json)
        {
            this.BeginInvoke((Action)(() =>
            {
                CanvasLeave(s, "ESP switched to Deck");   // in case its "leave" got lost
                DeckButton button;
                try
                {
                    button = Newtonsoft.Json.JsonConvert.DeserializeObject<DeckButton>(json);
                }
                catch (Exception ex)
                {
                    Log(s, $"Deck: bad action JSON ({ex.Message})", LogError);
                    return;
                }
                if (button == null) return;

                string result = ActionExecutor.Run(button);
                string label = string.IsNullOrEmpty(button.Label) ? "?" : button.Label;
                Log(s, $"Deck: [{label}] {result}",
                    result.Contains("failed") ? LogError : LogDeck);
            }));
        }

        // ------------------------------------------------------------------
        // Monitor control event (page=0xFF from ESP, fired from background thread)
        // ------------------------------------------------------------------

        private void OnMonitorControl(DeviceSession s, byte cmd)
        {
            const byte SUBSCRIBE = 0x01;
            const byte UNSUBSCRIBE = 0x02;

            this.BeginInvoke((Action)(() =>
            {
                if (!_sessions.Contains(s)) return;
                switch (cmd)
                {
                    case SUBSCRIBE:
                        CanvasLeave(s, "ESP switched to Monitor");   // in case its "leave" got lost
                        Log(s, "Monitor: subscribed", LogMonitor);
                        MonitorSubscribe(s);
                        break;

                    case UNSUBSCRIBE:
                        Log(s, "Monitor: unsubscribed", LogMonitor);
                        MonitorUnsubscribe(s);
                        break;

                    default:
                        Log(s, $"Monitor: unknown cmd 0x{cmd:X2}", LogMisc);
                        break;
                }
            }));
        }

        // ------------------------------------------------------------------
        // Media control event (page=0xFE from ESP, fired from background thread)
        // ------------------------------------------------------------------

        private void OnMediaControl(DeviceSession s, byte cmd)
        {
            const byte SUBSCRIBE = 0x01;
            const byte UNSUBSCRIBE = 0x02;
            const byte PLAY_PAUSE = 0x03;
            const byte NEXT = 0x04;
            const byte PREV = 0x05;

            this.BeginInvoke((Action)(() =>
            {
                if (!_sessions.Contains(s)) return;
                switch (cmd)
                {
                    case SUBSCRIBE:
                        CanvasLeave(s, "ESP switched to Media");   // in case its "leave" got lost
                        Log(s, "Media: subscribed", LogMedia);
                        MediaSubscribe(s);
                        break;

                    case UNSUBSCRIBE:
                        Log(s, "Media: unsubscribed", LogMedia);
                        MediaUnsubscribe(s);
                        break;

                    case PLAY_PAUSE:
                        _nowPlaying.TogglePlayPause();
                        Log(s, "Media: play/pause (from ESP)", LogMedia);
                        break;

                    case NEXT:
                        _nowPlaying.Next();
                        Log(s, "Media: next (from ESP)", LogMedia);
                        break;

                    case PREV:
                        _nowPlaying.Previous();
                        Log(s, "Media: prev (from ESP)", LogMedia);
                        break;

                    default:
                        Log(s, $"Media: unknown cmd 0x{cmd:X2}", LogMisc);
                        break;
                }
            }));
        }

        private void OnMediaSeek(DeviceSession s, uint positionMs)
        {
            this.BeginInvoke((Action)(() =>
            {
                _nowPlaying.SeekTo(TimeSpan.FromMilliseconds(positionMs));
                Log(s, $"Media: seek to {TimeSpan.FromMilliseconds(positionMs):hh\\:mm\\:ss} (from ESP)", LogMedia);
            }));
        }

        private void OnModeReport(DeviceSession s, HidReceiver.EspMode mode)
        {
            this.BeginInvoke((Action)(() =>
            {
                if (!_sessions.Contains(s)) return;
                s.Mode = mode;   // ticks the current mode in Device > Mode
                if (mode != HidReceiver.EspMode.Canvas)
                {
                    s.CanvasRefusedLogged = false;
                    if (_canvasOwner == s)
                    {
                        _canvas.OnModeReport(mode);
                        CanvasRelease(s);
                    }
                }
                if (s.Name == null) s.Receiver.SendNameQuery();   // lost / not yet answered: ask again

                switch (mode)
                {
                    case HidReceiver.EspMode.Canvas:
                        Log(s, "Canvas: ESP in canvas mode", LogCanvas);
                        if (!s.OtaRunning && CanvasClaim(s)) _canvas.OnModeReport(mode);
                        break;

                    case HidReceiver.EspMode.Monitor:
                        Log(s, "Monitor: ESP in monitor mode, subscribed", LogMonitor);
                        MonitorSubscribe(s);
                        break;

                    case HidReceiver.EspMode.Media:
                        // Covers the case where the ESP was already on the
                        // Media page before this app started (or restarted)
                        // -- ESP already sent its one-shot subscribe while
                        // nothing was listening, so without this the PC side
                        // would never start sending and the ESP would be
                        // stuck showing its own local fake-data fallback.
                        Log(s, "Media: ESP in media mode, subscribed", LogMedia);
                        MediaSubscribe(s);
                        break;

                    case HidReceiver.EspMode.Touchpad:
                        Log(s, "Touchpad: ESP in touchpad mode", LogTouchpad);
                        break;

                    case HidReceiver.EspMode.Deck:
                        Log(s, "Deck: ESP in deck mode", LogDeck);
                        break;

                    case HidReceiver.EspMode.Mix:
                        // Its Monitor / Media subscriptions come from the ESP
                        // itself (it repeats them after this query).
                        Log(s, "Mix: ESP in mix mode", LogMisc);
                        break;

                    default:
                        // a mode this build doesn't know yet (newer firmware)
                        Log(s, $"Mode: ESP reported unknown mode {(int)mode}", LogMisc);
                        break;
                }
            }));
        }

        private void OnDeviceName(DeviceSession s, bool accepted, string name)
        {
            this.BeginInvoke((Action)(() =>
            {
                if (!_sessions.Contains(s)) return;
                string old = s.Label;
                bool first = s.Name == null;
                s.Name = string.IsNullOrEmpty(name) ? null : name;
                if (s.Name != null && s.Serial.Length == 12)
                    _nameBySerial[s.Serial] = s.Name;
                if (!accepted)
                    Log(s, "Name: rejected by the device", LogError);
                else if (first)
                    Log(s, old == s.Label ? "Name: reported" : $"Name: reported (was shown as {old})", LogMisc);
                else if (old != s.Label)
                    Log(s, $"Name: renamed from {old}", LogMisc);
            }));
        }

        // ------------------------------------------------------------------
        // Toolbar handlers
        // ------------------------------------------------------------------

        private void tsBtnClearLog_Click(object sender, EventArgs e)
        {
            txtLog.Clear();
        }

        private void tsMenuDeckEdit_Click(object sender, EventArgs e)
        {
            SingleWindow.Show(() => new FormDeckEditor());   // already open: brought to the front
        }

        // ------------------------------------------------------------------
        // Device menu (toolbar) and the same items in the tray. Rebuilt every
        // time it opens: one ESDeck (or none) = a flat list, as before; two or
        // more = one submenu per device ("name — mode"), plus Update / Identify All.
        // ------------------------------------------------------------------
        private static readonly Color MenuFore = Color.FromArgb(220, 220, 220);

        private static ToolStripMenuItem MenuEntry(string text, EventHandler click = null, bool enabled = true)
        {
            var item = new ToolStripMenuItem(text) { ForeColor = MenuFore, Enabled = enabled };
            if (click != null) item.Click += click;
            return item;
        }

        private void RebuildToolbarDevice()
        {
            var old = new List<ToolStripItem>();
            foreach (ToolStripItem item in _tsMenuDevice.DropDownItems) old.Add(item);
            _tsMenuDevice.DropDownItems.Clear();
            foreach (var item in old) item.Dispose();   // submenus own a dropdown window each
            foreach (var item in BuildDeviceItems())
                _tsMenuDevice.DropDownItems.Add(item);
        }

        private void RebuildTrayDevice()
        {
            foreach (var item in _trayDeviceItems)
            {
                trayMenu.Items.Remove(item);
                item.Dispose();
            }
            _trayDeviceItems.Clear();
            int at = trayMenu.Items.IndexOf(_trayCanvas);
            foreach (var item in BuildDeviceItems())
            {
                trayMenu.Items.Insert(at++, item);
                _trayDeviceItems.Add(item);
            }
        }

        private List<ToolStripItem> BuildDeviceItems()
        {
            var items = new List<ToolStripItem>();
            var cards = EsDeckDrive.FindCards();
            bool inStorage = cards.Count > 0;

            if (_sessions.Count == 0)
            {
                items.Add(MenuEntry("Firmware Update...", enabled: false));
                if (!inStorage)
                {
                    items.Add(new ToolStripSeparator());
                    items.Add(MenuEntry("Mode", enabled: false));
                    items.Add(MenuEntry("Config", enabled: false));
                }
            }
            else if (_sessions.Count == 1)
            {
                items.AddRange(BuildSessionItems(_sessions[0]));
            }
            else
            {
                foreach (var s in _sessions)
                {
                    string mode = s.Mode?.ToString() ?? "?";
                    var sub = MenuEntry($"{s.Label.Replace("&", "&&")} — {mode}");
                    foreach (var item in BuildSessionItems(s))
                        sub.DropDownItems.Add(item);
                    items.Add(sub);
                }
                items.Add(new ToolStripSeparator());
                items.Add(MenuEntry("Firmware Update All...", (o, e) => FirmwareUpdateAll(),
                                    _sessions.Exists(x => !x.OtaRunning)));
                items.Add(MenuEntry("Identify All", (o, e) =>
                {
                    foreach (var s in _sessions) Identify(s);
                }));
            }

            // Storage Mode: one Finish & Restart per card (named after its
            // board when known), plus Finish All with two or more.
            if (inStorage)
            {
                items.Add(new ToolStripSeparator());
                foreach (var c in cards)
                {
                    var card = c;
                    items.Add(MenuEntry($"Finish && Restart: {CardLabel(card).Replace("&", "&&")}",
                                        (o, e) => FinishStorage(new List<EsDeckDrive.Card> { card })));
                }
                if (cards.Count > 1)
                    items.Add(MenuEntry("Finish All && Restart", (o, e) => FinishStorage(cards)));
            }
            return items;
        }

        private List<ToolStripItem> BuildSessionItems(DeviceSession s)
        {
            bool idle = !s.OtaRunning;
            var items = new List<ToolStripItem>
            {
                MenuEntry("Firmware Update...", (o, e) => FirmwareUpdate(s), idle),
                new ToolStripSeparator(),
            };

            var mode = BuildModeMenu(s);
            mode.Enabled = idle;
            items.Add(mode);
            var cfg = BuildConfigMenu(s);
            cfg.Enabled = idle && s.Mode != null;
            items.Add(cfg);
            var theme = BuildThemeMenu(s);
            // Canvas has no theme: its icons come from here
            theme.Enabled = idle && s.Mode != null && s.Mode != HidReceiver.EspMode.Canvas;
            items.Add(theme);

            items.Add(new ToolStripSeparator());
            items.Add(MenuEntry("Rename...", (o, e) => Rename(s), idle));
            items.Add(MenuEntry("Identify", (o, e) => Identify(s), idle));
            items.Add(MenuEntry("Save Log...", (o, e) => SaveDeviceLog(s), idle && _logPendingSession == null));
            return items;
        }

        // ------------------------------------------------------------------
        // Device > Mode: switch the ESP's UI mode from the PC (HID command
        // 0x0F, same switch as Settings > Mode on the device), or to Storage
        // Mode (its own command 0x0E -- USB becomes a drive, one-way). In
        // Storage Mode there's no HID to switch with; "Finish & Restart"
        // ejects the drive and the firmware restarts into HID in its
        // boot-default mode.
        // ------------------------------------------------------------------
        private static readonly HidReceiver.EspMode[] ModeOrder =
        {
            HidReceiver.EspMode.Deck, HidReceiver.EspMode.Monitor, HidReceiver.EspMode.Media,
            HidReceiver.EspMode.Touchpad, HidReceiver.EspMode.Canvas, HidReceiver.EspMode.Mix,
        };

        private ToolStripMenuItem BuildModeMenu(DeviceSession s)
        {
            var menu = MenuEntry("Mode");
            // Modes the device can't enter right now (no SD card: Deck /
            // Monitor / Storage) are grayed out -- it reports them with its
            // mode reply; older firmware doesn't, then everything is on.
            foreach (var m in ModeOrder)
            {
                var mode = m;
                bool ok = s.Receiver.ModeAvailable(m);
                var item = MenuEntry(m.ToString(), (o, e) => SwitchMode(s, mode), ok);
                item.Checked = s.Mode == m;
                menu.DropDownItems.Add(item);
            }
            menu.DropDownItems.Add(new ToolStripSeparator());
            bool storageOk = s.Receiver.StorageAvailable;
            menu.DropDownItems.Add(MenuEntry("Storage", (o, e) => StorageMode(s), storageOk));
            return menu;
        }

        private void SwitchMode(DeviceSession s, HidReceiver.EspMode mode)
        {
            if (!_sessions.Contains(s) || s.OtaRunning || s.Mode == mode) return;
            if (!s.Receiver.ModeAvailable(mode)) return;   // grayed out in the menu anyway
            if (s.Receiver.SendMode(mode))
                Log(s, $"Mode: switch to {mode} requested", LogMisc);
            else
                Log(s, $"Mode: failed to send the switch to {mode}", LogError);
        }

        // ------------------------------------------------------------------
        // Device > Config: the current mode's configs, picked the same as
        // Select Config on the device. Deck / Monitor / Media / Touchpad: the
        // ESP sends the json files on its SD card each time the menu opens.
        // Canvas: its configs live here, so it's the Canvas folder's list.
        // ------------------------------------------------------------------
        private ToolStripMenuItem BuildConfigMenu(DeviceSession s)
        {
            var menu = MenuEntry("Config");
            menu.DropDownItems.Add(ConfigInfoItem("Loading..."));   // keeps the submenu arrow
            menu.DropDownOpening += (o, e) => FillConfigMenu(menu, s);
            return menu;
        }

        private static ToolStripMenuItem ConfigInfoItem(string text) =>
            new ToolStripMenuItem(text) { Enabled = false, ForeColor = MenuFore };

        private static void ShowConfigInfo(ToolStripMenuItem menu, string text)
        {
            ReplaceDropDownItems(menu, new List<ToolStripItem> { ConfigInfoItem(text) });
        }

        /// <summary>
        /// Swaps a submenu's items without ever leaving it empty: new ones in
        /// first, then the old ones out. A submenu that's open and briefly has
        /// no items gets hidden and re-shown by WinForms without being placed
        /// again -- it then pops up at the top-left of the screen (seen with
        /// one config: "Loading..." -> one name, same height, no relayout).
        /// </summary>
        private static void ReplaceDropDownItems(ToolStripMenuItem menu, IList<ToolStripItem> items)
        {
            var old = new List<ToolStripItem>();
            foreach (ToolStripItem it in menu.DropDownItems) old.Add(it);

            menu.DropDown.SuspendLayout();
            foreach (var it in items) menu.DropDownItems.Add(it);
            foreach (var it in old)
            {
                menu.DropDownItems.Remove(it);
                it.Dispose();
            }
            menu.DropDown.ResumeLayout(true);
        }

        private static ToolStripMenuItem ConfigItem(string name, bool active, Action click)
        {
            var item = new ToolStripMenuItem(name.Replace("&", "&&")) { ForeColor = MenuFore, Checked = active };
            item.Click += (s, e) => click();
            return item;
        }

        private void FillConfigMenu(ToolStripMenuItem menu, DeviceSession s)
        {
            if (s.Mode == HidReceiver.EspMode.Canvas)
            {
                List<string> names;
                try { names = CanvasPaths.ListConfigs(); }
                catch { names = new List<string>(); }
                if (names.Count == 0) { ShowConfigInfo(menu, "(no configs)"); return; }

                string active = CanvasPaths.ActiveConfigName;
                var items = new List<ToolStripItem>();
                foreach (var n in names)
                {
                    string name = n;
                    bool isActive = string.Equals(name, active, StringComparison.OrdinalIgnoreCase);
                    items.Add(ConfigItem(name, isActive, () => SelectCanvasConfig(name, isActive)));
                }
                ReplaceDropDownItems(menu, items);
                return;
            }

            ShowConfigInfo(menu, "Loading...");
            _cfgTimeout.Stop();
            s.CfgSeq++;
            if (!_sessions.Contains(s) || !s.Receiver.SendConfigListRequest(s.CfgSeq))
            {
                _cfgPendingSession = null;
                _cfgPendingMenu = null;
                ShowConfigInfo(menu, "(no answer)");
                return;
            }
            _cfgPendingSession = s;
            _cfgPendingMenu = menu;
            _cfgTimeout.Start();
        }

        private void OnConfigList(DeviceSession s, HidReceiver.EspConfigList list)
        {
            this.BeginInvoke((Action)(() =>
            {
                if (_cfgPendingMenu == null || _cfgPendingSession != s || list.Seq != s.CfgSeq)
                    return;   // answer to an older request, or another device's
                var menu = _cfgPendingMenu;
                _cfgPendingMenu = null;
                _cfgPendingSession = null;
                _cfgTimeout.Stop();
                if (menu.IsDisposed) return;   // menu closed and rebuilt meanwhile

                if (list.Names.Count == 0) { ShowConfigInfo(menu, "(no configs)"); return; }
                var items = new List<ToolStripItem>();
                for (int i = 0; i < list.Names.Count; i++)
                {
                    string name = list.Names[i];
                    bool isActive = i == list.Active;
                    var mode = list.Mode;
                    items.Add(ConfigItem(name, isActive, () => SelectEspConfig(s, mode, name, isActive)));
                }
                ReplaceDropDownItems(menu, items);
            }));
        }

        private void ConfigTimeout_Tick(object sender, EventArgs e)
        {
            _cfgTimeout.Stop();
            if (_cfgPendingMenu == null) return;
            if (!_cfgPendingMenu.IsDisposed)
                ShowConfigInfo(_cfgPendingMenu, "(no answer)");   // not connected, or firmware without this command
            _cfgPendingMenu = null;
            _cfgPendingSession = null;
        }

        private void SelectEspConfig(DeviceSession s, HidReceiver.EspMode mode, string name, bool isActive)
        {
            if (isActive || !_sessions.Contains(s) || s.OtaRunning) return;
            if (s.Mode != mode)
            {
                Log(s, $"Config: ESP left {mode}, {name} not applied", LogError);
                return;
            }
            if (s.Receiver.SendConfigSelect(mode, name))
                Log(s, $"Config: switch {mode} to {name} requested", LogMisc);
            else
                Log(s, $"Config: failed to send {name}", LogError);
        }

        // ------------------------------------------------------------------
        // Device > Theme: the current mode's side icon theme, picked the same
        // as Select Theme on the device. The ESP sends the themes on its SD
        // card each time the menu opens; "(Default)" is added here (it's no
        // theme, so the ESP doesn't list it). Not for Canvas.
        // ------------------------------------------------------------------
        private const string ThemeDefaultLabel = "(Default)";

        private ToolStripMenuItem BuildThemeMenu(DeviceSession s)
        {
            var menu = MenuEntry("Theme");
            menu.DropDownItems.Add(ConfigInfoItem("Loading..."));   // keeps the submenu arrow
            menu.DropDownOpening += (o, e) => FillThemeMenu(menu, s);
            return menu;
        }

        private void FillThemeMenu(ToolStripMenuItem menu, DeviceSession s)
        {
            ShowConfigInfo(menu, "Loading...");
            _themeTimeout.Stop();
            s.ThemeSeq++;
            if (!_sessions.Contains(s) || !s.Receiver.SendThemeListRequest(s.ThemeSeq))
            {
                _themePendingSession = null;
                _themePendingMenu = null;
                ShowConfigInfo(menu, "(no answer)");
                return;
            }
            _themePendingSession = s;
            _themePendingMenu = menu;
            _themeTimeout.Start();
        }

        private void OnThemeList(DeviceSession s, HidReceiver.EspConfigList list)
        {
            this.BeginInvoke((Action)(() =>
            {
                if (_themePendingMenu == null || _themePendingSession != s || list.Seq != s.ThemeSeq)
                    return;   // answer to an older request, or another device's
                var menu = _themePendingMenu;
                _themePendingMenu = null;
                _themePendingSession = null;
                _themeTimeout.Stop();
                if (menu.IsDisposed) return;   // menu closed and rebuilt meanwhile

                var mode = list.Mode;
                var items = new List<ToolStripItem>();
                bool defaultActive = list.Active < 0;
                items.Add(ConfigItem(ThemeDefaultLabel, defaultActive,
                                     () => SelectEspTheme(s, mode, "", defaultActive)));
                if (list.Names.Count == 0)
                    items.Add(ConfigInfoItem("(no themes)"));
                for (int i = 0; i < list.Names.Count; i++)
                {
                    string name = list.Names[i];
                    bool isActive = i == list.Active;
                    items.Add(ConfigItem(name, isActive, () => SelectEspTheme(s, mode, name, isActive)));
                }
                ReplaceDropDownItems(menu, items);
            }));
        }

        private void ThemeTimeout_Tick(object sender, EventArgs e)
        {
            _themeTimeout.Stop();
            if (_themePendingMenu == null) return;
            if (!_themePendingMenu.IsDisposed)
                ShowConfigInfo(_themePendingMenu, "(no answer)");   // not connected, or firmware without this command
            _themePendingMenu = null;
            _themePendingSession = null;
        }

        private void SelectEspTheme(DeviceSession s, HidReceiver.EspMode mode, string name, bool isActive)
        {
            if (isActive || !_sessions.Contains(s) || s.OtaRunning) return;
            string label = name.Length > 0 ? name : ThemeDefaultLabel;
            if (s.Mode != mode)
            {
                Log(s, $"Theme: ESP left {mode}, {label} not applied", LogError);
                return;
            }
            if (s.Receiver.SendThemeSelect(mode, name))
                Log(s, $"Theme: switch {mode} to {label} requested", LogMisc);
            else
                Log(s, $"Theme: failed to send {label}", LogError);
        }

        // ------------------------------------------------------------------
        // Device > Save Log...: the device's log (the 64KB ring buffer its
        // Settings log viewer shows) to a file here. Gone after a crash --
        // a crash is what the coredump is for.
        // ------------------------------------------------------------------
        private void SaveDeviceLog(DeviceSession s)
        {
            if (!_sessions.Contains(s) || s.OtaRunning || _logPendingSession != null) return;
            s.LogSeq++;
            if (!s.Receiver.SendLogDumpRequest(s.LogSeq))
            {
                Log(s, "Log: failed to send the request", LogError);
                return;
            }
            _logPendingSession = s;
            _logTimeout.Start();
            Log(s, "Log: reading the device log...", LogMisc);
        }

        private void LogTimeout_Tick(object sender, EventArgs e)
        {
            _logTimeout.Stop();
            var s = _logPendingSession;
            _logPendingSession = null;
            if (s != null)
                Log(s, "Log: no answer (firmware older than 6.2.9?)", LogError);
        }

        private void OnDeviceLog(DeviceSession s, byte seq, byte[] data, bool dropped)
        {
            this.BeginInvoke((Action)(() =>
            {
                if (_logPendingSession != s || seq != s.LogSeq) return;   // not the one asked for
                _logPendingSession = null;
                _logTimeout.Stop();

                string name = s.Label;
                foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
                string path;
                using (var dlg = new SaveFileDialog())
                {
                    dlg.Title = $"Save the log of {s.Label}";
                    dlg.Filter = "Log (*.log)|*.log|Text (*.txt)|*.txt";
                    dlg.FileName = $"{name}_{DateTime.Now:yyyyMMdd_HHmmss}.log";
                    dlg.InitialDirectory = SourceDirs.Log;
                    if (dlg.ShowDialog(this) != DialogResult.OK) return;
                    path = dlg.FileName;
                }

                // the device's lines end in "\n"; Notepad & co. want "\r\n"
                string text = System.Text.Encoding.UTF8.GetString(data).Replace("\r\n", "\n").Replace("\n", "\r\n");
                var head = new System.Text.StringBuilder();
                head.Append($"# {s.Label}  S/N {s.Serial}  saved {DateTime.Now:yyyy-MM-dd HH:mm:ss}\r\n");
                if (dropped) head.Append("# older lines were already overwritten (the device keeps the last 64 KB)\r\n");
                try
                {
                    File.WriteAllText(path, head + text, new System.Text.UTF8Encoding(false));
                    SourceDirs.RememberLog(path);
                    Log(s, $"Log: {data.Length / 1024.0:0.#} KB saved to {path}", LogMisc);
                }
                catch (Exception ex)
                {
                    Log(s, "Log: cannot write the file: " + ex.Message, LogError);
                }
            }));
        }

        private void SelectCanvasConfig(string name, bool isActive)
        {
            if (isActive) return;
            try
            {
                CanvasPaths.ActiveConfigName = name;   // CanvasLink's folder watcher reloads and resends
                AppendLog($"Canvas: switched to config {name}", LogCanvas);
            }
            catch (Exception ex)
            {
                AppendLog("Canvas: cannot write active.txt: " + ex.Message, LogError);
            }
        }

        // ------------------------------------------------------------------
        // Device > Rename... / Identify: the name lives on the device (NVS),
        // so it follows the board to any PC. Identify shows it full screen on
        // the device for a moment -- which one is which.
        // ------------------------------------------------------------------
        private void Rename(DeviceSession s)
        {
            if (!_sessions.Contains(s) || s.OtaRunning) return;
            if (s.Name == null)
            {
                MessageBox.Show($"{s.Label} didn't report a name -- its firmware is probably too old " +
                                "for names. Update the firmware first.",
                    "Rename", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            string newName;
            using (var dlg = new FormRename(s.Name, s.Serial))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                newName = dlg.DeviceName;
            }
            if (newName == s.Name || !_sessions.Contains(s)) return;

            if (s.Receiver.SendName(newName))
                Log(s, $"Name: rename to {newName} requested", LogMisc);   // reply -> OnDeviceName
            else
                Log(s, "Name: failed to send the rename", LogError);
        }

        private void Identify(DeviceSession s)
        {
            if (!_sessions.Contains(s) || s.OtaRunning) return;
            if (!s.Receiver.SendIdentify())
                Log(s, "Identify: failed to send", LogError);
        }

        private void StorageMode(DeviceSession s)
        {
            if (!_sessions.Contains(s) || s.OtaRunning || !s.Receiver.StorageAvailable) return;
            var confirm = MessageBox.Show(
                $"Switch {s.Label} to Storage Mode?\n\n" +
                "The SD card shows up as a drive. Deck, Monitor, Media, Touchpad and Canvas " +
                "stop until the device restarts.\n\n" +
                "When done, use Device > Finish & Restart (or eject the drive in Windows).",
                "Storage Mode", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (confirm != DialogResult.Yes || !_sessions.Contains(s)) return;

            if (s.Receiver.SendStorageMode())
            {
                s.StorageRequested = true;
                Log(s, "Storage: switch requested", LogStorage);
            }
            else
                Log(s, "Storage: failed to send the switch request", LogError);
        }

        /// <summary>"ESDeck-sub (F:)" -- the board's name if seen this run,
        /// else its serial's last digits, else just the drive.</summary>
        private string CardLabel(EsDeckDrive.Card card)
        {
            string letter = card.Root.Substring(0, 2);
            if (card.Serial.Length > 0 && _nameBySerial.TryGetValue(card.Serial, out string name))
                return $"{name} ({letter})";
            if (card.Serial.Length == 12)
                return $"S/N ...{card.Serial.Substring(8)} ({letter})";
            return letter;
        }

        /// <summary>Ejects the cards one after another (background); each
        /// board restarts into HID once its card is ejected.</summary>
        private void FinishStorage(List<EsDeckDrive.Card> cards)
        {
            var labels = new List<string>();
            foreach (var c in cards) labels.Add(CardLabel(c));

            System.Threading.Tasks.Task.Run(() =>
            {
                var failed = new List<string>();
                for (int i = 0; i < cards.Count; i++)
                {
                    string label = labels[i];
                    BeginInvoke((Action)(() => AppendLog($"Storage: ejecting {label}", LogStorage)));
                    string err = EsDeckDrive.Eject(cards[i].Root);
                    BeginInvoke((Action)(() =>
                    {
                        if (err == null)
                            AppendLog($"Storage: {label} ejected, device is restarting", LogStorage);
                        else
                            AppendLog($"Storage: eject of {label} failed: {err}", LogError);
                    }));
                    if (err != null) failed.Add($"{label}: {err}");
                }
                if (failed.Count == 0) return;
                BeginInvoke((Action)(() =>
                    MessageBox.Show("Eject failed:\n\n" + string.Join("\n", failed), "Finish & Restart",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning)));
            });
        }

        // ------------------------------------------------------------------
        // Device > Firmware Update... (per device) / Firmware Update All...
        // (every connected ESDeck, one after another, same image) -- over
        // HID, no Storage Mode / SD card / UART.
        // ------------------------------------------------------------------

        /// <summary>File dialog + image check. null if cancelled / invalid
        /// (already told the user).</summary>
        private byte[] PickFirmware(string forWhom, out string summary)
        {
            summary = null;
            string path;
            using (var dlg = new OpenFileDialog())
            {
                dlg.Title = $"Select ESDeck firmware (.bin) for {forWhom}";
                dlg.Filter = "Firmware image (*.bin)|*.bin";
                dlg.InitialDirectory = SourceDirs.Firmware;   // last firmware's folder ("" = Windows decides)
                if (dlg.ShowDialog() != DialogResult.OK) return null;
                path = dlg.FileName;
                SourceDirs.RememberFirmware(path);
            }

            byte[] image;
            try { image = File.ReadAllBytes(path); }
            catch (Exception ex)
            {
                MessageBox.Show($"Cannot read file:\n{ex.Message}", "Firmware Update",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                return null;
            }

            string err = OtaUploader.Validate(image, out string project, out string version);
            if (err != null)
            {
                MessageBox.Show(err, "Firmware Update", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return null;
            }

            summary = $"{Path.GetFileName(path)}\n" +
                      $"Project: {project}\nVersion: {version}\nSize: {image.Length / 1024} KB";
            return image;
        }

        /// <summary>UI thread: s is about to be updated. false if it's gone / busy.</summary>
        private bool OtaBegin(DeviceSession s)
        {
            if (!_sessions.Contains(s) || s.OtaRunning) return false;
            s.OtaRunning = true;
            CanvasLeave(s, "firmware update");

            // Keep the HID channel for the update: stop streaming Monitor /
            // Media data to this device (it ignores it during the update
            // anyway). Time sync and mode query keep running.
            MonitorUnsubscribe(s);
            MediaUnsubscribe(s);
            return true;
        }

        /// <summary>UI thread: s's update ended.</summary>
        private void OtaEnd(DeviceSession s, bool ok)
        {
            s.OtaRunning = false;
            // On success the device reboots; the reconnect path (timerHid_Tick)
            // queries the mode as usual. On failure it stays on the old
            // firmware in whatever mode it was in -- ask, OnModeReport
            // re-subscribes.
            if (!ok && _sessions.Contains(s))
            {
                s.Receiver.SendModeQuery();
                Log(s, "HID: sent mode query", LogMisc);
            }
        }

        private void FirmwareUpdate(DeviceSession s)
        {
            if (!_sessions.Contains(s) || s.OtaRunning) return;

            byte[] image = PickFirmware(s.Label, out string summary);
            if (image == null) return;

            var confirm = MessageBox.Show(
                $"Update the firmware of {s.Label}?\n\n{summary}\n\n" +
                "Don't unplug the device until it reboots.",
                "Firmware Update", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (confirm != DialogResult.Yes || !OtaBegin(s)) return;

            System.Threading.Tasks.Task.Run(() =>
            {
                bool ok = s.Ota.Run(image);
                BeginInvoke((Action)(() =>
                {
                    OtaEnd(s, ok);
                    if (!ok)
                        MessageBox.Show($"Firmware update of {s.Label} failed -- see the log. " +
                                        "The device keeps its current firmware.",
                            "Firmware Update", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }));
            });
        }

        private void FirmwareUpdateAll()
        {
            var targets = _sessions.FindAll(x => !x.OtaRunning);
            if (targets.Count == 0) return;

            byte[] image = PickFirmware("all devices", out string summary);
            if (image == null) return;

            var names = new System.Text.StringBuilder();
            foreach (var s in targets) names.Append("  ").Append(s.Label).Append('\n');
            var confirm = MessageBox.Show(
                $"Update the firmware of these {targets.Count} devices, one after another?\n\n" +
                $"{names}\n{summary}\n\n" +
                "Don't unplug any device until the last one has rebooted.",
                "Firmware Update All", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (confirm != DialogResult.Yes) return;

            AppendLog($"OTA: updating {targets.Count} devices", LogOta);
            System.Threading.Tasks.Task.Run(() =>
            {
                var failed = new List<string>();
                for (int i = 0; i < targets.Count; i++)
                {
                    var s = targets[i];
                    // Begin / end on the UI thread (sessions, menus, Canvas
                    // live there); the transfer itself here. One device at
                    // a time: the others keep working meanwhile.
                    bool started = (bool)Invoke((Func<bool>)(() => OtaBegin(s)));
                    if (!started)
                    {
                        failed.Add($"{s.Label} (disconnected / busy)");
                        continue;
                    }
                    Invoke((Action)(() => Log(s, $"OTA: device {i + 1} of {targets.Count}", LogOta)));
                    bool ok = s.Ota.Run(image);
                    Invoke((Action)(() => OtaEnd(s, ok)));
                    if (!ok) failed.Add(s.Label);
                }

                BeginInvoke((Action)(() =>
                {
                    if (failed.Count == 0)
                    {
                        AppendLog($"OTA: all {targets.Count} devices updated", LogOta);
                        return;
                    }
                    AppendLog($"OTA: {failed.Count} of {targets.Count} failed", LogError);
                    MessageBox.Show("Firmware update failed for:\n\n  " + string.Join("\n  ", failed) +
                                    "\n\nSee the log. Those devices keep their current firmware.",
                        "Firmware Update All", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }));
            });
        }

        // ------------------------------------------------------------------
        // Discord menu handlers
        // ------------------------------------------------------------------

        private void tsMenuDiscordReconnect_Click(object sender, EventArgs e)
        {
            AppendLog("Discord: reconnecting...", LogDiscord);
            _ = DiscordRpcClient.Instance.ConnectAsync();
        }

        // ------------------------------------------------------------------
        // Monitor
        // ------------------------------------------------------------------
        private void tsMenuMonitorEdit_Click(object sender, EventArgs e)
        {
            SingleWindow.Show(() => new FormMonitorEditor());
        }

        // ------------------------------------------------------------------
        // Media
        // ------------------------------------------------------------------
        private void tsMenuMediaEdit_Click(object sender, EventArgs e)
        {
            SingleWindow.Show(() => new FormMediaEditor());
        }

        // ------------------------------------------------------------------
        // Touchpad
        // ------------------------------------------------------------------
        private void tsMenuTouchpadEdit_Click(object sender, EventArgs e)
        {
            SingleWindow.Show(() => new FormTouchpadEditor());
        }

        // ------------------------------------------------------------------
        // Assets
        // ------------------------------------------------------------------

        private void tsMenuAssetsFontClock_Click(object sender, EventArgs e)
        {
            SingleWindow.Show(() => new FormFontClockBuilder());
        }

        private void tsMenuAssetsFontNotify_Click(object sender, EventArgs e)
        {
            SingleWindow.Show(() => new FormFontNotifyBuilder());
        }

        private void tsMenuAssetsBg_Click(object sender, EventArgs e)
        {
            SingleWindow.Show(() => new FormBgImporter());
        }

        private void tsMenuAssetsIco_Click(object sender, EventArgs e)
        {
            SingleWindow.Show(() => new FormIcoImporter());
        }

        private void tsMenuAssetsSideIcon_Click(object sender, EventArgs e)
        {
            SingleWindow.Show(() => new FormSideIconImporter());
        }

        private void tsMenuAssetsBootAnim_Click(object sender, EventArgs e)
        {
            SingleWindow.Show(() => new FormBootAnimConverter());
        }

        // ------------------------------------------------------------------
        // Discord status update
        // ------------------------------------------------------------------

        public void SetDiscordStatus(bool connected)
        {
            if (this.InvokeRequired)
            {
                this.BeginInvoke((Action)(() => SetDiscordStatus(connected)));
                return;
            }

            if (connected)
            {
                ssLblDiscord.Text = "Discord: Connected";
                ssLblDiscord.ForeColor = Color.Green;
            }
            else
            {
                ssLblDiscord.Text = "Discord: Disconnected";
                ssLblDiscord.ForeColor = Color.Red;
            }
        }

        // ------------------------------------------------------------------
        // Global hotkeys: the user's own (Hotkeys... on the toolbar), stored
        // in the user settings, so each PC has its own set. Actions on an
        // ESDeck go to every connected one, or to the one whose USB serial
        // the hotkey names (a board that isn't plugged in: nothing happens).
        // ------------------------------------------------------------------

        /// <summary>Registers list with Windows and logs the combinations
        /// another program already holds.</summary>
        private void ApplyHotkeys(List<HotkeyBinding> list)
        {
            _hotkeyList = list;
            _hotkeyFailed = _hotkeys.Register(list);
            foreach (var b in _hotkeyFailed)
                AppendLog($"Hotkey {b.KeyText} ({b.ActionText}): taken by another program, not active", LogError);
        }

        /// <summary>Every ESDeck the device list offers as a target: the
        /// connected ones, the ones seen this run, and the ones the hotkeys
        /// already name.</summary>
        private List<KeyValuePair<string, string>> HotkeyDevices()
        {
            var bySerial = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in _sessions)
                if (s.Serial.Length > 0) bySerial[s.Serial] = s.Label;
            foreach (var kv in _nameBySerial)
                if (!bySerial.ContainsKey(kv.Key)) bySerial[kv.Key] = kv.Value;
            foreach (var b in _hotkeyList)
                if (b.Target.Length > 0 && !bySerial.ContainsKey(b.Target)) bySerial[b.Target] = b.TargetName;
            return new List<KeyValuePair<string, string>>(bySerial);
        }

        private void EditHotkeys()
        {
            _hotkeys.UnregisterAll();   // pressing them while recording must not run them
            List<HotkeyBinding> result = null;
            try
            {
                using (var dlg = new FormHotkeys(_hotkeyList, HotkeyDevices(), _hotkeyFailed))
                {
                    if (dlg.ShowDialog(this) == DialogResult.OK) result = dlg.Result;
                }
            }
            finally
            {
                if (result == null) ApplyHotkeys(_hotkeyList);   // cancelled: back as they were
            }
            if (result == null) return;

            if (!HotkeyBinding.Save(result))
                AppendLog("Hotkeys: cannot write the user settings, kept for this run only", LogError);
            ApplyHotkeys(result);
            AppendLog($"Hotkeys: {result.Count - _hotkeyFailed.Count} active", LogMisc);
            if (_hotkeyFailed.Count > 0)
            {
                var keys = new List<string>();
                foreach (var b in _hotkeyFailed) keys.Add($"{b.KeyText}  ({b.ActionText})");
                MessageBox.Show(this, "These are taken by another program and don't work:\n\n" +
                                string.Join("\n", keys), "Hotkeys", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        /// <summary>The connected ESDecks a hotkey acts on (logs when none).</summary>
        private List<DeviceSession> HotkeyTargets(HotkeyBinding b)
        {
            var list = b.Target.Length == 0
                ? new List<DeviceSession>(_sessions)
                : _sessions.FindAll(s => string.Equals(s.Serial, b.Target, StringComparison.OrdinalIgnoreCase));
            if (list.Count == 0)
                AppendLog($"Hotkey {b.KeyText}: {(b.Target.Length == 0 ? "no ESDeck connected" : b.TargetText + " not connected")}", LogMisc);
            return list;
        }

        private void RunHotkey(HotkeyBinding b)
        {
            switch (b.Action)
            {
                case HotkeyAction.ToggleWindow:
                    // in front: back to the tray (as the X button does); hidden,
                    // minimized or behind other windows: brought up
                    if (Visible && WindowState != FormWindowState.Minimized && Form.ActiveForm == this) Hide();
                    else ShowMainWindow();
                    break;

                case HotkeyAction.OpenEditor:
                    OpenEditor(b.Mode);
                    break;

                case HotkeyAction.OpenCurrentEditor:
                {
                    var s = HotkeyTargets(b).Find(x => x.Mode != null);
                    if (s != null) OpenEditor(s.Mode.Value);
                    break;
                }

                case HotkeyAction.SwitchMode:
                    foreach (var s in HotkeyTargets(b)) SwitchMode(s, b.Mode);
                    break;

                case HotkeyAction.NextMode:
                case HotkeyAction.PrevMode:
                    foreach (var s in HotkeyTargets(b)) CycleMode(s, b.Action == HotkeyAction.NextMode ? 1 : -1);
                    break;

                case HotkeyAction.StorageMode:
                    foreach (var s in HotkeyTargets(b)) StorageMode(s);   // asks first, like the menu
                    break;

                case HotkeyAction.FinishStorage:
                {
                    var cards = EsDeckDrive.FindCards();
                    if (b.Target.Length > 0)
                        cards = cards.FindAll(c => string.Equals(c.Serial, b.Target, StringComparison.OrdinalIgnoreCase));
                    if (cards.Count == 0)
                        AppendLog($"Hotkey {b.KeyText}: no ESDeck in Storage Mode", LogMisc);
                    else
                        FinishStorage(cards);
                    break;
                }

                case HotkeyAction.FirmwareUpdate:
                {
                    var targets = HotkeyTargets(b).FindAll(x => !x.OtaRunning);
                    if (targets.Count == 0) break;
                    if (b.Target.Length == 0 && _sessions.Count > 1) FirmwareUpdateAll();
                    else FirmwareUpdate(targets[0]);
                    break;
                }
            }
        }

        /// <summary>Next / previous mode in the Mode menu's order, skipping
        /// the ones the device can't enter now (no SD card).</summary>
        private void CycleMode(DeviceSession s, int step)
        {
            if (s.Mode == null || s.OtaRunning) return;
            int n = ModeOrder.Length;
            int at = Array.IndexOf(ModeOrder, s.Mode.Value);
            if (at < 0) return;
            for (int i = 1; i < n; i++)
            {
                var m = ModeOrder[((at + step * i) % n + n) % n];
                if (s.Receiver.ModeAvailable(m)) { SwitchMode(s, m); return; }
            }
        }

        private void OpenEditor(HidReceiver.EspMode mode)
        {
            switch (mode)
            {
                case HidReceiver.EspMode.Deck: SingleWindow.Show(() => new FormDeckEditor()); break;
                case HidReceiver.EspMode.Monitor: SingleWindow.Show(() => new FormMonitorEditor()); break;
                case HidReceiver.EspMode.Media: SingleWindow.Show(() => new FormMediaEditor()); break;
                case HidReceiver.EspMode.Touchpad: SingleWindow.Show(() => new FormTouchpadEditor()); break;
                case HidReceiver.EspMode.Mix: SingleWindow.Show(() => new FormMixEditor()); break;
                case HidReceiver.EspMode.Canvas: SingleWindow.Show(() => new FormCanvasEditor(_canvas?.Bridge)); break;
            }
        }

        // ------------------------------------------------------------------
        // Tray handlers
        // ------------------------------------------------------------------

        private void FormM_FormClosing(object sender, FormClosingEventArgs e)
        {
            if (_forceClose) return;
            if (e.CloseReason != CloseReason.UserClosing)
            {
                // Windows shutdown / logoff, Task Manager, Application.Exit:
                // really quit. Cancelling here would block shutdown (Windows
                // counts the veto as soon as any window of ours is visible,
                // e.g. the off-screen Canvas renderer).
                Shutdown();
                Program.ReleaseLock();   // the process may be killed before Main's finally
                return;
            }
            // X button: keep running in the tray
            e.Cancel = true;
            this.Hide();
            notifyIcon.ShowBalloonTip(1000, "ESDeck PC",
                                      "Running in background", ToolTipIcon.Info);
        }

        private void notifyIcon_DoubleClick(object sender, EventArgs e) => ShowMainWindow();
        private void trayMenuOpen_Click(object sender, EventArgs e) => ShowMainWindow();

        private void trayMenuExit_Click(object sender, EventArgs e)
        {
            Shutdown();
            Application.Exit();
        }

        /// <summary>Stops everything (tray Exit, Windows shutdown). Once only.</summary>
        private void Shutdown()
        {
            if (_forceClose) return;
            _forceClose = true;
            _monitor.Dispose();
            _nowPlaying.Dispose();
            _nowPlayingSender.Dispose();
            _nowPlayingImageSender.Dispose();
            _audioLevel.Dispose();
            _audioLevelSender.Dispose();
            _canvas.Dispose();
            _hotkeys?.Dispose();
            foreach (var sess in _sessions) sess.Receiver.Stop();
            DiscordRpcClient.Instance.Dispose();
            notifyIcon.Visible = false;
        }

        private void SetTrayConnected(int count)
        {
            notifyIcon.Icon = count > 0 ? _trayIconOn : _trayIconOff;
            notifyIcon.Text = count == 0 ? "ESDeck PC - Disconnected"
                            : count == 1 ? "ESDeck PC - Connected"
                            : $"ESDeck PC - {count} devices connected";
        }

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr hIcon);

        // Grayed copy of the app icon (same look as a disabled toolbar image).
        // Made once at startup; the GDI handle is copied into a managed Icon
        // and freed right away.
        private static Icon MakeGrayIcon(Icon src)
        {
            using (var bmp = src.ToBitmap())
            using (var gray = (Bitmap)ToolStripRenderer.CreateDisabledImage(bmp))
            {
                IntPtr h = gray.GetHicon();
                try
                {
                    using (var tmp = Icon.FromHandle(h))
                        return (Icon)tmp.Clone();
                }
                finally { DestroyIcon(h); }
            }
        }

        /// <summary>Canvas on the PC (one window; shows Canvas while the ESP
        /// is in another mode, see FormCanvasWindow).</summary>
        private void ShowCanvasWindow()
        {
            if (_canvas == null) return;
            if (_canvasWindow == null || _canvasWindow.IsDisposed)
            {
                _canvasWindow = new FormCanvasWindow(_canvas);
                _canvasWindow.FormClosed += (s, e) => _canvasWindow = null;
                _canvasWindow.Show();
            }
            else
            {
                if (_canvasWindow.WindowState == FormWindowState.Minimized)
                    _canvasWindow.WindowState = FormWindowState.Normal;
                _canvasWindow.Activate();
            }
        }

        private void ShowMainWindow()
        {
            this.Show();
            this.WindowState = FormWindowState.Normal;
            this.Activate();
        }

        // ------------------------------------------------------------------
        // Log helper
        // ------------------------------------------------------------------

        /// <summary>A line about one ESDeck: "[name] text". Lines from the
        /// shared senders / Canvas / Discord go through AppendLog as is.</summary>
        private void Log(DeviceSession s, string text, Color color) =>
            AppendLog($"[{s.Label}] {text}", color);

        private void AppendLog(string text, Color color)
        {
            if (txtLog.InvokeRequired)
            {
                txtLog.Invoke((Action)(() => AppendLog(text, color)));
                return;
            }

            string line = $"[{DateTime.Now:HH:mm:ss}] {text}\n";
            txtLog.SelectionStart = txtLog.TextLength;
            txtLog.SelectionLength = 0;
            txtLog.SelectionColor = color;
            txtLog.AppendText(line);
            txtLog.ScrollToCaret();
        }

    }
}