namespace Loupedeck.DeskLightPlugin
{
    using System;

    public class DeskLightPlugin : Plugin
    {
        public override Boolean UsesApplicationApiOnly => true;
        public override Boolean HasNoApplication => true;

        internal DeskLightController Light { get; private set; }

        public DeskLightPlugin()
        {
            PluginLog.Init(this.Log);
            PluginResources.Init(this.Assembly);
            this.Light = new DeskLightController();
        }

        public override void Load()
        {
            // Connect to the light in the background so the first click is instant.
            DeskLightUi.Run("Connect", this.Light.WarmUpAsync);
            try
            {
                OverlayPopup.Start(this.Light.MinKelvin, this.Light.MaxKelvin);
                this.Light.StateChanged += () => OverlayPopup.Refresh(this.Light);
            }
            catch (Exception ex)
            {
                PluginLog.Error(ex, "Popup could not start");
            }
        }

        public override void Unload()
        {
            OverlayPopup.Stop();
            WheelHook.Stop();
            this.Light?.Dispose();
        }
    }
}
