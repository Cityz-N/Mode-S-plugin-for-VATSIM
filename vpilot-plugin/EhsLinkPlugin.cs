// EHS Link plugin for vPilot: publishes your autopilot selections (selected altitude, heading,
// IAS/Mach, V/S) so controllers running the EHS Link EuroScope plugin can see them.
// Data goes to a public MQTT broker, never over the VATSIM network. See PROTOCOL.md.
//
// Install: copy EhsLink.vPilot.dll into vPilot's Plugins folder and restart vPilot.
// Optional: EhsLink.ini next to the DLL (see ReadConfig) to change brokers or timings, or to list
// aircraft that never send ("off_aircraft = <part of the sim title>", one per line).
// Tray icon: sharing is on at every vPilot start; the icon's menu pauses it for the session or
// switches it off for good for the current aircraft (written to EhsLink.ini).

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using RossCarlson.Vatsim.Vpilot.Plugins;

namespace EhsLink
{
    public class EhsLinkPlugin : IPlugin
    {
        public const string Version = "0.2.3";
        public const string TopicRoot = "ehslink/v1/";

        private IBroker _broker;
        private SynchronizationContext _ui;
        private readonly object _gate = new object();
        private readonly ModuleReader _sim = new ModuleReader();

        // config
        private List<KeyValuePair<string, int>> _brokers = new List<KeyValuePair<string, int>>
        {
            new KeyValuePair<string, int>("broker.hivemq.com", 1883),
            new KeyValuePair<string, int>("broker.emqx.io", 1883),
        };
        private int _pollMs = 250, _minIntervalMs = 1000, _heartbeatMs = 10000, _currentSpeedMs = 5000;
        private Selections _lastSentSel;

        // state
        private volatile string _callsign;          // non-null while connected to VATSIM as a pilot
        private MqttClient _mqtt;
        private int _brokerIndex;
        private DateTime _nextConnectAttempt = DateTime.MinValue;
        private string _lastKey;
        private DateTime _lastSent = DateTime.MinValue;
        private ReadStatus? _lastStatus;
        private string _lastSource;

        // on/off
        private volatile bool _paused;                       // "Send EHS data" unticked: this vPilot session only
        private readonly List<string> _offAircraft = new List<string>();   // lower-case title fragments (EhsLink.ini)
        private string _iniPath;
        private string _lastOff;                             // last off reason reported, to post once
        private TrayIcon _tray;

        public string Name => "EHS Link";

        public void Initialize(IBroker broker)
        {
            _broker = broker;
            _ui = SynchronizationContext.Current;
            ReadConfig();

            broker.NetworkConnected += (s, e) =>
            {
                if (e.ObserverMode) return;
                lock (_gate) { _callsign = Sanitize(e.Callsign); _lastKey = null; }
            };
            broker.NetworkDisconnected += (s, e) => StopSession();
            broker.SessionEnded += (s, e) =>
            {
                StopSession();
                _sim.Dispose();   // close SimConnect cleanly before vPilot exits
                try { _tray?.Dispose(); } catch { }
            };

            try
            {
                _tray = new TrayIcon();
                _tray.SendChanged += on => { _paused = !on; };
                _tray.NeverChanged += SetNeverForAircraft;
                _tray.Start();
            }
            catch { _tray = null; }   // no tray: sharing still works, just without the switch

            new Thread(Loop) { IsBackground = true, Name = "EHS Link" }.Start();
            Post("EHS Link " + Version + " loaded. Your autopilot selections will be shared with EHS Link controllers while you're connected " +
                 "(switch it off with the EHS Link icon in the Windows tray).");
        }

        // ------------------------------------------------------------------ main loop

        private void Loop()
        {
            var sim = _sim;
            sim.Start();
            {
                while (true)
                {
                    Thread.Sleep(_pollMs);
                    try { Tick(sim); }
                    catch (Exception ex) { Post("EHS Link error: " + ex.Message); Thread.Sleep(5000); }
                }
            }
        }

        private void Tick(ModuleReader sim)
        {
            string callsign;
            lock (_gate) callsign = _callsign;

            Selections sel;
            var status = sim.Read(out sel);
            var title = status == ReadStatus.NoSim || status == ReadStatus.NoModule || status == ReadStatus.SimConnectUnavailable
                ? null : sim.LastTitle;
            bool never = IsOffAircraft(title);

            // Switched off (session pause or "never for this aircraft"): clear what controllers
            // see at once and stay quiet until switched back on.
            string off = _paused ? "paused" : never ? "aircraft" : null;
            if (off != null)
            {
                lock (_gate) { if (_callsign == callsign) ClearAndDisconnect(callsign); }
                if (off != _lastOff)
                {
                    _lastOff = off;
                    _lastStatus = null;   // report the aircraft again when switched back on
                    Post(off == "paused"
                        ? "EHS Link is off until you tick 'Send EHS data' in the tray icon or restart vPilot."
                        : "EHS Link is off for this aircraft (" + title + "). Untick 'Never for this aircraft' in the tray icon to share again.");
                }
                Tray(TrayState.Off, off == "paused" ? "off (paused)" : "off for this aircraft",
                     off == "paused" ? "Off: paused until vPilot restarts" : "Off for this aircraft", title, never);
                return;
            }
            if (_lastOff != null) { _lastOff = null; Post("EHS Link is on again."); }

            // Yellow even before connecting, so a pilot sees it while setting up the flight.
            bool unreadable = status == ReadStatus.NoProfile || status == ReadStatus.NoApData || status == ReadStatus.PmdgBroadcastOff;
            if (unreadable)
            {
                bool pmdg = title != null && title.IndexOf("pmdg", StringComparison.OrdinalIgnoreCase) >= 0;
                Tray(TrayState.Unreadable, "this aircraft can't be read",
                     pmdg ? "Can't read this aircraft yet: turn any MCP knob once"
                          : "Can't read this aircraft: nothing is sent (send a snapshot)", title, never);
            }

            if (callsign == null)
            {
                if (!unreadable) Tray(TrayState.Standby, "on, not connected", "On: waiting for a VATSIM connection", title, never);
                return;
            }

            ReportStatus(status, sim, sel);
            if (status != ReadStatus.Ok)
            {
                if (!unreadable) Tray(TrayState.Standby, "on, nothing to send", "On: " + StandbyText(status), title, never);
                return;
            }

            // Same lock as StopSession, so a disconnect can never interleave with a publish
            // (which would leave stale retained data on the broker).
            bool sending;
            lock (_gate)
            {
                if (_callsign != callsign) return;
                sending = EnsureMqtt(callsign);
                if (sending) PublishIfDue(callsign, sel);
            }
            if (sending && sel.Verified) Tray(TrayState.Sending, "sending as " + callsign, "Sending as " + callsign + " (" + sel.Source + ")", title, never);
            else if (sending) Tray(TrayState.SendingUnverified, "sending as " + callsign + ", not verified",
                                   "Sending as " + callsign + " (" + sel.Source + ", not verified: a snapshot would help)", title, never);
            else Tray(TrayState.Standby, "on, connecting", "On: connecting to the EHS server", title, never);
        }

        private static string StandbyText(ReadStatus s)
        {
            switch (s)
            {
                case ReadStatus.NoSim: return "waiting for the simulator";
                case ReadStatus.NoModule: return "EHS Link module not running in MSFS";
                case ReadStatus.NoProfile: case ReadStatus.NoApData: return "this aircraft can't be read";
                case ReadStatus.PmdgBroadcastOff: return "PMDG data not available";
                default: return "nothing to send";
            }
        }

        private void Tray(TrayState state, string tip, string statusLine, string title, bool never)
        {
            try { _tray?.Update(state, tip, statusLine, !_paused, title, never); } catch { }
        }

        // Caller holds _gate. Removes our retained data from the broker and closes the connection.
        private void ClearAndDisconnect(string callsign)
        {
            var m = _mqtt;
            if (m == null) return;
            if (callsign != null && m.IsConnected)
            {
                try { m.Publish(TopicRoot + callsign, new byte[0], true); } catch { }
            }
            try { m.Disconnect(); } catch { }
            _mqtt = null;
            _lastKey = null;
        }

        // ------------------------------------------------------------------ per-aircraft off list

        private bool IsOffAircraft(string title)
        {
            if (string.IsNullOrEmpty(title)) return false;
            var t = title.ToLowerInvariant();
            lock (_offAircraft)
                foreach (var f in _offAircraft) if (f.Length > 0 && t.Contains(f)) return true;
            return false;
        }

        // From the tray: add the exact title to EhsLink.ini, or remove every entry matching it.
        private void SetNeverForAircraft(string title, bool never)
        {
            if (string.IsNullOrEmpty(title)) return;
            var t = title.ToLowerInvariant();
            lock (_offAircraft)
            {
                if (never) { if (!IsOffAircraft(title)) _offAircraft.Add(t); }
                else _offAircraft.RemoveAll(f => t.Contains(f));
            }
            try
            {
                var lines = File.Exists(_iniPath) ? new List<string>(File.ReadAllLines(_iniPath)) : new List<string>();
                lines.RemoveAll(l => OffEntry(l) != null && (never ? OffEntry(l) == t : t.Contains(OffEntry(l))));
                if (never) lines.Add("off_aircraft = " + title);
                File.WriteAllLines(_iniPath, lines, new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                Post("EHS Link couldn't save this to " + _iniPath + " (" + ex.Message + "). It applies until vPilot restarts.");
            }
        }

        private static string OffEntry(string line)
        {
            var l = line.Trim();
            var eq = l.IndexOf('=');
            if (eq < 0 || !l.Substring(0, eq).Trim().Equals("off_aircraft", StringComparison.OrdinalIgnoreCase)) return null;
            return l.Substring(eq + 1).Trim().ToLowerInvariant();
        }

        private void PublishIfDue(string callsign, Selections sel)
        {
            var now = DateTime.UtcNow;
            var key = sel.Key();
            var since = (now - _lastSent).TotalMilliseconds;
            bool changed = key != _lastKey;
            // Current IAS/Mach moves all the time: send it like a radar sweep, at most every 5 s.
            bool speedDue = since >= _currentSpeedMs && sel.CurrentSpeedDiffers(_lastSentSel);
            if ((changed && since >= _minIntervalMs) || speedDue || since >= _heartbeatMs)
            {
                var unix = (long)(now - new DateTime(1970, 1, 1)).TotalSeconds;
                try
                {
                    _mqtt.Publish(TopicRoot + callsign, Encoding.UTF8.GetBytes(sel.ToJson(callsign, unix)), true);
                    _lastKey = key;
                    _lastSent = now;
                    _lastSentSel = sel;
                }
                catch { DropMqtt(); }
            }
        }

        private bool EnsureMqtt(string callsign)
        {
            if (_mqtt != null && _mqtt.IsConnected) return true;
            if (DateTime.UtcNow < _nextConnectAttempt) return false;

            var b = _brokers[_brokerIndex % _brokers.Count];
            var client = new MqttClient();
            try
            {
                var clientId = "ehsp-" + callsign + "-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                client.Connect(b.Key, b.Value, clientId, 30, TopicRoot + callsign, new byte[0], true);
                _mqtt = client;
                _lastKey = null;                 // force an immediate publish
                _lastSent = DateTime.MinValue;
                Post("EHS Link connected to " + b.Key + ".");
                return true;
            }
            catch (Exception ex)
            {
                client.Dispose();
                Post("EHS Link couldn't reach " + b.Key + " (" + ex.Message + "). Trying the next broker in 10 s.");
                _brokerIndex++;
                _nextConnectAttempt = DateTime.UtcNow.AddSeconds(10);
                return false;
            }
        }

        private void DropMqtt()
        {
            try { _mqtt?.Dispose(); } catch { }
            _mqtt = null;
            _nextConnectAttempt = DateTime.UtcNow.AddSeconds(2);
        }

        private void StopSession()
        {
            lock (_gate)
            {
                var cs = _callsign;
                _callsign = null;
                var m = _mqtt;
                if (cs != null && m != null && m.IsConnected)
                {
                    try { m.Publish(TopicRoot + cs, new byte[0], true); } catch { }   // clear our retained data
                }
                try { m?.Disconnect(); } catch { }
                _mqtt = null;
                _brokerIndex = 0;
                _lastStatus = null;
            }
        }

        private void ReportStatus(ReadStatus status, ModuleReader sim, Selections sel)
        {
            var source = sel?.Source;
            if (status == _lastStatus && source == _lastSource) return;
            _lastStatus = status; _lastSource = source;
            switch (status)
            {
                case ReadStatus.NoSim:
                    Post("EHS Link is waiting for the simulator.");
                    break;
                case ReadStatus.SimConnectUnavailable:
                    Post("EHS Link can't use SimConnect (" + sim.FatalError + "). Please report this with your vPilot version.");
                    break;
                case ReadStatus.NoModule:
                    Post("EHS Link: the EHS Link module isn't running in MSFS. Copy the 'ehslink-module' folder into your " +
                         "MSFS Community folder and restart the simulator.");
                    break;
                case ReadStatus.NoProfiles:
                    Post("EHS Link: the module can't read its profiles.ini. Reinstall the 'ehslink-module' folder.");
                    break;
                case ReadStatus.NoProfile:
                    Post("EHS Link: no profile for this aircraft (" + sim.LastTitle + "), so nothing is being shared.");
                    break;
                case ReadStatus.PmdgBroadcastOff:
                    Post("EHS Link: PMDG data isn't available. Add these lines to the end of the aircraft's Options ini " +
                         "(e.g. ...\\pmdg-aircraft-77w\\work\\777_Options.ini), make the file read-only, then reload the aircraft:  [SDK]  EnableDataBroadcast=1");
                    break;
                case ReadStatus.NoApData:
                    Post("EHS Link: this aircraft (" + sim.LastTitle + ") doesn't publish its autopilot selections in a way EHS Link can read yet, " +
                         "so nothing is being shared. An aircraft profile can be added to profiles.ini.");
                    break;
                case ReadStatus.Ok:
                    Post("EHS Link reading " + sim.LastTitle + " with the '" + source + "' profile" +
                         (sel.Verified ? "." : " (not yet verified for this aircraft: please report if values look wrong)."));
                    break;
            }
        }

        // ------------------------------------------------------------------ helpers

        private void ReadConfig()
        {
            try
            {
                var dir = Path.GetDirectoryName(typeof(EhsLinkPlugin).Assembly.Location);
                var path = Path.Combine(dir ?? ".", "EhsLink.ini");
                _iniPath = path;
                if (!File.Exists(path)) return;
                foreach (var raw in File.ReadAllLines(path))
                {
                    var line = raw.Trim();
                    if (line.Length == 0 || line[0] == ';' || line[0] == '#' || line[0] == '[') continue;
                    var eq = line.IndexOf('=');
                    if (eq < 0) continue;
                    var k = line.Substring(0, eq).Trim().ToLowerInvariant();
                    var v = line.Substring(eq + 1).Trim();
                    int n;
                    switch (k)
                    {
                        case "brokers":   // brokers = host[:port], host[:port]
                            var list = new List<KeyValuePair<string, int>>();
                            foreach (var item in v.Split(','))
                            {
                                var parts = item.Trim().Split(':');
                                if (parts[0].Length == 0) continue;
                                list.Add(new KeyValuePair<string, int>(parts[0], parts.Length > 1 && int.TryParse(parts[1], out n) ? n : 1883));
                            }
                            if (list.Count > 0) _brokers = list;
                            break;
                        case "min_interval_ms": if (int.TryParse(v, out n) && n >= 200) _minIntervalMs = n; break;
                        case "heartbeat_ms": if (int.TryParse(v, out n) && n >= 2000) _heartbeatMs = n; break;
                        case "off_aircraft": if (v.Length > 0) lock (_offAircraft) _offAircraft.Add(v.ToLowerInvariant()); break;
                    }
                }
            }
            catch { /* defaults */ }
        }

        private static string Sanitize(string callsign)
        {
            var s = Regex.Replace((callsign ?? "").ToUpperInvariant(), "[^A-Z0-9_]", "");
            return s.Length == 0 ? null : s;
        }

        private void Post(string text)
        {
            Action a = () => { try { _broker.PostDebugMessage(text); } catch { } };
            if (_ui != null) _ui.Post(_ => a(), null); else a();
        }
    }
}
