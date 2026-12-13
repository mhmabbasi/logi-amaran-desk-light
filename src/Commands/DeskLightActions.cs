namespace Loupedeck.DeskLightPlugin
{
    using System;
    using System.Threading.Tasks;

    internal static class DeskLightUi
    {
        public static DeskLightController Light(Plugin plugin) => (plugin as DeskLightPlugin)?.Light;

        public static BitmapImage StateImage(DeskLightController light) => light?.State switch
        {
            LightState.On => PluginResources.Image("light_on.svg"),
            LightState.Off => PluginResources.Image("light_off.svg"),
            LightState.Unknown => PluginResources.Image("light_on.svg"),
            _ => PluginResources.Image("light_offline.svg"),
        };

        // Never block the plugin service thread.
        public static void Run(String what, Func<Task> action) => _ = Task.Run(async () =>
        {
            try
            {
                await action();
            }
            catch (Exception ex)
            {
                PluginLog.Error(ex, $"{what} failed");
            }
        });

        public static String Status(DeskLightController light, String whenOn) => light?.State switch
        {
            LightState.On => whenOn,
            LightState.Off => "Off",
            LightState.Unknown => whenOn,
            LightState.NotSetUp => "Setup",
            _ => "No light",
        };

        // What the bubble shows while the light is on: brightness, or for 3 s after a tone change the Kelvin value.
        public static String ValueText(DeskLightController light) =>
            light == null ? "" : light.ShowKelvin ? $"{light.Kelvin}K" : Status(light, $"{light.BrightnessPercent}%");

        // Light icon with the current value drawn large under it, so it updates live while scrolling.
        public static BitmapImage ValueImage(DeskLightController light, PluginImageSize imageSize)
        {
            var icon = StateImage(light);
            try
            {
                using var b = new BitmapBuilder(imageSize);
                var w = b.Width;
                var h = b.Height;
                b.Clear(BitmapColor.Black);
                var iconSize = (Int32)(h * 0.55);
                b.DrawImage(icon, (w - iconSize) / 2, (Int32)(h * 0.04), iconSize, iconSize);
                var text = ValueText(light);
                var fontSize = Math.Max(10, (Int32)(h * (text.Length > 4 ? 0.24 : 0.30)));
                b.DrawText(text, 0, (Int32)(h * 0.58), w, (Int32)(h * 0.40), BitmapColor.White, fontSize, fontSize, 0, null);
                return b.ToImage();
            }
            catch (Exception ex)
            {
                PluginLog.Warning(ex, "Drawing the value image failed");
                return icon;
            }
        }

        // Image refreshes are capped at ~20 per second; the last change always gets drawn.
        public static Action Throttle(Action refresh)
        {
            var gate = new Object();
            var last = DateTime.MinValue;
            var pending = false;
            return () =>
            {
                lock (gate)
                {
                    var wait = 50 - (Int32)(DateTime.UtcNow - last).TotalMilliseconds;
                    if (wait <= 0)
                    {
                        last = DateTime.UtcNow;
                    }
                    else
                    {
                        if (pending)
                        {
                            return;
                        }

                        pending = true;
                        _ = Task.Delay(wait).ContinueWith(_ =>
                        {
                            lock (gate)
                            {
                                pending = false;
                                last = DateTime.UtcNow;
                            }

                            refresh();
                        });
                        return;
                    }
                }

                refresh();
            };
        }
    }

    // Main Actions Ring bubble. Click = on/off. Scroll wheel while hovering = brightness.
    public class DeskLightAdjustment : PluginDynamicAdjustment
    {
        public DeskLightAdjustment()
            : base("Desk Light", "Click: light on/off. Scroll: brightness.", "Desk Light", false)
        {
        }

        private DeskLightController Light => DeskLightUi.Light(this.Plugin);
        private Action _refresh;
        private DateTime _toneHandledAt = DateTime.MinValue;

        protected override Boolean OnLoad()
        {
            this._refresh = DeskLightUi.Throttle(() =>
            {
                this.AdjustmentValueChanged();
                this.ActionImageChanged();
            });
            if (this.Light != null)
            {
                this.Light.StateChanged += this._refresh;
            }

            WheelHook.Start();
            return true;
        }

        protected override Boolean OnUnload()
        {
            if (this.Light != null)
            {
                this.Light.StateChanged -= this._refresh;
            }

            WheelHook.Stop();
            return true;
        }

        protected override void RunCommand(String actionParameter)
        {
            PluginLog.Info("[click] Desk Light adjustment RunCommand");
            var light = this.Light;
            if (light != null)
            {
                DeskLightUi.Run("Toggle", light.ToggleAsync);
            }
        }

        protected override Boolean ProcessButtonEvent2(String actionParameter, DeviceButtonEvent2 buttonEvent)
        {
            PluginLog.Info($"[click] Desk Light adjustment button event: {buttonEvent?.EventType} control={buttonEvent?.ControlId}");
            return false;
        }

        // The plugin API reports both wheels identically (same control id, no modifier), so the wheel
        // is identified from Windows: WheelHook timestamps WM_MOUSEWHEEL (vertical) and
        // WM_MOUSEHWHEEL (horizontal thumb wheel). A tick that follows a horizontal wheel message
        // changes colour temperature; everything else changes brightness. Config "ToneWheelControlIds"
        // still works too, if a future Options+ sends distinct control ids.
        protected override Boolean ProcessEncoderEvent(String actionParameter, DeviceEncoderEvent encoderEvent)
        {
            if (encoderEvent == null)
            {
                return false;
            }

            var light = this.Light;
            var (vAge, hAge) = WheelHook.Ages();
            var (vCount, hCount) = WheelHook.Counts();
            var horizontal = hAge < 400 && hAge <= vAge;
            var tone = horizontal || light?.IsToneWheel(encoderEvent.ControlId) == true;
            PluginLog.Info($"[wheel] encoder control={encoderEvent.ControlId} clicks={encoderEvent.Clicks} hook={(WheelHook.IsRunning ? "on" : "off")} vAge={Fmt(vAge)} hAge={Fmt(hAge)} vCount={vCount} hCount={hCount} -> {(tone ? "tone" : "brightness")}");
            if (!tone || light == null)
            {
                return false;   // ApplyAdjustment handles brightness
            }

            this._toneHandledAt = DateTime.UtcNow;
            light.AdjustKelvin(encoderEvent.Clicks);
            OverlayPopup.Show(light, PopupFocus.Kelvin);
            return true;
        }

        private static String Fmt(Int32 ms) => ms == Int32.MaxValue ? "never" : $"{ms}ms";

        protected override void ApplyAdjustment(String actionParameter, Int32 diff)
        {
            // If the service still calls ApplyAdjustment after ProcessEncoderEvent took the tick as tone, skip it.
            if ((DateTime.UtcNow - this._toneHandledAt).TotalMilliseconds < 30)
            {
                return;
            }

            this.Light?.AdjustBrightness(diff);
            OverlayPopup.Show(this.Light, PopupFocus.Brightness);
        }

        protected override String GetAdjustmentValue(String actionParameter) => DeskLightUi.ValueText(this.Light);

        protected override BitmapImage GetCommandImage(String actionParameter, PluginImageSize imageSize) => DeskLightUi.StateImage(this.Light);

        protected override BitmapImage GetAdjustmentImage(String actionParameter, PluginImageSize imageSize) => DeskLightUi.StateImage(this.Light);
    }

    // Second bubble. Click = on/off. Scroll wheel while hovering = colour temperature.
    public class DeskLightToneAdjustment : PluginDynamicAdjustment
    {
        public DeskLightToneAdjustment()
            : base("Desk Light Tone", "Click: light on/off. Scroll: warm / cool.", "Desk Light", false)
        {
        }

        private DeskLightController Light => DeskLightUi.Light(this.Plugin);

        protected override Boolean OnLoad()
        {
            if (this.Light != null)
            {
                this.Light.StateChanged += this.AdjustmentValueChanged;
            }

            return true;
        }

        protected override Boolean OnUnload()
        {
            if (this.Light != null)
            {
                this.Light.StateChanged -= this.AdjustmentValueChanged;
            }

            return true;
        }

        protected override void RunCommand(String actionParameter)
        {
            var light = this.Light;
            if (light != null)
            {
                DeskLightUi.Run("Toggle", light.ToggleAsync);
            }
        }

        protected override Boolean ProcessEncoderEvent(String actionParameter, DeviceEncoderEvent encoderEvent)
        {
            if (encoderEvent != null)
            {
                PluginLog.Info($"[wheel] Desk Light Tone encoder control={encoderEvent.ControlId} modifiers={encoderEvent.ModifierIds} clicks={encoderEvent.Clicks} device={encoderEvent.DeviceType}");
            }

            return false;
        }

        protected override void ApplyAdjustment(String actionParameter, Int32 diff)
        {
            PluginLog.Info($"[wheel] Desk Light Tone diff={diff} param='{actionParameter}'");
            this.Light?.AdjustKelvin(diff);
        }

        protected override String GetAdjustmentValue(String actionParameter) =>
            DeskLightUi.Status(this.Light, $"{this.Light?.Kelvin}K");

        protected override BitmapImage GetCommandImage(String actionParameter, PluginImageSize imageSize) => PluginResources.Image("tone.svg");

        protected override BitmapImage GetAdjustmentImage(String actionParameter, PluginImageSize imageSize) => PluginResources.Image("tone.svg");
    }

    // Click target for the ring bubble. The Actions Ring does not call RunCommand on an adjustment
    // placed as a slot's press action, so the slot uses this command for press and the
    // DeskLightAdjustment for rotate.
    public class ToggleDeskLightCommand : PluginDynamicCommand
    {
        public ToggleDeskLightCommand() : base("Desk Light On/Off", "Toggle the desk light", "Desk Light") { }

        protected override Boolean OnLoad()
        {
            var light = DeskLightUi.Light(this.Plugin);
            if (light != null)
            {
                light.StateChanged += DeskLightUi.Throttle(this.ActionImageChanged);
            }

            return true;
        }

        protected override void RunCommand(String actionParameter)
        {
            PluginLog.Info("[click] Desk Light toggle");
            var light = DeskLightUi.Light(this.Plugin);
            if (light != null)
            {
                DeskLightUi.Run("Toggle", async () =>
                {
                    await light.ToggleAsync();
                    OverlayPopup.Show(light, PopupFocus.Power);
                });
            }
        }

        protected override BitmapImage GetCommandImage(String actionParameter, PluginImageSize imageSize) => DeskLightUi.StateImage(DeskLightUi.Light(this.Plugin));
    }

    public class DeskLightOnCommand : PluginDynamicCommand
    {
        public DeskLightOnCommand() : base("Desk Light On", "Turn the desk light on", "Desk Light") { }

        protected override void RunCommand(String actionParameter)
        {
            var light = DeskLightUi.Light(this.Plugin);
            if (light != null)
            {
                PluginLog.Info("[click] Desk Light On");
                DeskLightUi.Run("On", () => light.SetPowerAsync(true));
            }
        }

        protected override BitmapImage GetCommandImage(String actionParameter, PluginImageSize imageSize) => PluginResources.Image("light_on.svg");
    }

    public class DeskLightOffCommand : PluginDynamicCommand
    {
        public DeskLightOffCommand() : base("Desk Light Off", "Turn the desk light off", "Desk Light") { }

        protected override void RunCommand(String actionParameter)
        {
            var light = DeskLightUi.Light(this.Plugin);
            if (light != null)
            {
                DeskLightUi.Run("Off", () => light.SetPowerAsync(false));
            }
        }

        protected override BitmapImage GetCommandImage(String actionParameter, PluginImageSize imageSize) => PluginResources.Image("light_off.svg");
    }
}
