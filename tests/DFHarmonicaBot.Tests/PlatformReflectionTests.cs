using System.Reflection;
using System.Runtime.InteropServices;
using DFHarmonicaBot.Platform.Windows;
using Xunit;

namespace DFHarmonicaBot.Tests;

public sealed class PlatformReflectionTests
{
    [Fact]
    public void AllWinmmDllImportsUseExplicitLowercaseEntryPoints()
    {
        var expected = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [nameof(Win32InputBackend) + ".TimeBeginPeriod"] = "timeBeginPeriod",
            [nameof(Win32InputBackend) + ".TimeEndPeriod"] = "timeEndPeriod",
            [nameof(Win32WaveOutSynth) + ".WaveOutOpen"] = "waveOutOpen",
            [nameof(Win32WaveOutSynth) + ".WaveOutPrepareHeader"] = "waveOutPrepareHeader",
            [nameof(Win32WaveOutSynth) + ".WaveOutWrite"] = "waveOutWrite",
            [nameof(Win32WaveOutSynth) + ".WaveOutUnprepareHeader"] = "waveOutUnprepareHeader",
            [nameof(Win32WaveOutSynth) + ".WaveOutReset"] = "waveOutReset",
            [nameof(Win32WaveOutSynth) + ".WaveOutPause"] = "waveOutPause",
            [nameof(Win32WaveOutSynth) + ".WaveOutRestart"] = "waveOutRestart",
            [nameof(Win32WaveOutSynth) + ".WaveOutClose"] = "waveOutClose"
        };

        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var type in new[] { typeof(Win32InputBackend), typeof(Win32WaveOutSynth) })
        {
            foreach (var method in type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            {
                var attr = method.GetCustomAttribute<DllImportAttribute>();
                if (attr == null || !string.Equals(attr.Value, "winmm.dll", StringComparison.OrdinalIgnoreCase))
                    continue;

                var key = $"{type.Name}.{method.Name}";
                found[key] = attr.EntryPoint ?? method.Name;
            }
        }

        Assert.Equal(expected.Count, found.Count);
        foreach (var (key, entryPoint) in expected)
        {
            Assert.True(found.TryGetValue(key, out var actual), $"Missing winmm import {key}");
            Assert.Equal(entryPoint, actual);
        }
    }
}
