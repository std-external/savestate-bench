using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Celeste;
using Celeste.Mod;
using Microsoft.Xna.Framework;
using Monocle;

namespace Celeste.Mod.SaveStateBench;

internal static class BenchLog {
    internal static void Log(string message) {
        Console.WriteLine("[SaveStateBench] " + message);
    }
}

public class SaveStateBenchModule : EverestModule {
    public static SaveStateBenchModule Instance { get; private set; }

    public override Type SettingsType => typeof(SaveStateBenchSettings);
    public static SaveStateBenchSettings Settings => (SaveStateBenchSettings) Instance._Settings;

    public SaveStateBenchModule() {
        Instance = this;
    }

    public override void Load() {
        On.Celeste.OuiMainMenu.ctor += OnOuiMainMenuCtor;
        On.Celeste.Level.Begin += OnLevelBegin;
        On.Monocle.Engine.Update += OnEngineUpdate;
        BenchLog.Log("module loaded");
    }

    public override void Unload() {
        BenchLog.Log("module unloaded");
    }

    private static void OnOuiMainMenuCtor(On.Celeste.OuiMainMenu.orig_ctor orig, OuiMainMenu self) {
        orig(self);
        BenchEnv.Load();
        if (!BenchEnv.Enabled || BenchEnv.Started) return;
        self.Add(new BenchStarter());
    }

    private static void OnLevelBegin(On.Celeste.Level.orig_Begin orig, Level self) {
        orig(self);
        if (!BenchEnv.Enabled) return;
        BenchDriver.OnLevelBegin(self);
    }

    private static void OnEngineUpdate(On.Monocle.Engine.orig_Update orig, Engine self, GameTime gameTime) {
        orig(self, gameTime);
        if (!BenchEnv.Enabled) return;
        try {
            BenchDriver.Tick();
        } catch (Exception e) {
            BenchLog.Log("driver exception: " + e);
            BenchDriver.Abort("exception: " + e.GetType().Name + ": " + e.Message);
        }
    }
}

public class SaveStateBenchSettings : EverestModuleSettings {
}

internal static class BenchEnv {
    internal static bool Enabled;
    internal static bool Started;
    internal static string OutPath;
    internal static string Target = "auto";
    internal static int Cycles = 5;
    internal static int Warmup = 2;
    internal static int IdleFrames = 60;
    internal static string AreaSid;
    internal static int AreaId = -1;
    internal static string Room;
    internal static int? MuffinPersist;
    internal static int? MuffinPrewarm;
    internal static int? SrtPreclone;

    private static bool loaded;

    internal static void Load() {
        if (loaded) return;
        loaded = true;
        Enabled = Environment.GetEnvironmentVariable("BENCH") == "1";
        OutPath = Environment.GetEnvironmentVariable("BENCH_OUT") ?? "/tmp/savestate-bench.jsonl";
        Target = Environment.GetEnvironmentVariable("BENCH_TARGET") ?? "auto";
        if (int.TryParse(Environment.GetEnvironmentVariable("BENCH_CYCLES"), out int c)) Cycles = Math.Max(1, c);
        if (int.TryParse(Environment.GetEnvironmentVariable("BENCH_WARMUP"), out int w)) Warmup = Math.Max(0, w);
        if (int.TryParse(Environment.GetEnvironmentVariable("BENCH_IDLE_FRAMES"), out int f)) IdleFrames = Math.Max(1, f);
        if (int.TryParse(Environment.GetEnvironmentVariable("BENCH_AREA"), out int a)) AreaId = a;
        AreaSid = Environment.GetEnvironmentVariable("BENCH_SID");
        Room = Environment.GetEnvironmentVariable("BENCH_ROOM");
        MuffinPersist = ParseBoolEnv("BENCH_MUFFIN_PERSIST");
        MuffinPrewarm = ParseBoolEnv("BENCH_MUFFIN_PREWARM");
        SrtPreclone = ParseBoolEnv("BENCH_SRT_PRECLONE");
        BenchLog.Log($"bench env enabled={Enabled} out={OutPath} target={Target} cycles={Cycles} warmup={Warmup} idle={IdleFrames} areaId={AreaId} sid={AreaSid} room={Room}");
        if (Enabled) DumpModules();
    }

    private static int? ParseBoolEnv(string name) {
        string v = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrEmpty(v)) return null;
        return v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
    }

    private static void DumpModules() {
        var sb = new StringBuilder();
        foreach (EverestModule module in Everest.Modules) {
            sb.AppendLine($"module {module.Metadata?.Name} {module.Metadata?.VersionString} type={module.GetType().FullName}");
        }
        BenchLog.Log(sb.ToString());
    }
}

internal class BenchStarter : Component {
    private int frames;

    public BenchStarter() : base(true, false) {
    }

    public override void Update() {
        base.Update();
        frames++;
        if (frames < 30) return;
        RemoveSelf();
        if (BenchEnv.Started) return;
        BenchEnv.Started = true;

        AreaKey key = default;
        bool found = false;
        if (!string.IsNullOrEmpty(BenchEnv.AreaSid)) {
            foreach (AreaData data in AreaData.Areas) {
                if (string.Equals(data.SID, BenchEnv.AreaSid, StringComparison.OrdinalIgnoreCase)) {
                    key = new AreaKey(data.ID);
                    found = true;
                    break;
                }
            }
        } else if (BenchEnv.AreaId >= 0) {
            key = new AreaKey(BenchEnv.AreaId);
            found = true;
        }

        if (!found) {
            BenchLog.Log("no area configured, staying in menu");
            return;
        }

        if (SaveData.Instance == null) {
            SaveData.Start(new SaveData(), 0);
            BenchLog.Log("created an empty save file for the benchmark");
        }

        // Everest caches AreaKey.LevelSet in a non-thread-safe static dictionary; touching every
        // SID here fills it on the main thread so the LevelLoader thread cannot race with us.
        try {
            foreach (AreaData data in AreaData.Areas) {
                if (!string.IsNullOrEmpty(data.SID)) {
                    AreaKey probe = new AreaKey(data.ID);
                    _ = probe.LevelSet;
                }
            }
        } catch (Exception e) {
            BenchLog.Log("levelset prewarm failed: " + e.Message);
        }

        Session session = new Session(key);
        if (!string.IsNullOrEmpty(BenchEnv.Room)) session.Level = BenchEnv.Room;
        BenchLog.Log($"starting level {key.ID} ({BenchEnv.AreaSid}) room={BenchEnv.Room}");
        Engine.Scene = new LevelLoader(session, Vector2.One);
    }
}

/// <summary>
/// Drives the loaded save-state mod through save/load cycles and records timings.
/// One operation per measurement, with an idle window in between so background
/// pre-clone/pre-warm work can finish like it does during normal play.
/// </summary>
internal static class BenchDriver {
    private enum Step { Idle, SaveWarm, LoadWarm, Save, Load, Done }

    private static string target;          // "srt" | "muffin"
    private static Level level;
    private static Step step = Step.Idle;
    private static int waitFrames;
    private static int warmupLeft;
    private static int cyclesLeft;
    private static int levelBeginFrame;
    private static readonly List<OpResult> results = new();
    private static readonly StringBuilder runLog = new();
    private static bool aborted;

    // reflection handles
    private static object stateManager;        // SRT StateManager instance
    private static MethodInfo srtSave, srtLoad;
    private static MethodInfo srtClear;
    private static PropertyInfo srtStateProp;
    private static MethodInfo muffinSave, muffinLoad, muffinReleaseFreeze;
    private static PropertyInfo muffinStatus;
    private static Type stateManagerType;

    private sealed class OpResult {
        public string kind;
        public double ms;
        public int frame;
        public long allocBytes;
        public int gen0, gen1, gen2;
        public bool ok;
        public string extra;
        public double unfreezeMs;
    }

    internal static void OnLevelBegin(Level lv) {
        if (aborted) return;
        level = lv;
        levelBeginFrame = (int)Engine.FrameCounter;
        BenchLog.Log($"level begin {lv.Session.Area.GetSID()} room={lv.Session.Level} entities={lv.Entities.Count} components={lv.Entities.Sum(e => e.Components.Count)}");
        try {
            ResolveTarget();
        } catch (Exception e) {
            BenchLog.Log("resolve target failed: " + e);
            Abort("resolve failed: " + e.Message);
            return;
        }
        warmupLeft = BenchEnv.Warmup;
        cyclesLeft = BenchEnv.Cycles;
        step = Step.SaveWarm;
        waitFrames = 60; // let the level settle and the mod's own warm-up save finish
        ApplyVariants();
        BenchLog.Log($"driver ready target={target}");
    }

    private static void ApplyVariants() {
        try {
            if (target == "srt" && BenchEnv.SrtPreclone.HasValue) {
                Type smType = stateManager.GetType();
                PropertyInfo p = smType.GetProperty("PreCloneEnabled", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                p?.SetValue(null, BenchEnv.SrtPreclone.Value == 1);
                BenchLog.Log($"variant srt preclone={BenchEnv.SrtPreclone.Value}");
            }
            if (target == "muffin") {
                Type smType = stateManagerType;
                if (BenchEnv.MuffinPersist.HasValue) {
                    MethodInfo m = smType.GetMethod("SetPersistStates", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                    m?.Invoke(null, new object[] { BenchEnv.MuffinPersist.Value == 1 });
                    BenchLog.Log($"variant muffin persist={BenchEnv.MuffinPersist.Value}");
                }
                if (BenchEnv.MuffinPrewarm.HasValue) {
                    PropertyInfo settingsProp = smType.Assembly.GetType("Celeste.Mod.muffinHacksV1.muffinHacksV1Module").GetProperty("Settings", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                    object settings = settingsProp?.GetValue(null);
                    PropertyInfo pre = settings?.GetType().GetProperty("PrewarmEnabled", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    pre?.SetValue(settings, BenchEnv.MuffinPrewarm.Value == 1);
                    BenchLog.Log($"variant muffin prewarm={BenchEnv.MuffinPrewarm.Value} (settings={settings != null}, prop={pre != null})");
                }
            }
        } catch (Exception e) {
            BenchLog.Log("apply variants failed: " + e);
        }
    }

    private static void ResolveTarget() {
        string requested = BenchEnv.Target;
        var srtModule = Everest.Modules.FirstOrDefault(m => m.GetType().FullName == "Celeste.Mod.SpeedrunTool.SpeedrunToolModule");
        var muffinModule = Everest.Modules.FirstOrDefault(m => m.GetType().FullName == "Celeste.Mod.muffinHacksV1.muffinHacksV1Module");

        if (requested == "auto") {
            if (srtModule != null) requested = "srt";
            else if (muffinModule != null) requested = "muffin";
        }
        target = requested;

        if (target == "srt") {
            if (srtModule == null) throw new Exception("SpeedrunTool module not loaded");
            Type smType = srtModule.GetType().Assembly.GetType("Celeste.Mod.SpeedrunTool.SaveLoad.StateManager", true);
            srtStateProp = smType.GetProperty("State", BindingFlags.Public | BindingFlags.Instance);
            Type slotsType = srtModule.GetType().Assembly.GetType("Celeste.Mod.SpeedrunTool.SaveLoad.SaveSlotsManager", true);
            PropertyInfo inst = slotsType.GetProperty("StateManagerInstance", BindingFlags.Public | BindingFlags.Static)
                                ?? smType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static);
            stateManager = inst.GetValue(null);
            srtSave = smType.GetMethod("SaveStateImpl", BindingFlags.Instance | BindingFlags.NonPublic);
            srtLoad = smType.GetMethod("LoadStateImpl", BindingFlags.Instance | BindingFlags.NonPublic);
            srtClear = smType.GetMethod("ClearStateImpl", BindingFlags.Instance | BindingFlags.NonPublic);
            if (srtSave == null || srtLoad == null) throw new Exception("SRT save/load methods not found");
            BenchLog.Log($"resolved SRT StateManager {smType.FullName}, state={srtStateProp?.GetValue(stateManager)}");
        } else if (target == "muffin") {
            if (muffinModule == null) throw new Exception("muffinHacksV1 module not loaded");
            Type smType = muffinModule.GetType().Assembly.GetType("Celeste.Mod.muffinHacksV1.SaveState.StateManager", true);
            stateManagerType = smType;
            muffinSave = smType.GetMethod("DoSave", BindingFlags.Static | BindingFlags.NonPublic);
            muffinLoad = smType.GetMethod("DoLoad", BindingFlags.Static | BindingFlags.NonPublic);
            muffinReleaseFreeze = smType.GetMethod("ReleaseFreeze", BindingFlags.Static | BindingFlags.NonPublic);
            muffinStatus = smType.GetProperty("CurrentStatus", BindingFlags.Static | BindingFlags.NonPublic);
            if (muffinSave == null || muffinLoad == null) throw new Exception("muffin save/load methods not found");
            BenchLog.Log($"resolved muffin StateManager {smType.FullName}, status={muffinStatus?.GetValue(null)}");
        } else {
            throw new Exception("no supported save-state mod loaded (target=" + requested + ")");
        }
    }

    internal static void Tick() {
        if (aborted || step == Step.Idle || step == Step.Done) return;
        if (waitFrames > 0) { waitFrames--; return; }

        Level lv = Engine.Scene as Level;
        if (lv == null || lv != level) return; // wait for the same level instance

        switch (step) {
            case Step.SaveWarm:
            case Step.Save: {
                Step next = step == Step.SaveWarm ? Step.LoadWarm : Step.Load;
                OpResult r = RunSave();
                r.kind = step == Step.SaveWarm ? "warm-save" : "save";
                if (step == Step.Save) results.Add(r);
                LogResult(r);
                step = next;
                waitFrames = BenchEnv.IdleFrames;
                break;
            }
            case Step.LoadWarm:
            case Step.Load: {
                Step current = step;
                OpResult r = RunLoad();
                r.kind = current == Step.LoadWarm ? "warm-load" : "load";
                if (current == Step.Load) results.Add(r);
                LogResult(r);
                step = current == Step.LoadWarm ? (warmupLeft-- > 0 ? Step.SaveWarm : Step.Save) : NextAfterLoad();
                waitFrames = BenchEnv.IdleFrames;
                break;
            }
        }
    }

    private static Step NextAfterLoad() {
        cyclesLeft--;
        if (cyclesLeft <= 0) {
            Finish();
            return Step.Done;
        }
        return Step.Save;
    }

    private static OpResult RunSave() {
        var r = new OpResult { frame = (int)Engine.FrameCounter };
        long alloc0 = GC.GetTotalAllocatedBytes(false);
        int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
        Stopwatch sw = Stopwatch.StartNew();
        try {
            if (target == "srt") {
                object[] args = { true, null };
                bool ok = (bool)srtSave.Invoke(stateManager, args);
                r.ok = ok;
                r.extra = "popup=" + (args[1] as string);
            } else {
                muffinSave.Invoke(null, new object[] { level, 0 });
                r.ok = true;
            }
        } catch (Exception e) {
            r.ok = false;
            r.extra = e.InnerException?.ToString() ?? e.ToString();
        }
        sw.Stop();
        r.ms = sw.Elapsed.TotalMilliseconds;
        r.allocBytes = GC.GetTotalAllocatedBytes(false) - alloc0;
        r.gen0 = GC.CollectionCount(0) - g0;
        r.gen1 = GC.CollectionCount(1) - g1;
        r.gen2 = GC.CollectionCount(2) - g2;
        return r;
    }

    private static OpResult RunLoad() {
        var r = new OpResult { frame = (int)Engine.FrameCounter };
        long alloc0 = GC.GetTotalAllocatedBytes(false);
        int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
        Stopwatch sw = Stopwatch.StartNew();
        try {
            if (target == "srt") {
                object[] args = { true, null };
                bool ok = (bool)srtLoad.Invoke(stateManager, args);
                r.ok = ok;
                r.extra = "popup=" + (args[1] as string);
            } else {
                muffinLoad.Invoke(null, new object[] { level, 0, false });
                r.ok = true;
            }
        } catch (Exception e) {
            r.ok = false;
            r.extra = e.InnerException?.ToString() ?? e.ToString();
        }
        sw.Stop();
        r.ms = sw.Elapsed.TotalMilliseconds;
        r.allocBytes = GC.GetTotalAllocatedBytes(false) - alloc0;
        r.gen0 = GC.CollectionCount(0) - g0;
        r.gen1 = GC.CollectionCount(1) - g1;
        r.gen2 = GC.CollectionCount(2) - g2;
        if (target == "muffin") {
            // outside the timed region: muffin freezes the level after a load
            Stopwatch unfreeze = Stopwatch.StartNew();
            try {
                muffinReleaseFreeze.Invoke(null, new object[] { level, "bench" });
            } catch (Exception e) {
                r.extra = "unfreeze failed: " + e.Message;
            }
            unfreeze.Stop();
            r.unfreezeMs = unfreeze.Elapsed.TotalMilliseconds;
        }
        return r;
    }

    private static void LogResult(OpResult r) {
        BenchLog.Log($"op {r.kind} ok={r.ok} ms={r.ms:F2} allocMB={r.allocBytes / 1048576.0:F2} gc={r.gen0}/{r.gen1}/{r.gen2} frame={r.frame} {r.extra}");
    }

    private static void Finish() {
        step = Step.Done;
        try {
            WriteResults();
        } catch (Exception e) {
            BenchLog.Log("write results failed: " + e);
        }
        BenchLog.Log("benchmark done");
        if (Environment.GetEnvironmentVariable("BENCH_EXIT") == "1") {
            BenchLog.Log("exiting");
            Environment.Exit(0);
        }
    }

    private static void WriteResults() {
        // settled heap measurement, kept out of the timed cycles
        GC.Collect(2, GCCollectionMode.Forced, true, true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, true, true);
        long heap = GC.GetTotalMemory(true);

        double[] saves = results.Where(x => x.kind == "save").Select(x => x.ms).ToArray();
        double[] loads = results.Where(x => x.kind == "load").Select(x => x.ms).ToArray();

        var record = new Dictionary<string, object> {
            ["time"] = DateTime.Now.ToString("o"),
            ["target"] = target,
            ["sid"] = level.Session.Area.GetSID(),
            ["areaId"] = level.Session.Area.ID,
            ["room"] = level.Session.Level,
            ["entities"] = level.Entities.Count,
            ["components"] = level.Entities.Sum(e => e.Components.Count),
            ["cycles"] = results.Count(x => x.kind == "save"),
            ["warmup"] = BenchEnv.Warmup,
            ["idleFrames"] = BenchEnv.IdleFrames,
            ["variant"] = new { persist = BenchEnv.MuffinPersist, prewarm = BenchEnv.MuffinPrewarm, preclone = BenchEnv.SrtPreclone },
            ["mods"] = Everest.Modules.Select(m => m.Metadata?.Name + "@" + m.Metadata?.VersionString).ToArray(),
            ["saves"] = saves,
            ["loads"] = loads,
            ["saveMedian"] = Percentile(saves, 0.5),
            ["loadMedian"] = Percentile(loads, 0.5),
            ["saveP95"] = Percentile(saves, 0.95),
            ["loadP95"] = Percentile(loads, 0.95),
            ["heapMB"] = heap / 1048576.0,
            ["ops"] = results.Select(x => new { x.kind, x.ms, x.allocBytes, x.gen0, x.gen1, x.gen2, x.ok, x.extra, x.unfreezeMs }).ToArray(),
            ["modTimings"] = ReadModTimings(),
        };

        var opts = new JsonSerializerOptions { WriteIndented = false };
        string line = JsonSerializer.Serialize(record, opts);
        File.AppendAllText(BenchEnv.OutPath, line + "\n");
        BenchLog.Log("RESULT " + line);
    }

    private static Dictionary<string, object> ReadModTimings() {
        var d = new Dictionary<string, object>();
        try {
            if (target == "srt") {
                Type t = stateManager.GetType();
                foreach (string name in new[] { "LastSaveMs", "IsSaved", "SavedByTas", "PreCloneEnabled" }) {
                    MemberInfo mi = (MemberInfo)t.GetProperty(name, BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                                    ?? t.GetField(name, BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                    if (mi is PropertyInfo p) d[name] = p.GetValue(p.GetMethod.IsStatic ? null : stateManager)?.ToString();
                    else if (mi is FieldInfo f) d[name] = f.GetValue(f.IsStatic ? null : stateManager)?.ToString();
                }
            } else {
                Type t = stateManagerType;
                foreach (string name in new[] { "LastSaveMs", "LastPrewarmMs", "LoadCounter" }) {
                    PropertyInfo p = t.GetProperty(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                    if (p != null) d[name] = p.GetValue(null)?.ToString();
                }
                MethodInfo avg = t.GetMethod("AverageLoadMs", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                MethodInfo samples = t.GetMethod("LoadSamples", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (avg != null) {
                    d["avgLoadWarm"] = avg.Invoke(null, new object[] { true })?.ToString();
                    d["avgLoadCold"] = avg.Invoke(null, new object[] { false })?.ToString();
                }
                if (samples != null) {
                    d["loadSamplesWarm"] = samples.Invoke(null, new object[] { true })?.ToString();
                    d["loadSamplesCold"] = samples.Invoke(null, new object[] { false })?.ToString();
                }
            }
        } catch (Exception e) {
            d["error"] = e.Message;
        }
        return d;
    }


    internal static void Abort(string reason) {
        aborted = true;
        step = Step.Done;
        BenchLog.Log("ABORT " + reason);
        try {
            File.AppendAllText(BenchEnv.OutPath, JsonSerializer.Serialize(new Dictionary<string, object> {
                ["time"] = DateTime.Now.ToString("o"),
                ["target"] = target ?? "unknown",
                ["aborted"] = reason,
            }) + "\n");
        } catch {
        }
    }

    private static double Percentile(double[] values, double p) {
        if (values.Length == 0) return -1;
        double[] sorted = values.OrderBy(x => x).ToArray();
        int idx = (int)Math.Ceiling(p * sorted.Length) - 1;
        return sorted[Math.Clamp(idx, 0, sorted.Length - 1)];
    }
}
