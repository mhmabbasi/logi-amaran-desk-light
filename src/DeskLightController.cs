namespace Loupedeck.DeskLightPlugin
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;

    using Loupedeck.DeskLightPlugin.Mesh;

    // User settings: %LOCALAPPDATA%\DeskLightPlugin\config.json (created on first run).
    internal sealed class DeskLightConfig
    {
        // Which lights to control: names (partial match) or mesh addresses from mesh.json. Empty = all.
        public List<String> Lights { get; set; } = new();

        public Int32 BrightnessStepPercent { get; set; } = 2;   // per wheel tick
        public Int32 MinBrightnessPercent { get; set; } = 1;
        public Int32 KelvinStep { get; set; } = 100;            // per wheel tick
        public Int32 MinKelvin { get; set; } = 2700;            // set to your light's range (2700-6500 K fits the amaran Verge)
        public Int32 MaxKelvin { get; set; } = 6500;

        // Wheel control ids (see "[wheel] ... encoder control=N" in the plugin log) that should change
        // colour temperature on the main Desk Light bubble, e.g. the horizontal thumb wheel. Empty = all brightness.
        public List<Int32> ToneWheelControlIds { get; set; } = new();

        public static String FilePath => Path.Combine(MeshConfig.Dir, "config.json");

        public static DeskLightConfig Load()
        {
            var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true, WriteIndented = true };
            try
            {
                if (File.Exists(FilePath))
                {
                    var cfg = JsonSerializer.Deserialize<DeskLightConfig>(File.ReadAllText(FilePath), opts) ?? new DeskLightConfig();
                    File.WriteAllText(FilePath, JsonSerializer.Serialize(cfg, opts));   // adds any new settings with defaults
                    return cfg;
                }

                var def = new DeskLightConfig();
                Directory.CreateDirectory(MeshConfig.Dir);
                File.WriteAllText(FilePath, JsonSerializer.Serialize(def, opts));
                return def;
            }
            catch (Exception ex)
            {
                PluginLog.Warning(ex, $"Could not read {FilePath}, using defaults");
                return new DeskLightConfig();
            }
        }
    }

    internal enum LightState { Unknown, On, Off, Offline, NotSetUp }

    internal sealed class LightInfo
    {
        public Boolean? On;
        public Int32 Intensity = 500;   // 0..1000
        public Int32 Kelvin = 4300;
        public DateTime LastStatus = DateTime.MinValue;
    }

    // Talks to the light directly over Bluetooth mesh. No amaran software needed at runtime.
    internal sealed class DeskLightController : IDisposable
    {
        public event Action StateChanged;

        private readonly DeskLightConfig _config;
        private readonly MeshConfig _mesh;
        private readonly MeshLink _link;
        private readonly List<Int32> _targets = new();
        private readonly ConcurrentDictionary<Int32, LightInfo> _info = new();
        private readonly Coalescer _brightnessSender = new();
        private readonly Coalescer _kelvinSender = new();
        private Boolean _online;

        public DeskLightController()
        {
            MeshLog.Write = s => PluginLog.Info(s);
            this._config = DeskLightConfig.Load();
            try
            {
                this._mesh = MeshConfig.Load();
            }
            catch (Exception ex)
            {
                PluginLog.Warning(ex, "Could not read mesh.json");
            }

            if (this._mesh == null)
            {
                PluginLog.Warning($"No {MeshConfig.FilePath}. Run MeshTool import once to read your light's keys.");
                return;
            }

            var wanted = this._config.Lights ?? new List<String>();
            var picked = this._mesh.Lights.Where(l => wanted.Count == 0 || wanted.Any(w =>
                    (l.Name ?? "").Contains(w, StringComparison.OrdinalIgnoreCase) || l.Address.ToString() == w))
                .Select(l => l.Address).ToList();
            if (picked.Count == 0)
            {
                picked = this._mesh.Lights.Select(l => l.Address).ToList();
            }

            this._targets.AddRange(picked);
            foreach (var t in this._targets)
            {
                this._info[t] = new LightInfo();
            }

            PluginLog.Info($"Desk light targets: {String.Join(", ", this._mesh.Lights.Where(l => picked.Contains(l.Address)).Select(l => $"{l.Name} [{l.Address}]"))}");

            this._link = new MeshLink(this._mesh);
            this._link.ConnectionChanged += c =>
            {
                this._online = c;
                this.StateChanged?.Invoke();
                if (c)
                {
                    _ = this.RefreshStatusAsync();
                }
            };
            this._link.StatusReceived += this.OnStatus;
        }

        public Boolean IsSetUp => this._link != null;

        public Boolean IsToneWheel(Int32 controlId) => this._config.ToneWheelControlIds?.Contains(controlId) == true;

        public LightState State
        {
            get
            {
                if (this._link == null)
                {
                    return LightState.NotSetUp;
                }

                if (!this._online)
                {
                    return LightState.Offline;
                }

                var known = this._targets.Select(t => this._info[t].On).Where(o => o.HasValue).ToList();
                if (known.Count == 0)
                {
                    return LightState.Unknown;
                }

                return known.Any(o => o.Value) ? LightState.On : LightState.Off;
            }
        }

        private LightInfo Primary => this._targets.Count > 0 ? this._info[this._targets[0]] : new LightInfo();

        public Int32 BrightnessPercent => (Int32)Math.Round(this.Primary.Intensity / 10.0);
        public Int32 Kelvin => this.Primary.Kelvin;

        // The bubble shows the colour temperature for a few seconds after it changes, then brightness again.
        public Int32 MinKelvin => this._config.MinKelvin;
        public Int32 MaxKelvin => this._config.MaxKelvin;

        public Boolean ShowKelvin => DateTime.UtcNow < this._showKelvinUntil;
        private DateTime _showKelvinUntil = DateTime.MinValue;
        private Timer _kelvinDisplayTimer;

        public async Task WarmUpAsync()
        {
            if (this._link != null && await this._link.EnsureConnectedAsync())
            {
                await this.RefreshStatusAsync();
            }
        }

        public async Task RefreshStatusAsync()
        {
            if (this._link == null)
            {
                return;
            }

            foreach (var t in this._targets)
            {
                await this._link.RequestStatusAsync(t);
            }
        }

        private void OnStatus(Int32 src, TelinkStatus st)
        {
            if (!this._info.TryGetValue(src, out var info))
            {
                return;
            }

            info.On = st.On;
            info.Intensity = st.Intensity;
            if (!st.IsHsi && st.Kelvin > 0)
            {
                info.Kelvin = st.Kelvin;
            }

            info.LastStatus = DateTime.UtcNow;
            PluginLog.Info($"Light {src}: {st}");
            this.StateChanged?.Invoke();
        }

        public async Task ToggleAsync()
        {
            if (this._link == null)
            {
                return;
            }

            await this.SetPowerAsync(this.State != LightState.On);
        }

        public async Task SetPowerAsync(Boolean on)
        {
            if (this._link == null)
            {
                return;
            }

            foreach (var t in this._targets)
            {
                var sent = await this._link.SendTelinkAsync(t, Telink.OnOff(on), 3);
                PluginLog.Info($"Power {(on ? "on" : "off")} -> light {t}: {(sent ? "sent" : "NOT sent (no Bluetooth link)")}");
                if (sent)
                {
                    this._info[t].On = on;
                }
            }

            this.StateChanged?.Invoke();

            // Confirm the real state shortly after.
            _ = Task.Delay(400).ContinueWith(_ => this.RefreshStatusAsync());
        }

        // Wheel ticks → brightness. Ignored while the light is off.
        public void AdjustBrightness(Int32 ticks)
        {
            if (this._link == null || this.State != LightState.On || ticks == 0)
            {
                return;
            }

            var min = Math.Clamp(this._config.MinBrightnessPercent, 1, 100) * 10;
            foreach (var t in this._targets)
            {
                var info = this._info[t];
                info.Intensity = Math.Clamp(info.Intensity + ticks * this._config.BrightnessStepPercent * 10, min, 1000);
            }

            this._showKelvinUntil = DateTime.MinValue;
            this.StateChanged?.Invoke();
            this._brightnessSender.Set(async repeats =>
            {
                foreach (var t in this._targets)
                {
                    await this._link.SendTelinkAsync(t, Telink.Brightness(this._info[t].Intensity), repeats);
                }
            });
        }

        // Wheel ticks → colour temperature. Ignored while the light is off.
        public void AdjustKelvin(Int32 ticks)
        {
            if (this._link == null || this.State != LightState.On || ticks == 0)
            {
                return;
            }

            foreach (var t in this._targets)
            {
                var info = this._info[t];
                info.Kelvin = Math.Clamp(info.Kelvin + ticks * this._config.KelvinStep, this._config.MinKelvin, this._config.MaxKelvin);
            }

            this._showKelvinUntil = DateTime.UtcNow.AddSeconds(3);
            this._kelvinDisplayTimer ??= new Timer(_ => this.StateChanged?.Invoke());
            this._kelvinDisplayTimer.Change(3100, Timeout.Infinite);
            this.StateChanged?.Invoke();
            this._kelvinSender.Set(async repeats =>
            {
                foreach (var t in this._targets)
                {
                    var info = this._info[t];
                    await this._link.SendTelinkAsync(t, Telink.Cct(info.Kelvin, info.Intensity), repeats);
                }
            });
        }

        public void Dispose()
        {
            this._kelvinDisplayTimer?.Dispose();
            this._link?.Dispose();
        }
    }

    // Sends only the latest value while the wheel spins (one send in flight at a time),
    // then repeats the final value once things go quiet, because mesh messages are unacknowledged.
    internal sealed class Coalescer
    {
        private readonly Object _lock = new();
        private Func<Int32, Task> _pending;
        private Func<Int32, Task> _last;
        private Boolean _running;
        private Int32 _generation;

        public void Set(Func<Int32, Task> send)
        {
            lock (this._lock)
            {
                this._pending = send;
                this._generation++;
                if (this._running)
                {
                    return;
                }

                this._running = true;
            }

            _ = Task.Run(this.LoopAsync);
        }

        private async Task LoopAsync()
        {
            while (true)
            {
                Func<Int32, Task> next;
                lock (this._lock)
                {
                    next = this._pending;
                    this._pending = null;
                    if (next == null)
                    {
                        this._running = false;
                        break;
                    }

                    this._last = next;
                }

                try
                {
                    await next(1);
                }
                catch (Exception ex)
                {
                    PluginLog.Warning(ex, "Send failed");
                }

                await Task.Delay(40);
            }

            // Trailing repeat of the final value.
            var gen = this._generation;
            await Task.Delay(350);
            Func<Int32, Task> final = null;
            lock (this._lock)
            {
                if (gen == this._generation && !this._running)
                {
                    final = this._last;
                }
            }

            if (final != null)
            {
                try
                {
                    await final(2);
                }
                catch
                {
                }
            }
        }
    }
}
