using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Blackframe
{
    public enum RecState { Idle, Starting, Recording, Paused, Finalizing }

    public class CaptureTarget
    {
        public int Monitor;            // DXGI output index, -1 = whole virtual desktop
        public bool HasRect;
        public int X, Y, W, H;         // crop (monitor-relative) or full size
        public string Label = "";
    }

    public class TrackInfo { public string Kind { get; set; } public string File { get; set; } public string Fmt { get; set; } public int Rate { get; set; } public int Ch { get; set; } }
    public class SegmentInfo
    {
        public string Video { get; set; }
        public double AudioLead { get; set; }
        public List<TrackInfo> Tracks { get; set; } = new();
        public List<double> KeyTimes { get; set; } = new();
        public List<double> MouseTimes { get; set; } = new();
    }
    public class SessionInfo
    {
        public string Dir { get; set; }
        public string FinalPath { get; set; }
        public AppSettings Cfg { get; set; }
        public List<SegmentInfo> Segments { get; set; } = new();
        public void Save()
        {
            try { File.WriteAllText(Path.Combine(Dir, "session.json"), JsonSerializer.Serialize(this)); } catch { }
        }
    }

    public sealed class Recorder
    {
        public RecState State { get; private set; } = RecState.Idle;
        public double Fps;
        public long Dropped => dropBase + dropCur;
        public string ResolutionText = "";
        public string EncoderName = "";
        public string SourceLabel = "";
        public string Warnings = "";
        public float MicLevel => audio?.Mic != null ? audio.Mic.Level * micGain : 0f;
        public event Action<string> Faulted;

        AppSettings cfg; CaptureTarget tgt; SessionInfo ses; SegmentInfo seg;
        Process ff; volatile AudioSeg audio;
        Stopwatch segWatch = new(); TimeSpan done = TimeSpan.Zero;
        volatile bool stopping, capturing;
        long dropBase, dropCur; double videoT0; float micGain = 1f;
        int outW, outH;
        readonly StringBuilder errLog = new();
        readonly object clickLock = new();
        readonly List<long> keyTs = new(), mouseTs = new();

        public TimeSpan Elapsed => done + (State == RecState.Recording ? segWatch.Elapsed : TimeSpan.Zero);
        public void Warn(string w) { Warnings += (Warnings.Length > 0 ? "\n" : "") + w; }
        public void NoteKey() { if (capturing) lock (clickLock) keyTs.Add(Stopwatch.GetTimestamp()); }
        public void NoteMouse() { if (capturing) lock (clickLock) mouseTs.Add(Stopwatch.GetTimestamp()); }
        string Tail() { lock (errLog) { var s = errLog.ToString().Trim(); return s.Length > 600 ? s.Substring(s.Length - 600) : s; } }

        // ---------------------------------------------------------------- start / pause / resume / stop
        public Task StartAsync(AppSettings c, CaptureTarget t) => Task.Run(async () =>
        {
            if (State != RecState.Idle) return;
            State = RecState.Starting;
            Warnings = ""; done = TimeSpan.Zero; dropBase = 0; dropCur = 0; Fps = 0;
            try
            {
                cfg = c.Clone(); tgt = t; SourceLabel = t.Label;
                int targetH = cfg.Resolution switch { "720p" => 720, "1440p" => 1440, _ => 1080 };
                outH = Math.Min(targetH, t.H) & ~1;
                outW = (int)Math.Round(t.W * (double)outH / t.H / 2.0) * 2;
                ResolutionText = $"{outW}×{outH}";
                EncoderName = Encoders.Resolve(cfg.Codec, cfg.Encoder);
                micGain = (float)(Math.Pow(10, cfg.MicGainDb / 20.0) * cfg.MicVolume / 100.0);

                Directory.CreateDirectory(cfg.OutputDir);
                var dir = Directory.CreateDirectory(Path.Combine(Paths.Sessions, DateTime.Now.ToString("yyyyMMdd_HHmmss"))).FullName;
                string ext = cfg.Container == "MKV" ? ".mkv" : ".mp4";
                var final = Path.Combine(cfg.OutputDir, $"BLACKFRAME_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}{ext}");
                ses = new SessionInfo { Dir = dir, FinalPath = final, Cfg = cfg };
                try { await BeginSegment(); }
                catch { try { Directory.Delete(dir, true); } catch { } throw; }
            }
            catch { State = RecState.Idle; throw; }
        });

        public Task PauseAsync() => Task.Run(async () =>
        {
            if (State != RecState.Recording) return;
            await EndSegment();
            State = RecState.Paused;
        });

        public Task ResumeAsync() => Task.Run(async () =>
        {
            if (State != RecState.Paused) return;
            State = RecState.Starting;
            try { await BeginSegment(); }
            catch { State = RecState.Paused; throw; }
        });

        public Task<string> StopAsync() => Task.Run(async () =>
        {
            if (State != RecState.Recording && State != RecState.Paused) return "";
            bool wasRec = State == RecState.Recording;
            State = RecState.Finalizing;
            try
            {
                if (wasRec) await EndSegment();
                ses.Save();
                var path = Muxer.Finalize(ses);
                try { Directory.Delete(ses.Dir, true); } catch { }
                return path;
            }
            finally { State = RecState.Idle; Fps = 0; }
        });

        // ---------------------------------------------------------------- segments
        async Task BeginSegment()
        {
            int idx = ses.Segments.Count;
            seg = new SegmentInfo { Video = Path.Combine(ses.Dir, $"seg{idx}.mkv") };
            ses.Segments.Add(seg);
            lock (clickLock) { keyTs.Clear(); mouseTs.Clear(); }
            lock (errLog) errLog.Clear();
            stopping = false; ff = null; dropCur = 0;

            var a = new AudioSeg(cfg, Path.Combine(ses.Dir, $"seg{idx}"), seg, this);
            audio = a; capturing = true;
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            bool got = false;
            try
            {
                var psi = new ProcessStartInfo(Paths.Ffmpeg)
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
                };
                foreach (var x in VideoArgs(seg.Video)) psi.ArgumentList.Add(x);
                var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
                p.OutputDataReceived += (s, e) =>
                {
                    var l = e.Data; if (l == null) return;
                    int i = l.IndexOf('='); if (i < 0) return;
                    var k = l.Substring(0, i); var v = l.Substring(i + 1);
                    if (k == "frame" && !got && long.TryParse(v, out var f) && f >= 1)
                    {
                        got = true;
                        videoT0 = a.Clock.Elapsed.TotalSeconds;
                        segWatch = Stopwatch.StartNew();
                        tcs.TrySetResult(true);
                    }
                    else if (k == "fps" && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var fp)) Fps = fp;
                    else if (k == "drop_frames" && long.TryParse(v, out var d)) dropCur = d;
                };
                p.ErrorDataReceived += (s, e) => { if (e.Data != null) lock (errLog) errLog.AppendLine(e.Data); };
                p.Exited += (s, e) =>
                {
                    if (!stopping && State == RecState.Recording) Faulted?.Invoke(Tail());
                    tcs.TrySetResult(false);
                };
                p.Start(); ff = p;
                p.BeginOutputReadLine(); p.BeginErrorReadLine();
                try { p.PriorityClass = ProcessPriorityClass.AboveNormal; } catch { }
                var first = await Task.WhenAny(tcs.Task, Task.Delay(12000));
                if (first != tcs.Task || !tcs.Task.Result) throw new Exception("FFmpeg could not start capturing. " + Tail());
            }
            catch
            {
                capturing = false; stopping = true;
                try { ff?.Kill(true); } catch { }
                a.Stop(); ses.Segments.Remove(seg); audio = null;
                throw;
            }
            seg.AudioLead = videoT0 + cfg.SyncOffsetMs / 1000.0;
            ses.Save();
            State = RecState.Recording;
        }

        async Task EndSegment()
        {
            capturing = false; stopping = true;
            done += segWatch.Elapsed; segWatch.Stop();
            await Task.Run(() =>
            {
                try { ff.StandardInput.WriteLine("q"); ff.StandardInput.Flush(); } catch { }
                try { if (!ff.WaitForExit(20000)) ff.Kill(true); } catch { }
            });
            var a = audio;
            await Task.Run(() => a?.Stop());
            lock (clickLock)
            {
                double F = Stopwatch.Frequency;
                seg.KeyTimes = keyTs.Select(t => (t - a.StartTs) / F).Where(x => x >= 0).ToList();
                seg.MouseTimes = mouseTs.Select(t => (t - a.StartTs) / F).Where(x => x >= 0).ToList();
            }
            ses.Save();
            dropBase += dropCur; dropCur = 0; Fps = 0;
        }

        // ---------------------------------------------------------------- ffmpeg command line
        List<string> VideoArgs(string outFile)
        {
            var a = new List<string> { "-hide_banner", "-loglevel", "warning", "-nostats", "-progress", "pipe:1", "-stats_period", "0.05" };
            string vf = $"scale=-2:{outH}:flags=fast_bilinear:out_color_matrix=bt709:out_range=tv,format=nv12";
            string fps = cfg.Fps.ToString();
            string cur = cfg.DrawCursor ? "1" : "0";
            if (tgt.Monitor >= 0)
            {
                string src = $"ddagrab=output_idx={tgt.Monitor}:framerate={fps}:draw_mouse={cur}";
                if (tgt.HasRect) src += $":video_size={tgt.W}x{tgt.H}:offset_x={tgt.X}:offset_y={tgt.Y}";
                a.AddRange(new[] { "-f", "lavfi", "-i", $"{src},hwdownload,format=bgra,{vf}" });
            }
            else
            {
                a.AddRange(new[] { "-f", "gdigrab", "-rtbufsize", "256M", "-framerate", fps, "-draw_mouse", cur,
                                   "-offset_x", tgt.X.ToString(), "-offset_y", tgt.Y.ToString(),
                                   "-video_size", $"{tgt.W}x{tgt.H}", "-i", "desktop", "-vf", vf });
            }
            a.AddRange(new[] { "-fps_mode", "cfr", "-r", fps, "-an" });
            a.AddRange(EncoderArgs());
            a.AddRange(new[] { "-colorspace", "bt709", "-color_primaries", "bt709", "-color_trc", "bt709", "-color_range", "tv",
                               "-g", (cfg.Fps * 2).ToString(), "-f", "matroska", "-y", outFile });
            return a;
        }

        IEnumerable<string> EncoderArgs()
        {
            string b = cfg.VideoBitrateMbps.ToString("0.#", CultureInfo.InvariantCulture);
            string mx = (cfg.VideoBitrateMbps * 1.5).ToString("0.#", CultureInfo.InvariantCulture);
            string bs = (cfg.VideoBitrateMbps * 2).ToString("0.#", CultureInfo.InvariantCulture);
            string e = EncoderName;
            var l = new List<string> { "-c:v", e, "-b:v", b + "M", "-maxrate", mx + "M", "-bufsize", bs + "M" };
            bool h265 = e.Contains("hevc") || e.Contains("265");
            if (e.EndsWith("_nvenc")) l.AddRange(new[] { "-preset", "p4", "-tune", "hq", "-rc", "vbr", "-profile:v", h265 ? "main" : "high" });
            else if (e.EndsWith("_amf")) l.AddRange(new[] { "-quality", "balanced", "-rc", "vbr_peak" });
            else if (e.EndsWith("_qsv")) l.AddRange(new[] { "-preset", "veryfast" });
            else if (e == "libx264") l.AddRange(new[] { "-preset", "veryfast", "-profile:v", "high" });
            else l.AddRange(new[] { "-preset", "ultrafast", "-x265-params", "log-level=error" });
            return l;
        }
    }

    // ==================================================================== final mux (video + audio mix)
    public static class Muxer
    {
        static string F(double d) => d.ToString("0.###", CultureInfo.InvariantCulture);

        public static string Finalize(SessionInfo s)
        {
            var segs = s.Segments.Where(x => File.Exists(x.Video) && new FileInfo(x.Video).Length > 4096).ToList();
            if (segs.Count == 0) throw new Exception("No video data was recorded.");
            Directory.CreateDirectory(Path.GetDirectoryName(s.FinalPath));
            var c = s.Cfg;
            if (segs.Count == 1) { Mux(segs[0], s.FinalPath, c, true, s.Dir, 0); return s.FinalPath; }

            var parts = new List<string>();
            for (int i = 0; i < segs.Count; i++)
            {
                var p = Path.Combine(s.Dir, $"mux{i}.mkv");
                Mux(segs[i], p, c, false, s.Dir, i);
                parts.Add(p);
            }
            var list = Path.Combine(s.Dir, "list.txt");
            File.WriteAllLines(list, parts.Select(p => "file '" + p.Replace("\\", "/").Replace("'", "'\\''") + "'"));
            var a = new List<string> { "-y", "-hide_banner", "-loglevel", "error", "-f", "concat", "-safe", "0", "-i", list, "-c", "copy" };
            AddContainerFlags(a, c, true);
            a.Add(s.FinalPath);
            Run(a);
            return s.FinalPath;
        }

        static void AddContainerFlags(List<string> a, AppSettings c, bool final)
        {
            if (final && c.Container == "MP4")
            {
                if (c.Codec.Contains("265")) a.AddRange(new[] { "-tag:v", "hvc1" });
                a.AddRange(new[] { "-movflags", "+faststart" });
            }
        }

        static void Mux(SegmentInfo seg, string outPath, AppSettings c, bool final, string dir, int idx)
        {
            var a = new List<string> { "-y", "-hide_banner", "-loglevel", "error", "-i", seg.Video };
            var fc = new List<string>(); var labs = new List<string>(); int n = 1;
            const string St = "aresample=48000,aformat=sample_fmts=fltp:channel_layouts=stereo";

            void Raw(string file, string fmt, int rate, int ch)
            {
                double lead = seg.AudioLead;
                if (lead >= 0) { a.Add("-ss"); a.Add(F(lead)); } else { a.Add("-itsoffset"); a.Add(F(-lead)); }
                a.AddRange(new[] { "-f", fmt, "-ar", rate.ToString(), "-ac", ch.ToString(), "-i", file });
            }

            foreach (var t in seg.Tracks)
            {
                if (!File.Exists(t.File) || new FileInfo(t.File).Length < 4000) continue;
                string pre = t.Ch == 1 ? "pan=stereo|c0=c0|c1=c0," : "";
                Raw(t.File, t.Fmt, t.Rate, t.Ch);
                if (t.Kind == "mic")
                {
                    string ch = pre + St;
                    if (c.NoiseSuppression) ch += ",highpass=f=70,afftdn=nf=-40:nr=14:tn=1";
                    if (c.NoiseReduction) ch += ",agate=threshold=0.012:ratio=3:attack=5:release=300";
                    ch += $",volume={F(c.MicGainDb)}dB";
                    if (c.AutoGain) ch += ",dynaudnorm=f=250:g=11:p=0.9:m=8";
                    ch += $",volume={F(c.MicVolume / 100.0)}";
                    fc.Add($"[{n}:a]{ch}[a{n}]");
                }
                else fc.Add($"[{n}:a]{pre}{St},volume={F(c.SysVolume / 100.0)}[a{n}]");
                labs.Add($"[a{n}]"); n++;
            }
            if (c.KeyOn && seg.KeyTimes.Count > 0)
            {
                var f = Path.Combine(dir, $"k{idx}.raw"); GenClicks(f, seg.KeyTimes, false);
                Raw(f, "s16le", 48000, 1);
                fc.Add($"[{n}:a]pan=stereo|c0=c0|c1=c0,{St},volume={F(c.KeyVolume / 100.0)}[a{n}]"); labs.Add($"[a{n}]"); n++;
            }
            if (c.MouseOn && seg.MouseTimes.Count > 0)
            {
                var f = Path.Combine(dir, $"m{idx}.raw"); GenClicks(f, seg.MouseTimes, true);
                Raw(f, "s16le", 48000, 1);
                fc.Add($"[{n}:a]pan=stereo|c0=c0|c1=c0,{St},volume={F(c.MouseVolume / 100.0)}[a{n}]"); labs.Add($"[a{n}]"); n++;
            }

            if (labs.Count > 0)
            {
                fc.Add(labs.Count == 1 ? $"{labs[0]}anull[mx]"
                                       : $"{string.Join("", labs)}amix=inputs={labs.Count}:normalize=0:duration=longest[mx]");
                fc.Add("[mx]alimiter=limit=0.95:level=0,aresample=async=1:first_pts=0[aout]");
                a.AddRange(new[] { "-filter_complex", string.Join(";", fc), "-map", "0:v:0", "-map", "[aout]",
                                   "-c:v", "copy", "-c:a", "aac", "-b:a", c.AudioKbps + "k", "-ar", "48000", "-shortest" });
            }
            else a.AddRange(new[] { "-map", "0:v:0", "-c:v", "copy", "-an" });
            AddContainerFlags(a, c, final);
            a.Add(outPath);
            Run(a);
        }

        static void Run(List<string> args)
        {
            var psi = new ProcessStartInfo(Paths.Ffmpeg) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            foreach (var x in args) psi.ArgumentList.Add(x);
            using var p = Process.Start(psi);
            string err = p.StandardError.ReadToEnd();
            p.WaitForExit();
            if (p.ExitCode != 0) throw new Exception("FFmpeg: " + (err.Length > 500 ? err.Substring(err.Length - 500) : err));
        }

        // Generated click effects (streamed to disk, so long sessions use no memory)
        static void GenClicks(string path, List<double> times, bool mouse)
        {
            using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
            var zero = new byte[96000]; var r = new Random(7); long pos = 0;
            foreach (var t in times.OrderBy(x => x))
            {
                long tg = Math.Max(pos, (long)(t * 48000));
                long gap = (tg - pos) * 2;
                while (gap > 0) { int k = (int)Math.Min(gap, zero.Length); fs.Write(zero, 0, k); gap -= k; }
                var click = Click(r, mouse);
                fs.Write(click, 0, click.Length);
                pos = tg + click.Length / 2;
            }
        }

        static byte[] Click(Random r, bool mouse)
        {
            int n = mouse ? 1400 : 1100;
            var s = new short[n];
            double f = mouse ? 850 + r.Next(-60, 60) : 1700 + r.Next(0, 900);
            double th = mouse ? 150 : 200 + r.Next(0, 60);
            for (int i = 0; i < n; i++)
            {
                double t = i / 48000.0;
                double env = Math.Exp(-t / (mouse ? 0.0045 : 0.0028));
                double thock = Math.Exp(-t / 0.010) * Math.Sin(2 * Math.PI * th * t) * (mouse ? 0.55 : 0.45);
                double noise = (r.NextDouble() * 2 - 1) * Math.Exp(-t / 0.0012) * 0.6;
                double v = (Math.Sin(2 * Math.PI * f * t) * 0.45 * env + noise + thock) * 0.8;
                s[i] = (short)(Math.Clamp(v, -1, 1) * 30000);
            }
            var b = new byte[n * 2];
            Buffer.BlockCopy(s, 0, b, 0, b.Length);
            return b;
        }
    }
}
