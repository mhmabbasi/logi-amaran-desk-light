namespace Loupedeck.DeskLightPlugin
{
    using System;

    // Universal plugin: not tied to any foreground application.
    public class DeskLightApplication : ClientApplication
    {
        protected override String GetProcessName() => "";
        protected override String GetBundleName() => "";
    }
}
