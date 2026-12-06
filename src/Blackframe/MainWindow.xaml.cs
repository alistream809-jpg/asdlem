using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using NAudio.CoreAudioApi;
using WF = System.Windows.Forms;

namespace Blackframe
{
    public class HistoryItem : INotifyPropertyChanged
    {
        public string Path { get; }
        public string Name { get; }
        public string Info { get; }
        ImageSource thumb;
        public ImageSource Thumb { get => thumb; set { thumb = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumb))); } }
        public event PropertyChangedEventHandler PropertyChanged;

        public HistoryItem(FileInfo f)
        {
            Path = f.FullName; Name = f.Name;
            Info = $"{f.Length / 1048576.0:0.0} MB · {f.LastWriteTime:dd MMM HH:mm}";
        }

        string ThumbFile()
        {
            var key = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(Path + new FileInfo(Path).Length)))[..16];
            return System.IO.Path.Combine(Paths.Thumbs, key + ".jpg");
        }

        public async Task LoadThumbAsync()
        {
            try
            {
                var tf = ThumbFile();
                if (!File.Exists(tf))
                {
                    await Task.Run(() =>
                    {
                        foreach (var ss in new[] { "1", "0" })
                        {
                            var psi = new ProcessStartInfo(Paths.Ffmpeg) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
                            foreach (var a in new[] { "-y", "-hide_banner", "-loglevel", "error", "-ss", ss, "-i", Path, "-frames:v", "1", "-vf", "scale=384:-2", tf })
                                psi.ArgumentList.Add(a);
                            using var p = Process.Start(psi);
                            p.StandardError.ReadToEnd(); p.WaitForExit(15000);
                            if (File.Exists(tf)) break;
                        }
                    });
                }
                if (File.Exists(tf))
                {
                    var bi = new BitmapImage();
                    bi.BeginInit(); bi.CacheOption = BitmapCacheOption.OnLoad; bi.UriSource = new Uri(tf); bi.EndInit(); bi.Freeze();
                    Thumb = bi;
                }
            }
            catch { }
        }
    }

    public partial class MainWindow : Window
    {
        AppSettings S;
        readonly Recorder R = new();
        readonly ObservableCollection<HistoryItem> history = new();
        DispatcherTimer tick;
        IntPtr hwnd;
        HwndSource src;
        IntPtr kbHook = IntPtr.Zero, msHook = IntPtr.Zero;
        readonly Native.HookProc kbProc, msProc;
        readonly HashSet<int> down = new();
        List<DeviceItem> micDevs = new(), sysDevs = new();
        List<WinInfo> wins = new();
        bool affinityOk, busy;
        int diskTick = 0;
        string lastWarn = "";

        public MainWindow()
        {
            InitializeComponent();
            S = AppSettings.Load();
            SettingsGrid.DataContext = S;
            HistoryList.ItemsSource = history;
            kbProc = KbHook; msProc = MsHook;
            Loaded += OnLoaded;
            Closing += OnClosing;
            R.Faulted += msg => Dispatcher.InvokeAsync(async () => { Msg("Recording stopped unexpectedly. " + msg); await DoStop(); });
        }

        async void OnLoaded(object sender, RoutedEventArgs e)
        {
            hwnd = new WindowInteropHelper(this).Handle;
            src = HwndSource.FromHwnd(hwnd);
            src.AddHook(WndProc);
            // Our own window is never part of the captured picture
            affinityOk = Native.SetWindowDisplayAffinity(hwnd, 0x11);

            LoadDevices(); LoadScreens(); RefreshWindows();
            CodecCombo_Refresh();
            OutDirText.Text = S.OutputDir;
            HkStartBox.Text = S.HkStart.ToString(); HkStopBox.Text = S.HkStop.ToString();
            HkPauseBox.Text = S.HkPause.ToString(); HkResumeBox.Text = S.HkResume.ToString();
            RegisterHotkeys();
            NavRecord.IsChecked = true;
            (S.SourceMode == "Window" ? TabWindow : S.SourceMode == "Region" ? TabRegion : TabScreen).IsChecked = true;
            UpdateRegionLabel();

            tick = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
            tick.Tick += Tick; tick.Start();

            if (!Paths.HasFfmpeg()) Msg("ffmpeg.exe was not found next to BLACKFRAME.exe. Reinstall or place ffmpeg.exe in the app folder.");
            await LoadHistory();
            await Encoders.ProbeAsync();
            CodecCombo_Refresh();
            await Recover();
        }

        void OnClosing(object sender, CancelEventArgs e)
        {
            if (R.State == RecState.Recording || R.State == RecState.Paused || R.State == RecState.Finalizing)
            {
                if (MessageBox.Show("A recording is in progress. Stop and save it before closing?", "BLACKFRAME",
                        MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.No) { e.Cancel = true; return; }
                try { UnhookAll(); R.StopAsync().Wait(60000); } catch { }
            }
            S.Save();
            UnhookAll();
            for (int i = 1; i <= 4; i++) Native.UnregisterHotKey(hwnd, i);
        }

        // ------------------------------------------------------------ chrome
        void TitleBar_Down(object s, MouseButtonEventArgs e) { if (e.ClickCount == 1) DragMove(); }
        void Min_Click(object s, RoutedEventArgs e) => WindowState = WindowState.Minimized;
        void Close_Click(object s, RoutedEventArgs e) => Close();
        void Msg(string t) { MessageText.Text = t; }

        void Nav_Checked(object s, RoutedEventArgs e)
        {
            if (PageRecord == null || PageSettings == null) return;
            var show = s == NavSettings ? (UIElement)PageSettings : PageRecord;
            PageRecord.Visibility = show == PageRecord ? Visibility.Visible : Visibility.Collapsed;
            PageSettings.Visibility = show == PageSettings ? Visibility.Visible : Visibility.Collapsed;
            show.Opacity = 0;
            show.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(240)));
            if (show == PageRecord) S.Save();
        }

        // ------------------------------------------------------------ devices / sources
        void LoadDevices()
        {
            micDevs = new() { new DeviceItem("", "System default microphone") };
            sysDevs = new() { new DeviceItem("", "System default output") };
            try
            {
                using var en = new MMDeviceEnumerator();
                foreach (var d in en.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active)) micDevs.Add(new DeviceItem(d.ID, d.FriendlyName));
                foreach (var d in en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)) sysDevs.Add(new DeviceItem(d.ID, d.FriendlyName));
            }
            catch { }
            if (!micDevs.Any(d => d.Id == S.MicDeviceId)) S.MicDeviceId = "";
            if (!sysDevs.Any(d => d.Id == S.SysDeviceId)) S.SysDeviceId = "";
            MicCombo.ItemsSource = micDevs; SysCombo.ItemsSource = sysDevs;
            MicCombo.SelectedValue = S.MicDeviceId; SysCombo.SelectedValue = S.SysDeviceId;
        }

        void LoadScreens()
        {
            var l = new List<string>();
            var all = WF.Screen.AllScreens;
            for (int i = 0; i < all.Length; i++)
                l.Add($"Display {i + 1} — {all[i].Bounds.Width}×{all[i].Bounds.Height}{(all[i].Primary ? " (primary)" : "")}");
            if (all.Length > 1) l.Add("All displays (combined)");
            ScreenCombo.ItemsSource = l;
            ScreenCombo.SelectedIndex = Math.Clamp(S.MonitorIndex, 0, l.Count - 1);
        }

        void ScreenCombo_Changed(object s, SelectionChangedEventArgs e) { if (S != null && ScreenCombo.SelectedIndex >= 0) S.MonitorIndex = ScreenCombo.SelectedIndex; }

        void RefreshWindows()
        {
            var prev = (WindowCombo.SelectedItem as WinInfo)?.Title;
            wins = Native.ListWindows(hwnd);
            WindowCombo.ItemsSource = wins;
            WindowCombo.SelectedItem = wins.FirstOrDefault(w => w.Title == prev) ?? wins.FirstOrDefault();
        }
        void RefreshWin_Click(object s, RoutedEventArgs e) => RefreshWindows();

        void Source_Changed(object s, RoutedEventArgs e)
        {
            if (S == null || ScreenCombo == null) return;
            S.SourceMode = (string)((RadioButton)s).Tag;
            ScreenCombo.Visibility = S.SourceMode == "Screen" ? Visibility.Visible : Visibility.Collapsed;
            WindowPanel.Visibility = S.SourceMode == "Window" ? Visibility.Visible : Visibility.Collapsed;
            RegionPanel.Visibility = S.SourceMode == "Region" ? Visibility.Visible : Visibility.Collapsed;
            if (S.SourceMode == "Window") RefreshWindows();
        }

        void UpdateRegionLabel()
        {
            RegionLabel.Text = S.RegionW > 0 ? $"{S.RegionW}×{S.RegionH} on Display {S.RegionMonitor + 1}" : "No area selected yet";
        }

        void Region_Click(object s, RoutedEventArgs e)
        {
            var all = WF.Screen.AllScreens;
            var scr = WF.Screen.FromHandle(hwnd);
            var win = new RegionSelector(scr);
            WindowState = WindowState.Minimized;
            win.ShowDialog();
            WindowState = WindowState.Normal; Activate();
            if (win.Ok)
            {
                S.RegionMonitor = Array.FindIndex(all, a => a.DeviceName == scr.DeviceName);
                if (S.RegionMonitor < 0) S.RegionMonitor = 0;
                S.RegionX = win.RX; S.RegionY = win.RY; S.RegionW = win.RW; S.RegionH = win.RH;
                UpdateRegionLabel();
            }
        }

        CaptureTarget BuildTarget()
        {
            var all = WF.Screen.AllScreens;
            if (S.SourceMode == "Screen")
            {
                if (S.MonitorIndex >= all.Length)
                {
                    var v = WF.SystemInformation.VirtualScreen;
                    return new CaptureTarget { Monitor = -1, X = v.X, Y = v.Y, W = v.Width & ~1, H = v.Height & ~1, Label = "All displays" };
                }
                var sc = all[S.MonitorIndex];
                return new CaptureTarget { Monitor = S.MonitorIndex, W = sc.Bounds.Width & ~1, H = sc.Bounds.Height & ~1, Label = $"Display {S.MonitorIndex + 1}" };
            }
            if (S.SourceMode == "Region")
            {
                if (S.RegionW <= 0 || S.RegionMonitor >= all.Length) { Msg("Select a region first."); return null; }
                return new CaptureTarget { Monitor = S.RegionMonitor, HasRect = true, X = S.RegionX, Y = S.RegionY, W = S.RegionW, H = S.RegionH, Label = $"Region {S.RegionW}×{S.RegionH}" };
            }
            var w = WindowCombo.SelectedItem as WinInfo;
            if (w == null || !Native.GetRect(w.Handle, out var r)) { Msg("Choose a window first (and make sure it is open)."); return null; }
            var rc = new System.Drawing.Rectangle(r.L, r.T, r.R - r.L, r.B - r.T);
            var scr = WF.Screen.FromRectangle(rc);
            int mi = Array.FindIndex(all, a => a.DeviceName == scr.DeviceName); if (mi < 0) mi = 0;
            int x = Math.Max(0, rc.X - scr.Bounds.X), y = Math.Max(0, rc.Y - scr.Bounds.Y);
            int ww = Math.Min(rc.Width, scr.Bounds.Width - x) & ~1, hh = Math.Min(rc.Height, scr.Bounds.Height - y) & ~1;
            if (ww < 64 || hh < 64) { Msg("The window is too small or off-screen."); return null; }
            return new CaptureTarget { Monitor = mi, HasRect = true, X = x & ~1, Y = y & ~1, W = ww, H = hh, Label = w.Title };
        }

        // ------------------------------------------------------------ encoders
        void CodecCombo_Refresh()
        {
            var cur = S.Encoder;
            var list = Encoders.Available(S.Codec);
            EncoderCombo.ItemsSource = list;
            EncoderCombo.SelectedItem = list.Contains(cur) ? cur : "Auto";
        }
        void Codec_Changed(object s, SelectionChangedEventArgs e) { if (S != null && IsLoaded) CodecCombo_Refresh(); }

        // ------------------------------------------------------------ record control
        void Start_Click(object s, RoutedEventArgs e) => _ = DoStart();
        void Stop_Click(object s, RoutedEventArgs e) => _ = DoStop();
        void Pause_Click(object s, RoutedEventArgs e) => _ = DoPause(R.State == RecState.Recording);

        async Task DoStart()
        {
            if (busy || R.State != RecState.Idle) return;
            busy = true;
            try
            {
                if (!Paths.HasFfmpeg()) { Msg("ffmpeg.exe not found."); return; }
                var t = BuildTarget(); if (t == null) return;
                try
                {
                    Directory.CreateDirectory(S.OutputDir);
                    var free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(S.OutputDir))).AvailableFreeSpace;
                    if (free < 500L * 1024 * 1024) { Msg("Less than 500 MB free on the recording drive."); return; }
                }
                catch { }
                S.Save();
                Msg("");
                if (!affinityOk) WindowState = WindowState.Minimized;   // old Windows: cannot exclude our window, so hide it
                SetHooks();
                await R.StartAsync(S, t);
            }
            catch (Exception ex) { UnhookAll(); WindowState = WindowState.Normal; Msg("Could not start: " + ex.Message); }
            finally { busy = false; }
        }

        async Task DoPause(bool pause)
        {
            if (busy) return;
            busy = true;
            try
            {
                if (pause && R.State == RecState.Recording) await R.PauseAsync();
                else if (!pause && R.State == RecState.Paused) await R.ResumeAsync();
            }
            catch (Exception ex) { Msg(ex.Message); }
            finally { busy = false; }
        }

        async Task DoStop()
        {
            if (busy || (R.State != RecState.Recording && R.State != RecState.Paused)) return;
            busy = true; UnhookAll();
            try
            {
                Msg("Finalizing recording…");
                var p = await R.StopAsync();
                WindowState = WindowState.Normal;
                Msg("Saved: " + p);
                await LoadHistory();
            }
            catch (Exception ex) { Msg("Could not finalize: " + ex.Message + "  (data is kept and will be recovered on next start)"); }
            finally { busy = false; }
        }

        async Task Recover()
        {
            try
            {
                foreach (var d in Directory.GetDirectories(Paths.Sessions))
                {
                    var js = Path.Combine(d, "session.json");
                    if (!File.Exists(js)) { try { Directory.Delete(d, true); } catch { } continue; }
                    var ses = JsonSerializer.Deserialize<SessionInfo>(File.ReadAllText(js));
                    if (ses == null) continue;
                    Msg("Recovering an unfinished recording…");
                    try
                    {
                        var p = await Task.Run(() => Muxer.Finalize(ses));
                        try { Directory.Delete(d, true); } catch { }
                        Msg("Recovered unfinished recording: " + p);
                        await LoadHistory();
                    }
                    catch { try { Directory.Delete(d, true); } catch { } }
                }
            }
            catch { }
        }

        // ------------------------------------------------------------ UI tick
        void Tick(object s, EventArgs e)
        {
            var st = R.State;
            TimerText.Text = R.Elapsed.ToString(@"hh\:mm\:ss");
            StatusText.Text = st switch { RecState.Recording => "● RECORDING", RecState.Paused => "PAUSED", RecState.Starting => "STARTING…", RecState.Finalizing => "FINALIZING…", _ => "READY" };
            StartBtn.IsEnabled = st == RecState.Idle;
            PauseBtn.IsEnabled = st == RecState.Recording || st == RecState.Paused;
            StopBtn.IsEnabled = PauseBtn.IsEnabled;
            PauseLabel.Text = st == RecState.Paused ? "RESUME" : "PAUSE";
            PauseIcon.Text = st == RecState.Paused ? "\uE768" : "\uE769";
            bool active = st == RecState.Recording;
            FpsText.Text = active ? R.Fps.ToString("0.0") : "—";
            ResText.Text = st == RecState.Idle ? S.Resolution : R.ResolutionText;
            DropText.Text = R.Dropped.ToString();
            SrcText.Text = st == RecState.Idle ? SourceNow() : R.SourceLabel;
            MicName.Text = !S.MicOn ? "Microphone off" : (micDevs.FirstOrDefault(d => d.Id == S.MicDeviceId)?.Name ?? "Default");
            double lv = active ? R.MicLevel : 0;
            double db = Math.Clamp((20 * Math.Log10(Math.Max(lv, 1e-5)) + 60) / 60.0, 0, 1);
            MicMeter.Value = Math.Max(db, MicMeter.Value * 0.8);
            ClipText.Visibility = lv >= 0.99 ? Visibility.Visible : Visibility.Hidden;
            if (R.Warnings != lastWarn) { lastWarn = R.Warnings; if (lastWarn.Length > 0) Msg(lastWarn); }
            if (diskTick++ % 10 == 0) UpdateDisk();
        }

        string SourceNow() => S.SourceMode switch
        {
            "Window" => (WindowCombo.SelectedItem as WinInfo)?.Title ?? "No window",
            "Region" => S.RegionW > 0 ? $"Region {S.RegionW}×{S.RegionH}" : "No region",
            _ => ScreenCombo.SelectedItem as string ?? "Display"
        };

        void UpdateDisk()
        {
            try
            {
                var free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(S.OutputDir))).AvailableFreeSpace / 1073741824.0;
                DiskText.Text = $"{free:0.0} GB"; DiskText2.Text = $"{free:0.0} GB free on this drive";
            }
            catch { DiskText.Text = "—"; }
        }

        // ------------------------------------------------------------ hotkeys
        IntPtr WndProc(IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled)
        {
            if (msg == 0x0312)
            {
                int id = (int)w; handled = true;
                Dispatcher.InvokeAsync(() =>
                {
                    switch (id)
                    {
                        case 1: _ = DoStart(); break;
                        case 2: _ = DoStop(); break;
                        case 3: _ = DoPause(true); break;
                        case 4: _ = DoPause(false); break;
                    }
                });
            }
            return IntPtr.Zero;
        }

        void RegisterHotkeys()
        {
            var defs = new[] { S.HkStart, S.HkStop, S.HkPause, S.HkResume };
            var failed = new List<string>();
            for (int i = 0; i < 4; i++)
            {
                Native.UnregisterHotKey(hwnd, i + 1);
                if (!Native.RegisterHotKey(hwnd, i + 1, defs[i].Mods | 0x4000, defs[i].Vk)) failed.Add(defs[i].ToString());
            }
            if (failed.Count > 0) Msg("These hotkeys are already used by another program: " + string.Join(", ", failed));
        }

        void Hk_KeyDown(object s, KeyEventArgs e)
        {
            e.Handled = true;
            var k = e.Key == Key.System ? e.SystemKey : e.Key;
            if (k is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.None or Key.ImeProcessed) return;
            uint m = 0;
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) m |= 1;
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) m |= 2;
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) m |= 4;
            var def = new HotKeyDef(m, (uint)KeyInterop.VirtualKeyFromKey(k));
            var tb = (TextBox)s;
            switch ((string)tb.Tag)
            {
                case "Start": S.HkStart = def; break;
                case "Stop": S.HkStop = def; break;
                case "Pause": S.HkPause = def; break;
                case "Resume": S.HkResume = def; break;
            }
            tb.Text = def.ToString();
            RegisterHotkeys();
        }

        // ------------------------------------------------------------ key / mouse click hooks (for click-sound effects)
        void SetHooks()
        {
            UnhookAll();
            var mod = Native.GetModuleHandle(null);
            if (S.KeyOn) kbHook = Native.SetWindowsHookEx(13, kbProc, mod, 0);
            if (S.MouseOn) msHook = Native.SetWindowsHookEx(14, msProc, mod, 0);
            down.Clear();
        }
        void UnhookAll()
        {
            if (kbHook != IntPtr.Zero) { Native.UnhookWindowsHookEx(kbHook); kbHook = IntPtr.Zero; }
            if (msHook != IntPtr.Zero) { Native.UnhookWindowsHookEx(msHook); msHook = IntPtr.Zero; }
        }
        IntPtr KbHook(int code, IntPtr w, IntPtr l)
        {
            if (code >= 0)
            {
                int msg = (int)w, vk = Marshal.ReadInt32(l);
                if (msg == 0x100 || msg == 0x104) { if (down.Add(vk)) R.NoteKey(); }
                else if (msg == 0x101 || msg == 0x105) down.Remove(vk);
            }
            return Native.CallNextHookEx(kbHook, code, w, l);
        }
        IntPtr MsHook(int code, IntPtr w, IntPtr l)
        {
            if (code >= 0) { int msg = (int)w; if (msg == 0x201 || msg == 0x204 || msg == 0x207) R.NoteMouse(); }
            return Native.CallNextHookEx(msHook, code, w, l);
        }

        // ------------------------------------------------------------ storage / history
        void Browse_Click(object s, RoutedEventArgs e)
        {
            using var dlg = new WF.FolderBrowserDialog { SelectedPath = S.OutputDir, Description = "Choose the recording folder" };
            if (dlg.ShowDialog() == WF.DialogResult.OK)
            {
                S.OutputDir = dlg.SelectedPath; OutDirText.Text = S.OutputDir; S.Save();
                UpdateDisk(); _ = LoadHistory();
            }
        }

        void OpenFolder_Click(object s, RoutedEventArgs e)
        {
            try { Directory.CreateDirectory(S.OutputDir); Process.Start(new ProcessStartInfo("explorer.exe", $"\"{S.OutputDir}\"") { UseShellExecute = true }); } catch { }
        }

        async Task LoadHistory()
        {
            history.Clear();
            if (!Directory.Exists(S.OutputDir)) return;
            var files = new DirectoryInfo(S.OutputDir).GetFiles()
                .Where(f => f.Extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase) || f.Extension.Equals(".mkv", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => f.LastWriteTime).Take(40).ToList();
            foreach (var f in files) history.Add(new HistoryItem(f));
            foreach (var h in history.ToList()) await h.LoadThumbAsync();
        }

        static HistoryItem ItemOf(object sender) => (HistoryItem)((FrameworkElement)sender).DataContext;

        void Play_Click(object s, RoutedEventArgs e)
        {
            try { Process.Start(new ProcessStartInfo(ItemOf(s).Path) { UseShellExecute = true }); } catch (Exception ex) { Msg(ex.Message); }
        }
        void Folder_Click(object s, RoutedEventArgs e)
        {
            try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{ItemOf(s).Path}\"") { UseShellExecute = true }); } catch { }
        }
        void Delete_Click(object s, RoutedEventArgs e)
        {
            var it = ItemOf(s);
            if (MessageBox.Show($"Delete {it.Name}? This cannot be undone.", "BLACKFRAME", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            try { File.Delete(it.Path); history.Remove(it); UpdateDisk(); } catch (Exception ex) { Msg(ex.Message); }
        }
    }
}
