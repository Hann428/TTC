// SPDX-License-Identifier: GPL-3.0-or-later
using System.IO;
using System.Runtime.InteropServices;

namespace CheatL.Desktop;

internal enum TrainerSoundKind
{
    Apply,
    LockOn,
    LockOff
}

/// <summary>
/// Pure-code procedural UI sound cues (#05 Starship Chime — soft harmonic fifth/ninth chimes)
/// played asynchronously via winmm.dll PlaySoundW from static unmanaged PCM WAV buffers.
/// Zero external audio files, zero third-party packages, auto-muted in offline smoke runs.
/// </summary>
internal static class TrainerSoundEffects
{
    const int SampleRate = 44100;
    const uint SND_ASYNC = 0x0001;
    const uint SND_NODEFAULT = 0x0002;
    const uint SND_MEMORY = 0x0004;
    const double MasterPeakGain = 0.42;

    static readonly object Gate = new();
    static readonly bool OfflineSmokeSuppressed = DetectOfflineSmokeArgs();
    static bool initialized;
    static bool enabled = true;
    static IntPtr applyBuffer;
    static IntPtr lockOnBuffer;
    static IntPtr lockOffBuffer;

    internal static event Action<bool>? EnabledChanged;

    internal static bool Enabled
    {
        get
        {
            EnsurePreferenceLoaded();
            return enabled;
        }
        set
        {
            bool changed;
            lock (Gate)
            {
                EnsurePreferenceLoadedLocked();
                changed = enabled != value;
                enabled = value;
                if (changed && !OfflineSmokeSuppressed)
                    SavePreference(value);
            }
            if (changed)
                EnabledChanged?.Invoke(value);
        }
    }

    internal static void PlayApply() => Play(TrainerSoundKind.Apply);
    internal static void PlayLockOn() => Play(TrainerSoundKind.LockOn);
    internal static void PlayLockOff() => Play(TrainerSoundKind.LockOff);

    internal static void Play(TrainerSoundKind kind)
    {
        if (OfflineSmokeSuppressed || !Enabled) return;
        try
        {
            IntPtr ptr = GetOrCreateBuffer(kind);
            if (ptr != IntPtr.Zero)
                PlaySoundW(ptr, IntPtr.Zero, SND_MEMORY | SND_ASYNC | SND_NODEFAULT);
        }
        catch
        {
            // Never disrupt gameplay or UI if the host has no audio device.
        }
    }

    internal static byte[] BuildWavBytes(TrainerSoundKind kind)
    {
        double[] samples = kind switch
        {
            // #05 星舰仪表柔和和弦 (Starship Chime):
            // Apply (0.18 s): D5 (587.3 Hz) + A5 (880.0 Hz) soft fifth chime
            TrainerSoundKind.Apply => SynthesizeNotes(0.18,
                (0.000, 0.16, 587.3, 0.008, 2.4, 0.80),
                (0.012, 0.16, 880.0, 0.008, 2.6, 0.65)),
            // Lock On (0.24 s): C5 (523.3 Hz) -> G5 (784.0 Hz) -> D6 (1174.7 Hz) rising add9 chime
            TrainerSoundKind.LockOn => SynthesizeNotes(0.24,
                (0.000, 0.18, 523.3, 0.008, 2.4, 0.75),
                (0.045, 0.18, 784.0, 0.008, 2.4, 0.70),
                (0.090, 0.15, 1174.7, 0.008, 2.6, 0.55)),
            // Lock Off (0.22 s): G5 (784.0 Hz) -> C5 (523.3 Hz) gentle falling fifth release
            TrainerSoundKind.LockOff => SynthesizeNotes(0.22,
                (0.000, 0.15, 784.0, 0.008, 2.5, 0.70),
                (0.060, 0.16, 523.3, 0.008, 2.6, 0.75)),
            _ => []
        };
        return EncodePcm16MonoWav(samples, MasterPeakGain);
    }

    static double[] SynthesizeNotes(double totalSec, params (double Start, double Dur, double Freq, double Atk, double Curve, double Amp)[] notes)
    {
        int totalSamples = (int)(SampleRate * totalSec);
        double[] mix = new double[totalSamples];
        foreach (var note in notes)
        {
            int startIdx = (int)(SampleRate * note.Start);
            int noteLen = (int)(SampleRate * note.Dur);
            for (int i = 0; i < noteLen; i++)
            {
                int idx = startIdx + i;
                if ((uint)idx >= (uint)totalSamples) break;
                double t = i / (double)SampleRate;
                double env = EnvelopeAd(t, note.Dur, note.Atk, note.Curve);
                mix[idx] += Math.Sin(2.0 * Math.PI * note.Freq * t) * env * note.Amp;
            }
        }
        return mix;
    }

    static double EnvelopeAd(double t, double dur, double atk, double curve)
    {
        if (t < 0 || t >= dur) return 0;
        if (t < atk) return t / atk;
        double rem = (dur - t) / Math.Max(dur - atk, 1e-6);
        return rem > 0 ? Math.Pow(rem, curve) : 0;
    }

    static byte[] EncodePcm16MonoWav(double[] samples, double gain)
    {
        double peak = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            double a = Math.Abs(samples[i]);
            if (a > peak) peak = a;
        }
        double scale = peak > 1e-9 ? (32767.0 * gain) / peak : 0;
        int dataBytes = samples.Length * 2;
        byte[] wav = new byte[44 + dataBytes];
        using var ms = new MemoryStream(wav);
        using var bw = new BinaryWriter(ms);
        bw.Write("RIFF"u8);
        bw.Write(36 + dataBytes);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16); // PCM chunk size
        bw.Write((short)1); // PCM format
        bw.Write((short)1); // Mono
        bw.Write(SampleRate);
        bw.Write(SampleRate * 2); // ByteRate
        bw.Write((short)2); // BlockAlign
        bw.Write((short)16); // BitsPerSample
        bw.Write("data"u8);
        bw.Write(dataBytes);
        for (int i = 0; i < samples.Length; i++)
        {
            double v = Math.Clamp(samples[i] * scale, -32767.0, 32767.0);
            bw.Write((short)Math.Round(v));
        }
        return wav;
    }

    static IntPtr GetOrCreateBuffer(TrainerSoundKind kind)
    {
        lock (Gate)
        {
            ref IntPtr slot = ref applyBuffer;
            if (kind == TrainerSoundKind.LockOn) slot = ref lockOnBuffer;
            else if (kind == TrainerSoundKind.LockOff) slot = ref lockOffBuffer;
            if (slot != IntPtr.Zero) return slot;
            byte[] wav = BuildWavBytes(kind);
            IntPtr mem = Marshal.AllocHGlobal(wav.Length);
            Marshal.Copy(wav, 0, mem, wav.Length);
            slot = mem;
            return slot;
        }
    }

    static void EnsurePreferenceLoaded()
    {
        if (initialized) return;
        lock (Gate) EnsurePreferenceLoadedLocked();
    }

    static void EnsurePreferenceLoadedLocked()
    {
        if (initialized) return;
        initialized = true;
        if (OfflineSmokeSuppressed) { enabled = false; return; }
        try
        {
            string path = PreferencePath();
            if (File.Exists(path))
            {
                string raw = File.ReadAllText(path).Trim();
                if (raw.Equals("0", StringComparison.Ordinal) || raw.Equals("false", StringComparison.OrdinalIgnoreCase))
                    enabled = false;
            }
        }
        catch { }
    }

    static void SavePreference(bool value)
    {
        try
        {
            string path = PreferencePath();
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, value ? "1" : "0");
        }
        catch { }
    }

    static string PreferencePath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CheatL", "sound-enabled.txt");

    static bool DetectOfflineSmokeArgs()
    {
        try
        {
            foreach (string arg in Environment.GetCommandLineArgs())
            {
                if (arg.Contains("offline-smoke", StringComparison.OrdinalIgnoreCase)
                    || arg.Equals("--offline-only", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch { }
        return false;
    }

    [DllImport("winmm.dll", EntryPoint = "PlaySoundW", CharSet = CharSet.Unicode)]
    static extern bool PlaySoundW(IntPtr pszSound, IntPtr hmod, uint fdwSound);
}
