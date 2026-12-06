using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Blackframe
{
    /// <summary>Writes raw PCM from a WASAPI device. Silence is inserted whenever the device
    /// delivers nothing (loopback is silent when nothing plays), so the file always matches wall-clock time.</summary>
    sealed class CaptureTrack
    {
        readonly WasapiCapture cap;
        readonly FileStream fs;
        readonly Stopwatch clk;
        readonly WaveFormat fmt;
        readonly bool isFloat;
        readonly int bits;
        readonly object gate = new();
        readonly ManualResetEventSlim stopped = new(false);
        long written;
        public volatile float Level;
        public TrackInfo Info;

        public CaptureTrack(MMDevice dev, bool loopback, string path, Stopwatch clock, string kind)
        {
            clk = clock;
            cap = loopback ? new WasapiLoopbackCapture(dev) : new WasapiCapture(dev, true, 30);
            fmt = cap.WaveFormat;
            var std = fmt is WaveFormatExtensible ex ? ex.ToStandardWaveFormat() : fmt;
            isFloat = std.Encoding == WaveFormatEncoding.IeeeFloat;
            bits = std.BitsPerSample;
            string ff = isFloat ? "f32le" : bits switch { 16 => "s16le", 24 => "s24le", 32 => "s32le", _ => "s16le" };
            fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16);
            Info = new TrackInfo { Kind = kind, File = path, Fmt = ff, Rate = fmt.SampleRate, Ch = fmt.Channels };
            cap.DataAvailable += OnData;
            cap.RecordingStopped += (s, e) => stopped.Set();
        }

        public void Start() => cap.StartRecording();

        void OnData(object s, WaveInEventArgs e)
        {
            if (e.BytesRecorded <= 0) return;
            lock (gate)
            {
                long bps = fmt.AverageBytesPerSecond;
                long startExpected = (long)((clk.Elapsed.TotalSeconds - (double)e.BytesRecorded / bps) * bps);
                startExpected -= startExpected % fmt.BlockAlign;
                long gap = startExpected - written;
                if (gap > bps / 10) Silence(gap);
                fs.Write(e.Buffer, 0, e.BytesRecorded);
                written += e.BytesRecorded;
                Level = Peak(e.Buffer, e.BytesRecorded);
            }
        }

        float Peak(byte[] b, int n)
        {
            float p = 0;
            if (isFloat)
            {
                for (int i = 0; i + 3 < n; i += 4) { float v = Math.Abs(BitConverter.ToSingle(b, i)); if (v > p) p = v; }
            }
            else if (bits == 16)
            {
                for (int i = 0; i + 1 < n; i += 2) { float v = Math.Abs(BitConverter.ToInt16(b, i) / 32768f); if (v > p) p = v; }
            }
            return p;
        }

        void Silence(long bytes)
        {
            var z = new byte[65536];
            while (bytes > 0) { int k = (int)Math.Min(bytes, z.Length); fs.Write(z, 0, k); written += k; bytes -= k; }
        }

        public void Stop()
        {
            try { cap.StopRecording(); stopped.Wait(1500); } catch { }
            lock (gate)
            {
                try
                {
                    long bps = fmt.AverageBytesPerSecond;
                    long target = (long)(clk.Elapsed.TotalSeconds * bps);
                    target -= target % fmt.BlockAlign;
                    if (target > written) Silence(target - written);
                    fs.Flush(); fs.Dispose();
                }
                catch { }
            }
            try { cap.Dispose(); } catch { }
        }
    }

    sealed class AudioSeg
    {
        public readonly Stopwatch Clock = Stopwatch.StartNew();
        public readonly long StartTs = Stopwatch.GetTimestamp();
        public CaptureTrack Mic, Sys;
        readonly MMDeviceEnumerator en = new();

        MMDevice Pick(string id, DataFlow flow)
        {
            if (!string.IsNullOrEmpty(id)) { try { return en.GetDevice(id); } catch { } }
            return en.GetDefaultAudioEndpoint(flow, Role.Console);
        }

        public AudioSeg(AppSettings c, string prefix, SegmentInfo seg, Recorder r)
        {
            if (c.MicOn)
            {
                try
                {
                    Mic = new CaptureTrack(Pick(c.MicDeviceId, DataFlow.Capture), false, prefix + "_mic.raw", Clock, "mic");
                    seg.Tracks.Add(Mic.Info);
                    Mic.Start();
                }
                catch (Exception e) { r.Warn("Microphone unavailable: " + e.Message); try { Mic?.Stop(); } catch { } Mic = null; }
            }
            if (c.SysOn)
            {
                try
                {
                    Sys = new CaptureTrack(Pick(c.SysDeviceId, DataFlow.Render), true, prefix + "_sys.raw", Clock, "sys");
                    seg.Tracks.Add(Sys.Info);
                    Sys.Start();
                }
                catch (Exception e) { r.Warn("System audio unavailable: " + e.Message); try { Sys?.Stop(); } catch { } Sys = null; }
            }
        }

        public void Stop() { Mic?.Stop(); Sys?.Stop(); }
    }
}
