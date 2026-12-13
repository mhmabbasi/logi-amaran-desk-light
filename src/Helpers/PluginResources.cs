namespace Loupedeck.DeskLightPlugin
{
    using System;
    using System.Collections.Concurrent;
    using System.Reflection;

    internal static class PluginResources
    {
        private static Assembly _assembly;
        private static readonly ConcurrentDictionary<String, BitmapImage> Cache = new();

        public static void Init(Assembly assembly) => _assembly = assembly;

        // Loads an embedded image (svg/png) once and caches it.
        public static BitmapImage Image(String fileName) =>
            Cache.GetOrAdd(fileName, f => _assembly.ReadImage(_assembly.FindFileOrThrow(f)));
    }
}
