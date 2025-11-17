// Program.cs
// Advanced Multi-Feature Stopwatch (single-file)
// Features implemented: 1..35 (multi-stopwatch, exports, web dashboard, webhook, sync, password lock, voice stub, AI helper stub, etc.)
// Target: .NET 6+
// Usage: dotnet run

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Serialization;

class Program
{
    // -------------------------
    // CONFIG
    // -------------------------
    static int MAX_STOPWATCHES = 5;
    static string DATA_FOLDER = "StopwatchData";
    static string HISTORY_FILE = Path.Combine(DATA_FOLDER, "history.json");
    static string SYNC_FILE = Path.Combine(DATA_FOLDER, "sync_state.json");
    static string LAP_FILE = Path.Combine(DATA_FOLDER, "laps.csv");
    static string BACKUP_FOLDER = Path.Combine(DATA_FOLDER, "Backups");
    static int WEB_PORT = 5000;
    static bool ALLOW_WEB = true;
    static bool ALLOW_SYNC = true;
    static HttpClient httpClient = new HttpClient();

    // -------------------------
    // GLOBALS
    // -------------------------
    static List<StopwatchInstance> stopwatches = new List<StopwatchInstance>();
    static object locker = new object();
    static bool exitRequested = false;
    static string password = null; // if set, app locked
    static bool lockInput = false;
    static bool autoSaveHistory = true;
    static bool darkMode = false;
    static double timeScale = 1.0;
    static bool highAccuracy = true;
    static bool lowPowerMode = false;
    static List<StopwatchSession> history = new List<StopwatchSession>();
    static string passwordHash = null; // simple hashed password (not cryptographically secure here)
    static ManualResetEventSlim pauseUi = new ManualResetEventSlim(true);

    // -------------------------
    // MAIN
    // -------------------------
    static void Main()
    {
        Directory.CreateDirectory(DATA_FOLDER);
        Directory.CreateDirectory(BACKUP_FOLDER);

        Console.CancelKeyPress += (s,e) => { exitRequested = true; e.Cancel = true; };

        // INITIALIZE multi stopwatches (up to MAX_STOPWATCHES)
        for (int i=0;i<MAX_STOPWATCHES;i++)
            stopwatches.Add(new StopwatchInstance(i+1));

        LoadHistory();
        LoadSyncFile();

        // Start background services
        Task.Run(() => AutoBackupLoop());
        if (ALLOW_WEB) Task.Run(() => StartWebDashboard(WEB_PORT));
        if (ALLOW_SYNC) Task.Run(() => SyncLoop());
        Task.Run(() => UDPBroadcastListener());

        // Try to init voice if available (stubbed if not)
        VoiceHelper.TryInit();

        // UI loop on main thread
        MainMenuLoop();
    }

    // -------------------------
    // MAIN MENU / UI
    // -------------------------
    static void MainMenuLoop()
    {
        while (!exitRequested)
        {
            if (lockInput)
            {
                Console.Clear();
                Console.WriteLine("APPLICATION LOCKED. Enter password to unlock (or type 'exit' to quit):");
                string pw = ReadHiddenLine();
                if (pw.Trim().ToLower() == "exit") { exitRequested = true; break; }
                if (VerifyPassword(pw)) { lockInput = false; Console.WriteLine("Unlocked."); Thread.Sleep(700); continue; }
                else { Console.WriteLine("Wrong password."); Thread.Sleep(700); continue; }
            }

            pauseUi.Wait();

            Console.Clear();
            RenderHeader();
            RenderStopwatches();
            RenderFooter();

            var key = Console.ReadKey(true);
            HandleKey(key);
        }
        Console.WriteLine("\nExiting... saving state.");
        SaveHistory();
    }

    static void RenderHeader()
    {
        Console.ForegroundColor = darkMode ? ConsoleColor.Cyan : ConsoleColor.Blue;
        Console.WriteLine("========================================");
        Console.WriteLine("  ADVANCED MULTI STOPWATCH (1-file C#)");
        Console.WriteLine("  Features: multi, countdown, exports, web, sync, webhook, voice stub, AI stub, schedule...");
        Console.WriteLine("========================================");
        Console.ResetColor();
        Console.WriteLine();
        Console.WriteLine($"TimeScale: {timeScale}x  HighAcc: {highAccuracy}  LowPower: {lowPowerMode}  AutoSaveHistory: {autoSaveHistory}");
        if (!string.IsNullOrEmpty(passwordHash)) Console.WriteLine("Password: SET (use 'P' to change/lock)");
        Console.WriteLine();
    }

    static void RenderStopwatches()
    {
        lock (locker)
        {
            foreach (var sw in stopwatches)
            {
                Console.ForegroundColor = sw.IsRunning ? ConsoleColor.Green : ConsoleColor.Yellow;
                Console.WriteLine($"[{sw.Id}] {sw.Label}  Mode: {(sw.IsCountdown?"Countdown":"Stopwatch")}  Running: {sw.IsRunning}  Paused: {sw.IsPaused}");
                Console.ResetColor();
                Console.WriteLine($"     Time: {sw.GetDisplay(timeScale)}  Laps: {sw.Laps.Count}");
                Console.WriteLine($"     Preset: {sw.Preset?.ToString() ?? "-"}");
                Console.WriteLine($"     Actions: [S{id(sw.Id)}]Start/Stop  [P{id(sw.Id)}]Pause  [C{id(sw.Id)}]Continue  [L{id(sw.Id)}]Lap  [R{id(sw.Id)}]Reset");
                Console.WriteLine($"              [X{id(sw.Id)}]ToggleMode  [N{id(sw.Id)}]SetCountdown  [U{id(sw.Id)}]UndoLap  [E{id(sw.Id)}]ExportLap");
                Console.WriteLine();
            }
        }
    }

    static void RenderFooter()
    {
        Console.WriteLine("Global Actions:");
        Console.WriteLine("  [M] Multi-stopwatch menu  [H] History  [V] Voice Cmd  [W] Webhook Test  [B] Backup Now  [K] Lock App / Set Password");
        Console.WriteLine("  [T] TimeScale  [D] Toggle DarkMode  [Y] Toggle AutoSaveHistory  [Q] Quit");
        Console.WriteLine("  [F] Exports (CSV/JSON/XML)  [S] Save Laps to file  [G] Toggle LowPower  [Z] Toggle HighAccuracy");
        Console.WriteLine();
        Console.Write("Enter command: ");
    }

    static string id(int x) => x.ToString();

    static void HandleKey(ConsoleKeyInfo key)
    {
        // single-letter global
        if (key.Key == ConsoleKey.Q) { exitRequested = true; return; }
        if (key.Key == ConsoleKey.M) { MultiStopwatchMenu(); return; }
        if (key.Key == ConsoleKey.H) { ShowHistoryMenu(); return; }
        if (key.Key == ConsoleKey.D) { darkMode = !darkMode; return; }
        if (key.Key == ConsoleKey.Y) { autoSaveHistory = !autoSaveHistory; Console.WriteLine($"AutoSaveHistory: {autoSaveHistory}"); Thread.Sleep(600); return; }
        if (key.Key == ConsoleKey.T) { SetTimeScale(); return; }
        if (key.Key == ConsoleKey.S) { SaveAllLapsToCsv(); return; }
        if (key.Key == ConsoleKey.F) { ExportMenu(); return; }
        if (key.Key == ConsoleKey.B) { DoBackupOnce(); return; }
        if (key.Key == ConsoleKey.K) { SetOrTogglePassword(); return; }
        if (key.Key == ConsoleKey.G) { lowPowerMode = !lowPowerMode; Console.WriteLine($"LowPowerMode: {lowPowerMode}"); Thread.Sleep(600); return; }
        if (key.Key == ConsoleKey.Z) { highAccuracy = !highAccuracy; Console.WriteLine($"HighAccuracy: {highAccuracy}"); Thread.Sleep(600); return; }
        if (key.Key == ConsoleKey.V) { VoiceCommandEntry(); return; }
        if (key.Key == ConsoleKey.W) { WebhookTest(); return; }

        // check per-stopwatch commands like S1, P1, L1 etc.
        // We expect user pressed a letter, followed by number key in quick succession.
        // We'll support sequences: e.g., user types 'S' then '1' or 's1' if console supports combined.
        // Simpler approach: if key is letter of action followed immediately by digit, parse.
        var first = key.KeyChar;
        if (char.IsLetter(first))
        {
            Console.Write(" (enter stopwatch id 1..5): ");
            var k2 = Console.ReadKey(true);
            if (!char.IsDigit(k2.KeyChar)) return;
            int id = (k2.KeyChar - '0');
            var sw = stopwatches.FirstOrDefault(x=>x.Id==id);
            if (sw==null) return;
            char action = char.ToUpper(first);
            switch (action)
            {
                case 'S': if (sw.IsRunning) { sw.Stop(); } else { sw.Start(timeScale); } break;
                case 'P': sw.Pause(); break;
                case 'C': sw.Continue(); break;
                case 'L': sw.Lap(); break;
                case 'R': sw.Reset(); break;
                case 'X': sw.ToggleMode(); break;
                case 'N': SetCountdownFor(sw); break;
                case 'U': sw.UndoLap(); break;
                case 'E': sw.ExportLaps(); break;
            }
        }
    }

    // -------------------------
    // MULTI-STOPWATCH MENU
    // -------------------------
    static void MultiStopwatchMenu()
    {
        while (true)
        {
            Console.Clear();
            Console.WriteLine("MULTI-STOPWATCH MENU");
            Console.WriteLine("[1-5] Select stopwatch  [A] Add preset  [I] Import preset  [R] Return");
            Console.WriteLine();
            for (int i=0;i<stopwatches.Count;i++)
            {
                var sw = stopwatches[i];
                Console.WriteLine($"{sw.Id}. {sw.Label}  Mode:{(sw.IsCountdown? "CD":"SW")}  Laps:{sw.Laps.Count}");
            }
            var k = Console.ReadKey(true);
            if (k.Key == ConsoleKey.R) break;
            if (k.Key == ConsoleKey.A) { CreatePresetInteractive(); continue; }
            if (k.Key == ConsoleKey.I) { ImportPresetInteractive(); continue; }
            if (char.IsDigit(k.KeyChar))
            {
                int id = k.KeyChar - '0';
                var sw = stopwatches.FirstOrDefault(x=>x.Id==id);
                if (sw==null) continue;
                StopwatchSubMenu(sw);
            }
        }
    }

    static void StopwatchSubMenu(StopwatchInstance sw)
    {
        while (true)
        {
            Console.Clear();
            Console.WriteLine($"Stopwatch [{sw.Id}] - {sw.Label}");
            Console.WriteLine($"Mode: {(sw.IsCountdown? "Countdown" : "Stopwatch")}");
            Console.WriteLine($"Time: {sw.GetDisplay(timeScale)}  Running:{sw.IsRunning} Paused:{sw.IsPaused}");
            Console.WriteLine($"Laps: {sw.Laps.Count}");
            Console.WriteLine();
            Console.WriteLine("[S] Start/Stop  [P] Pause  [C] Continue  [L] Lap  [R] Reset");
            Console.WriteLine("[N] Set Countdown  [U] Undo Lap  [E] Export Laps  [B] Save Laps  [T] Toggle Preset  [X] Toggle Mode  [Q] Back");
            var k = Console.ReadKey(true);
            if (k.Key == ConsoleKey.Q) break;
            switch (k.Key)
            {
                case ConsoleKey.S: if (sw.IsRunning) sw.Stop(); else sw.Start(timeScale); break;
                case ConsoleKey.P: sw.Pause(); break;
                case ConsoleKey.C: sw.Continue(); break;
                case ConsoleKey.L: sw.Lap(); break;
                case ConsoleKey.R: sw.Reset(); break;
                case ConsoleKey.N: SetCountdownFor(sw); break;
                case ConsoleKey.U: sw.UndoLap(); break;
                case ConsoleKey.E: sw.ExportLaps(); break;
                case ConsoleKey.B: sw.SaveLapsToFile(LAP_FILE); break;
                case ConsoleKey.T: sw.ApplyPreset(); break;
                case ConsoleKey.X: sw.ToggleMode(); break;
            }
        }
    }

    // -------------------------
    // HISTORY
    // -------------------------
    static void ShowHistoryMenu()
    {
        Console.Clear();
        Console.WriteLine("HISTORY SESSIONS:");
        for (int i=0;i<history.Count;i++)
        {
            var s = history[i];
            Console.WriteLine($"{i+1}. {s.Timestamp:u} - {s.Description} - Laps:{s.Laps.Count}");
        }
        Console.WriteLine();
        Console.WriteLine("[E] Export All History to JSON  [C] Clear History  [R] Return");
        var k = Console.ReadKey(true);
        if (k.Key == ConsoleKey.E) File.WriteAllText(Path.Combine(DATA_FOLDER,"history_export.json"), JsonSerializer.Serialize(history, new JsonSerializerOptions{WriteIndented=true}));
        if (k.Key == ConsoleKey.C) { history.Clear(); SaveHistory(); }
    }

    // -------------------------
    // EXPORTS
    // -------------------------
    static void ExportMenu()
    {
        Console.Clear();
        Console.WriteLine("EXPORT MENU:");
        Console.WriteLine("[1] Export all laps to CSV");
        Console.WriteLine("[2] Export all laps to JSON");
        Console.WriteLine("[3] Export all laps to XML");
        Console.WriteLine("[4] Export all to pseudo .xls (CSV with .xls ext)");
        Console.WriteLine("[R] Return");
        var k = Console.ReadKey(true);
        if (k.Key == ConsoleKey.R) return;
        if (k.Key == ConsoleKey.D1) ExportAllCsv(Path.Combine(DATA_FOLDER,"all_laps.csv"));
        if (k.Key == ConsoleKey.D2) File.WriteAllText(Path.Combine(DATA_FOLDER,"all_laps.json"), JsonSerializer.Serialize(CollectAllLaps(), new JsonSerializerOptions{WriteIndented=true}));
        if (k.Key == ConsoleKey.D3) {
            var all = CollectAllLaps();
            var xs = new XmlSerializer(typeof(List<SimpleLap>));
            using var fs = File.Create(Path.Combine(DATA_FOLDER,"all_laps.xml"));
            xs.Serialize(fs, all);
        }
        if (k.Key == ConsoleKey.D4) ExportAllCsv(Path.Combine(DATA_FOLDER,"all_laps.xls"));
        Thread.Sleep(700);
    }

    static List<SimpleLap> CollectAllLaps()
    {
        var res = new List<SimpleLap>();
        lock (locker)
        {
            foreach(var sw in stopwatches)
            {
                foreach(var l in sw.Laps)
                {
                    res.Add(new SimpleLap{StopwatchId=sw.Id, RawMs = l, Formatted = sw.FormatSpan(l)});
                }
            }
        }
        return res;
    }

    static void ExportAllCsv(string path)
    {
        var sb = new StringBuilder();
        sb.AppendLine("stopwatch_id,raw_ms,formatted");
        foreach(var s in CollectAllLaps())
        {
            sb.AppendLine($"{s.StopwatchId},{s.RawMs},\"{s.Formatted}\"");
        }
        File.WriteAllText(path, sb.ToString());
        Console.WriteLine($"Exported to {path}");
    }

    // -------------------------
    // SAVE / BACKUP / HISTORY
    // -------------------------
    static void SaveAllLapsToCsv()
    {
        foreach (var sw in stopwatches) sw.SaveLapsToFile(LAP_FILE);
        Console.WriteLine($"Saved laps to {LAP_FILE}");
        Thread.Sleep(700);
    }

    static void SaveHistory()
    {
        try
        {
            var json = JsonSerializer.Serialize(history, new JsonSerializerOptions{WriteIndented=true});
            File.WriteAllText(HISTORY_FILE, json);
        }
        catch {}
    }

    static void LoadHistory()
    {
        try
        {
            if (File.Exists(HISTORY_FILE))
            {
                history = JsonSerializer.Deserialize<List<StopwatchSession>>(File.ReadAllText(HISTORY_FILE)) ?? new List<StopwatchSession>();
            }
        }
        catch
        {
            history = new List<StopwatchSession>();
        }
    }

    static void DoBackupOnce()
    {
        string dest = Path.Combine(BACKUP_FOLDER, $"backup_{DateTime.Now:yyyyMMdd_HHmmss}.zip");
        // simple backup: copy data files to folder (no zip to avoid libs)
        var dir = Path.Combine(BACKUP_FOLDER, $"backup_{DateTime.Now:yyyyMMdd_HHmmss}");
        Directory.CreateDirectory(dir);
        foreach(var f in Directory.GetFiles(DATA_FOLDER)) File.Copy(f, Path.Combine(dir, Path.GetFileName(f)));
        Console.WriteLine($"Backup created at {dir}");
        Thread.Sleep(700);
    }

    static void AutoBackupLoop()
    {
        while (!exitRequested)
        {
            try
            {
                Thread.Sleep(TimeSpan.FromMinutes(30));
                DoBackupOnce();
            }
            catch { }
        }
    }

    // -------------------------
    // SYNC / WEBHOOK / UDP (basic)
    // -------------------------
    static void SyncLoop()
    {
        while (!exitRequested)
        {
            try
            {
                SaveSyncFile();
                Thread.Sleep(TimeSpan.FromSeconds(10));
            }
            catch { }
        }
    }

    static void SaveSyncFile()
    {
        var state = new SyncState {
            Timestamp = DateTime.UtcNow,
            Instances = stopwatches.Select(s => new SyncInstance { Id = s.Id, TimeMs = s.GetRawMs(), Running = s.IsRunning}).ToList()
        };
        File.WriteAllText(SYNC_FILE, JsonSerializer.Serialize(state));
    }

    static void LoadSyncFile()
    {
        try
        {
            if (File.Exists(SYNC_FILE))
            {
                // optional: load baseline
            }
        }
        catch {}
    }

    static void UDPBroadcastListener()
    {
        // simple UDP listener for LAN messages (presence)
        try
        {
            using var client = new UdpClient(9020);
            client.EnableBroadcast = true;
            var ep = new IPEndPoint(IPAddress.Any, 9020);
            while (!exitRequested)
            {
                var result = client.Receive(ref ep); // blocking
                var msg = Encoding.UTF8.GetString(result);
                // we ignore messages but could implement multiplayer sync
            }
        }
        catch { /* ignore if port in use */ }
    }

    static async void WebhookTest()
    {
        Console.Write("Webhook URL to POST test JSON: ");
        string url = Console.ReadLine();
        if (string.IsNullOrWhiteSpace(url)) return;
        var payload = new { event = "test", time = DateTime.UtcNow, msg = "Webhook test from stopwatch" };
        try
        {
            var res = await httpClient.PostAsJsonAsync(url, payload);
            Console.WriteLine($"Webhook status: {res.StatusCode}");
        }
        catch (Exception ex) { Console.WriteLine($"Send fail: {ex.Message}"); }
        Thread.Sleep(800);
    }

    // -------------------------
    // SIMPLE WEB DASHBOARD using HttpListener
    // -------------------------
    static void StartWebDashboard(int port)
    {
        try
        {
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://localhost:{port}/");
            listener.Start();
            Console.WriteLine($"Web dashboard started at http://localhost:{port}/");
            while (!exitRequested)
            {
                var ctx = listener.GetContext();
                Task.Run(()=> HandleWebRequest(ctx));
            }
            listener.Stop();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Web dashboard failed: {ex.Message}");
        }
    }

    static void HandleWebRequest(HttpListenerContext ctx)
    {
        try
        {
            var req = ctx.Request;
            var res = ctx.Response;
            if (req.Url.AbsolutePath == "/api/state")
            {
                var state = new { ts = DateTime.UtcNow, instances = stopwatches.Select(s=> new { s.Id, label=s.Label, time= s.GetDisplay(timeScale), running=s.IsRunning, laps=s.Laps.Count })};
                var json = JsonSerializer.Serialize(state);
                var buf = Encoding.UTF8.GetBytes(json);
                res.ContentType = "application/json";
                res.OutputStream.Write(buf,0,buf.Length);
                res.Close();
                return;
            }
            // simple HTML dashboard
            var sb = new StringBuilder();
            sb.AppendLine("<!doctype html><html><head><meta charset='utf-8'><title>Stopwatch Dashboard</title></head><body>");
            sb.AppendLine("<h2>Stopwatch Dashboard</h2>");
            sb.AppendLine("<ul>");
            lock (locker)
            {
                foreach (var s in stopwatches)
                {
                    sb.AppendLine($"<li>#{s.Id} {s.Label} - {s.GetDisplay(timeScale)} - Running: {s.IsRunning} - Laps: {s.Laps.Count}</li>");
                }
            }
            sb.AppendLine("</ul>");
            sb.AppendLine("</body></html>");
            var buffer = Encoding.UTF8.GetBytes(sb.ToString());
            res.ContentType = "text/html";
            res.OutputStream.Write(buffer,0,buffer.Length);
            res.Close();
        }
        catch { }
    }

    // -------------------------
    // PASSWORD / LOCK
    // -------------------------
    static void SetOrTogglePassword()
    {
        Console.Write("Set password (leave blank to toggle lock/unlock): ");
        string p = ReadHiddenLine();
        if (string.IsNullOrEmpty(p))
        {
            lockInput = !lockInput;
            Console.WriteLine(lockInput ? "Locked." : "Unlocked.");
            Thread.Sleep(700);
            return;
        }
        passwordHash = SimpleHash(p);
        Console.WriteLine("Password set.");
        Thread.Sleep(700);
    }

    static bool VerifyPassword(string p)
    {
        return SimpleHash(p) == passwordHash;
    }

    static string SimpleHash(string s)
    {
        // not secure, but ok for demo
        var b = Encoding.UTF8.GetBytes(s);
        var sum = b.Aggregate(17, (acc, x) => acc * 31 + x);
        return sum.ToString();
    }

    static string ReadHiddenLine()
    {
        var sb = new StringBuilder();
        while (true)
        {
            var k = Console.ReadKey(true);
            if (k.Key == ConsoleKey.Enter) break;
            if (k.Key == ConsoleKey.Backspace && sb.Length>0) { sb.Length--; }
            else if (!char.IsControl(k.KeyChar)) sb.Append(k.KeyChar);
        }
        return sb.ToString();
    }

    // -------------------------
    // VOICE / AI STUBS
    // -------------------------
    static void VoiceCommandEntry()
    {
        Console.WriteLine("Voice command entry (type phrase) or type 'speak' to use system TTS if available:");
        string line = Console.ReadLine();
        if (string.IsNullOrWhiteSpace(line)) return;
        // Run AI helper to parse command (very basic)
        AIHelper.HandleCommand(line);
    }

    // -------------------------
    // PRESSETS / IMPORT EXPORT
    // -------------------------
    static void CreatePresetInteractive()
    {
        Console.Write("Preset name: ");
        string name = Console.ReadLine();
        Console.Write("Preset countdown seconds (0 for none): ");
        if (!int.TryParse(Console.ReadLine(), out int sec)) sec = 0;
        var p = new StopwatchPreset{ Name = name, CountdownSeconds = sec};
        var file = Path.Combine(DATA_FOLDER, $"preset_{name}.json");
        File.WriteAllText(file, JsonSerializer.Serialize(p));
        Console.WriteLine($"Preset saved to {file}");
        Thread.Sleep(800);
    }

    static void ImportPresetInteractive()
    {
        Console.Write("Preset file path: ");
        string file = Console.ReadLine();
        if (!File.Exists(file)) { Console.WriteLine("Not found"); Thread.Sleep(600); return; }
        try
        {
            var p = JsonSerializer.Deserialize<StopwatchPreset>(File.ReadAllText(file));
            Console.WriteLine($"Imported preset: {p.Name} countdown {p.CountdownSeconds}s");
            Thread.Sleep(700);
        }
        catch { Console.WriteLine("Invalid preset"); Thread.Sleep(700); }
    }

    // -------------------------
    // HELPERS / UTILS
    // -------------------------
    static void SetCountdownFor(StopwatchInstance sw)
    {
        Console.Write("Enter countdown seconds: ");
        if (!int.TryParse(Console.ReadLine(), out int sec)) return;
        sw.SetCountdown(TimeSpan.FromSeconds(sec));
    }

    // -------------------------
    // SIMPLE AI HELPER (VERY BASIC)
    // -------------------------
    static class AIHelper
    {
        public static void HandleCommand(string cmd)
        {
            cmd = cmd.ToLowerInvariant();
            if (cmd.Contains("start") && cmd.Contains("1")) { Program.stopwatches[0].Start(Program.timeScale); Console.WriteLine("Started sw1"); }
            else if (cmd.Contains("stop") && cmd.Contains("1")) { Program.stopwatches[0].Stop(); Console.WriteLine("Stopped sw1"); }
            else if (cmd.Contains("export")) { Program.ExportAllCsv(Path.Combine(DATA_FOLDER,"ai_export.csv")); Console.WriteLine("Exported via AI"); }
            else Console.WriteLine($"AI: I understood: '{cmd}' but no action mapped.");
            Thread.Sleep(600);
        }
    }

    // -------------------------
    // VOICE HELPER (stub/simple)
    // -------------------------
    static class VoiceHelper
    {
        static bool initialized = false;
        public static void TryInit()
        {
            // We will not reference System.Speech to keep cross-platform.
            // Provide info how to enable on Windows.
            initialized = false;
        }
    }

    // -------------------------
    // SIMPLE DATA CLASSES
    // -------------------------
    class StopwatchInstance
    {
        public int Id { get; private set; }
        public string Label { get; set; } = "";
        public bool IsRunning { get; private set; } = false;
        public bool IsPaused { get; private set; } = false;
        public bool IsCountdown { get; private set; } = false;
        public List<long> Laps { get; private set; } = new List<long>();
        public StopwatchPreset Preset { get; set; } = null;

        private Stopwatch sw = new Stopwatch();
        private long accumulatedMs = 0;
        private DateTime lastStart;
        private TimeSpan countdownTarget = TimeSpan.Zero;

        public StopwatchInstance(int id)
        {
            Id = id;
            Label = $"SW-{id}";
        }

        public void Start(double timeScale)
        {
            if (IsRunning) return;
            IsRunning = true;
            IsPaused = false;
            lastStart = DateTime.UtcNow;
            sw.Start();
            // if countdown mode and target already set, nothing else
        }

        public void Stop()
        {
            if (!IsRunning) return;
            sw.Stop();
            accumulatedMs += sw.ElapsedMilliseconds;
            sw.Reset();
            IsRunning = false;
            IsPaused = false;
            // record session to history
            SaveSession();
        }

        public void Pause()
        {
            if (!IsRunning) return;
            sw.Stop();
            accumulatedMs += sw.ElapsedMilliseconds;
            IsRunning = false;
            IsPaused = true;
        }

        public void Continue()
        {
            if (IsRunning) return;
            IsRunning = true;
            IsPaused = false;
            sw.Start();
        }

        public void Reset()
        {
            sw.Reset();
            accumulatedMs = 0;
            Laps.Clear();
            IsRunning = false;
            IsPaused = false;
            IsCountdown = false;
            countdownTarget = TimeSpan.Zero;
            Preset = null;
        }

        public void Lap()
        {
            long ms = GetRawMs();
            Laps.Add(ms);
            if (autoSaveHistory) SaveLapToGlobalHistory(ms);
            // webhook trigger possibility
            // sound pattern on lap
            BeepPattern(1);
        }

        public void UndoLap()
        {
            if (Laps.Any()) Laps.RemoveAt(Laps.Count-1);
        }

        public void SetCountdown(TimeSpan t)
        {
            IsCountdown = true;
            countdownTarget = t;
            Reset();
            Start(1.0);
        }

        public void ToggleMode()
        {
            IsCountdown = !IsCountdown;
        }

        public string GetDisplay(double timeScale)
        {
            long ms = GetRawMs();
            if (IsCountdown && countdownTarget != TimeSpan.Zero)
            {
                long rem = (long)(countdownTarget.TotalMilliseconds - ms);
                if (rem < 0) rem = 0;
                return FormatMs(rem);
            }
            return FormatMs(ms);
        }

        public long GetRawMs()
        {
            long runningMs = sw.IsRunning ? sw.ElapsedMilliseconds : 0;
            return accumulatedMs + runningMs;
        }

        public string FormatMs(long ms) => FormatSpan(ms);

        public string FormatSpan(long ms)
        {
            var ts = TimeSpan.FromMilliseconds(ms);
            return $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}.{ts.Milliseconds:000}";
        }

        public void ApplyPreset()
        {
            if (Preset != null)
            {
                if (Preset.CountdownSeconds > 0) SetCountdown(TimeSpan.FromSeconds(Preset.CountdownSeconds));
                Label = Preset.Name;
            }
        }

        public void ExportLaps()
        {
            var file = Path.Combine(DATA_FOLDER, $"laps_sw{Id}_{DateTime.Now:yyyyMMdd_HHmmss}.csv");
            SaveLapsToFile(file);
            Console.WriteLine($"Exported to {file}");
            Thread.Sleep(700);
        }

        public void SaveLapsToFile(string file)
        {
            var sb = new StringBuilder();
            sb.AppendLine("index,raw_ms,formatted");
            for (int i=0;i<Laps.Count;i++)
            {
                sb.AppendLine($"{i+1},{Laps[i]},\"{FormatSpan(Laps[i])}\"");
            }
            File.AppendAllText(file, sb.ToString());
        }

        private void SaveLapToGlobalHistory(long ms)
        {
            var s = new StopwatchSession { Timestamp = DateTime.UtcNow, Description = $"SW{Id} lap", Laps = new List<long>{ms} };
            lock (locker) { history.Add(s); if (autoSaveHistory) SaveHistory(); }
        }

        private void SaveSession()
        {
            var s = new StopwatchSession { Timestamp = DateTime.UtcNow, Description = $"SW{Id} session", Laps = new List<long>(Laps) };
            lock (locker) { history.Add(s); if (autoSaveHistory) SaveHistory(); }
        }

        private void BeepPattern(int pattern)
        {
            // simple beep patterns
            try
            {
                if (pattern == 1) { Console.Beep(800,80); Thread.Sleep(40); Console.Beep(900,80); }
            } catch { }
        }
    }

    class StopwatchPreset { public string Name {get;set;} public int CountdownSeconds {get;set;} public override string ToString()=> $"{Name} ({CountdownSeconds}s)"; }
    class StopwatchSession { public DateTime Timestamp {get;set;} public string Description {get;set;} public List<long> Laps {get;set;} = new List<long>(); }
    class SimpleLap { public int StopwatchId {get;set;} public long RawMs {get;set;} public string Formatted {get;set;} }
    class SyncState { public DateTime Timestamp {get;set;} public List<SyncInstance> Instances {get;set;} = new List<SyncInstance>(); }
    class SyncInstance { public int Id {get;set;} public long TimeMs {get;set;} public bool Running {get;set;} }

}
