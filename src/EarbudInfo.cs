// EarbudInfo - diagnostics and controls for Bluetooth earbuds on Windows.
// Runs in the tray. Ctrl+9 (or clicking the tray icon) opens a quick panel; the dashboard has everything.
//
// Reads what Windows knows (connection, battery, audio mode), Bluetooth LE
// broadcasts (signal strength), and - for Philips earbuds - talks to the
// earbuds' own "PHILIPS" control channel using the same commands the official
// Philips Headphones app sends (decoded from that app).
//
// Safety: the only thing ever written to the earbuds is a Philips control frame
// on the PHILIPS characteristic. "Get" frames only ask; "Set" frames are only
// sent when you click a control. The firmware-update channel (FF12) is never used.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using System.Windows.Forms;
using Panel = System.Windows.Forms.Panel;
using Timer = System.Windows.Forms.Timer;
using Point = System.Drawing.Point;
using Size = System.Drawing.Size;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Devices.Enumeration;
using Windows.Foundation;
using Windows.Networking.Sockets;
using Windows.Storage.Streams;

static class W {
  public static async Task<T> A<T>(IAsyncOperation<T> op, int timeoutMs = 15000) {
    var end = DateTime.Now.AddMilliseconds(timeoutMs);
    while (op.Status == AsyncStatus.Started) { if (DateTime.Now > end) { op.Cancel(); throw new TimeoutException(); } await Task.Delay(15); }
    if (op.Status != AsyncStatus.Completed) throw new Exception("WinRT " + op.Status);
    return op.GetResults();
  }
  public static async Task A(IAsyncAction op, int timeoutMs = 15000) {
    var end = DateTime.Now.AddMilliseconds(timeoutMs);
    while (op.Status == AsyncStatus.Started) { if (DateTime.Now > end) { op.Cancel(); throw new TimeoutException(); } await Task.Delay(15); }
    if (op.Status != AsyncStatus.Completed) throw new Exception("WinRT " + op.Status);
  }
  public static void On<H>(object target, string evt, H handler) {
    var ei = target.GetType().GetEvent(evt);
    var add = (Func<H, EventRegistrationToken>)Delegate.CreateDelegate(typeof(Func<H, EventRegistrationToken>), target, ei.GetAddMethod());
    var rem = (Action<EventRegistrationToken>)Delegate.CreateDelegate(typeof(Action<EventRegistrationToken>), target, ei.GetRemoveMethod());
    WindowsRuntimeMarshal.AddEventHandler(add, rem, handler);
  }
  public static byte[] Bytes(IBuffer b) { var r = DataReader.FromBuffer(b); var a = new byte[b.Length]; r.ReadBytes(a); return a; }
  public static IBuffer Buf(byte[] f) { var w = new DataWriter(); w.WriteBytes(f); return w.DetachBuffer(); }
}

// ---------------- Core Audio (read-only) ----------------
[ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDeviceEnumerator {
  int EnumAudioEndpoints(int flow, int mask, out IMMDeviceCollection col);
  int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice dev);
}
[ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDeviceCollection { int GetCount(out int n); int Item(int i, out IMMDevice dev); }
[ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDevice {
  int Activate(ref Guid iid, int ctx, IntPtr p, [MarshalAs(UnmanagedType.IUnknown)] out object o);
  int OpenPropertyStore(int access, out IPropertyStore ps);
  int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
  int GetState(out int st);
}
[ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IPropertyStore { int GetCount(out int n); int GetAt(int i, out PKey k); int GetValue(ref PKey k, out PV v); }
[ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioMeterInformation { int GetPeakValue(out float peak); }
[ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioClient {
  int Initialize(int a, int b, long c, long d, IntPtr e, IntPtr f);
  int GetBufferSize(out uint n);
  int GetStreamLatency(out long l);
  int GetCurrentPadding(out uint p);
  int IsFormatSupported(int m, IntPtr f, out IntPtr c);
  int GetMixFormat(out IntPtr f);
}
[StructLayout(LayoutKind.Sequential)] struct PKey { public Guid fmtid; public int pid; }
[StructLayout(LayoutKind.Explicit, Size = 24)] struct PV { [FieldOffset(0)] public short vt; [FieldOffset(8)] public IntPtr p; }
[ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDeviceEnumeratorCo { }

class Endpoint { public string Name; public bool Render; public bool IsDefault; public float Peak; public string Format; }

static class CoreAudio {
  [DllImport("ole32.dll")] static extern int PropVariantClear(ref PV v);
  [DllImport("ole32.dll")] static extern void CoTaskMemFree(IntPtr p);
  static string Name(IMMDevice d) {
    IPropertyStore ps; d.OpenPropertyStore(0, out ps);
    var k = new PKey { fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), pid = 14 };
    PV v; ps.GetValue(ref k, out v);
    var s = v.vt == 31 ? Marshal.PtrToStringUni(v.p) : "";
    PropVariantClear(ref v); Marshal.ReleaseComObject(ps);
    return s;
  }
  public static List<Endpoint> For(string deviceName) {
    var list = new List<Endpoint>();
    var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCo();
    try {
      string defId = null; IMMDevice def;
      if (en.GetDefaultAudioEndpoint(0, 1, out def) == 0) { def.GetId(out defId); Marshal.ReleaseComObject(def); }
      foreach (var flow in new[] { 0, 1 }) {
        IMMDeviceCollection col; en.EnumAudioEndpoints(flow, 1, out col);
        int n; col.GetCount(out n);
        for (int i = 0; i < n; i++) {
          IMMDevice d; col.Item(i, out d);
          var nm = Name(d);
          if (nm.IndexOf(deviceName, StringComparison.OrdinalIgnoreCase) >= 0) {
            string id; d.GetId(out id);
            var ep = new Endpoint { Name = nm, Render = flow == 0, IsDefault = id == defId };
            try {
              object o; var g = typeof(IAudioMeterInformation).GUID;
              d.Activate(ref g, 23, IntPtr.Zero, out o);
              float pk; ((IAudioMeterInformation)o).GetPeakValue(out pk); ep.Peak = pk; Marshal.ReleaseComObject(o);
              g = typeof(IAudioClient).GUID; d.Activate(ref g, 23, IntPtr.Zero, out o);
              IntPtr wf; ((IAudioClient)o).GetMixFormat(out wf);
              ep.Format = string.Format("{0:0.#} kHz, {1} ch, {2}-bit", Marshal.ReadInt32(wf, 4) / 1000.0, Marshal.ReadInt16(wf, 2), Marshal.ReadInt16(wf, 14));
              CoTaskMemFree(wf); Marshal.ReleaseComObject(o);
            } catch { }
            list.Add(ep);
          }
          Marshal.ReleaseComObject(d);
        }
        Marshal.ReleaseComObject(col);
      }
    } finally { Marshal.ReleaseComObject(en); }
    return list;
  }
}

// ---------------- Philips control protocol ----------------
// Frame: FF 01 <total length> 04 71 <cmd hi> <cmd lo> [data...] <XOR of all previous bytes>
static class Cmd {
  public const int FeatureMisc1 = 0x8110, FeatureMisc2 = 0x8160, Fw = 0x8012, ChipVendor = 0x8010, ChipModel = 0x8011,
    BattL = 0x80E2, BattR = 0x80E1, BattCase = 0x80E3, Charge = 0x80E0,
    GameGet = 0x8117, GameSet = 0x8118, GameNtf = 0x811D,
    EqSupport = 0x8090, EqGet = 0x8091, EqSet = 0x8092,
    BassGet = 0x816D, BassSet = 0x816E,
    ApoSupport = 0x80EB, ApoGet = 0x80EC, ApoSet = 0x80ED,
    NtfBattery = 0x80E4, NtfCharge = 0x80E7;
  public static byte[] Frame(int cmd, params byte[] data) {
    var f = new List<byte> { 0xFF, 0x01, 0, 0x04, 0x71, (byte)(cmd >> 8), (byte)cmd };
    if (data != null) f.AddRange(data);
    f[2] = (byte)(f.Count + 1);
    byte x = 0; foreach (var b in f) x ^= b; f.Add(x);
    return f.ToArray();
  }
  // Splits a received byte stream into valid frames (checks header, length and checksum).
  public static List<byte[]> Parse(byte[] buf) {
    var res = new List<byte[]>(); int i = 0;
    while (i + 8 <= buf.Length) {
      if (buf[i] != 0xFF || buf[i + 1] != 0x01) { i++; continue; }
      int len = buf[i + 2];
      if (len < 8 || i + len > buf.Length) break;
      byte x = 0; for (int k = 0; k < len - 1; k++) x ^= buf[i + k];
      if (x == buf[i + len - 1]) { var f = new byte[len]; Array.Copy(buf, i, f, 0, len); res.Add(f); i += len; } else i++;
    }
    return res;
  }
  public static string Describe(byte[] f) {
    int c = (f[5] << 8) | f[6]; int v = f.Length > 8 ? f[7] : -1;
    switch (c) {
      case NtfBattery: return "battery level changed";
      case NtfCharge: return "charging state changed";
      case GameNtf: return "game mode switched " + (v == 1 ? "ON" : "OFF");
      case 0x8188: return "media info changed";
      default: return "cmd " + c.ToString("X4") + " = " + BitConverter.ToString(f, 7, Math.Max(0, f.Length - 8)).Replace("-", " ");
    }
  }
}

class Philips {
  public static readonly Guid Service = new Guid("80727376-7380-8372-6965-688072797869");
  public static readonly Guid Char = new Guid("80727376-7380-8365-8665-667669658073");
  public static readonly string[] EqNames = { "Off", "Bass", "Voice", "Powerful", "Treble" };
  public static readonly string[] ApoNames = { "Never", "30 min", "1 hour", "2 hours", "4 hours", "6 hours" };

  public ulong LeAddress; public bool Ready, Connecting; public string Status = "Looking for the control channel...";
  public int? L, R, Case, Charge, Game, Eq, Bass, Apo;
  public bool SupGame, SupEq, SupBass, SupApo;
  public string Fw, Chip;
  public DateTime LastBattQuery; public const int BatteryEvery = 300;
  public Action<string> Log = s => { };
  BluetoothLEDevice dev; GattCharacteristic ch; GattSession session; DateTime nextTry, downSince; string chipVendor;
  bool classicUp, everReady; int tries;   // retry quickly after the earbuds connect; the LE side comes up a few seconds after the audio
  // 2, 3, ... 8 s for the first dozen tries, then every 30 s.
  TimeSpan Backoff() { tries++; return TimeSpan.FromSeconds(tries <= 12 ? Math.Min(1 + tries, 8) : 30); }

  // Closes the LE link but keeps the last readings (for the tray tooltip).
  void Drop() {
    Ready = false; ch = null;
    if (session != null) { try { session.Dispose(); } catch { } session = null; }
    if (dev != null) { try { dev.Dispose(); } catch { } dev = null; }
  }
  public void ReconnectSoon() { if (!Ready && !Connecting) nextTry = DateTime.MinValue; }
  public void Reset() {
    Drop();
    L = R = Case = Charge = Game = Eq = Bass = Apo = null; Status = "Looking for the control channel...";
  }

  public async Task Tick(bool classicConnected) {
    if (!classicConnected) { if (Ready || dev != null) Reset(); classicUp = false; return; }
    if (!classicUp) { classicUp = true; tries = 0; nextTry = DateTime.MinValue; Status = "Connecting to the control channel..."; }
    if (!Ready) { if (LeAddress != 0 && !Connecting && DateTime.Now > nextTry) await Connect(); return; }
    // Windows can drop an idle LE link without telling us; notice within a few seconds and reconnect.
    if (dev != null && dev.ConnectionStatus != BluetoothConnectionStatus.Connected) {
      if (downSince == DateTime.MinValue) downSince = DateTime.Now;
      else if ((DateTime.Now - downSince).TotalSeconds > 3) {
        Log("Control channel dropped, reconnecting"); Drop(); Status = "Reconnecting..."; nextTry = DateTime.MinValue; downSince = DateTime.MinValue;
      }
      return;
    }
    downSince = DateTime.MinValue;
    if ((DateTime.Now - LastBattQuery).TotalSeconds > BatteryEvery) await QueryBattery();
  }

  async Task Connect() {
    Connecting = true; Status = "Connecting to the control channel...";
    nextTry = DateTime.Now + Backoff();
    try {
      GattDeviceServicesResult sr = null;
      Drop();
      for (int i = 0; i < 2; i++) {   // short attempts; the retry timer above does the waiting
        if (dev != null) { try { dev.Dispose(); } catch { } }
        dev = await W.A(BluetoothLEDevice.FromBluetoothAddressAsync(LeAddress), 6000);
        if (dev == null) break;
        if (session == null) {   // ask Windows to keep this link up instead of dropping it when idle
          try { session = await W.A(GattSession.FromDeviceIdAsync(dev.BluetoothDeviceId), 6000); session.MaintainConnection = true; } catch { }
        }
        // cached service list first (fast); a full rescan only if the Philips service is missing
        sr = await W.A(dev.GetGattServicesAsync(i == 0 ? BluetoothCacheMode.Cached : BluetoothCacheMode.Uncached), 8000);
        if (sr.Status == GattCommunicationStatus.Success && sr.Services.Any(s => s.Uuid == Service)) break;
      }
      if (sr == null || sr.Status != GattCommunicationStatus.Success) { Status = "Control channel unreachable, retrying..."; Connecting = false; return; }
      var svc = sr.Services.FirstOrDefault(s => s.Uuid == Service);
      if (svc == null) {
        if (everReady || tries <= 12) { Status = "Connecting to the control channel..."; Connecting = false; return; }
        Status = "No Philips control channel on this device"; nextTry = DateTime.Now.AddMinutes(5); Connecting = false; return;
      }
      var cr = await W.A(svc.GetCharacteristicsAsync(BluetoothCacheMode.Cached));
      ch = cr.Characteristics.FirstOrDefault(c => c.Uuid == Char);
      if (ch == null) {   // Windows sometimes returns an incomplete list right after another program used the earbuds
        cr = await W.A(svc.GetCharacteristicsAsync(BluetoothCacheMode.Uncached));
        ch = cr.Characteristics.FirstOrDefault(c => c.Uuid == Char);
      }
      if (ch == null) { Status = "Connecting to the control channel..."; Connecting = false; return; }
      W.On(ch, "ValueChanged", new TypedEventHandler<GattCharacteristic, GattValueChangedEventArgs>((x, e) => Feed(W.Bytes(e.CharacteristicValue))));
      await W.A(ch.WriteClientCharacteristicConfigurationDescriptorAsync(GattClientCharacteristicConfigurationDescriptorValue.Notify));
      Ready = true; everReady = true; tries = 0; Status = "Connected";
      Log("Connected to the Philips control channel");
      foreach (var c in new[] { Cmd.FeatureMisc1, Cmd.FeatureMisc2, Cmd.EqSupport, Cmd.ApoSupport, Cmd.Fw, Cmd.ChipVendor, Cmd.ChipModel,
                                Cmd.GameGet, Cmd.EqGet, Cmd.BassGet, Cmd.ApoGet }) await Get(c);
      await QueryBattery();
    } catch (Exception ex) { Status = "Control channel error, retrying..."; Log("Control channel error: " + ex.Message); Ready = false; }
    Connecting = false;
  }

  public async Task QueryBattery() {
    LastBattQuery = DateTime.Now;
    foreach (var c in new[] { Cmd.BattL, Cmd.BattR, Cmd.BattCase, Cmd.Charge }) await Get(c);
  }

  public Task Get(int cmd) { return Send(Cmd.Frame(cmd)); }
  public async Task Set(int cmd, int value, int confirmWith) {
    Log("You set " + DescribeSet(cmd, value));
    await Send(Cmd.Frame(cmd, (byte)value));
    await Task.Delay(500);
    await Get(confirmWith);
  }
  static string DescribeSet(int cmd, int v) {
    if (cmd == Cmd.GameSet) return "game mode " + (v == 1 ? "ON" : "OFF");
    if (cmd == Cmd.EqSet) return "sound preset to " + EqNames[v];
    if (cmd == Cmd.BassSet) return "dynamic bass " + (v == 1 ? "ON" : "OFF");
    if (cmd == Cmd.ApoSet) return "auto power-off to " + ApoNames[v];
    return cmd.ToString("X4") + "=" + v;
  }

  async Task Send(byte[] frame) {
    var c = ch;
    if (c == null || c.Uuid != Char || (!Ready && !Connecting)) return;   // only ever write to the PHILIPS control characteristic, and only while it is up
    try {
      var st = await W.A(c.WriteValueAsync(W.Buf(frame), GattWriteOption.WriteWithResponse), 4000);
      if (st != GattCommunicationStatus.Success) { Log("Write failed: " + st); Drop(); Status = "Reconnecting..."; nextTry = DateTime.MinValue; }
    } catch (Exception ex) { Log("Write error: " + ex.Message); Drop(); Status = "Reconnecting..."; nextTry = DateTime.MinValue; }
    await Task.Delay(120);
  }

  // Handles frames from either the LE control channel or the serial channel.
  public void Feed(byte[] data) {
    foreach (var f in Cmd.Parse(data)) {
      int c = (f[5] << 8) | f[6]; int v = f.Length > 8 ? f[7] : -1;
      switch (c) {
        case Cmd.BattL: L = v * 10; break;
        case Cmd.BattR: R = v * 10; break;
        case Cmd.BattCase: Case = v * 10; break;
        case Cmd.Charge: Charge = v & 7; break;
        case Cmd.GameGet: case Cmd.GameNtf: Game = v; break;
        case Cmd.EqGet: Eq = v; break;
        case Cmd.BassGet: Bass = v; break;
        case Cmd.ApoGet: Apo = v; break;
        case Cmd.FeatureMisc1: SupGame = ((v >> 4) & 1) == 1; break;
        case Cmd.FeatureMisc2: SupBass = ((v >> 5) & 1) == 1; break;
        case Cmd.EqSupport: SupEq = v != 0; break;
        case Cmd.ApoSupport: SupApo = v == 1; break;
        case Cmd.Fw: Fw = Text(f); break;
        case Cmd.ChipVendor: chipVendor = Text(f); break;
        case Cmd.ChipModel: Chip = ((chipVendor ?? "") + " " + Text(f)).Trim(); break;
        case Cmd.NtfBattery: case Cmd.NtfCharge: LastBattQuery = DateTime.MinValue; break;  // re-query on next tick
      }
      if (c == Cmd.GameNtf || c == Cmd.NtfBattery || c == Cmd.NtfCharge) Log("Earbuds: " + Cmd.Describe(f));
    }
  }
  static string Text(byte[] f) { return System.Text.Encoding.ASCII.GetString(f, 7, f.Length - 8).Trim('\0', ' '); }
}

// ---------------- Windows-side data model ----------------
class Bud {
  public ulong Address; public string Name = "?"; public BluetoothDevice Dev;
  public string HfpId, DevNodeId;
  public bool Connected;
  public int? Battery;
  public int? Rssi; public DateTime RssiAt;
  public DateTime? PairedSince;
  public List<string> Services = new List<string>();
  public List<Endpoint> Audio = new List<Endpoint>();
  public Philips Ctl = new Philips();
  public string Mac { get { return string.Join(":", Enumerable.Range(0, 6).Select(i => ((Address >> (40 - 8 * i)) & 0xFF).ToString("X2"))); } }
  public string MacHex { get { return Address.ToString("X12"); } }
}

static class Probe {
  const string BATT = "{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2";
  const string INSTALL = "{83DA6326-97A6-4088-9453-A1923F573B29} 101";
  static readonly string[] AudioProfiles = { "0000110B", "0000111E", "00001108" };

  public static async Task<List<Bud>> FindPaired() {
    var res = new List<Bud>();
    var infos = await W.A(DeviceInformation.FindAllAsync(BluetoothDevice.GetDeviceSelectorFromPairingState(true)));
    var nodes = await W.A(DeviceInformation.FindAllAsync("System.Devices.DeviceInstanceId:~<\"BTHENUM\"", new[] { "System.Devices.DeviceInstanceId" }, DeviceInformationKind.Device));
    var nodeIds = nodes.Select(n => n.Id.ToUpperInvariant()).ToList();
    foreach (var di in infos) {
      try {
        var d = await W.A(BluetoothDevice.FromIdAsync(di.Id));
        if (d == null) continue;
        var b = new Bud { Address = d.BluetoothAddress, Name = d.Name, Dev = d };
        b.DevNodeId = nodeIds.FirstOrDefault(x => x.StartsWith(@"BTHENUM\DEV_" + b.MacHex));
        b.HfpId = nodeIds.FirstOrDefault(x => x.Contains("0000111E") && x.Contains(b.MacHex));
        if (nodeIds.Any(x => x.Contains(b.MacHex) && AudioProfiles.Any(p => x.Contains(p)))) res.Add(b);
      } catch { }
    }
    return res;
  }

  public static async Task Refresh(Bud b) {
    b.Connected = b.Dev.ConnectionStatus == BluetoothConnectionStatus.Connected;
    b.Name = b.Dev.Name;
    if (b.HfpId != null) {
      try {
        var di = await W.A(DeviceInformation.CreateFromIdAsync(b.HfpId, new[] { BATT }, DeviceInformationKind.Device));
        object v; b.Battery = di.Properties.TryGetValue(BATT, out v) && v != null ? (int?)Convert.ToInt32(v) : null;
      } catch { }
    }
    if (b.DevNodeId != null && !b.PairedSince.HasValue) {
      try {
        var di = await W.A(DeviceInformation.CreateFromIdAsync(b.DevNodeId, new[] { INSTALL }, DeviceInformationKind.Device));
        object v; if (di.Properties.TryGetValue(INSTALL, out v) && v is DateTimeOffset) b.PairedSince = ((DateTimeOffset)v).LocalDateTime;
      } catch { }
    }
    try { b.Audio = b.Connected ? CoreAudio.For(b.Name) : new List<Endpoint>(); } catch { b.Audio = new List<Endpoint>(); }
  }
}

// Remembers each earbud's LE address so the control channel connects right away next time.
static class Store {
  static string Path { get { return System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Application.ExecutablePath), "EarbudInfo.le-addresses.txt"); } }
  public static ulong Load(ulong classic) {
    try { foreach (var l in System.IO.File.ReadAllLines(Path)) { var p = l.Split('='); if (p.Length == 2 && Convert.ToUInt64(p[0], 16) == classic) return Convert.ToUInt64(p[1], 16); } } catch { }
    return 0;
  }
  public static void Save(ulong classic, ulong le) {
    try {
      var lines = System.IO.File.Exists(Path) ? System.IO.File.ReadAllLines(Path).Where(l => !l.StartsWith(classic.ToString("X12") + "=")).ToList() : new List<string>();
      lines.Add(classic.ToString("X12") + "=" + le.ToString("X12")); System.IO.File.WriteAllLines(Path, lines);
    } catch { }
  }
}

// ---------------- Listeners: LE broadcasts + serial channel (listen only) ----------------
class Listeners {
  public List<string> Events = new List<string>();
  public Func<Bud> Current;
  BluetoothLEAdvertisementWatcher w;
  StreamSocket sock; ulong sockFor; DateTime nextTry;

  bool scanning = true;
  public void Scan(bool on) {
    if (w == null || on == scanning) return; scanning = on;
    try { if (on) w.Start(); else w.Stop(); } catch { }
  }
  public void StartBle() {
    w = new BluetoothLEAdvertisementWatcher(); w.ScanningMode = BluetoothLEScanningMode.Active;
    W.On(w, "Received", new TypedEventHandler<BluetoothLEAdvertisementWatcher, BluetoothLEAdvertisementReceivedEventArgs>((s, e) => {
      var b = Current(); if (b == null) return;
      var name = e.Advertisement.LocalName ?? "";
      bool match = name.Length > 0 && name.IndexOf(b.Name, StringComparison.OrdinalIgnoreCase) >= 0;
      // Philips earbuds put the last 4 bytes of their classic address in the broadcast
      var tail = BitConverter.ToString(new[] { (byte)(b.Address >> 24), (byte)(b.Address >> 16), (byte)(b.Address >> 8), (byte)b.Address });
      if (!match) foreach (var md in e.Advertisement.ManufacturerData) if (BitConverter.ToString(W.Bytes(md.Data)).StartsWith(tail)) match = true;
      if (!match) return;
      b.Rssi = e.RawSignalStrengthInDBm; b.RssiAt = DateTime.Now;
      if (e.BluetoothAddress != b.Address && b.Ctl.LeAddress != e.BluetoothAddress) { b.Ctl.LeAddress = e.BluetoothAddress; Store.Save(b.Address, e.BluetoothAddress); }
    }));
    w.Start();
  }

  public async Task TickSpp() {
    var b = Current();
    if (b == null || !b.Connected) { Close(); return; }
    if (sock != null && sockFor == b.Address) return;
    Close();
    if (DateTime.Now < nextTry) return;
    nextTry = DateTime.Now.AddSeconds(15);
    try {
      var res = await W.A(b.Dev.GetRfcommServicesAsync(BluetoothCacheMode.Cached));
      var spp = res.Services.FirstOrDefault(x => x.ServiceId.Uuid == new Guid("00001101-0000-1000-8000-00805f9b34fb"));
      if (spp == null) return;
      var s = new StreamSocket();
      await W.A(s.ConnectAsync(spp.ConnectionHostName, spp.ConnectionServiceName));
      sock = s; sockFor = b.Address;
      var rd = new DataReader(s.InputStream); rd.InputStreamOptions = InputStreamOptions.Partial;
      while (sock == s) {
        uint n;
        try { n = await W.A(rd.LoadAsync(512), int.MaxValue); } catch { n = 0; }
        if (n == 0) { if (sock == s) Close(); break; }
        var buf = new byte[n]; rd.ReadBytes(buf);
        if (Cmd.Parse(buf).Count > 0) b.Ctl.Feed(buf);
        else Add("Earbuds sent: " + BitConverter.ToString(buf).Replace("-", " "));
      }
    } catch { }
  }
  public void Add(string s) { lock (Events) { Events.Insert(0, DateTime.Now.ToString("HH:mm:ss") + "  " + s); if (Events.Count > 200) Events.RemoveAt(Events.Count - 1); } }
  void Close() { if (sock != null) { var s = sock; sock = null; try { s.Dispose(); } catch { } } }
}

// Gives memory back to Windows while the app sits in the tray.
static class Mem {
  [DllImport("kernel32.dll")] static extern bool SetProcessWorkingSetSize(IntPtr p, IntPtr min, IntPtr max);
  public static void Trim() {
    try { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); SetProcessWorkingSetSize(System.Diagnostics.Process.GetCurrentProcess().Handle, (IntPtr)(-1), (IntPtr)(-1)); } catch { }
  }
}

// ---------------- UI ----------------
static class Native {
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [DllImport("user32.dll")] public static extern int GetSystemMetrics(int i);
  [DllImport("user32.dll")] public static extern uint GetDpiForSystem();
  [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr h);
  [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr h, IntPtr dc);
  [DllImport("gdi32.dll")] public static extern int GetDeviceCaps(IntPtr dc, int i);
  public static float Scale() {
    try { var d = GetDpiForSystem(); if (d > 0) return d / 96f; } catch { }
    try { var dc = GetDC(IntPtr.Zero); int d = GetDeviceCaps(dc, 88); ReleaseDC(IntPtr.Zero, dc); if (d > 0) return d / 96f; } catch { }
    return 1f;
  }
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
}

static class Theme {
  public static float S = 1f;   // display scale (1.0 = 100%)
  public static readonly Color Bg = Color.FromArgb(18, 18, 18), Surface = Color.FromArgb(24, 24, 24), Surface2 = Color.FromArgb(40, 40, 40),
    Hover = Color.FromArgb(52, 52, 52), Border = Color.FromArgb(40, 40, 40), Text1 = Color.FromArgb(255, 255, 255),
    Text2 = Color.FromArgb(179, 179, 179), Text3 = Color.FromArgb(150, 150, 150), Accent = Color.FromArgb(30, 215, 96), AccentHover = Color.FromArgb(59, 228, 119),
    OnAccent = Color.FromArgb(0, 0, 0), Off = Color.FromArgb(83, 83, 83), Warn = Color.FromArgb(245, 196, 81), Bad = Color.FromArgb(241, 94, 108),
    CloseHover = Color.FromArgb(232, 17, 35);
  public static readonly string IconFont = HasFont("Segoe Fluent Icons") ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";
  static bool HasFont(string n) { try { using (var f = new FontFamily(n)) return f.Name == n; } catch { return false; } }
  public const string IcHeadphone = "", IcGame = "", IcBass = "", IcEq = "", IcPlay = "", IcPause = "",
    IcPrev = "", IcNext = "", IcOpen = "", IcClock = "", IcSettings = "", IcMin = "", IcMax = "",
    IcRestore = "", IcClose = "", IcShuffle = "", IcRepeat = "", IcRepeatOne = "", IcBack = "", IcBolt = "", IcNote = "";
  public static Color BattColor(int pct) { return pct >= 50 ? Accent : pct >= 20 ? Warn : Bad; }

  static Dictionary<string, Font> fonts = new Dictionary<string, Font>();
  // Fonts in pixels so they scale with the drawing transform.
  public static Font F(float pt, bool semibold = false) { return Get((semibold ? "Segoe UI Semibold" : "Segoe UI"), pt); }
  public static Font I(float pt) { return Get(IconFont, pt); }
  static Font Get(string name, float pt) {
    var k = name + pt; Font f;
    if (!fonts.TryGetValue(k, out f)) { f = new Font(name, pt * 96f / 72f, GraphicsUnit.Pixel); fonts[k] = f; }
    return f;
  }

  public static GraphicsPath Round(RectangleF r, float rad) {
    var p = new GraphicsPath(); float d = Math.Min(rad * 2, Math.Min(r.Width, r.Height));
    p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
    p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90); p.CloseFigure(); return p;
  }
  public static void Fill(Graphics g, RectangleF r, float rad, Color c) { using (var p = Round(r, rad)) using (var b = new SolidBrush(c)) g.FillPath(b, p); }
  public static void Circle(Graphics g, RectangleF r, Color c) { using (var b = new SolidBrush(c)) g.FillEllipse(b, r); }
  public static void Text(Graphics g, string s, Font f, Color c, RectangleF r, StringAlignment h = StringAlignment.Near, StringAlignment v = StringAlignment.Near) {
    using (var sf = new StringFormat { Alignment = h, LineAlignment = v, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
    using (var b = new SolidBrush(c)) g.DrawString(s ?? "", f, b, r, sf);
  }
  public static void Icon(Graphics g, string glyph, float pt, Color c, RectangleF r) { Text(g, glyph, I(pt), c, new RectangleF(r.X, r.Y + 0.5f, r.Width, r.Height), StringAlignment.Center, StringAlignment.Center); }

  // Circular battery gauge with the percentage in the middle.
  public static void Ring(Graphics g, PointF center, float dia, float stroke, int? pct, Font valueFont, bool charging) {
    var r = new RectangleF(center.X - dia / 2, center.Y - dia / 2, dia, dia);
    using (var p = new Pen(Surface2, stroke)) g.DrawEllipse(p, r);
    if (pct.HasValue) {
      using (var p = new Pen(BattColor(pct.Value), stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        g.DrawArc(p, r, -90, Math.Max(2f, 360f * Math.Min(100, pct.Value) / 100f));
      Text(g, pct + "%", valueFont, Text1, r, StringAlignment.Center, StringAlignment.Center);
    } else Text(g, "—", valueFont, Text2, r, StringAlignment.Center, StringAlignment.Center);
    if (charging) {
      float bd = Math.Max(14, dia * 0.3f);
      var bolt = new RectangleF(center.X + dia * 0.5f - bd * 0.7f, center.Y - dia * 0.5f - bd * 0.2f, bd, bd);
      Circle(g, bolt, Accent); Icon(g, IcBolt, bd * 0.4f, OnAccent, bolt);
    }
  }
  public static Icon MakeIcon(int size) {
    var bmp = new Bitmap(size, size);
    using (var g = Graphics.FromImage(bmp)) {
      g.SmoothingMode = SmoothingMode.AntiAlias; g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
      Fill(g, new RectangleF(0, 0, size, size), size * 0.28f, Accent);
      Text(g, IcHeadphone, new Font(IconFont, size * 0.5f, GraphicsUnit.Pixel), OnAccent, new RectangleF(0, size * 0.04f, size, size), StringAlignment.Center, StringAlignment.Center);
    }
    return System.Drawing.Icon.FromHandle(bmp.GetHicon());
  }
}

// Simple key=value settings stored next to the exe.
static class Settings {
  static Dictionary<string, string> d;
  static string Path { get { return System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Application.ExecutablePath), "EarbudInfo.settings.txt"); } }
  static void Load() {
    if (d != null) return; d = new Dictionary<string, string>();
    try { foreach (var l in System.IO.File.ReadAllLines(Path)) { int i = l.IndexOf('='); if (i > 0) d[l.Substring(0, i)] = l.Substring(i + 1); } } catch { }
  }
  public static string Get(string k, string def) { Load(); string v; return d.TryGetValue(k, out v) ? v : def; }
  public static bool Bool(string k, bool def) { return Get(k, def ? "1" : "0") == "1"; }
  public static void Set(string k, string v) {
    Load(); d[k] = v;
    try { System.IO.File.WriteAllLines(Path, d.Select(x => x.Key + "=" + x.Value)); } catch { }
  }
  public static bool StartWithWindows {
    get { try { using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run")) return k != null && k.GetValue("EarbudInfo") != null; } catch { return false; } }
    set {
      try {
        using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true)) {
          if (value) k.SetValue("EarbudInfo", "\"" + Application.ExecutablePath + "\" --tray"); else k.DeleteValue("EarbudInfo", false);
        }
      } catch { }
    }
  }
}

// Global keyboard shortcuts.
static class Shortcuts {
  public static readonly string[] Ids = { "panel", "playpause", "prev", "next", "shuffle", "repeat", "eq", "game", "bass" };
  public static readonly string[] Names = { "Show quick panel", "Play / pause", "Previous track", "Next track", "Shuffle", "Repeat", "Next sound preset", "Game mode", "Dynamic bass" };
  static readonly string[] Defaults = { "2,57", "", "", "", "3,83", "3,82", "3,69", "3,71", "" };   // Ctrl+9, Ctrl+Alt+S, Ctrl+Alt+R, Ctrl+Alt+E, Ctrl+Alt+G
  public static string Raw(string id) { return Settings.Get("hk." + id, Defaults[Array.IndexOf(Ids, id)]); }
  public static bool Parse(string raw, out int mods, out int vk) {
    mods = 0; vk = 0; if (string.IsNullOrEmpty(raw)) return false;
    var p = raw.Split(','); return p.Length == 2 && int.TryParse(p[0], out mods) && int.TryParse(p[1], out vk) && vk > 0;
  }
  public static string Text(string id) {
    int m, vk; if (!Parse(Raw(id), out m, out vk)) return "Not set";
    var parts = new List<string>();
    if ((m & 2) != 0) parts.Add("Ctrl"); if ((m & 1) != 0) parts.Add("Alt"); if ((m & 4) != 0) parts.Add("Shift"); if ((m & 8) != 0) parts.Add("Win");
    var n = ((Keys)vk).ToString();
    if (n.Length == 2 && n[0] == 'D' && char.IsDigit(n[1])) n = n.Substring(1);
    if (n.StartsWith("NumPad")) n = "Num " + n.Substring(6);
    var map = new Dictionary<string, string> { { "Oemcomma", "," }, { "OemPeriod", "." }, { "OemMinus", "-" }, { "Oemplus", "=" }, { "OemQuestion", "/" }, { "Oem1", ";" }, { "Oem7", "'" }, { "OemOpenBrackets", "[" }, { "Oem6", "]" }, { "Oem5", "\\" }, { "Oemtilde", "`" } };
    string mm; if (map.TryGetValue(n, out mm)) n = mm;
    parts.Add(n); return string.Join(" + ", parts);
  }
  public static string Panel { get { var t = Text("panel"); return t == "Not set" ? "the tray icon" : t; } }
}

class Hotkeys : NativeWindow, IDisposable {
  [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr h, int id, int mods, int vk);
  [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr h, int id);
  public event Action<string> Pressed = a => { };
  public HashSet<string> Failed = new HashSet<string>();
  public Hotkeys() { CreateHandle(new CreateParams()); Apply(); }
  public void Suspend() { for (int i = 0; i < Shortcuts.Ids.Length; i++) UnregisterHotKey(Handle, i + 1); }
  public void Apply() {
    Suspend(); Failed.Clear();
    for (int i = 0; i < Shortcuts.Ids.Length; i++) {
      int m, vk; if (!Shortcuts.Parse(Shortcuts.Raw(Shortcuts.Ids[i]), out m, out vk)) continue;
      if (!RegisterHotKey(Handle, i + 1, m | 0x4000, vk)) Failed.Add(Shortcuts.Ids[i]);
    }
  }
  protected override void WndProc(ref Message m) {
    if (m.Msg == 0x0312) { int i = m.WParam.ToInt32() - 1; if (i >= 0 && i < Shortcuts.Ids.Length) Pressed(Shortcuts.Ids[i]); }
    base.WndProc(ref m);
  }
  public void Dispose() { Suspend(); DestroyHandle(); }
}

// Now-playing info and transport controls through Windows' media controls.
class Media {
  [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, int flags, IntPtr extra);
  Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager mgr;
  public string Title, Artist, App; public bool Playing, Shuffle, CanShuffle, CanRepeat; public int Repeat;   // 0 off, 1 one, 2 all
  public Image Art; string artKey;
  Windows.Media.Control.GlobalSystemMediaTransportControlsSession Session() { try { return mgr != null ? mgr.GetCurrentSession() : null; } catch { return null; } }
  public async Task Refresh() {
    try {
      if (mgr == null) mgr = await W.A(Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager.RequestAsync());
      var s = mgr.GetCurrentSession();
      if (s == null) { Title = Artist = App = null; Playing = Shuffle = CanShuffle = CanRepeat = false; Repeat = 0; if (Art != null) Art.Dispose(); Art = null; artKey = null; return; }
      var p = await W.A(s.TryGetMediaPropertiesAsync());
      Title = p.Title; Artist = p.Artist;
      var key = p.Title + "|" + p.Artist + "|" + p.AlbumTitle;
      if (key != artKey) {   // album art, loaded once per track
        artKey = key; Image art = null;
        try {
          if (p.Thumbnail != null) {
            var st = await W.A(p.Thumbnail.OpenReadAsync());
            var rd = new DataReader(st.GetInputStreamAt(0)); uint size = (uint)st.Size;
            await W.A(rd.LoadAsync(size)); var bytes = new byte[size]; rd.ReadBytes(bytes);
            using (var ms = new System.IO.MemoryStream(bytes)) using (var full = Image.FromStream(ms)) {
              art = new Bitmap(128, 128);
              using (var g = Graphics.FromImage(art)) { g.InterpolationMode = InterpolationMode.HighQualityBicubic; g.DrawImage(full, 0, 0, 128, 128); }
            }
          }
        } catch { }
        var old = Art; Art = art; if (old != null) old.Dispose();
      }
      var pi = s.GetPlaybackInfo();
      Playing = pi.PlaybackStatus == Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
      var sh = pi.IsShuffleActive; Shuffle = sh.HasValue && sh.Value;
      var rp = pi.AutoRepeatMode;
      Repeat = !rp.HasValue ? 0 : rp.Value == Windows.Media.MediaPlaybackAutoRepeatMode.Track ? 1 : rp.Value == Windows.Media.MediaPlaybackAutoRepeatMode.List ? 2 : 0;
      CanShuffle = pi.Controls.IsShuffleEnabled; CanRepeat = pi.Controls.IsRepeatEnabled;
      var id = s.SourceAppUserModelId ?? "";
      if (id.Contains("!")) id = id.Substring(id.LastIndexOf('!') + 1);
      if (id.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) id = id.Substring(0, id.Length - 4);
      if (id.IndexOf("spotify", StringComparison.OrdinalIgnoreCase) >= 0) id = "Spotify";
      App = id.Length > 0 ? char.ToUpper(id[0]) + id.Substring(1) : null;
    } catch { }
  }
  public async Task Command(int which) {   // 0 prev, 1 play/pause, 2 next
    bool ok = false;
    try {
      var s = Session();
      if (s != null) ok = await W.A(which == 0 ? s.TrySkipPreviousAsync() : which == 1 ? s.TryTogglePlayPauseAsync() : s.TrySkipNextAsync());
    } catch { }
    if (!ok) { byte vk = (byte)(which == 0 ? 0xB1 : which == 1 ? 0xB3 : 0xB0); keybd_event(vk, 0, 1, IntPtr.Zero); keybd_event(vk, 0, 3, IntPtr.Zero); }
    if (which == 1) Playing = !Playing;
    await Task.Delay(250); await Refresh();
  }
  public async Task ToggleShuffle() {
    await Refresh(); var s = Session(); if (s == null) return;
    try { await W.A(s.TryChangeShuffleActiveAsync(!Shuffle)); Shuffle = !Shuffle; } catch { }
    await Task.Delay(250); await Refresh();
  }
  public async Task CycleRepeat() {   // off -> all -> one -> off
    await Refresh(); var s = Session(); if (s == null) return;
    var next = Repeat == 0 ? Windows.Media.MediaPlaybackAutoRepeatMode.List : Repeat == 2 ? Windows.Media.MediaPlaybackAutoRepeatMode.Track : Windows.Media.MediaPlaybackAutoRepeatMode.None;
    try { await W.A(s.TryChangeAutoRepeatModeAsync(next)); } catch { }
    await Task.Delay(250); await Refresh();
  }
}

// Owns the earbud state; the dashboard and quick panel both read from it.
class Engine {
  public List<Bud> Buds = new List<Bud>(); public Bud Cur; public Listeners L = new Listeners(); public Media Media = new Media();
  public bool Sending, Loaded; public event Action Changed = () => { };
  public Func<bool> Active = () => true;   // is a window showing?
  Timer timer; bool busy, wasActive; int ticks, idle;

  public async Task Init() {
    L.Current = () => Cur;
    try { Buds = await Probe.FindPaired(); } catch { Buds = new List<Bud>(); }
    foreach (var b in Buds) { b.Ctl.Log = L.Add; b.Ctl.LeAddress = Store.Load(b.Address); try { await Probe.Refresh(b); } catch { } }
    Buds = Buds.OrderByDescending(b => b.Connected).ToList();
    var saved = Settings.Get("device", "");
    Cur = Pick(); Loaded = true;
    try { L.StartBle(); } catch { }
    await Media.Refresh();
    Changed();
    timer = new Timer { Interval = 1000 }; timer.Tick += async (s, e) => await Tick(); timer.Start();
  }
  public void Select(Bud b) { if (b != Cur) { if (Cur != null) Cur.Ctl.Reset(); Cur = b; Changed(); } }
  public static string DefaultId { get { return Settings.Get("defaultDevice", Settings.Get("device", "")); } }
  // Connected default first, then any connected pair, then the default, then anything.
  Bud Pick() {
    var def = DefaultId; var conn = Buds.Where(b => b.Connected).ToList();
    return conn.FirstOrDefault(b => b.MacHex == def) ?? conn.FirstOrDefault() ?? Buds.FirstOrDefault(b => b.MacHex == def) ?? Buds.FirstOrDefault();
  }
  // Follow whichever earbuds connect (checked every 3 seconds; a cheap status read).
  void Follow() {
    if (Buds.Count < 2 || !Settings.Bool("autoSwitch", true)) return;
    foreach (var x in Buds) { try { x.Connected = x.Dev.ConnectionStatus == BluetoothConnectionStatus.Connected; } catch { } }
    if (Cur != null && Cur.Connected) return;
    var p = Pick();
    if (p != null && p != Cur && p.Connected) { L.Add("Switched to " + p.Name + " (connected)"); Select(p); }
  }

  async Task Tick() {
    if (busy) return; busy = true;
    try {
      if (ticks % 3 == 0 || !Loaded) Follow();
      bool active = Active();
      if (active && !wasActive && Cur != null) { Cur.Ctl.LastBattQuery = DateTime.MinValue; Cur.Ctl.ReconnectSoon(); }
      wasActive = active;
      if (Cur != null) {
        if (active) await Probe.Refresh(Cur);
        else Cur.Connected = Cur.Dev.ConnectionStatus == BluetoothConnectionStatus.Connected;   // cheap check only
        var t1 = L.TickSpp();
        if (!Sending) await Cur.Ctl.Tick(Cur.Connected);
      }
      L.Scan(active || Cur == null || Cur.Ctl.LeAddress == 0);   // signal scanning only while it's on screen (or still learning the address)
      if (active) { idle = 0; if (++ticks % 2 == 0) await Media.Refresh(); }
      else if (++idle == 4 || idle % 300 == 0) Mem.Trim();
    } catch { }
    busy = false; Changed();
  }

  public async Task Set(int cmd, int value, int confirm, Func<Philips, int?> read, bool chime) {
    if (Cur == null || !Cur.Ctl.Ready || Sending) return;
    var ctl = Cur.Ctl; Sending = true; Changed();
    try { await ctl.Set(cmd, value, confirm); await Task.Delay(300); } catch { }
    Sending = false; Changed();
    if (chime && read(ctl) == value && Settings.Bool("chime", true)) Chime.Play(value == 1);   // only once the earbuds confirm the change
  }
  public Task ToggleGame() { var c = Cur == null ? null : Cur.Ctl; return c == null || !c.Game.HasValue ? Task.FromResult(0) : Set(Cmd.GameSet, c.Game == 1 ? 0 : 1, Cmd.GameGet, x => x.Game, true); }
  public Task ToggleBass() { var c = Cur == null ? null : Cur.Ctl; return c == null || !c.Bass.HasValue ? Task.FromResult(0) : Set(Cmd.BassSet, c.Bass == 1 ? 0 : 1, Cmd.BassGet, x => x.Bass, true); }
  public Task SetEq(int v) { return Set(Cmd.EqSet, v, Cmd.EqGet, x => x.Eq, false); }
  public Task SetApo(int v) { return Set(Cmd.ApoSet, v, Cmd.ApoGet, x => x.Apo, false); }
  public bool CanControl(bool supported) { return Cur != null && Cur.Connected && Cur.Ctl.Ready && !Sending && supported; }

  // Made-up data for README screenshots (--demo-shot): no real addresses, devices or media.
  public Task Demo() {
    var a = new Bud { Address = 0x001A2B3C4D5E, Name = "Philips TAQ2000", Connected = true, Battery = 80, Rssi = -48, RssiAt = DateTime.Now.AddSeconds(-12), PairedSince = new DateTime(2026, 1, 15) };
    var k = a.Ctl; k.Ready = true; k.Status = "Connected"; k.L = 80; k.R = 70; k.Case = 60; k.Charge = 0; k.Game = 0; k.Eq = 3; k.Bass = 1; k.Apo = 0;
    k.SupGame = k.SupEq = k.SupBass = k.SupApo = true; k.Fw = "V2.0.4.6"; k.Chip = "Bluetrum AB5716D";
    a.Audio = new List<Endpoint> { new Endpoint { Name = "Headphones (Philips TAQ2000)", Render = true, IsDefault = true, Peak = 0.2f, Format = "44.1 kHz, 2 ch, 32-bit" } };
    var b = new Bud { Address = 0x0A0B0C0D0E0F, Name = "Other Earbuds", Connected = false };
    Buds = new List<Bud> { a, b }; Cur = a; Loaded = true;
    Media.Title = "Midnight Drive"; Media.Artist = "Example Artist"; Media.App = "Spotify"; Media.Playing = true;
    Media.CanShuffle = Media.CanRepeat = true; Media.Shuffle = true; Media.Repeat = 2;
    var art = new Bitmap(128, 128);
    using (var g = Graphics.FromImage(art)) {
      g.SmoothingMode = SmoothingMode.AntiAlias;
      using (var br = new LinearGradientBrush(new Rectangle(0, 0, 128, 128), Color.FromArgb(30, 215, 96), Color.FromArgb(40, 30, 90), 45f)) g.FillRectangle(br, 0, 0, 128, 128);
      using (var br = new SolidBrush(Color.FromArgb(70, 255, 255, 255))) { g.FillEllipse(br, 52, 18, 64, 64); g.FillEllipse(br, 14, 66, 40, 40); }
    }
    Media.Art = art;
    foreach (var s in new[] { "Connected to the Philips control channel", "You set sound preset to Powerful", "Earbuds: game mode switched OFF", "You set dynamic bass ON", "Earbuds: battery level changed" }) L.Add(s);
    Changed(); return Task.FromResult(0);
  }
}

// Short confirmation chime played through the default output (your earbuds).
static class Chime {
  static byte[] on, off;
  public static void Play(bool up) {
    try {
      if (on == null) { on = Make(new[] { 660.0, 990.0 }); off = Make(new[] { 990.0, 660.0 }); }
      var p = new System.Media.SoundPlayer(new System.IO.MemoryStream(up ? on : off)); p.Play();
    } catch { }
  }
  static byte[] Make(double[] notes) {
    const int rate = 44100; int per = rate * 110 / 1000, gap = rate * 30 / 1000;
    var samples = new List<short>();
    foreach (var hz in notes) {
      for (int i = 0; i < per; i++) {
        double env = Math.Min(1.0, i / (rate * 0.005)) * Math.Pow(1.0 - (double)i / per, 2);
        samples.Add((short)(Math.Sin(2 * Math.PI * hz * i / rate) * env * 9000));
      }
      for (int i = 0; i < gap; i++) samples.Add(0);
    }
    var ms = new System.IO.MemoryStream(); var bw = new System.IO.BinaryWriter(ms);
    int dataLen = samples.Count * 2;
    bw.Write(System.Text.Encoding.ASCII.GetBytes("RIFF")); bw.Write(36 + dataLen); bw.Write(System.Text.Encoding.ASCII.GetBytes("WAVEfmt "));
    bw.Write(16); bw.Write((short)1); bw.Write((short)1); bw.Write(rate); bw.Write(rate * 2); bw.Write((short)2); bw.Write((short)16);
    bw.Write(System.Text.Encoding.ASCII.GetBytes("data")); bw.Write(dataLen); foreach (var s in samples) bw.Write(s);
    return ms.ToArray();
  }
}

static class Dwm {
  [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int val, int size);
  public static void Style(IntPtr h) {
    try { int dark = 1; DwmSetWindowAttribute(h, 20, ref dark, 4); } catch { }
    try { int c = 2; DwmSetWindowAttribute(h, 33, ref c, 4); } catch { }
  }
}

class Hit { public RectangleF R; public Func<Task> Click; public bool Enabled = true; public string Id, Name; public bool Tip; }

// A window that draws everything itself at the display's real resolution.
class PaintedForm : Form {
  protected List<Hit> hits = new List<Hit>(); protected string hover;
  public PaintedForm() {
    AutoScaleMode = AutoScaleMode.None; DoubleBuffered = true;
    SetStyle(ControlStyles.ResizeRedraw | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
  }
  protected PointF L(Point p) { return new PointF(p.X / Theme.S, p.Y / Theme.S); }
  protected float LW { get { return ClientSize.Width / Theme.S; } }
  protected float LH { get { return ClientSize.Height / Theme.S; } }
  protected Hit HitAt(PointF p) { for (int i = hits.Count - 1; i >= 0; i--) if (hits[i].R.Contains(p)) return hits[i].Enabled ? hits[i] : null; return null; }
  protected override void OnMouseMove(MouseEventArgs e) {
    base.OnMouseMove(e);
    var h = HitAt(L(e.Location)); var id = h == null ? null : h.Id;
    Cursor = h != null ? Cursors.Hand : Cursors.Default;
    if (id != hover) { hover = id; Invalidate(); TipFor(h); }
  }
  protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); TipFor(null); if (hover != null) { hover = null; Invalidate(); } }
  protected override async void OnMouseClick(MouseEventArgs e) {
    base.OnMouseClick(e);
    if (e.Button != MouseButtons.Left) return;
    TipFor(null); if (focus != null) { focus = null; Invalidate(); }
    var h = HitAt(L(e.Location)); if (h != null && h.Click != null) await h.Click();
  }
  public void PaintTo(Graphics g) { OnPaint(new PaintEventArgs(g, ClientRectangle)); }
  protected void Add(string id, RectangleF r, bool enabled, Func<Task> click, string name = null, bool tip = false) { hits.Add(new Hit { Id = id, R = r, Enabled = enabled, Click = click, Name = name, Tip = tip }); }

  // ---- keyboard: Tab / arrows move a green focus ring, Enter or Space presses
  protected string focus;
  protected virtual bool CaptureKeys { get { return false; } }
  protected override bool ProcessCmdKey(ref Message msg, Keys keyData) {
    var k = keyData & Keys.KeyCode;
    if (!CaptureKeys) {
      if (k == Keys.Tab || k == Keys.Right || k == Keys.Down || k == Keys.Left || k == Keys.Up) {
        MoveFocus((keyData & Keys.Shift) != 0 || k == Keys.Left || k == Keys.Up ? -1 : 1); return true;
      }
      if ((k == Keys.Enter || k == Keys.Space) && focus != null) {
        var h = hits.FirstOrDefault(x => x.Id == focus);
        if (h != null) Press(h);
        return true;
      }
    }
    return base.ProcessCmdKey(ref msg, keyData);
  }
  void MoveFocus(int d) {
    var list = hits.Where(h => h.Enabled && h.Click != null).ToList(); if (list.Count == 0) return;
    int i = list.FindIndex(h => h.Id == focus);
    i = i < 0 ? (d > 0 ? 0 : list.Count - 1) : (i + d + list.Count) % list.Count;
    focus = list[i].Id; Invalidate();
    try { AccessibilityNotifyClients(AccessibleEvents.Focus, hits.IndexOf(list[i])); } catch { }
  }
  protected void DrawFocus(Graphics g) {
    if (focus == null) return;
    var h = hits.FirstOrDefault(x => x.Id == focus); if (h == null) return;
    var r = h.R; r.Inflate(3, 3);
    using (var p = new Pen(Theme.Accent, 2)) using (var path = Theme.Round(r, Math.Min(r.Height / 2, 12))) g.DrawPath(p, path);
  }

  // ---- screen readers: every clickable area is exposed as a named button
  public List<Hit> Hits { get { return hits; } }
  public string FocusId { get { return focus; } }
  public async void Press(Hit h) { if (h.Enabled && h.Click != null) await h.Click(); }
  public Rectangle ScreenRect(RectangleF r) { float S = Theme.S; return RectangleToScreen(new Rectangle((int)(r.X * S), (int)(r.Y * S), (int)(r.Width * S), (int)(r.Height * S))); }
  protected override AccessibleObject CreateAccessibilityInstance() { return new PaintedAccessible(this); }

  // ---- dark tooltips for icon-only buttons
  ToolTip tt; Timer tipTimer; Hit tipHit;
  static Font tipFont;
  void TipFor(Hit h) {
    if (tt == null) {
      if (h == null) return;
      tipFont = tipFont ?? new Font("Segoe UI", 9f);
      tt = new ToolTip { OwnerDraw = true, UseAnimation = false, UseFading = false };
      tt.Popup += (s, e) => { var sz = TextRenderer.MeasureText(tipHit == null ? "" : (tipHit.Name ?? ""), tipFont); e.ToolTipSize = new Size(sz.Width + (int)(18 * Theme.S), sz.Height + (int)(10 * Theme.S)); };
      tt.Draw += (s, e) => {
        e.Graphics.Clear(Theme.Surface2);
        using (var p = new Pen(Theme.Hover)) e.Graphics.DrawRectangle(p, 0, 0, e.Bounds.Width - 1, e.Bounds.Height - 1);
        TextRenderer.DrawText(e.Graphics, e.ToolTipText, tipFont, e.Bounds, Theme.Text1, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
      };
      tipTimer = new Timer { Interval = 500 };
      tipTimer.Tick += (s, e) => {
        tipTimer.Stop(); if (tipHit == null || !Visible) return;
        float S = Theme.S;
        tt.Show(tipHit.Name, this, new Point((int)(tipHit.R.X * S), (int)((tipHit.R.Bottom + 6) * S)), 4000);
      };
    }
    tipTimer.Stop(); tt.Hide(this);
    tipHit = h != null && h.Tip && !string.IsNullOrEmpty(h.Name) ? h : null;
    if (tipHit != null) tipTimer.Start();
  }
  protected static Task Done() { return Task.FromResult(0); }
  protected Graphics Begin(PaintEventArgs e) {
    var g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias; g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
    g.InterpolationMode = InterpolationMode.HighQualityBicubic; g.PixelOffsetMode = PixelOffsetMode.HighQuality;
    g.ScaleTransform(Theme.S, Theme.S); hits.Clear(); return g;
  }
  protected void ShowMenu(ContextMenuStrip m, RectangleF under) { m.Show(PointToScreen(new Point((int)(under.X * Theme.S), (int)(under.Bottom * Theme.S + 4)))); }
  protected ContextMenuStrip DropMenu(IEnumerable<string> items, int? current, Func<int, Task> pick) {
    return DarkMenu.Make(items, current, pick);
  }
}

class PaintedAccessible : Control.ControlAccessibleObject {
  readonly PaintedForm f;
  public PaintedAccessible(PaintedForm form) : base(form) { f = form; }
  public override int GetChildCount() { return f.Hits.Count; }
  public override AccessibleObject GetChild(int i) { return i >= 0 && i < f.Hits.Count ? new HitAccessible(f, f.Hits[i], this) : null; }
  public override AccessibleObject GetFocused() { var h = f.Hits.FirstOrDefault(x => x.Id == f.FocusId); return h == null ? base.GetFocused() : new HitAccessible(f, h, this); }
}
class HitAccessible : AccessibleObject {
  readonly PaintedForm f; readonly Hit h; readonly AccessibleObject parent;
  public HitAccessible(PaintedForm form, Hit hit, AccessibleObject p) { f = form; h = hit; parent = p; }
  public override string Name { get { return h.Name ?? h.Id; } set { } }
  public override AccessibleRole Role { get { return AccessibleRole.PushButton; } }
  public override Rectangle Bounds { get { return f.ScreenRect(h.R); } }
  public override AccessibleObject Parent { get { return parent; } }
  public override AccessibleStates State {
    get { var s = AccessibleStates.Focusable; if (!h.Enabled) s |= AccessibleStates.Unavailable; if (h.Id == f.FocusId) s |= AccessibleStates.Focused; return s; }
  }
  public override string DefaultAction { get { return "Press"; } }
  public override void DoDefaultAction() { f.BeginInvoke(new Action(() => f.Press(h))); }
}

// ---------------- Quick panel ----------------
class Flyout : PaintedForm {
  readonly Engine E; readonly Action openDashboard; readonly bool shot;
  Timer anim; int animStep; int targetTop; DateTime lastHidden;
  const int Wd = 360, Ht = 400;

  public Flyout(Engine e, Action openDash, bool shotMode) {
    E = e; openDashboard = openDash; shot = shotMode;
    FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true; StartPosition = FormStartPosition.Manual;
    BackColor = Theme.Surface; ClientSize = new Size((int)(Wd * Theme.S), (int)(Ht * Theme.S)); KeyPreview = true; Text = "Earbud quick controls";
    Deactivate += (s, a) => { if (!shot) HideFly(); };
    KeyDown += async (s, a) => { if (a.KeyCode == Keys.Escape) HideFly(); else if (a.KeyCode == Keys.Space) await E.Media.Command(1); };
    E.Changed += () => { if (Visible) Invalidate(); };
    anim = new Timer { Interval = 12 };
    anim.Tick += (s, a) => { animStep++; double t = Math.Min(1.0, animStep / 10.0); double ease = 1 - Math.Pow(1 - t, 3); Opacity = ease; Top = targetTop + (int)((1 - ease) * 14 * Theme.S); if (t >= 1) anim.Stop(); };
  }
  protected override CreateParams CreateParams { get { var cp = base.CreateParams; cp.ClassStyle |= 0x20000; cp.ExStyle |= 0x80; return cp; } } // drop shadow, tool window
  protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Dwm.Style(Handle); }
  protected override bool ShowWithoutActivation { get { return shot; } }

  public void Toggle() { if (Visible) HideFly(); else if ((DateTime.Now - lastHidden).TotalMilliseconds > 250) ShowFly(); }
  public void ShowFly() {
    if (shot) { Location = new Point(-30000, -30000); Show(); return; }
    var wa = Screen.FromPoint(Cursor.Position).WorkingArea; int m = (int)(12 * Theme.S);
    targetTop = wa.Bottom - Height - m; Left = wa.Right - Width - m; Top = targetTop + (int)(14 * Theme.S); Opacity = 0;
    Show(); Activate(); animStep = 0; anim.Start();
    var t = E.Media.Refresh();
  }
  public void HideFly() { if (!Visible) return; anim.Stop(); Hide(); lastHidden = DateTime.Now; }

  protected override void OnPaint(PaintEventArgs e) {
    var g = Begin(e);
    using (var p = new Pen(Theme.Border)) g.DrawRectangle(p, 0, 0, Wd - 1 / Theme.S, Ht - 1 / Theme.S);
    var b = E.Cur; var c = b == null ? null : b.Ctl; bool conn = b != null && b.Connected;

    // Header
    Theme.Circle(g, new RectangleF(14, 14, 32, 32), conn ? Theme.Accent : Theme.Surface2);
    Theme.Icon(g, Theme.IcHeadphone, 12, conn ? Theme.OnAccent : Theme.Text1, new RectangleF(14, 14, 32, 32));
    Theme.Text(g, b == null ? "No earbuds" : b.Name, Theme.F(10.5f, true), Theme.Text1, new RectangleF(54, 12, Wd - 54 - 46, 20));
    string status = b == null ? (E.Loaded ? "No paired earbuds found" : "Loading...") : !conn ? "Not connected" : !c.Ready ? c.Status :
      E.Sending ? "Updating..." : "Connected" + (c.Game == 1 ? "  ·  Game mode" : "");
    Theme.Text(g, status, Theme.F(8.25f), conn ? Theme.Text2 : Theme.Warn, new RectangleF(54, 31, Wd - 54 - 46, 16));
    var openR = new RectangleF(Wd - 14 - 28, 16, 28, 28);
    if (hover == "open") Theme.Fill(g, openR, 7, Theme.Hover);
    Theme.Icon(g, Theme.IcOpen, 10, Theme.Text2, openR);
    Add("open", openR, true, () => { HideFly(); openDashboard(); return Done(); }, "Open dashboard", true);

    // Battery: small rings
    float colW = (Wd - 28) / 3f, ringY = 82;
    var names = new[] { "Left", "Right", "Case" };
    int?[] vals = c != null && conn ? new[] { c.L, c.R, c.Case } : new int?[] { null, null, null };
    var chg = new[] { c != null && conn && c.Charge.HasValue && (c.Charge & 1) != 0, c != null && conn && c.Charge.HasValue && (c.Charge & 2) != 0, false };
    for (int i = 0; i < 3; i++) {
      float cx = 14 + colW * i + colW / 2;
      Theme.Ring(g, new PointF(cx, ringY), 42, 4, vals[i], Theme.F(8.25f, true), chg[i]);
      Theme.Text(g, names[i], Theme.F(8.25f), Theme.Text2, new RectangleF(cx - colW / 2, ringY + 24, colW, 16), StringAlignment.Center);
    }

    // Controls: round icon buttons
    // each button: feature name, and its current value underneath
    var eqVal = c != null && conn && c.Eq.HasValue && c.Eq.Value < Philips.EqNames.Length ? Philips.EqNames[c.Eq.Value] : "—";
    Func<int?, string> onOff = v => c == null || !conn || !v.HasValue ? "—" : v == 1 ? "On" : "Off";
    float by = 150;
    RoundButton(g, "game", 14 + colW * 0 + colW / 2, by, Theme.IcGame, "Game mode", onOff(c == null ? null : c.Game), c != null && c.Game == 1, E.CanControl(c != null && c.SupGame && c.Game.HasValue), () => E.ToggleGame());
    RoundButton(g, "bass", 14 + colW * 1 + colW / 2, by, Theme.IcBass, "Dynamic bass", onOff(c == null ? null : c.Bass), c != null && c.Bass == 1, E.CanControl(c != null && c.SupBass && c.Bass.HasValue), () => E.ToggleBass());
    RoundButton(g, "eq", 14 + colW * 2 + colW / 2, by, Theme.IcEq, "Sound preset", eqVal, false, E.CanControl(c != null && c.SupEq && c.Eq.HasValue),
      () => E.SetEq(((c.Eq ?? 0) + 1) % Philips.EqNames.Length));

    // Media: most of the panel
    var m = E.Media;
    var mc = new RectangleF(10, 218, Wd - 20, Ht - 228);
    Theme.Fill(g, mc, 12, Theme.Surface2);
    var art = new RectangleF(mc.X + 12, mc.Y + 12, 76, 76);
    DrawArt(g, m, art);
    float tx = art.Right + 14, tw = mc.Right - tx - 12;
    bool none = string.IsNullOrEmpty(m.Title);
    Theme.Text(g, none ? "Nothing playing" : m.Title, Theme.F(12, true), none ? Theme.Text2 : Theme.Text1, new RectangleF(tx, art.Y + 8, tw, 24));
    Theme.Text(g, none ? "Start music in any app" : (m.Artist ?? ""), Theme.F(9.5f), Theme.Text2, new RectangleF(tx, art.Y + 34, tw, 20));
    if (!string.IsNullOrEmpty(m.App)) Theme.Text(g, m.App, Theme.F(8.25f, true), Theme.Accent, new RectangleF(tx, art.Y + 56, tw, 16));
    Transport(g, this, m, mc.Bottom - 40, Wd / 2f, 1f);
    DrawFocus(g);
  }

  public static void DrawArt(Graphics g, Media m, RectangleF art) {
    if (m.Art != null) { using (var p = Theme.Round(art, 8)) { var st = g.Save(); g.SetClip(p, CombineMode.Intersect); g.DrawImage(m.Art, art); g.Restore(st); } }
    else { Theme.Fill(g, art, 8, Theme.Hover); Theme.Icon(g, Theme.IcNote, art.Width * 0.26f, Theme.Text2, art); }
  }

  // Shuffle · previous · play/pause · next · repeat (shared with the dashboard)
  public static void Transport(Graphics g, PaintedForm f, Media m, float y, float mid, float k) {
    var flyHover = f is Flyout ? ((Flyout)f).hover : ((Dashboard)f).HoverId;
    Action<string, float, float, string, Color, bool, Func<Task>, string> btn = (id, cx, d, icon, col, primary, click, name) => {
      var r = new RectangleF(cx - d / 2, y - d / 2, d, d);
      if (primary) Theme.Circle(g, r, flyHover == id ? Theme.AccentHover : Theme.Accent);
      else if (flyHover == id) Theme.Circle(g, r, Theme.Hover);
      Theme.Icon(g, icon, d * (primary ? 0.3f : 0.3f), primary ? Theme.OnAccent : col, new RectangleF(r.X + (icon == Theme.IcPlay ? 1 : 0), r.Y, r.Width, r.Height));
      if (f is Flyout) ((Flyout)f).AddHit(id, r, click, name); else ((Dashboard)f).AddHit(id, r, click, name);
    };
    // unavailable (the music app doesn't support it) is clearly dimmer than plain "off"
    Color shCol = !m.CanShuffle ? Theme.Off : m.Shuffle ? Theme.Accent : Theme.Text2;
    Color rpCol = !m.CanRepeat ? Theme.Off : m.Repeat > 0 ? Theme.Accent : Theme.Text2;
    string app = string.IsNullOrEmpty(m.App) ? "this app" : m.App;
    string shName = !m.CanShuffle ? "Shuffle is not available in " + app : "Shuffle: " + (m.Shuffle ? "on" : "off");
    string rpName = !m.CanRepeat ? "Repeat is not available in " + app : "Repeat: " + (m.Repeat == 1 ? "this track" : m.Repeat == 2 ? "all" : "off");
    btn("shuffle", mid - 136 * k, 34 * k, Theme.IcShuffle, shCol, false, () => m.ToggleShuffle(), shName);
    btn("prev", mid - 74 * k, 44 * k, Theme.IcPrev, Theme.Text1, false, () => m.Command(0), "Previous track");
    btn("play", mid, 56 * k, m.Playing ? Theme.IcPause : Theme.IcPlay, Theme.Text1, true, () => m.Command(1), m.Playing ? "Pause" : "Play");
    btn("next", mid + 74 * k, 44 * k, Theme.IcNext, Theme.Text1, false, () => m.Command(2), "Next track");
    btn("repeat", mid + 136 * k, 34 * k, m.Repeat == 1 ? Theme.IcRepeatOne : Theme.IcRepeat, rpCol, false, () => m.CycleRepeat(), rpName);
    if (m.Shuffle) Theme.Circle(g, new RectangleF(mid - 136 * k - 2, y + 13 * k, 4, 4), Theme.Accent);
    if (m.Repeat > 0) Theme.Circle(g, new RectangleF(mid + 136 * k - 2, y + 13 * k, 4, 4), Theme.Accent);
  }
  public void AddHit(string id, RectangleF r, Func<Task> click, string name = null) { Add(id, r, true, click, name, true); }

  void RoundButton(Graphics g, string id, float cx, float cy, string icon, string label, string value, bool on, bool enabled, Func<Task> click) {
    float d = 40; var r = new RectangleF(cx - d / 2, cy - d / 2, d, d);
    Color bg = on ? (hover == id ? Theme.AccentHover : Theme.Accent) : (hover == id ? Theme.Hover : Theme.Surface2);
    if (!enabled) bg = Color.FromArgb(110, bg);
    Theme.Circle(g, r, bg);
    Theme.Icon(g, icon, 12, enabled ? (on ? Theme.OnAccent : Theme.Text1) : Theme.Text3, r);
    Theme.Text(g, label, Theme.F(8.25f), enabled ? Theme.Text1 : Theme.Text3, new RectangleF(cx - 56, cy + d / 2 + 4, 112, 16), StringAlignment.Center);
    Theme.Text(g, value, Theme.F(8f), on ? Theme.Accent : Theme.Text2, new RectangleF(cx - 56, cy + d / 2 + 20, 112, 15), StringAlignment.Center);
    Add(id, r, enabled, click, label + ": " + value);
  }
}

// ---------------- Pill: small status popup above the taskbar ----------------
class Pill : PaintedForm {
  string icon = "", text = ""; Timer t = new Timer { Interval = 15 }; DateTime hideAt; float lw;
  const float H = 46;
  public Pill() {
    FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true; StartPosition = FormStartPosition.Manual; BackColor = Theme.Surface2;
    t.Tick += (s, e) => {
      if (DateTime.Now < hideAt) { if (Opacity < 1) Opacity = Math.Min(1, Opacity + 0.15); }
      else { Opacity -= 0.08; if (Opacity <= 0.01) { t.Stop(); Hide(); } }
    };
  }
  protected override bool ShowWithoutActivation { get { return true; } }
  protected override CreateParams CreateParams { get { var cp = base.CreateParams; cp.ExStyle |= 0x80 | 0x08000000 | 0x20 | 0x8; return cp; } }   // tool window, no focus, click-through, topmost
  protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Dwm.Style(Handle); }
  public void Fit(string glyph, string msg) {
    icon = glyph; text = msg;
    using (var b = new Bitmap(1, 1)) using (var g = Graphics.FromImage(b)) lw = g.MeasureString(text, Theme.F(10, true)).Width;
    ClientSize = new Size((int)((12 + 28 + 10 + lw + 18) * Theme.S), (int)(H * Theme.S));
    Invalidate();
  }
  public void Pop(string glyph, string msg) {
    Fit(glyph, msg);
    var wa = Screen.FromPoint(Cursor.Position).WorkingArea;
    Location = new Point(wa.Left + (wa.Width - Width) / 2, wa.Bottom - Height - (int)(20 * Theme.S));
    hideAt = DateTime.Now.AddMilliseconds(1800);
    if (!Visible) { Opacity = 0; Show(); }
    t.Start();
  }
  protected override void OnPaint(PaintEventArgs e) {
    var g = Begin(e);
    var dot = new RectangleF(10, (H - 28) / 2, 28, 28);
    Theme.Circle(g, dot, Theme.Accent);
    Theme.Icon(g, icon, 9, Theme.OnAccent, dot);
    Theme.Text(g, text, Theme.F(10, true), Theme.Text1, new RectangleF(dot.Right + 10, 0, lw + 8, H), StringAlignment.Near, StringAlignment.Center);
  }
}

// ---------------- Dashboard ----------------
class Dashboard : PaintedForm {
  readonly Engine E; readonly TrayApp App; readonly bool shot;
  public bool ReallyClose; public string View = "home"; string recording;
  float logScroll, logContent, logView; RectangleF logRect, thumbRect; bool dragging; float dragY0, scroll0;
  const float HeaderH = 60;
  public string HoverId { get { return hover; } }
  public void AddHit(string id, RectangleF r, Func<Task> click, string name = null) { Add(id, r, true, click, name, true); }
  protected override bool CaptureKeys { get { return recording != null; } }

  public Dashboard(Engine e, TrayApp app, bool shotMode) {
    E = e; App = app; shot = shotMode;
    Text = "Earbud Info"; Icon = Theme.MakeIcon(32); BackColor = Theme.Bg; KeyPreview = true; FormBorderStyle = FormBorderStyle.Sizable;
    var wa = Screen.PrimaryScreen.WorkingArea; float S = Theme.S;
    Size = new Size((int)Math.Min(1180 * S, wa.Width * 0.92), (int)Math.Min(640 * S, wa.Height * 0.92));
    MinimumSize = new Size((int)Math.Min(960 * S, wa.Width * 0.9), (int)Math.Min(620 * S, wa.Height * 0.9));
    if (shot) { StartPosition = FormStartPosition.Manual; Location = new Point(-30000, -30000); ShowInTaskbar = false; }
    else StartPosition = FormStartPosition.CenterScreen;
    E.Changed += () => { if (Visible) Invalidate(); };
    KeyDown += OnKey;
    MouseWheel += (s, a) => { if (logRect.Contains(L(a.Location))) { logScroll -= a.Delta / 120f * 60; ClampLog(); Invalidate(); } };
    MouseDown += (s, a) => { var p = L(a.Location); if (thumbRect.Width > 0 && new RectangleF(thumbRect.X - 6, thumbRect.Y, thumbRect.Width + 12, thumbRect.Height).Contains(p)) { dragging = true; dragY0 = p.Y; scroll0 = logScroll; Capture = true; } };
    MouseMove += (s, a) => { if (!dragging) return; var p = L(a.Location); float track = logView - thumbRect.Height; if (track > 0) { logScroll = scroll0 + (p.Y - dragY0) / track * (logContent - logView); ClampLog(); Invalidate(); } };
    MouseUp += (s, a) => { if (dragging) { dragging = false; Capture = false; Invalidate(); } };
  }
  protected override bool ShowWithoutActivation { get { return shot; } }
  protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Dwm.Style(Handle); }
  void ClampLog() { logScroll = Math.Max(0, Math.Min(logScroll, Math.Max(0, logContent - logView))); }

  // Remove the standard title bar but keep resizing, snapping and the window shadow.
  protected override void WndProc(ref Message m) {
    if (m.Msg == 0x83 && m.WParam != IntPtr.Zero) {   // WM_NCCALCSIZE
      if (WindowState == FormWindowState.Maximized) {
        var r = (Native.RECT)Marshal.PtrToStructure(m.LParam, typeof(Native.RECT));
        int fx = Native.GetSystemMetrics(32) + Native.GetSystemMetrics(92), fy = Native.GetSystemMetrics(33) + Native.GetSystemMetrics(92);
        r.L += fx; r.T += fy; r.R -= fx; r.B -= fy; Marshal.StructureToPtr(r, m.LParam, false);
      }
      m.Result = IntPtr.Zero; return;
    }
    if (m.Msg == 0x84) {   // WM_NCHITTEST
      long lp = m.LParam.ToInt64();
      var p = PointToClient(new Point((short)(lp & 0xFFFF), (short)((lp >> 16) & 0xFFFF)));
      int bd = (int)(6 * Theme.S);
      if (WindowState != FormWindowState.Maximized) {
        bool l = p.X < bd, r = p.X >= ClientSize.Width - bd, t = p.Y < bd, b = p.Y >= ClientSize.Height - bd;
        int ht = t && l ? 13 : t && r ? 14 : b && l ? 16 : b && r ? 17 : l ? 10 : r ? 11 : t ? 12 : b ? 15 : 0;
        if (ht != 0) { m.Result = (IntPtr)ht; return; }
      }
      var pl = L(p);
      if (pl.Y < HeaderH && hits.All(h => !h.R.Contains(pl))) { m.Result = (IntPtr)2; return; }   // drag the window by the header
      m.Result = (IntPtr)1; return;
    }
    base.WndProc(ref m);
  }

  void OnKey(object s, KeyEventArgs a) {
    if (recording == null) return;
    a.SuppressKeyPress = true; a.Handled = true;
    if (a.KeyCode == Keys.Escape) { StopRecording(); return; }
    if (a.KeyCode == Keys.Back || a.KeyCode == Keys.Delete) { Settings.Set("hk." + recording, ""); StopRecording(); return; }
    if (a.KeyCode == Keys.ControlKey || a.KeyCode == Keys.ShiftKey || a.KeyCode == Keys.Menu || a.KeyCode == Keys.LWin || a.KeyCode == Keys.RWin) return;
    int mods = (a.Control ? 2 : 0) | (a.Alt ? 1 : 0) | (a.Shift ? 4 : 0);
    if (mods == 0) return;   // needs Ctrl, Alt or Shift so it doesn't steal normal typing
    var raw = mods + "," + (int)a.KeyCode;
    foreach (var id in Shortcuts.Ids) if (id != recording && Shortcuts.Raw(id) == raw) Settings.Set("hk." + id, "");
    Settings.Set("hk." + recording, raw); StopRecording();
  }
  void StopRecording() { recording = null; if (App.Keys != null) App.Keys.Apply(); Invalidate(); }

  // ---- drawing helpers
  void Card(Graphics g, RectangleF r, string title) {
    Theme.Fill(g, r, 10, Theme.Surface);
    if (title != null) Theme.Text(g, title, Theme.F(11, true), Theme.Text1, new RectangleF(r.X + 18, r.Y + 14, r.Width - 36, 22));
  }
  void Row(Graphics g, RectangleF r, float y, string k, string v, Color vc) {
    Theme.Text(g, k, Theme.F(9.75f), Theme.Text2, new RectangleF(r.X + 18, y, r.Width / 2, 20));
    Theme.Text(g, v, Theme.F(9.75f), vc, new RectangleF(r.X + r.Width * 0.35f, y, r.Width * 0.65f - 18, 20), StringAlignment.Far);
  }
  void Switch(Graphics g, string id, float right, float cy, bool? on, bool enabled, Func<Task> click, string name = null) {
    var r = new RectangleF(right - 42, cy - 12, 42, 24);
    Color track = on == true ? (hover == id ? Theme.AccentHover : Theme.Accent) : (hover == id ? Color.FromArgb(110, 110, 110) : Theme.Off);
    if (!enabled || !on.HasValue) track = Color.FromArgb(90, track);
    Theme.Fill(g, r, 12, track);
    float kx = on == true ? r.Right - 21 : r.X + 3;
    Theme.Circle(g, new RectangleF(kx, r.Y + 3, 18, 18), enabled && on.HasValue ? Color.White : Color.FromArgb(150, 150, 150));
    Add(id, r, enabled && on.HasValue, click, name == null ? null : name + (on == true ? ", on" : on == false ? ", off" : ""));
  }
  void Pill(Graphics g, string id, RectangleF r, string text, bool enabled, Func<Task> click, string name = null) {
    Theme.Fill(g, r, r.Height / 2, hover == id ? Theme.Hover : Theme.Surface2);
    Theme.Text(g, text, Theme.F(9.25f, true), enabled ? Theme.Text1 : Theme.Text3, new RectangleF(r.X + 14, r.Y, r.Width - 44, r.Height), StringAlignment.Center, StringAlignment.Center);
    Theme.Icon(g, "\uE70D", 7, enabled ? Theme.Text2 : Theme.Text3, new RectangleF(r.Right - 32, r.Y, 20, r.Height));
    Add(id, r, enabled, click, name == null ? text : name + ": " + text);
  }
  void IconTile(Graphics g, RectangleF r, string glyph) { Theme.Fill(g, r, 8, Theme.Surface2); Theme.Icon(g, glyph, r.Width * 0.32f, Theme.Text1, r); }
  static string Ago(DateTime t) { var s = (DateTime.Now - t).TotalSeconds; return s < 60 ? (int)s + "s ago" : s < 3600 ? (int)(s / 60) + " min ago" : t.ToString("HH:mm"); }

  protected override void OnPaint(PaintEventArgs e) {
    var g = Begin(e);
    float W = LW, H = LH;
    DrawHeader(g, W);
    if (View == "settings") DrawSettings(g, W, H); else DrawHome(g, W, H);
    DrawFocus(g);
  }

  void DrawHeader(Graphics g, float W) {
    var b = E.Cur; bool conn = b != null && b.Connected;
    Theme.Fill(g, new RectangleF(18, 14, 32, 32), 8, Theme.Accent);
    Theme.Icon(g, Theme.IcHeadphone, 12, Theme.OnAccent, new RectangleF(18, 14, 32, 32));
    Theme.Text(g, "Earbud Info", Theme.F(12.5f, true), Theme.Text1, new RectangleF(60, 12, 260, 22));
    Theme.Text(g, "Quick panel: " + Shortcuts.Panel, Theme.F(8.25f), Theme.Text2, new RectangleF(60, 33, 300, 16));

    // window buttons, integrated into the header
    float bw = 46, x = W - bw * 3;
    var ids = new[] { "min", "max", "close" };
    var glyphs = new[] { Theme.IcMin, WindowState == FormWindowState.Maximized ? Theme.IcRestore : Theme.IcMax, Theme.IcClose };
    for (int i = 0; i < 3; i++) {
      var r = new RectangleF(x + bw * i, 0, bw, 36);
      if (hover == ids[i]) g.FillRectangle(new SolidBrush(ids[i] == "close" ? Theme.CloseHover : Theme.Hover), r);
      Theme.Icon(g, glyphs[i], 7.5f, Theme.Text1, r);
    }
    Add("min", new RectangleF(x, 0, bw, 36), true, () => { WindowState = FormWindowState.Minimized; return Done(); }, "Minimize", true);
    Add("max", new RectangleF(x + bw, 0, bw, 36), true, () => { WindowState = WindowState == FormWindowState.Maximized ? FormWindowState.Normal : FormWindowState.Maximized; return Done(); },
      WindowState == FormWindowState.Maximized ? "Restore" : "Maximize", true);
    Add("close", new RectangleF(x + bw * 2, 0, bw, 36), true, () => { Close(); return Done(); }, "Close (keeps running in the tray)", true);

    // settings button and status pill
    var gear = new RectangleF(x - 52, 12, 36, 36);
    Theme.Circle(g, gear, View == "settings" ? Theme.Accent : hover == "gear" ? Theme.Hover : Theme.Surface2);
    Theme.Icon(g, Theme.IcSettings, 11, View == "settings" ? Theme.OnAccent : Theme.Text1, gear);
    Add("gear", gear, true, () => { View = View == "settings" ? "home" : "settings"; recording = null; if (App.Keys != null) App.Keys.Apply(); Invalidate(); return Done(); },
      View == "settings" ? "Back to dashboard" : "Settings", true);

    var cc = b == null ? null : b.Ctl;
    bool ctlPending = conn && cc != null && !cc.Ready && cc.LeAddress != 0;
    string st = b == null ? (E.Loaded ? "No paired earbuds" : "Loading...") : b.Name + "  ·  " + (!conn ? "Not connected" : ctlPending ? "Connected  ·  controls connecting..." : "Connected");
    float pw = Math.Min(420, g.MeasureString(st, Theme.F(9.5f)).Width + 44);
    var pill = new RectangleF(gear.X - 12 - pw, 12, pw, 36);
    Theme.Fill(g, pill, 18, Theme.Surface);
    Theme.Circle(g, new RectangleF(pill.X + 16, pill.Y + 14, 8, 8), !conn ? Theme.Text3 : ctlPending ? Theme.Warn : Theme.Accent);
    Theme.Text(g, st, Theme.F(9.5f), Theme.Text1, new RectangleF(pill.X + 32, pill.Y, pill.Width - 40, pill.Height), StringAlignment.Near, StringAlignment.Center);
  }

  void DrawHome(Graphics g, float W, float H) {
    var b = E.Cur; var c = b == null ? null : b.Ctl; bool conn = b != null && b.Connected;
    float pad = 18, gap = 12, top = HeaderH + 8, bottom = H - pad;
    float inner = W - pad * 2 - gap * 2, w1 = inner * 0.35f, w2 = inner * 0.31f, w3 = inner - w1 - w2;
    float x1 = pad, x2 = x1 + w1 + gap, x3 = x2 + w2 + gap;

    // Battery
    var rb = new RectangleF(x1, top, w1, 222); Card(g, rb, "Battery");
    var names = new[] { "Left bud", "Right bud", "Case" };
    int?[] vals = c != null && conn ? new[] { c.L, c.R, c.Case } : new int?[] { null, null, null };
    var chg = new[] { c != null && conn && c.Charge.HasValue && (c.Charge & 1) != 0, c != null && conn && c.Charge.HasValue && (c.Charge & 2) != 0, false };
    float cw = (rb.Width - 20) / 3f;
    for (int i = 0; i < 3; i++) {
      float cx = rb.X + 10 + cw * i + cw / 2;
      Theme.Ring(g, new PointF(cx, rb.Y + 104), Math.Min(90, cw - 16), 7, vals[i], Theme.F(13, true), chg[i]);
      Theme.Text(g, names[i], Theme.F(9.25f), Theme.Text2, new RectangleF(cx - cw / 2, rb.Y + 160, cw, 20), StringAlignment.Center);
      if (chg[i]) Theme.Text(g, "Charging", Theme.F(8.25f, true), Theme.Accent, new RectangleF(cx - cw / 2, rb.Y + 180, cw, 18), StringAlignment.Center);
    }
    if (conn && c != null && !c.L.HasValue && b.Battery.HasValue)
      Theme.Text(g, "Windows reports " + b.Battery + "% (one bud)", Theme.F(8.25f), Theme.Text2, new RectangleF(rb.X + 18, rb.Bottom - 26, rb.Width - 36, 18));

    // Controls
    var rc = new RectangleF(x1, rb.Bottom + gap, w1, bottom - rb.Bottom - gap); Card(g, rc, "Controls");
    string cs = !conn ? "Connect your earbuds to use controls" : E.Sending ? "Updating..." : c != null && !c.Ready ? c.Status : "";
    if (cs.Length > 0) Theme.Text(g, cs, Theme.F(8.25f), E.Sending ? Theme.Accent : Theme.Text2, new RectangleF(rc.X + 110, rc.Y + 17, rc.Width - 128, 16), StringAlignment.Far);
    float rowH = Math.Max(46, Math.Min(58, (rc.Bottom - rc.Y - 54) / 4f)), ry = rc.Y + 48, right = rc.Right - 18;
    Action<string, string, string> label = (glyph, name, desc) => {
      IconTile(g, new RectangleF(rc.X + 18, ry + 4, 34, 34), glyph);
      Theme.Text(g, name, Theme.F(10, true), Theme.Text1, new RectangleF(rc.X + 64, ry + 2, rc.Width - 230, 20));
      Theme.Text(g, desc, Theme.F(8.25f), Theme.Text2, new RectangleF(rc.X + 64, ry + 22, rc.Width - 230, 18));
    };
    label(Theme.IcGame, "Game mode", "Lower audio delay");
    Switch(g, "sw-game", right, ry + 21, c == null ? null : c.Game == null ? (bool?)null : c.Game == 1, E.CanControl(c != null && c.SupGame), () => E.ToggleGame(), "Game mode"); ry += rowH;
    label(Theme.IcEq, "Sound preset", "Earbud equalizer");
    var eqR = new RectangleF(right - 140, ry + 6, 140, 32);
    Pill(g, "eq", eqR, c != null && c.Eq.HasValue && c.Eq.Value < Philips.EqNames.Length ? Philips.EqNames[c.Eq.Value] : "—", E.CanControl(c != null && c.SupEq && c.Eq.HasValue),
      () => { ShowMenu(DropMenu(Philips.EqNames, c.Eq, v => E.SetEq(v)), eqR); return Done(); }, "Sound preset"); ry += rowH;
    label(Theme.IcBass, "Dynamic bass", "Bass boost at low volume");
    Switch(g, "sw-bass", right, ry + 21, c == null ? null : c.Bass == null ? (bool?)null : c.Bass == 1, E.CanControl(c != null && c.SupBass), () => E.ToggleBass(), "Dynamic bass"); ry += rowH;
    label(Theme.IcClock, "Auto power-off", "When idle out of the case");
    var apoR = new RectangleF(right - 140, ry + 6, 140, 32);
    Pill(g, "apo", apoR, c != null && c.Apo.HasValue && c.Apo.Value < Philips.ApoNames.Length ? Philips.ApoNames[c.Apo.Value] : "—", E.CanControl(c != null && c.SupApo && c.Apo.HasValue),
      () => { ShowMenu(DropMenu(Philips.ApoNames, c.Apo, v => E.SetApo(v)), apoR); return Done(); }, "Auto power-off");

    // Audio
    var ra = new RectangleF(x2, top, w2, 222); Card(g, ra, "Audio");
    var stereo = b == null ? null : b.Audio.FirstOrDefault(a => a.Render && !a.Name.Contains("Hands-Free"));
    var hf = b == null ? null : b.Audio.FirstOrDefault(a => a.Render && a.Name.Contains("Hands-Free"));
    string mode; Color mc;
    if (!conn || b.Audio.Count == 0) { mode = "—"; mc = Theme.Text2; }
    else if (hf != null && (hf.IsDefault || hf.Peak > 0.0005f) && !(stereo != null && stereo.Peak > 0.0005f)) { mode = "Hands-free (call quality)"; mc = Theme.Warn; }
    else { mode = "Stereo (full quality)"; mc = Theme.Accent; }
    var active = b == null ? null : b.Audio.Where(a => a.Render).OrderByDescending(a => a.Peak).FirstOrDefault();
    bool playing = active != null && active.Peak > 0.0005f;
    bool isDefault = b != null && b.Audio.Any(a => a.Render && a.IsDefault);
    float y = ra.Y + 48;
    Row(g, ra, y, "Mode", mode, mc); y += 27;
    Row(g, ra, y, "Default output", conn ? (isDefault ? "Yes" : "No, another device is") : "—", isDefault || !conn ? Theme.Text1 : Theme.Warn); y += 27;
    Row(g, ra, y, "Windows format", (stereo ?? active) != null ? ((stereo ?? active).Format ?? "—") : "—", Theme.Text1); y += 27;
    Row(g, ra, y, "Output level", playing ? "Sound playing" : "Silent", Theme.Text1); y += 28;
    var meter = new RectangleF(ra.X + 18, y + 4, ra.Width - 36, 5);
    Theme.Fill(g, meter, 2.5f, Theme.Surface2);
    if (playing) { var mw = meter.Width * Math.Min(1f, (float)Math.Sqrt(active.Peak)); if (mw > 5) Theme.Fill(g, new RectangleF(meter.X, meter.Y, mw, 5), 2.5f, Theme.Accent); }

    // Signal
    var rs = new RectangleF(x2, ra.Bottom + gap, w2, 104); Card(g, rs, "Signal");
    bool fresh = b != null && b.Rssi.HasValue && (DateTime.Now - b.RssiAt).TotalSeconds < 300;
    if (fresh && conn) {
      int r = b.Rssi.Value; int bars = r >= -55 ? 4 : r >= -67 ? 3 : r >= -78 ? 2 : 1;
      var lbl = bars == 4 ? "Excellent" : bars == 3 ? "Good" : bars == 2 ? "Fair" : "Weak";
      var col = bars >= 3 ? Theme.Accent : bars == 2 ? Theme.Warn : Theme.Bad;
      for (int i = 0; i < 4; i++) { var h = 8 + i * 6; Theme.Fill(g, new RectangleF(rs.X + 18 + i * 10, rs.Y + 76 - h, 6, h), 2, i < bars ? col : Theme.Surface2); }
      Theme.Text(g, lbl + "   " + r + " dBm  ·  " + Ago(b.RssiAt), Theme.F(9.75f), Theme.Text1, new RectangleF(rs.X + 68, rs.Y + 56, rs.Width - 86, 20));
    } else Theme.Text(g, !conn ? "Not connected" : c != null && c.Ready ? "Not available while the control channel is connected" : "Reading signal...", Theme.F(8.75f), Theme.Text2, new RectangleF(rs.X + 18, rs.Y + 50, rs.Width - 36, 18));

    // Device
    var rd = new RectangleF(x2, rs.Bottom + gap, w2, bottom - rs.Bottom - gap); Card(g, rd, "Device");
    y = rd.Y + 48;
    Row(g, rd, y, "Model", b == null ? "—" : b.Name, Theme.Text1); y += 26;
    Row(g, rd, y, "Address", b == null ? "—" : b.Mac, Theme.Text1); y += 26;
    Row(g, rd, y, "Firmware", c != null && c.Fw != null ? c.Fw : "—", Theme.Text1); y += 26;
    Row(g, rd, y, "Chip", c != null && c.Chip != null ? c.Chip : "—", Theme.Text1); y += 26;
    if (y + 20 < rd.Bottom) Row(g, rd, y, "Paired", b != null && b.PairedSince.HasValue ? b.PairedSince.Value.ToString("MMM d, yyyy") : "—", Theme.Text1);

    // Now playing
    var m = E.Media;
    var rn = new RectangleF(x3, top, w3, 222); Card(g, rn, "Now playing");
    var art = new RectangleF(rn.X + 18, rn.Y + 48, 84, 84);
    Flyout.DrawArt(g, m, art);
    bool none = string.IsNullOrEmpty(m.Title);
    float tx = art.Right + 16, tw = rn.Right - tx - 18;
    Theme.Text(g, none ? "Nothing playing" : m.Title, Theme.F(12, true), none ? Theme.Text2 : Theme.Text1, new RectangleF(tx, art.Y + 10, tw, 24));
    Theme.Text(g, none ? "Start music in any app" : (m.Artist ?? ""), Theme.F(9.75f), Theme.Text2, new RectangleF(tx, art.Y + 36, tw, 20));
    if (!string.IsNullOrEmpty(m.App)) Theme.Text(g, m.App, Theme.F(8.5f, true), Theme.Accent, new RectangleF(tx, art.Y + 60, tw, 16));
    Flyout.Transport(g, this, m, rn.Bottom - 40, rn.X + rn.Width / 2, Math.Min(1f, rn.Width / 340f));

    // Activity log with a slim scrollbar; long lines wrap
    var rl = new RectangleF(x3, rn.Bottom + gap, w3, bottom - rn.Bottom - gap); Card(g, rl, "Activity");
    logRect = new RectangleF(rl.X + 18, rl.Y + 46, rl.Width - 30, rl.Height - 58); logView = logRect.Height;
    string[] ev; lock (E.L.Events) ev = E.L.Events.ToArray();
    var fTime = Theme.F(8.5f); var fMsg = Theme.F(9.25f); float textW = logRect.Width - 72 - 12;
    var heights = new float[ev.Length]; logContent = 0;
    for (int i = 0; i < ev.Length; i++) { var msg = ev[i].Length > 10 ? ev[i].Substring(10) : ev[i]; heights[i] = Math.Max(20, g.MeasureString(msg, fMsg, (int)textW).Height + 6); logContent += heights[i]; }
    ClampLog();
    var state = g.Save(); g.SetClip(logRect);
    float ly = logRect.Y - logScroll;
    if (ev.Length == 0) Theme.Text(g, "Nothing yet", Theme.F(9.25f), Theme.Text3, logRect);
    for (int i = 0; i < ev.Length; i++) {
      if (ly + heights[i] >= logRect.Y && ly <= logRect.Bottom) {
        Theme.Text(g, ev[i].Substring(0, Math.Min(8, ev[i].Length)), fTime, Theme.Text3, new RectangleF(logRect.X, ly + 1, 70, 18));
        using (var br = new SolidBrush(Theme.Text2)) g.DrawString(ev[i].Length > 10 ? ev[i].Substring(10) : ev[i], fMsg, br, new RectangleF(logRect.X + 72, ly, textW, heights[i]));
      }
      ly += heights[i];
    }
    g.Restore(state);
    thumbRect = RectangleF.Empty;
    if (logContent > logView) {
      float th = Math.Max(28, logView * logView / logContent), tt = logView - th;
      float ty = logRect.Y + (logContent - logView > 0 ? logScroll / (logContent - logView) * tt : 0);
      float tw2 = dragging || hover == "thumb" ? 6 : 4;
      thumbRect = new RectangleF(logRect.Right + 6 - tw2 / 2, ty, tw2, th);
      Theme.Fill(g, thumbRect, tw2 / 2, dragging ? Theme.Text2 : Theme.Off);
    }
  }

  void DrawSettings(Graphics g, float W, float H) {
    float pad = 18, gap = 12, top = HeaderH + 8, bottom = H - pad;
    float wl = (W - pad * 2 - gap) * 0.5f, xl = pad, xr = xl + wl + gap, wr = W - pad - xr;

    // Earbuds
    float eh = 64 + Math.Max(1, E.Buds.Count) * 58;
    var re = new RectangleF(xl, top, wl, eh); Card(g, re, "Earbuds");
    Theme.Text(g, "Diagnostics work for any Bluetooth earbuds. Controls work for Philips earbuds.", Theme.F(8.25f), Theme.Text2, new RectangleF(re.X + 18, re.Y + 36, re.Width - 36, 16));
    float y = re.Y + 60;
    if (E.Buds.Count == 0) Theme.Text(g, "No paired Bluetooth earbuds found", Theme.F(9.5f), Theme.Text2, new RectangleF(re.X + 18, y + 10, re.Width - 36, 20));
    foreach (var bud in E.Buds) {
      var bb = bud; var row = new RectangleF(re.X + 10, y, re.Width - 20, 52); string id = "dev-" + bud.MacHex;
      string did = "def-" + bud.MacHex; bool isDef = bud.MacHex == Engine.DefaultId;
      if (hover == id || hover == did) Theme.Fill(g, row, 8, Theme.Surface2);
      bool sel = bud == E.Cur;
      var dot = new RectangleF(row.X + 12, row.Y + 17, 18, 18);
      using (var p = new Pen(sel ? Theme.Accent : Theme.Off, 2)) g.DrawEllipse(p, dot);
      if (sel) Theme.Circle(g, new RectangleF(dot.X + 5, dot.Y + 5, 8, 8), Theme.Accent);
      Theme.Text(g, bud.Name, Theme.F(10, true), Theme.Text1, new RectangleF(row.X + 42, row.Y + 7, row.Width - 180, 20));
      bool full = bud.Ctl.Ready || bud.Ctl.LeAddress != 0;
      Theme.Text(g, (bud.Connected ? "Connected" : "Paired, not connected") + "  ·  " + (full ? "Diagnostics + controls" : "Diagnostics"), Theme.F(8.25f), Theme.Text2, new RectangleF(row.X + 42, row.Y + 27, row.Width - 60, 16));
      Add(id, row, true, () => { E.Select(bb); return Done(); }, bud.Name + (sel ? ", shown" : "") + (isDef ? ", default" : ""));
      var chip = new RectangleF(row.Right - 122, row.Y + 12, 110, 28);
      if (isDef) { Theme.Fill(g, chip, 14, Theme.Surface2); Theme.Text(g, "Default", Theme.F(8.75f, true), Theme.Accent, chip, StringAlignment.Center, StringAlignment.Center); }
      else {
        if (hover == did) Theme.Fill(g, chip, 14, Theme.Hover);
        Theme.Text(g, "Make default", Theme.F(8.75f, true), hover == did ? Theme.Text1 : Theme.Text2, chip, StringAlignment.Center, StringAlignment.Center);
      }
      Add(did, chip, !isDef, () => { Settings.Set("defaultDevice", bb.MacHex); E.Select(bb); Invalidate(); return Done(); }, "Make " + bud.Name + " the default");
      y += 58;
    }

    // General
    var rg = new RectangleF(xl, re.Bottom + gap, wl, Math.Min(bottom - re.Bottom - gap, 284)); Card(g, rg, "General");
    y = rg.Y + 52;
    Action<string, string, string, bool, Func<Task>> opt = (id, name, desc, on, click) => {
      Theme.Text(g, name, Theme.F(10, true), Theme.Text1, new RectangleF(rg.X + 18, y, rg.Width - 90, 20));
      Theme.Text(g, desc, Theme.F(8.25f), Theme.Text2, new RectangleF(rg.X + 18, y + 20, rg.Width - 90, 16));
      Switch(g, id, rg.Right - 18, y + 18, on, true, click, name);
      y += 54;
    };
    opt("st-startup", "Start with Windows", "Runs quietly in the tray when you sign in", Settings.StartWithWindows, () => { Settings.StartWithWindows = !Settings.StartWithWindows; Invalidate(); return Done(); });
    opt("st-chime", "Confirmation chime", "Plays when game mode or dynamic bass switches", Settings.Bool("chime", true), () => { Settings.Set("chime", Settings.Bool("chime", true) ? "0" : "1"); Invalidate(); return Done(); });
    opt("st-low", "Low battery alerts", "Notifies when a bud or the case reaches 20% and 10%", Settings.Bool("lowAlert", true), () => { Settings.Set("lowAlert", Settings.Bool("lowAlert", true) ? "0" : "1"); Invalidate(); return Done(); });
    opt("st-follow", "Follow connected earbuds", "Switches to whichever pair connects, preferring your default", Settings.Bool("autoSwitch", true), () => { Settings.Set("autoSwitch", Settings.Bool("autoSwitch", true) ? "0" : "1"); Invalidate(); return Done(); });

    // Shortcuts
    var rk = new RectangleF(xr, top, wr, Math.Min(bottom - top, 92 + Shortcuts.Ids.Length * 46)); Card(g, rk, "Keyboard shortcuts");
    Theme.Text(g, recording != null ? "Press the new shortcut (with Ctrl, Alt or Shift).  Esc cancels, Backspace clears." : "Work everywhere in Windows. Click one to change it.",
      Theme.F(8.25f), recording != null ? Theme.Accent : Theme.Text2, new RectangleF(rk.X + 18, rk.Y + 36, rk.Width - 36, 16));
    y = rk.Y + 64;
    for (int i = 0; i < Shortcuts.Ids.Length; i++) {
      var id = Shortcuts.Ids[i]; var hid = "hk-" + id;
      Theme.Text(g, Shortcuts.Names[i], Theme.F(10), Theme.Text1, new RectangleF(rk.X + 18, y + 8, rk.Width / 2, 20));
      bool rec = recording == id; bool failed = App.Keys != null && App.Keys.Failed.Contains(id);
      var txt = rec ? "Press keys..." : Shortcuts.Text(id);
      float cwid = Math.Max(110, g.MeasureString(txt, Theme.F(9.25f, true)).Width + 28);
      var chip = new RectangleF(rk.Right - 18 - cwid, y + 3, cwid, 30);
      Theme.Fill(g, chip, 6, rec ? Theme.Accent : hover == hid ? Theme.Hover : Theme.Surface2);
      Theme.Text(g, txt, Theme.F(9.25f, true), rec ? Theme.OnAccent : txt == "Not set" ? Theme.Text3 : Theme.Text1, chip, StringAlignment.Center, StringAlignment.Center);
      if (failed && !rec) Theme.Text(g, "Used by another app", Theme.F(8), Theme.Warn, new RectangleF(chip.X - 140, y + 10, 130, 16), StringAlignment.Far);
      var rid = id;
      Add(hid, chip, true, () => { recording = recording == rid ? null : rid; if (App.Keys != null) { if (recording != null) App.Keys.Suspend(); else App.Keys.Apply(); } Focus(); Invalidate(); return Done(); },
        Shortcuts.Names[i] + " shortcut: " + txt);
      y += 46;
    }
  }
}

// Dark, rounded dropdown menus that match the app (used by the dashboard pickers and the tray menu).
class DarkMenu : ToolStripProfessionalRenderer {
  bool checks;   // pickers show a check column; the tray menu centres its labels
  public DarkMenu() : base(new DarkColors()) { RoundedEdges = false; }
  public static ContextMenuStrip Strip(bool checks) {
    float S = Theme.S;
    var m = new ContextMenuStrip { ShowImageMargin = false, ShowCheckMargin = false, BackColor = Theme.Surface2, ForeColor = Theme.Text1, Renderer = new DarkMenu { checks = checks },
      Font = new Font("Segoe UI", 9.75f), Padding = new Padding(0, (int)(5 * S), 0, (int)(5 * S)), DropShadowEnabled = true };
    m.HandleCreated += (s, e) => Dwm.Style(m.Handle);
    return m;
  }
  public static ToolStripMenuItem Item(string text, bool check, bool checkColumn = false) {
    float S = Theme.S;
    return new ToolStripMenuItem(text) { ForeColor = Theme.Text1, Checked = check,
      Padding = new Padding((int)((checkColumn ? 24 : 18) * S), (int)(6 * S), (int)(18 * S), (int)(6 * S)) };
  }
  public static ContextMenuStrip Make(IEnumerable<string> items, int? current, Func<int, Task> pick) {
    var m = Strip(true); int i = 0;
    foreach (var s in items) { int k = i; var it = Item(s, current == i, true); it.Click += async (a, b) => await pick(k); m.Items.Add(it); i++; }
    return m;
  }
  // The part of an item that is inside the menu, so highlight and labels are symmetric.
  static Rectangle Row(ToolStripItem it) {
    var o = it.Owner; int w = o == null ? it.Width : o.Width - 2 * it.Bounds.X;
    return new Rectangle(0, 0, Math.Max(0, w), it.Height);
  }
  protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e) { e.Graphics.Clear(Theme.Surface2); }
  protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e) { }   // Windows draws the rounded border
  protected override void OnRenderImageMargin(ToolStripRenderEventArgs e) { }
  protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e) { }
  protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e) {
    if (!e.Item.Selected || !e.Item.Enabled) return;
    var g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias; float S = Theme.S; var r = Row(e.Item);
    Theme.Fill(g, new RectangleF(5 * S, 1 * S, r.Width - 10 * S, r.Height - 2 * S), 6 * S, Theme.Hover);
  }
  // Labels (and the check mark) drawn by us, centred vertically in the row.
  protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e) {
    var mi = e.Item as ToolStripMenuItem; bool on = mi != null && mi.Checked; float S = Theme.S;
    var row = Row(e.Item); var g = e.Graphics;
    var col = on ? Theme.Accent : Theme.Text1;
    var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
    if (!checks) { TextRenderer.DrawText(g, e.Text, e.TextFont, row, col, flags | TextFormatFlags.HorizontalCenter); return; }
    if (on) using (var f = new Font(Theme.IconFont, 9f)) TextRenderer.DrawText(g, "\uE73E", f, new Rectangle((int)(6 * S), 0, (int)(18 * S), row.Height), Theme.Accent, flags | TextFormatFlags.HorizontalCenter);
    int x = (int)(28 * S);
    TextRenderer.DrawText(g, e.Text, e.TextFont, new Rectangle(x, 0, row.Width - x, row.Height), col, flags | TextFormatFlags.Left);
  }
  protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e) {
    float S = Theme.S; int y = e.Item.Height / 2; var r = Row(e.Item);
    using (var p = new Pen(Theme.Hover)) e.Graphics.DrawLine(p, (int)(10 * S), y, r.Width - (int)(10 * S), y);
  }
}
class DarkColors : ProfessionalColorTable {
  public override Color MenuItemSelected { get { return Theme.Hover; } }
  public override Color MenuItemBorder { get { return Theme.Hover; } }
  public override Color MenuBorder { get { return Theme.Hover; } }
  public override Color ToolStripDropDownBackground { get { return Theme.Surface2; } }
  public override Color ImageMarginGradientBegin { get { return Theme.Surface2; } }
  public override Color ImageMarginGradientMiddle { get { return Theme.Surface2; } }
  public override Color ImageMarginGradientEnd { get { return Theme.Surface2; } }
  public override Color CheckBackground { get { return Theme.Surface2; } }
  public override Color CheckSelectedBackground { get { return Theme.Hover; } }
  public override Color CheckPressedBackground { get { return Theme.Hover; } }
  public override Color SeparatorDark { get { return Theme.Hover; } }
}

// Lives in the tray; the dashboard and quick panel come and go.
class TrayApp : ApplicationContext {
  public readonly Engine E = new Engine(); public readonly Dashboard Main; public readonly Flyout Fly; public readonly Pill Pill = new Pill(); public Hotkeys Keys;
  NotifyIcon tray; bool tipShown;
  public TrayApp(bool showMain, bool shot = false) {
    Main = new Dashboard(E, this, shot); Fly = new Flyout(E, OpenMain, shot);
    Main.FormClosing += (s, e) => {
      if (Main.ReallyClose || e.CloseReason != CloseReason.UserClosing) return;
      e.Cancel = true; Main.Hide();
      if (!tipShown && tray != null) { tipShown = true; tray.ShowBalloonTip(3000, "Earbud Info is still running", "Press " + Shortcuts.Panel + " or click the tray icon for quick controls.", ToolTipIcon.None); }
    };
    if (!shot) {
      var menu = DarkMenu.Strip(false);
      var mq = DarkMenu.Item("Quick controls", false); mq.Click += (s, e) => Fly.ShowFly(); menu.Items.Add(mq);
      var mo = DarkMenu.Item("Open dashboard", false); mo.Click += (s, e) => OpenMain(); menu.Items.Add(mo);
      menu.Items.Add(new ToolStripSeparator());
      var mx = DarkMenu.Item("Exit", false); mx.Click += (s, e) => Quit(); menu.Items.Add(mx);
      tray = new NotifyIcon { Icon = Theme.MakeIcon(SystemInformation.SmallIconSize.Width * 2), Text = "Earbud Info", Visible = true, ContextMenuStrip = menu };
      tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) Fly.Toggle(); };
      E.Changed += UpdateTrayText; E.Changed += CheckBattery;
      Keys = new Hotkeys(); Keys.Pressed += OnHotkey;
    }
    E.Active = () => Main.Visible || Fly.Visible;
    if (!shot) {   // opening the app again (Start menu, search) brings up the running copy
      var ui = new Control(); var h = ui.Handle;
      var evt = new System.Threading.EventWaitHandle(false, System.Threading.EventResetMode.AutoReset, Program.OpenEvent);
      System.Threading.ThreadPool.RegisterWaitForSingleObject(evt, (o, timedOut) => ui.BeginInvoke(new Action(OpenMain)), null, -1, false);
    }
    if (showMain) Main.Show();
    var t = Program.DemoMode ? E.Demo() : E.Init();
  }
  // One notification when a bud or the case drops to 20%, another at 10%. Resets once it charges back above 30%.
  Dictionary<string, int> warned = new Dictionary<string, int>();
  void CheckBattery() {
    var b = E.Cur; if (tray == null || b == null || !b.Connected || !b.Ctl.Ready) return;
    var c = b.Ctl; var low = new List<string>();
    Low(low, "Left bud", c.L, c.Charge.HasValue && (c.Charge.Value & 1) != 0);
    Low(low, "Right bud", c.R, c.Charge.HasValue && (c.Charge.Value & 2) != 0);
    Low(low, "Case", c.Case, false);
    if (low.Count > 0 && Settings.Bool("lowAlert", true))
      tray.ShowBalloonTip(6000, "Earbud battery low", string.Join("\n", low), ToolTipIcon.Warning);
  }
  void Low(List<string> low, string name, int? v, bool charging) {
    if (!v.HasValue) return;
    int prev; warned.TryGetValue(name, out prev);
    if (charging || v.Value >= 30) { warned[name] = 0; return; }
    int lvl = v.Value <= 10 ? 10 : v.Value <= 20 ? 20 : 0;
    if (lvl != 0 && (prev == 0 || lvl < prev)) { warned[name] = lvl; low.Add(name + ": " + v.Value + "%"); E.L.Add(name + " battery low (" + v.Value + "%)"); }
  }

  // Shortcut changes: every press updates the pill at once; the earbuds get only the final choice
  // once presses stop for a moment (like Windows' own volume/brightness popups).
  Dictionary<string, int?> target = new Dictionary<string, int?>(); Dictionary<string, int> seq = new Dictionary<string, int>();
  async Task Change(string key, string icon, Func<Philips, bool> sup, Func<Philips, int?> val, Func<int, int> next, Func<int, string> label, Func<int, Task> apply, string fail) {
    var b = E.Cur; var c = b == null ? null : b.Ctl;
    if (c == null || !b.Connected || !c.Ready || !sup(c) || !val(c).HasValue) { Pill.Pop(icon, "Earbud controls not connected"); return; }
    int? t; target.TryGetValue(key, out t);
    int v = next(t ?? val(c).Value); target[key] = v;
    Pill.Pop(icon, label(v));
    int s; seq.TryGetValue(key, out s); int my = s + 1; seq[key] = my;
    await Task.Delay(400);
    while (seq[key] == my && E.Sending) await Task.Delay(100);
    if (seq[key] != my) return;   // a newer press takes over
    if (val(c) != v) await apply(v);
    if (seq[key] != my) return;
    target[key] = null;
    if (val(c) != v) Pill.Pop(icon, fail);
  }

  async void OnHotkey(string id) {
    switch (id) {
      case "panel": Fly.Toggle(); break;
      case "playpause": await E.Media.Command(1); break;
      case "prev": await E.Media.Command(0); break;
      case "next": await E.Media.Command(2); break;
      case "shuffle": await E.Media.ToggleShuffle(); break;
      case "repeat": await E.Media.CycleRepeat(); break;
      case "eq": await Change("eq", Theme.IcEq, x => x.SupEq, x => x.Eq, v => (v + 1) % Philips.EqNames.Length, v => "Sound preset: " + Philips.EqNames[v],
        v => E.SetEq(v), "Couldn't change the sound preset"); break;
      case "game": await Change("game", Theme.IcGame, x => x.SupGame, x => x.Game, v => v == 1 ? 0 : 1, v => "Game mode " + (v == 1 ? "on" : "off"),
        v => E.Set(Cmd.GameSet, v, Cmd.GameGet, x => x.Game, true), "Couldn't switch game mode"); break;
      case "bass": await Change("bass", Theme.IcBass, x => x.SupBass, x => x.Bass, v => v == 1 ? 0 : 1, v => "Dynamic bass " + (v == 1 ? "on" : "off"),
        v => E.Set(Cmd.BassSet, v, Cmd.BassGet, x => x.Bass, true), "Couldn't switch dynamic bass"); break;
    }
    E.L.Add("Shortcut: " + Shortcuts.Names[Array.IndexOf(Shortcuts.Ids, id)]);
  }
  void UpdateTrayText() {
    var b = E.Cur; string s = "Earbud Info";
    if (b != null && b.Connected && b.Ctl.L.HasValue) s = b.Name + "\nL " + b.Ctl.L + "%  R " + b.Ctl.R + "%  Case " + b.Ctl.Case + "%";
    else if (b != null) s = b.Name + (b.Connected ? "" : " (not connected)");
    tray.Text = s.Length > 63 ? s.Substring(0, 63) : s;
  }
  public void OpenMain() { Main.Show(); if (Main.WindowState == FormWindowState.Minimized) Main.WindowState = FormWindowState.Normal; Main.Activate(); }
  public void Quit() { Main.ReallyClose = true; if (tray != null) tray.Visible = false; if (Keys != null) Keys.Dispose(); ExitThread(); }
}

static class Program {
  public static bool DemoMode;
  public const string OpenEvent = "EarbudInfo.Open";
  [STAThread] static void Main(string[] args) {
    try { Native.SetProcessDPIAware(); } catch { }
    Theme.S = Native.Scale();
    Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
    if (args.Length > 1 && args[0] == "--demo-shot") { DemoMode = true; Shot(args[1], 2); return; }
    if (args.Length > 1 && args[0] == "--menu-shot") {
      var m = DarkMenu.Make(Philips.EqNames, 3, v => Task.FromResult(0)); var h = m.Handle;
      m.Size = m.GetPreferredSize(Size.Empty); m.Items[1].Select();
      using (var bmp = new Bitmap(m.Width, m.Height)) { m.DrawToBitmap(bmp, new Rectangle(0, 0, m.Width, m.Height)); bmp.Save(args[1]); }
      var t = DarkMenu.Strip(false);
      foreach (var s in new[] { "Quick controls", "Open dashboard", "-", "Exit" }) { if (s == "-") t.Items.Add(new ToolStripSeparator()); else t.Items.Add(DarkMenu.Item(s, false)); }
      h = t.Handle; t.Size = t.GetPreferredSize(Size.Empty); t.Items[0].Select();
      using (var bmp = new Bitmap(t.Width, t.Height)) { t.DrawToBitmap(bmp, new Rectangle(0, 0, t.Width, t.Height)); bmp.Save(args[1].Replace(".png", "-tray.png")); }
      return;
    }
    if (args.Length > 1 && args[0] == "--shot") { Shot(args[1], args.Length > 2 ? int.Parse(args[2]) : 20); return; }
    bool fresh; var mutex = new System.Threading.Mutex(true, "EarbudInfo.SingleInstance", out fresh);
    if (!fresh) {   // already running: show its window instead of starting a second copy
      if (!args.Contains("--tray")) try { using (var e = System.Threading.EventWaitHandle.OpenExisting(OpenEvent)) e.Set(); } catch { }
      return;
    }
    Application.Run(new TrayApp(!args.Contains("--tray")));   // opened by you: dashboard + tray; at Windows startup: tray only
    GC.KeepAlive(mutex);
  }
  // Test helper: renders the dashboard, settings and quick panel off-screen to images (nothing appears on screen).
  static void Shot(string path, int secs) {
    var app = new TrayApp(true, true);
    var t = new Timer { Interval = secs * 1000 };
    t.Tick += (s, e) => {
      t.Stop();
      Render(app.Main, path);
      app.Main.View = "settings"; app.Main.Invalidate(); Render(app.Main, path.Replace(".png", "-settings.png"));
      app.Fly.ShowFly(); Render(app.Fly, path.Replace(".png", "-panel.png"));
      app.Pill.Fit(Theme.IcEq, "Sound preset: Powerful"); Render(app.Pill, path.Replace(".png", "-pill.png"));
      app.Quit();
    };
    t.Start();
    Application.Run(app);
  }
  // Paints the window's own content into an image, exactly as it draws on screen.
  static void Render(Form f, string path) {
    using (var bmp = new Bitmap(f.ClientSize.Width, f.ClientSize.Height)) {
      using (var g = Graphics.FromImage(bmp)) { g.Clear(f.BackColor); ((PaintedForm)f).PaintTo(g); }
      bmp.Save(path);
    }
  }
}
