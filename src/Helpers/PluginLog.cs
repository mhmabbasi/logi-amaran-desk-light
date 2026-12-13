namespace Loupedeck.DeskLightPlugin
{
    using System;

    internal static class PluginLog
    {
        private static PluginLogFile _log;

        public static void Init(PluginLogFile log) => _log = log;

        public static void Info(String text) => _log?.Info(text);
        public static void Warning(String text) => _log?.Warning(text);
        public static void Warning(Exception ex, String text) => _log?.Warning(ex, text);
        public static void Error(Exception ex, String text) => _log?.Error(ex, text);
    }
}
