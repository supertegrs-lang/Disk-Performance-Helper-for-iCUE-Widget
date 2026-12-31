using System; using System.Collections.Generic; using System.Diagnostics; using System.Globalization;
using System.IO; using System.Management; using System.Net; using System.Net.Sockets; using System.Text;
using System.Threading; using System.Runtime.InteropServices; using Microsoft.Win32.SafeHandles;

class DiskHelper {
  [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
  static extern SafeFileHandle CreateFile(string n, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr t);
  [DllImport("kernel32.dll", SetLastError=true)]
  static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[] i, int il, byte[] o, int ol, out int ret, IntPtr ov);

  static volatile string json = "{\"disks\":[]}";
  static Dictionary<string, PerformanceCounter[]> counters = new Dictionary<string, PerformanceCounter[]>();
  static Dictionary<string, string[]> info = new Dictionary<string, string[]>();

  static void Main() {
    bool first; var mutex = new Mutex(true, "DiskWidgetHelper", out first);
    if (!first) return;
    var listener = new TcpListener(IPAddress.Loopback, 47615); listener.Start();
    var t = new Thread(Sample); t.IsBackground = true; t.Start();
    while (true) {
      try {
        using (var c = listener.AcceptTcpClient()) {
          c.ReceiveTimeout = c.SendTimeout = 1000;
          var s = c.GetStream(); var request = new byte[4096]; int got = s.Read(request, 0, 4096);
          // Only iCUE widgets send this origin; web pages cannot fake it.
          if (Array.IndexOf(Encoding.ASCII.GetString(request, 0, got).Split(new[] { "\r\n" }, StringSplitOptions.None), "Origin: file://") < 0) {
            var no = Encoding.ASCII.GetBytes("HTTP/1.1 403 Forbidden\r\nConnection: close\r\nContent-Length: 0\r\n\r\n");
            s.Write(no, 0, no.Length); continue;
          }
          var body = Encoding.UTF8.GetBytes(json);
          var head = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nAccess-Control-Allow-Origin: *\r\nAccess-Control-Allow-Private-Network: true\r\nCache-Control: no-store\r\nConnection: close\r\nContent-Length: " + body.Length + "\r\n\r\n");
          s.Write(head, 0, head.Length); s.Write(body, 0, body.Length);
        }
      } catch (Exception) { }
    }
  }

  static void LoadInfo() {
    try {
      var q = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage", "SELECT DeviceId,FriendlyName,MediaType,BusType FROM MSFT_PhysicalDisk");
      foreach (ManagementObject d in q.Get()) {
        int media = Convert.ToInt32(d["MediaType"]), bus = Convert.ToInt32(d["BusType"]);
        string type = bus == 17 ? "NVMe SSD" : (bus == 11 ? "SATA " : "") + (media == 4 ? "SSD" : media == 3 ? "HDD" : "drive");
        info[(string)d["DeviceId"]] = new[] { (string)d["FriendlyName"], type };
      }
    } catch (Exception) { }
  }

  static Dictionary<string, string> temps = new Dictionary<string, string>();
  static Dictionary<string, DateTime> due = new Dictionary<string, DateTime>();

  // SSDs are asked every 5 s. Hard drives (and unknown types) every 30 s, and only while active.
  static string Temp(string id, bool active) {
    DateTime next;
    if (due.TryGetValue(id, out next) && DateTime.UtcNow < next) return temps[id];
    string[] m; bool ssd = info.TryGetValue(id, out m) && m[1].Contains("SSD");
    // Never touch an idle hard drive (or unknown type): show the last reading so it can sleep.
    if (!ssd && !active) { string last; if (temps.TryGetValue(id, out last)) return last; notes[id] = "Drive idle"; return "null"; }
    due[id] = DateTime.UtcNow.AddSeconds(ssd ? 5 : 30);
    return temps[id] = ReadTemp(id);
  }

  static Dictionary<string, string> notes = new Dictionary<string, string>();

  // Disk and partition number of a drive letter. Does not read the media.
  static Dictionary<string, string> volumes = new Dictionary<string, string>();

  // Label and capacity. SSDs: every 10 s. Hard drives: within 30 s of a write, never otherwise.
  static Dictionary<string, bool> written = new Dictionary<string, bool>();

  static Dictionary<string, long> startUsed = new Dictionary<string, long>();

  static string Volume(string letter, bool wrote, string where) {
    string[] parts = where.Split('"'), m;
    bool ssd = parts.Length > 3 && info.TryGetValue(parts[3], out m) && m[1].Contains("SSD");
    if (wrote) written[letter] = true;
    string v; DateTime next;
    bool known = volumes.TryGetValue(letter, out v);
    if (known) {
      if (!ssd && !written.ContainsKey(letter)) return v;
      if (due.TryGetValue(letter, out next) && DateTime.UtcNow < next) return v;
    }
    due[letter] = DateTime.UtcNow.AddSeconds(ssd ? 10 : 30);
    written.Remove(letter);
    try {
      var d = new DriveInfo(letter);
      long used = d.TotalSize - d.TotalFreeSpace, start;
      if (!startUsed.TryGetValue(letter, out start)) startUsed[letter] = start = used;
      v = ",\"name\":" + Str(d.VolumeLabel) + ",\"total\":" + d.TotalSize + ",\"used\":" + used + ",\"start\":" + start;
    } catch (Exception) { v = ""; }
    return volumes[letter] = v;
  }

  static string Where(string letter) {
    using (var h = CreateFile(@"\\.\" + letter, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero)) {
      var o = new byte[12]; int n;
      if (h.IsInvalid || !DeviceIoControl(h, 0x2D1080, null, 0, o, 12, out n, IntPtr.Zero)) return "";
      return ",\"disk\":\"" + BitConverter.ToInt32(o, 4) + "\",\"part\":\"" + BitConverter.ToInt32(o, 8) + "\"";
    }
  }

  // Highest reading per disk since the helper started.
  static Dictionary<string, int> maxes = new Dictionary<string, int>();

  static string ReadTemp(string id) {
    try {
      using (var h = CreateFile(@"\\.\PhysicalDrive" + id, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero)) {
        var query = new byte[12]; query[0] = 52; // StorageDeviceTemperatureProperty
        var o = new byte[512]; int n;
        notes[id] = "No temp sensor";
        if (!h.IsInvalid && DeviceIoControl(h, 0x2D1400, query, 12, o, 512, out n, IntPtr.Zero) && n >= 28 && BitConverter.ToUInt16(o, 12) > 0) {
          int c = BitConverter.ToInt16(o, 26);
          if (c > 0 && c < 120) { notes[id] = ""; int m; if (!maxes.TryGetValue(id, out m) || c > m) maxes[id] = c; return c.ToString(); }
        }
      }
    } catch (Exception) { }
    if (!notes.ContainsKey(id)) notes[id] = "Temp blocked";
    return "null";
  }

  // NVMe only: total written and life left, from the drive's health log. Read at start, then hourly.
  static Dictionary<string, string> wear = new Dictionary<string, string>();
  static Dictionary<string, DateTime> wearDue = new Dictionary<string, DateTime>();

  static string Wear(string id) {
    string[] m; if (!info.TryGetValue(id, out m) || m[1] != "NVMe SSD") return "";
    DateTime next;
    if (wearDue.TryGetValue(id, out next) && DateTime.UtcNow < next) return wear[id];
    wearDue[id] = DateTime.UtcNow.AddHours(1);
    try {
      using (var h = CreateFile(@"\\.\PhysicalDrive" + id, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero)) {
        var b = new byte[560]; int n;
        // device protocol query, NVMe, log page, health information, data offset 40, length 512
        int[,] q = { { 0, 50 }, { 8, 3 }, { 12, 2 }, { 16, 2 }, { 24, 40 }, { 28, 512 } };
        for (int i = 0; i < 6; i++) BitConverter.GetBytes(q[i, 1]).CopyTo(b, q[i, 0]);
        if (!h.IsInvalid && DeviceIoControl(h, 0x2D1400, b, b.Length, b, b.Length, out n, IntPtr.Zero)) {
          double tb = BitConverter.ToUInt64(b, 48 + 48) * 512000.0 / 1e12;
          return wear[id] = ",\"tbw\":" + tb.ToString("0.00", CultureInfo.InvariantCulture) + ",\"life\":" + Math.Max(0, 100 - b[48 + 5]);
        }
      }
    } catch (Exception) { }
    return wear[id] = "";
  }

  static string Str(string s) { return "\"" + (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"") + "\""; }

  // Last 301 read/write samples per drive letter (5 minutes, the longest graph).
  static Dictionary<string, List<string>> history = new Dictionary<string, List<string>>();

  static string History(string letter, string read, string write) {
    List<string> list;
    if (!history.TryGetValue(letter, out list)) history[letter] = list = new List<string>();
    list.Add("[" + read + "," + write + "]");
    if (list.Count > 301) list.RemoveAt(0);
    return ",\"hist\":[" + string.Join(",", list.ToArray()) + "]";
  }

  static void Sample() {
    var names = new[] { "Disk Read Bytes/sec", "Disk Write Bytes/sec", "Avg. Disk sec/Read", "Avg. Disk sec/Write" };
    for (int tick = 0; ; tick++) {
      try {
        if (tick == 0) LoadInfo(); // once: repeating this query could wake drives
        var items = new List<string>();
        foreach (var cat in new[] { "PhysicalDisk", "LogicalDisk" })
          foreach (var inst in new PerformanceCounterCategory(cat).GetInstanceNames()) {
            if (inst == "_Total" || (cat == "LogicalDisk" && !inst.EndsWith(":"))) continue;
            try {
              string key = cat + inst; PerformanceCounter[] p;
              if (!counters.TryGetValue(key, out p)) {
                p = new PerformanceCounter[4];
                for (int i = 0; i < 4; i++) { p[i] = new PerformanceCounter(cat, names[i], inst, true); p[i].NextValue(); }
                counters[key] = p;
              }
              var v = new string[4];
              for (int i = 0; i < 4; i++) v[i] = p[i].NextValue().ToString("0.######", CultureInfo.InvariantCulture);
              bool phys = cat == "PhysicalDisk";
              string id = phys ? inst.Split(' ')[0] : inst;
              string[] m; if (!phys || !info.TryGetValue(id, out m)) m = new[] { "", "" };
              items.Add("{\"id\":" + Str(id) + ",\"label\":" + Str(inst) + ",\"model\":" + Str(m[0]) + ",\"type\":" + Str(m[1]) +
                ",\"read\":" + v[0] + ",\"write\":" + v[1] + ",\"rlat\":" + v[2] + ",\"wlat\":" + v[3] + ",\"temp\":" + (phys ? Temp(id, v[0] != "0" || v[1] != "0") : "null") +
                (phys ? ",\"tnote\":" + Str(notes.ContainsKey(id) ? notes[id] : "") + ",\"tmax\":" + (maxes.ContainsKey(id) ? maxes[id].ToString() : "null") + Wear(id) : Where(inst) + Volume(inst, v[1] != "0", Where(inst)) + History(inst, v[0], v[1])) + "}");
            } catch (Exception) { counters.Remove(cat + inst); }
          }
        json = "{\"disks\":[" + string.Join(",", items.ToArray()) + "]}";
      } catch (Exception) { }
      Thread.Sleep(1000);
    }
  }
}
