using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Input;

namespace Blackframe
{
    public static class Paths
    {
        public static readonly string Data = Directory.CreateDirectory(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BLACKFRAME")).FullName;
        public static string Sessions => Directory.CreateDirectory(Path.Combine(Data, "sessions")).FullName;
        public static string Thumbs => Directory.CreateDirectory(Path.Combine(Data, "thumbs")).FullName;
        public static string SettingsFile => Path.Combine(Data, "settings.json");
        static string Bundled => Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? "", "ffmpeg.exe");
        public static string Ffmpeg => File.Exists(Bundled) ? Bundled : "ffmpeg";
        public static bool HasFfmpeg()
        {
            if (File.Exists(Bundled)) return true;
            try
            {
                var psi = new ProcessStartInfo("ffmpeg", "-version") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
                using var p = Process.Start(psi);
                p.StandardOutput.ReadToEnd(); p.WaitForExit();
                return p.ExitCode == 0;
            }
            catch { return false; }
        }
    }

    public class HotKeyDef
    {
        public uint Mods { get; set; }   // 1 Alt, 2 Ctrl, 4 Shift
        public uint Vk { get; set; }
        public HotKeyDef() { }
        public HotKeyDef(uint m, uint v) { Mods = m; Vk = v; }
        public override string ToString()
        {
            string s = "";
            if ((Mods & 2) != 0) s += "Ctrl+";
            if ((Mods & 1) != 0) s += "Alt+";
            if ((Mods & 4) != 0) s += "Shift+";
            return s + KeyInterop.KeyFromVirtualKey((int)Vk);
        }
    }

    public record DeviceItem(string Id, string Name);

    public class AppSettings
    {
        // Storage
        public string OutputDir { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "BLACKFRAME");
        // Source
        public string SourceMode { get; set; } = "Screen";
        public int MonitorIndex { get; set; } = 0;
        public int RegionMonitor { get; set; } = 0;
        public int RegionX { get; set; }
        public int RegionY { get; set; }
        public int RegionW { get; set; }
        public int RegionH { get; set; }
        // Video
        public string Resolution { get; set; } = "1080p";
        public int Fps { get; set; } = 60;
        public string Container { get; set; } = "MP4";
        public string Codec { get; set; } = "H.264";
        string _enc = "Auto";
        public string Encoder { get => _enc; set { if (!string.IsNullOrEmpty(value)) _enc = value; } }
        public double VideoBitrateMbps { get; set; } = 16;
        public bool DrawCursor { get; set; } = true;
        // Audio
        public bool MicOn { get; set; } = true;
        public string MicDeviceId { get; set; } = "";
        public double MicGainDb { get; set; } = 0;
        public double MicVolume { get; set; } = 100;
        public bool AutoGain { get; set; } = true;
        public bool NoiseSuppression { get; set; } = true;
        public bool NoiseReduction { get; set; } = false;
        public bool SysOn { get; set; } = false;
        public string SysDeviceId { get; set; } = "";
        public double SysVolume { get; set; } = 80;
        public bool KeyOn { get; set; } = true;
        public double KeyVolume { get; set; } = 60;
        public bool MouseOn { get; set; } = true;
        public double MouseVolume { get; set; } = 60;
        public int AudioKbps { get; set; } = 256;
        public double SyncOffsetMs { get; set; } = 0;
        // Hotkeys
        public HotKeyDef HkStart { get; set; } = new HotKeyDef(6, 0x78);
        public HotKeyDef HkStop { get; set; } = new HotKeyDef(6, 0x79);
        public HotKeyDef HkPause { get; set; } = new HotKeyDef(6, 0x7A);
        public HotKeyDef HkResume { get; set; } = new HotKeyDef(6, 0x7B);

        static readonly JsonSerializerOptions Opt = new() { WriteIndented = true };
        public static AppSettings Load()
        {
            try { return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(Paths.SettingsFile)) ?? new AppSettings(); }
            catch { return new AppSettings(); }
        }
        public void Save() { try { File.WriteAllText(Paths.SettingsFile, JsonSerializer.Serialize(this, Opt)); } catch { } }
        public AppSettings Clone() => JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(this));
    }

    public static class Encoders
    {
        public static readonly string[] Choices = { "Auto", "NVIDIA NVENC", "AMD AMF", "Intel Quick Sync", "CPU (x264/x265)" };
        static readonly Dictionary<string, bool> ok = new();
        public static bool Ready { get; private set; }

        public static async Task ProbeAsync()
        {
            var names = new[] { "h264_nvenc", "hevc_nvenc", "h264_amf", "hevc_amf", "h264_qsv", "hevc_qsv" };
            var res = await Task.WhenAll(names.Select(n => Task.Run(() => Test(n))));
            lock (ok) { for (int i = 0; i < names.Length; i++) ok[names[i]] = res[i]; }
            Ready = true;
        }

        static bool Test(string enc)
        {
            try
            {
                var psi = new ProcessStartInfo(Paths.Ffmpeg) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
                foreach (var a in new[] { "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=c=black:s=1280x720:r=30",
                                          "-frames:v", "10", "-pix_fmt", "nv12", "-c:v", enc, "-f", "null", "-" })
                    psi.ArgumentList.Add(a);
                using var p = Process.Start(psi);
                p.StandardError.ReadToEnd();
                if (!p.WaitForExit(20000)) { try { p.Kill(true); } catch { } return false; }
                return p.ExitCode == 0;
            }
            catch { return false; }
        }

        public static bool Has(string name) { lock (ok) return ok.TryGetValue(name, out var v) && v; }

        public static List<string> Available(string codec)
        {
            string s = codec.Contains("265") ? "hevc_" : "h264_";
            var l = new List<string> { "Auto" };
            if (Has(s + "nvenc")) l.Add("NVIDIA NVENC");
            if (Has(s + "amf")) l.Add("AMD AMF");
            if (Has(s + "qsv")) l.Add("Intel Quick Sync");
            l.Add("CPU (x264/x265)");
            return l;
        }

        /// <summary>Returns the ffmpeg encoder name for the codec + user choice.</summary>
        public static string Resolve(string codec, string choice)
        {
            bool h265 = codec.Contains("265");
            string s = h265 ? "hevc_" : "h264_";
            string pick = choice switch
            {
                "NVIDIA NVENC" => "nvenc",
                "AMD AMF" => "amf",
                "Intel Quick Sync" => "qsv",
                "CPU (x264/x265)" => "cpu",
                _ => "auto"
            };
            if (pick == "auto")
            {
                pick = "cpu";
                foreach (var k in new[] { "nvenc", "amf", "qsv" })
                    if (Has(s + k)) { pick = k; break; }
            }
            else if (pick != "cpu" && Ready && !Has(s + pick))
                throw new Exception($"{choice} is not available on this PC for {codec}. Choose Auto or another encoder.");
            return pick == "cpu" ? (h265 ? "libx265" : "libx264") : s + pick;
        }
    }

    public class WinInfo
    {
        public IntPtr Handle { get; set; }
        public string Title { get; set; }
    }
}
