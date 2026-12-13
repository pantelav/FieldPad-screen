using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using System.Text.RegularExpressions;
using System.Linq;
using BepInEx;
using HarmonyLib;
using UnityEngine;

namespace FieldPadRuTweaks
{
    public partial class Plugin : BaseUnityPlugin
    {
        private void Update()
        {
            if (_tries == 0)
                Logger.LogInfo("FieldPad RU Tweaks: update running");
            if (!_done)
                TryPatch();
            DumpTruncations();
            ProfUpdate();
        }

        private void Awake()
        {
            Logger.LogInfo("FieldPad RU Tweaks: awake");
            try
            {
                _small5x7 = Config.Bind("Captions", "SmallCaptions5x7", true,
                    "Draw tablet micro-captions with the 5x7 Cyrillic font instead of falling back to English.").Value;
                _profiling = Config.Bind("Profiler", "Enabled", false,
                    "Measure hot-prefix time/counters and dump profiler.log once a second (diagnostic build).").Value;
                Logger.LogInfo("FieldPad RU Tweaks: cfg ok" + (_profiling ? " profiler=ON" : ""));
            }
            catch (Exception e)
            {
                Logger.LogWarning("FieldPad RU Tweaks: cfg failed " + e);
            }
            _self = this;
            // No reflection inside the AssemblyLoad handler: it runs under the CLR loader
            // lock and GetType() there deadlocks the whole scan (observed 22:32).
            var worker = new System.Threading.Thread(WorkerLoop);
            worker.IsBackground = true;
            worker.Name = "FieldPadRuTweaks";
            worker.Start();
            Logger.LogInfo("FieldPad RU Tweaks: worker started");
        }

        private static System.Threading.Timer _timer;
        private static Plugin _self;
        private static int _ticks;
        private static long _lastAttempt;
        private static int _attempts;
        private static string _status = "init";
        private static int _patching; // 1 while a thread is inside TryPatchCoreLocked
        private static System.Threading.Thread _patchThread; // thread currently inside the guard, if any

        private static void WorkerLoop()
        {
            // Any single GetAssemblies()/GetType() can hang for good while the CLR is
            // loading assemblies (observed twice). So: never retry on the same thread.
            // Start a fresh attempt thread every 8 s; a hung one is simply abandoned.
            while (true)
            {
                try
                {
                    if (!_done)
                    {
                        long now = DateTime.UtcNow.Ticks;
                        if (now - System.Threading.Interlocked.Read(ref _lastAttempt) > TimeSpan.TicksPerSecond * 8)
                        {
                            System.Threading.Interlocked.Exchange(ref _lastAttempt, now);
                            var t = new System.Threading.Thread(AttemptOnce);
                            t.IsBackground = true;
                            t.Name = "FieldPadRuTweaks#" + _attempts;
                            t.Start();
                        }
                    }
                }
                catch (Exception e)
                {
                    LogW("FieldPad RU Tweaks: supervisor error " + e);
                }
                System.Threading.Thread.Sleep(1000);
            }
        }

        private static void AttemptOnce()
        {
            int id = _attempts++;
            Trace("attempt " + id + " start");
            try
            {
                Plugin self = _self;
                if (self != null)
                {
                    // Preempt a previous attempt only if its thread is
                    // actually gone. The unconditional reset let this
                    // thread re-enter TryPatchCoreLocked (main thread +
                    // worker racing at startup) and install every Harmony
                    // patch twice — every prefix then ran twice per call
                    // for the whole session, halving tablet FPS.
                    // Abandoning a hung thread is fine; re-entering the
                    // guarded routine is not. While another attempt is
                    // live, just trace and leave.
                    if (System.Threading.Volatile.Read(ref _patching) != 0
                        && _patchThread != null && _patchThread.IsAlive)
                    {
                        Trace("attempt " + id + " skip: previous attempt still running");
                        Trace("attempt " + id + " end done=" + _done + " " + _status);
                        return;
                    }
                    self.TryPatchCore();
                    self.DumpTruncations();
                }
                Trace("attempt " + id + " end done=" + _done + " " + _status);
            }
            catch (Exception e)
            {
                Trace("attempt " + id + " error " + e.GetType().Name + ": " + e.Message);
                LogW("FieldPad RU Tweaks: attempt error " + e);
            }
        }

        private static void Trace(string m)
        {
            try
            {
                Plugin self = _self;
                string dir = self != null
                    ? (Path.GetDirectoryName(self.Info.Location) ?? ".")
                    : Path.GetDirectoryName(typeof(Plugin).Assembly.Location) ?? ".";
                File.AppendAllText(Path.Combine(dir, "FieldPadRuTweaks.debug.log"),
                    DateTime.Now.ToString("HH:mm:ss") + " " + m + Environment.NewLine, Encoding.UTF8);
            }
            catch (Exception)
            {
            }
        }

        private static Assembly LoadFromWorkshop()
        {
            try
            {
                string steamapps = Path.GetFullPath(Path.Combine(Paths.GameRootPath, "..", ".."));
                string root = Path.Combine(steamapps, "workshop", "content", "544550");
                if (!Directory.Exists(root))
                    return null;
                foreach (string dll in Directory.GetFiles(root, "SDSFieldPad.dll", SearchOption.AllDirectories))
                {
                    Assembly a = Assembly.LoadFrom(dll);
                    if (a != null && a.GetType("PadMod.PadGfx", false) != null)
                        return a;
                }
            }
            catch (Exception e)
            {
                LogW("FieldPad RU Tweaks: LoadFrom failed " + e.Message);
            }
            return null;
        }

        private static void LogW(string m)
        {
            Plugin self = _self;
            if (self != null)
                self.Logger.LogWarning(m);
        }

        private static void OnAssemblyLoad(object sender, AssemblyLoadEventArgs e)
        {
            try
            {
                string n = e.LoadedAssembly.GetName().Name;
                if (n.IndexOf("Pad", StringComparison.OrdinalIgnoreCase) >= 0
                    || n.IndexOf("SDS", StringComparison.OrdinalIgnoreCase) >= 0)
                    LogW("FieldPad RU Tweaks: assembly load event " + n);
                if (n == "SDSFieldPad" || e.LoadedAssembly.GetType("PadMod.PadGfx", false) != null)
                    TryPatch();
            }
            catch (Exception)
            {
            }
        }

    }
}
