namespace Loupedeck.DeskLightPlugin.Mesh
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Text.Json;

    internal static class MeshLog
    {
        public static Action<String> Write { get; set; } = _ => { };
    }

    internal sealed class MeshLight
    {
        public String Name { get; set; }
        public String Mac { get; set; }       // e.g. "AA:BB:CC:DD:EE:FF"
        public Int32 Address { get; set; }    // mesh unicast address, e.g. 2
    }

    // %LOCALAPPDATA%\DeskLightPlugin\mesh.json — written once by MeshTool "import"
    // from the amaran Desktop database. Holds the keys of YOUR light's mesh network.
    internal sealed class MeshConfig
    {
        public String NetKey { get; set; }
        public String AppKey { get; set; }
        public List<MeshLight> Lights { get; set; } = new();

        // Optional: MAC of the light to connect to over Bluetooth (default: first light).
        public String ProxyMac { get; set; }

        // Our mesh source address. 0x0001 = the provisioner (what the amaran apps use).
        public Int32 Src { get; set; } = 1;

        // Sequence number to start from on the very first run (must be above what the app used).
        public Int32 InitialSeq { get; set; } = 12_000_000;

        public static String Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeskLightPlugin");
        public static String FilePath => Path.Combine(Dir, "mesh.json");

        private static readonly JsonSerializerOptions Opts = new() { PropertyNameCaseInsensitive = true, WriteIndented = true };

        public static MeshConfig Load() =>
            File.Exists(FilePath) ? JsonSerializer.Deserialize<MeshConfig>(File.ReadAllText(FilePath), Opts) : null;

        public void Save()
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Opts));
        }
    }

    // Replay protection: the lights drop any message whose sequence number is not
    // higher than the last one they saw from our address. So the sequence number
    // must survive restarts. We reserve blocks and persist the block end.
    internal sealed class MeshState
    {
        public Int64 SeqReservedUpTo { get; set; }
        public UInt32 IvIndex { get; set; }

        public static String FilePath => Path.Combine(MeshConfig.Dir, "mesh-state.json");

        private static readonly JsonSerializerOptions Opts = new() { PropertyNameCaseInsensitive = true, WriteIndented = true };

        public static MeshState Load()
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    return JsonSerializer.Deserialize<MeshState>(File.ReadAllText(FilePath), Opts);
                }
            }
            catch (Exception ex)
            {
                MeshLog.Write($"Could not read {FilePath}: {ex.Message}");
            }

            return null;
        }

        public void Save()
        {
            Directory.CreateDirectory(MeshConfig.Dir);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, Opts));
            File.Move(tmp, FilePath, true);
        }
    }
}
