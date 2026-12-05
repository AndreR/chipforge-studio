using System;
using System.Runtime.CompilerServices;

namespace ChipForge.Tests;

internal static class TestAudioSilenceInitializer
{
    [ModuleInitializer]
    internal static void Init()
    {
        Environment.SetEnvironmentVariable("CHIPFORGE_HEADLESS_AUDIO", "1");
    }
}
