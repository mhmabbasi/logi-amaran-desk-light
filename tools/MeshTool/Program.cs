// MeshTool: one-time setup + manual testing for the Desk Light plugin.
//   MeshTool import [path\to\amaran.db]   read mesh keys + lights from amaran Desktop's database → mesh.json
//   MeshTool scan                          list nearby Bluetooth mesh proxies
//   MeshTool status | on | off | bri <0-100> | cct <kelvin> [bri]   talk to the light directly
// Close amaran Desktop (and the Logi Plugin Service's plugin) before the direct commands:
// a light accepts only one proxy connection at a time.
using System.Text;
using Loupedeck.DeskLightPlugin.Mesh;
using Microsoft.Data.Sqlite;

MeshLog.Write = s => Console.WriteLine($"  {s}");
var cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "help";

switch (cmd)
{
    case "import": return Import(args.Length > 1 ? args[1] : null);
    case "scan":
        Console.WriteLine("Scanning 8 s for mesh proxies...");
        var a = await MeshLink.ScanForProxyAsync(new HashSet<ulong>(), TimeSpan.FromSeconds(8));
        Console.WriteLine(a == 0 ? "none found" : $"first proxy: {MeshLink.FormatMac(a)}");
        return 0;
    case "status": case "on": case "off": case "bri": case "cct":
        return await Direct(cmd, args);
    default:
        Console.WriteLine("usage: MeshTool import [db] | scan | status | on | off | bri <0-100> | cct <kelvin> [bri]");
        return 1;
}

static int Import(string db)
{
    db ??= FindDb();
    if (db == null) { Console.WriteLine("amaran.db not found. Pass its path."); return 1; }
    Console.WriteLine($"Reading {db}");
    // Copy first: the app may hold a lock.
    var copy = Path.Combine(Path.GetTempPath(), "amaran-copy.db");
    File.Copy(db, copy, true);
    using var con = new SqliteConnection($"Data Source={copy};Mode=ReadOnly");
    con.Open();

    var tables = Query(con, "SELECT name FROM sqlite_master WHERE type='table'").Select(r => r["name"]?.ToString()).ToList();
    Console.WriteLine("Tables: " + string.Join(", ", tables));

    var meshRows = Query(con, "SELECT * FROM mesh");
    foreach (var r in meshRows) Console.WriteLine("mesh row: " + string.Join(", ", r.Where(kv => !kv.Key.Contains("key", StringComparison.OrdinalIgnoreCase)).Select(kv => $"{kv.Key}={kv.Value}")));
    var mesh = meshRows.First();
    var cfg = MeshConfig.Load() ?? new MeshConfig();
    cfg.NetKey = Get(mesh, "net_key", "netkey", "network_key")?.ToUpperInvariant();
    cfg.AppKey = Get(mesh, "app_key", "appkey", "application_key")?.ToUpperInvariant();

    // If the app stored its own sequence number, start well above it.
    var seqStr = mesh.FirstOrDefault(kv => kv.Key.Contains("seq", StringComparison.OrdinalIgnoreCase)).Value?.ToString();
    if (long.TryParse(seqStr, out var appSeq) && appSeq + 100_000 > cfg.InitialSeq) cfg.InitialSeq = (int)Math.Min(appSeq + 100_000, 0xF00000);

    var fixtures = Query(con, "SELECT * FROM fixtures");
    cfg.Lights = new List<MeshLight>();
    foreach (var f in fixtures)
    {
        Console.WriteLine("fixture: " + string.Join(", ", f.Where(kv => !kv.Key.Contains("key", StringComparison.OrdinalIgnoreCase)).Select(kv => $"{kv.Key}={kv.Value}")));
        if (!int.TryParse(Get(f, "node_address", "address", "unicast_address"), out var addr) || addr < 2) continue;
        var mac = Get(f, "mac_address", "mac");
        if (mac != null && !mac.Contains(':') && mac.Length == 12) mac = string.Join(":", Enumerable.Range(0, 6).Select(i => mac.Substring(i * 2, 2)));
        cfg.Lights.Add(new MeshLight { Name = Get(f, "name", "fixture_name") ?? $"Light {addr}", Mac = mac?.ToUpperInvariant(), Address = addr });
    }

    if (string.IsNullOrEmpty(cfg.NetKey) || string.IsNullOrEmpty(cfg.AppKey) || cfg.Lights.Count == 0)
    { Console.WriteLine("Could not find keys/lights; schema differs. Nothing written."); return 1; }

    cfg.Save();
    Console.WriteLine($"Wrote {MeshConfig.FilePath}: {cfg.Lights.Count} light(s): " + string.Join(", ", cfg.Lights.Select(l => $"{l.Name} [{l.Address}] {l.Mac}")) + $"; first seq {cfg.InitialSeq}");
    return 0;
}

static string FindDb()
{
    foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) })
    {
        try
        {
            var hit = Directory.EnumerateFiles(root, "amaran.db", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 5 }).FirstOrDefault();
            if (hit != null) return hit;
        }
        catch { }
    }
    return null;
}

static List<Dictionary<string, object>> Query(SqliteConnection con, string sql)
{
    var list = new List<Dictionary<string, object>>();
    using var c = con.CreateCommand();
    c.CommandText = sql;
    using var r = c.ExecuteReader();
    while (r.Read())
    {
        var d = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < r.FieldCount; i++) d[r.GetName(i)] = r.IsDBNull(i) ? null : r.GetValue(i) is byte[] b ? Convert.ToHexString(b) : r.GetValue(i);
        list.Add(d);
    }
    return list;
}

static string Get(Dictionary<string, object> row, params string[] names)
{
    foreach (var n in names) if (row.TryGetValue(n, out var v) && v != null) return v.ToString();
    return null;
}

static async Task<int> Direct(string cmd, string[] args)
{
    var cfg = MeshConfig.Load();
    if (cfg == null) { Console.WriteLine("Run 'MeshTool import' first."); return 1; }
    using var link = new MeshLink(cfg);
    var got = new TaskCompletionSource<bool>();
    link.StatusReceived += (src, st) => { Console.WriteLine($"STATUS from {src}: {st}"); got.TrySetResult(true); };
    if (!await link.EnsureConnectedAsync()) return 2;
    var dst = cfg.Lights[0].Address;
    switch (cmd)
    {
        case "on": await link.SendTelinkAsync(dst, Telink.OnOff(true), 3); break;
        case "off": await link.SendTelinkAsync(dst, Telink.OnOff(false), 3); break;
        case "bri": await link.SendTelinkAsync(dst, Telink.Brightness(int.Parse(args[1]) * 10), 3); break;
        case "cct": await link.SendTelinkAsync(dst, Telink.Cct(int.Parse(args[1]), (args.Length > 2 ? int.Parse(args[2]) : 50) * 10), 3); break;
    }
    await Task.Delay(300);
    await link.RequestStatusAsync(dst);
    await Task.WhenAny(got.Task, Task.Delay(2000));
    if (!got.Task.IsCompleted) Console.WriteLine("(no status reply within 2 s)");
    return 0;
}
