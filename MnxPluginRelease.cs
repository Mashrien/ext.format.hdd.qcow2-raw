// The descriptor always reports the same four-part version as the built assembly.
internal static class MnxPluginRelease {
    internal static readonly string Version = typeof(MnxPluginRelease).Assembly.GetName().Version!.ToString();
    }
