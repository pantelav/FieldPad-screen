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
    [BepInPlugin("pante.fieldpad.rutweaks", "FieldPad RU Tweaks", "1.2.0")]
    public class Plugin : BaseUnityPlugin
    {
        private Harmony _harmony;
        private static Func<string, string> _ascii;
        private static Func<string, string> _t;
        private static Func<char, int> _gi;
        private static Func<byte[]> _fontAll;
        private static Func<string> _code;
        private static FieldInfo _off;
        private static Func<int> _offGet; // fast Off read; _off stays for the two write sites
        private static FieldInfo _trunc;
        private static bool _done;
        private static int _tries;
        private static int _dumped;
        private static bool _small5x7 = true;

        // translated text -> original English text, so the ASCII-only glyph sets can
        // show the original instead of a transliteration
        private static readonly ConcurrentDictionary<string, string> Rev = new ConcurrentDictionary<string, string>();

        // "Volume" is one English string with two meanings: the gas volume on the
        // atmos analyzer, the calculators and the room scan, and the sound level in
        // the settings. PadLang.T only sees the text, so one dictionary entry cannot
        // serve both. Swap the literal inside the gas methods only.
        private static readonly string[] GasVolumeMethods =
            { "AtmosRows", "CalcFill", "CalcMix", "CalcBurn", "CalcFurnace", "MixSide", "TabRoom" };

        private static MethodInfo _px;
        private static readonly ConcurrentDictionary<object, Action<int, int, int>> PxCache =
            new ConcurrentDictionary<object, Action<int, int, int>>();

        private void Update()
        {
            if (_tries == 0)
                Logger.LogInfo("FieldPad RU Tweaks: update running");
            if (!_done)
                TryPatch();
            DumpTruncations();
        }

        private void Awake()
        {
            Logger.LogInfo("FieldPad RU Tweaks: awake");
            try
            {
                _small5x7 = Config.Bind("Captions", "SmallCaptions5x7", true,
                    "Draw tablet micro-captions with the 5x7 Cyrillic font instead of falling back to English.").Value;
                Logger.LogInfo("FieldPad RU Tweaks: cfg ok");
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

        private static void TryPatch()
        {
            Plugin inst = _self;
            if (inst == null)
                return;
            if (_done)
                return;
            inst.TryPatchCore();
        }

        private void TryPatchCore()
        {
            // Update() on the main thread and the worker thread both call this at startup.
            // Without the guard every Harmony patch is installed twice, and non-idempotent
            // patches (Wrap/Trunc) then cut the text twice.
            if (_done)
                return;
            if (System.Threading.Interlocked.CompareExchange(ref _patching, 1, 0) != 0)
                return;
            _patchThread = System.Threading.Thread.CurrentThread;
            try
            {
                TryPatchCoreLocked();
            }
            finally
            {
                _patchThread = null;
                System.Threading.Interlocked.Exchange(ref _patching, 0);
            }
        }

        private void TryPatchCoreLocked()
        {
            if (_rules.Count == 0) LoadRules();
            _tries++;
            Assembly asm = null;
            foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (a.GetName().Name == "SDSFieldPad")
                {
                    asm = a;
                    break;
                }
            }
            if (asm == null)
            {
                foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                {
                    try
                    {
                        if (a.GetType("PadMod.PadGfx", false) != null)
                        {
                            asm = a;
                            break;
                        }
                    }
                    catch (Exception)
                    {
                    }
                }
            }
            if (asm == null)
            {
                asm = LoadFromWorkshop();
                if (asm != null)
                    Logger.LogInfo("FieldPad RU Tweaks: assembly via LoadFrom " + asm.GetName().Name);
            }
            if (asm == null)
            {
                _status = "no-asm/" + AppDomain.CurrentDomain.GetAssemblies().Length;
                if (_tries <= 2 || _tries % 30 == 0)
                    LogAsmNames();
                return;
            }
            _status = "asm:" + asm.GetName().Name;
            Logger.LogInfo("FieldPad RU Tweaks: assembly " + asm.GetName().Name + " @ " + asm.Location);

            Type gfx = asm.GetType("PadMod.PadGfx");
            Type lang = asm.GetType("PadMod.PadLang");
            Type os = asm.GetType("PadMod.PadOs");
            if (gfx == null || lang == null || os == null)
            {
                _status = "types-missing";
                return;
            }
            LoadOwnLanguage(lang);

            MethodInfo shownSmall = gfx.GetMethod("ShownSmall", BindingFlags.Public | BindingFlags.Static);
            MethodInfo ascii = gfx.GetMethod("Ascii", BindingFlags.Public | BindingFlags.Static);
            MethodInfo smallText = gfx.GetMethod("SmallText", BindingFlags.Public | BindingFlags.Instance);
            MethodInfo smallWidth = gfx.GetMethod("SmallWidth", BindingFlags.Public | BindingFlags.Static);
            MethodInfo textM = gfx.GetMethod("Text", BindingFlags.Public | BindingFlags.Instance, null,
                new[] { typeof(int), typeof(int), typeof(string), typeof(int), typeof(bool), typeof(int) }, null);
            MethodInfo textWidthM = gfx.GetMethod("TextWidth", BindingFlags.Public | BindingFlags.Static, null,
                new[] { typeof(string), typeof(bool) }, null);
            MethodInfo gi = gfx.GetMethod("Gi", BindingFlags.Public | BindingFlags.Static);
            MethodInfo px = gfx.GetMethod("Px", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(int), typeof(int), typeof(int) }, null);
            PropertyInfo fontAll = gfx.GetProperty("FontAll", BindingFlags.Public | BindingFlags.Static);
            MethodInfo caseM = lang.GetMethod("Case", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo t = lang.GetMethod("T", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(string) }, null);
            MethodInfo stBig = os.GetMethod("StBig", BindingFlags.NonPublic | BindingFlags.Instance);
            MethodInfo stBigW = os.GetMethod("StBigWidth", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo storeLines = os.GetMethod("StoreLines", BindingFlags.NonPublic | BindingFlags.Instance);
            PropertyInfo codeProp = lang.GetProperty("Code", BindingFlags.Public | BindingFlags.Static);
            FieldInfo offField = lang.GetField("Off", BindingFlags.Public | BindingFlags.Static);

            if (shownSmall == null || ascii == null || smallText == null || smallWidth == null || gi == null
                || px == null || fontAll == null || caseM == null || t == null || stBig == null
                || storeLines == null || codeProp == null || offField == null)
            {
                if (_tries % 600 == 0)
                    Logger.LogWarning("FieldPad RU Tweaks: waiting (SmallText=" + (smallText != null)
                        + " SmallWidth=" + (smallWidth != null) + " Gi=" + (gi != null) + " Px=" + (px != null)
                        + " FontAll=" + (fontAll != null) + " Case=" + (caseM != null) + " T=" + (t != null) + ")");
                return;
            }

            _ascii = (Func<string, string>)Delegate.CreateDelegate(typeof(Func<string, string>), ascii);
            _t = (Func<string, string>)Delegate.CreateDelegate(typeof(Func<string, string>), t);
            _px = px;
            _gi = (Func<char, int>)Delegate.CreateDelegate(typeof(Func<char, int>), gi);
            _fontAll = (Func<byte[]>)Delegate.CreateDelegate(typeof(Func<byte[]>), fontAll.GetGetMethod());
            _code = (Func<string>)Delegate.CreateDelegate(typeof(Func<string>), codeProp.GetGetMethod());
            _off = offField;
            try { _offGet = () => (int)offField.GetValue(null); } catch { _offGet = null; }
            _trunc = gfx.GetField("TruncLog", BindingFlags.Public | BindingFlags.Static);

            MethodInfo mutePre = M(nameof(MutePrefix));
            MethodInfo mutePost = M(nameof(MutePostfix));

            _harmony = new Harmony("pante.fieldpad.rutweaks");
            PatchSafe(shownSmall, M(nameof(ShownSmallPrefix)), null, "PadGfx.ShownSmall");
            PatchSafe(ascii, M(nameof(AsciiPrefix)), null, "PadGfx.Ascii");
            PatchSafe(smallText, M(nameof(SmallTextPrefix)), M(nameof(SmallTextOffPostfix)), "PadGfx.SmallText");
            PatchSafe(smallWidth, M(nameof(SmallWidthPrefix)), null, "PadGfx.SmallWidth");
            PatchSafe(textM, M(nameof(TextPrefix)), null, "PadGfx.Text");
            if (textWidthM != null)
                PatchSafe(textWidthM, M(nameof(TextWidthPrefix)), null, "PadGfx.TextWidth");
            PatchSafe(caseM, M(nameof(CasePrefix)), null, "PadLang.Case");
            PatchSafe(t, M(nameof(TPrefix)), M(nameof(TPostfix)), "PadLang.T");
            MethodInfo useM = lang.GetMethod("Use", BindingFlags.Public | BindingFlags.Static);
            if (useM != null)
                PatchSafe(useM, M(nameof(UsePrefix)), null, "PadLang.Use");
            PatchSafe(stBig, mutePre, mutePost, "PadOs.StBig");
            PatchSafe(storeLines, M(nameof(StoreLinesPrefix)), null, "PadOs.StoreLines");
            MethodInfo tip = os.GetMethod("Tip", BindingFlags.NonPublic | BindingFlags.Instance);
            PatchSafe(tip, M(nameof(TipPrefix)), null, "PadOs.Tip");
            // Logic-name lists: set the ThreadStatic depth flag for the whole
            // draw so TPrefix suppresses translation without a stack walk
            // (the in-mod profiler proved the walk is the top FPS cost).
            BindLogicListPatches(os);
            MethodInfo wrap = os.GetMethod("Wrap", BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(string), typeof(int) }, null);
            PatchSafe(wrap, M(nameof(WrapPrefix)), null, "PadOs.Wrap");
            if (stBigW != null)
                PatchSafe(stBigW, mutePre, mutePost, "PadOs.StBigWidth");
            // Enterprise/contracts: item names are glued into order titles at runtime
            // ("SUPPLY 75 IRON SHEETS"), so translate the name where it is produced.
            Type entRules = asm.GetType("PadMod.EntRules");
            if (entRules != null)
            {
                MethodInfo nameOf = entRules.GetMethod("NameOf", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(string) }, null);
                PatchSafe(nameOf, null, M(nameof(NameOfPostfix)), "EntRules.NameOf");
                // OneOf lives in EntRules (not EntJobs): patching EntJobs.OneOf bound
                // to null, so n==1 kept the English singular logic and produced a
                // bogus trailing letter on Russian names.
                MethodInfo oneOfR = entRules.GetMethod("OneOf", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(string) }, null);
                PatchSafe(oneOfR, M(nameof(OneOfPrefix)), null, "EntRules.OneOf");
            }
            else
            {
                Logger.LogWarning("FieldPad RU Tweaks: PadMod.EntRules not found");
            }
            Type entJobs = asm.GetType("PadMod.EntJobs");
            if (entJobs != null)
            {
                MethodInfo many = entJobs.GetMethod("Many", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(string), typeof(int) }, null);
                PatchSafe(many, M(nameof(ManyArgsPrefix)), null, "EntJobs.Many");
            }
            else
            {
                Logger.LogWarning("FieldPad RU Tweaks: PadMod.EntJobs not found");
            }
            // Suit page header: the right-aligned "CABLE: BACK PORT" caption is longer
            // in Russian than in English and slides under the UNPLUG button at x=440.
            // Shift only that button (AppSuit calls UnplugButton(440, ..., 84, 18))
            // 24 px left, which frees the caption while it stays in the header band.
            MethodInfo unplugBtn = os.GetMethod("UnplugButton", BindingFlags.NonPublic | BindingFlags.Instance);
            PatchSafe(unplugBtn, M(nameof(SuitUnplugPrefix)), null, "PadOs.UnplugButton");
            // Taskbar slots are 57 px wide: the group caption is clipped to 6 chars
            // and the app caption to 9 (drawn at 6 px/char = 6 chars fit). Supply
            // short-lived Russian labels where the effective names are built.
            MethodInfo looks = os.GetMethod("Looks", BindingFlags.NonPublic | BindingFlags.Instance);
            PatchSafe(looks, null, M(nameof(LooksPostfix)), "PadOs.Looks");
            // Emergency tiles: the name is clipped to (w-46)/7 bold chars and the
            // state to (w-46)/6; long Russian strings get cut mid-word. Map the
            // nine tile names/states to short Russian forms right before drawing.
            MethodInfo tile = os.GetMethod("Tile", BindingFlags.NonPublic | BindingFlags.Instance,
                null, new[] { typeof(int), typeof(int), typeof(int), typeof(int), typeof(string), typeof(string), typeof(string), typeof(bool) }, null);
            PatchSafe(tile, M(nameof(TilePrefix)), null, "PadOs.Tile");
            // Gas volume is labelled with the same English word as the sound level.
            // Rename the literal in the gas screens only, so the settings keep "Volume".
            MethodInfo gasVolume = M(nameof(GasVolumeTranspiler));
            foreach (string gasMethod in GasVolumeMethods)
            {
                MethodInfo gm = null;
                foreach (MethodInfo cand in os.GetMethods(BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (cand.Name == gasMethod)
                    {
                        gm = cand;
                        break;
                    }
                }
                if (gm == null)
                {
                    Logger.LogWarning("FieldPad RU Tweaks: PadOs." + gasMethod + " not found (gas volume label)");
                    continue;
                }
                PatchSafe(gm, null, null, gasVolume, "PadOs." + gasMethod + " (Volume)");
            }
            MethodInfo rowKey = os.GetMethod("AtmosRowKey", BindingFlags.NonPublic | BindingFlags.Static);
            if (rowKey != null)
            {
                PatchSafe(rowKey, null, M(nameof(AtmosRowKeyPostfix)), "PadOs.AtmosRowKey (Volume)");
            }
            else
            {
                Logger.LogWarning("FieldPad RU Tweaks: PadOs.AtmosRowKey not found");
            }
            // Device Scanner control panel: split the shared LOCK literal
            // into the row title ("Блокировка") and the command button
            // ("Блок"), and FREE -> "Разблок". See ControlPlateTranspiler.
            MethodInfo controlPlate = os.GetMethod("ControlPlate", BindingFlags.NonPublic | BindingFlags.Instance);
            if (controlPlate != null)
            {
                PatchSafe(controlPlate, null, null, M(nameof(ControlPlateTranspiler)), "PadOs.ControlPlate (Lock/Free)");
            }
            else
            {
                Logger.LogWarning("FieldPad RU Tweaks: PadOs.ControlPlate not found");
            }
            // Contract detail body: Describe() paragraphs are drawn by
            // SmallText at 7px line pitch, but SmallTextPrefix renders
            // Cyrillic in the 5x7 font (7px tall) — lines touch and the
            // tail of long descriptions runs under the pay table.
            // Widen the pitch to 9px inside DbDetail only.
            MethodInfo dbDetail = os.GetMethod("DbDetail", BindingFlags.NonPublic | BindingFlags.Instance);
            if (dbDetail != null)
            {
                PatchSafe(dbDetail, null, null, M(nameof(DbDetailTranspiler)), "PadOs.DbDetail (body pitch)");
            }
            else
            {
                Logger.LogWarning("FieldPad RU Tweaks: PadOs.DbDetail not found");
            }
            // HudAuto.Banners/Where assemble thirst/hunger/air prompts at runtime
            // and never hit PadLang.T: "THIRSTY 11%: WATER ON YOU: ..." stays English.
            Type hudAuto = asm.GetType("PadMod.HudAuto");
            if (hudAuto != null)
            {
                MethodInfo whereM = hudAuto.GetMethod("Where", BindingFlags.NonPublic | BindingFlags.Static);
                PatchSafe(whereM, null, M(nameof(HudWherePostfix)), "HudAuto.Where");
                MethodInfo bannersM = hudAuto.GetMethod("Banners", BindingFlags.Public | BindingFlags.Static);
                PatchSafe(bannersM, null, M(nameof(HudBannersPostfix)), "HudAuto.Banners");
            }
            else
            {
                Logger.LogWarning("FieldPad RU Tweaks: PadMod.HudAuto not found");
            }
            // Forecast (WhatIf) notes: WiNotes cuts note.Text into two lines
            // BEFORE any PadLang.T call, so the assembled English warning
            // ("DOOR IS OPEN ALREADY: ...") reached the screen untranslated
            // even though the same string translates fine elsewhere. Translate
            // each note at the top of WiNotes, before the cut. Idempotent:
            // already-Russian text is left alone.
            MethodInfo wiNotes = os.GetMethod("WiNotes", BindingFlags.NonPublic | BindingFlags.Instance);
            if (wiNotes != null)
            {
                PatchSafe(wiNotes, M(nameof(WiNotesPrefix)), null, "PadOs.WiNotes");
            }
            else
            {
                Logger.LogWarning("FieldPad RU Tweaks: PadOs.WiNotes not found");
            }

            _done = true;
            Logger.LogInfo("FieldPad RU Tweaks: ready");
        }


        private void LogAsmNames()
        {
            try
            {
                var names = new StringBuilder();
                foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                {
                    string n = a.GetName().Name;
                    if (n.IndexOf("SDS", StringComparison.OrdinalIgnoreCase) >= 0
                        || n.IndexOf("Pad", StringComparison.OrdinalIgnoreCase) >= 0
                        || n.IndexOf("Field", StringComparison.OrdinalIgnoreCase) >= 0)
                        names.Append(n).Append(' ');
                }
                string path = Path.Combine(Path.GetDirectoryName(Info.Location) ?? ".", "FieldPadRuTweaks.debug.log");
                Assembly[] all = AppDomain.CurrentDomain.GetAssemblies();
                var sb = new StringBuilder();
                sb.Append(DateTime.Now.ToString("HH:mm:ss")).Append(" try=").Append(_tries)
                  .Append(" count=").Append(all.Length).Append(" pad=[").Append(names).Append(']').Append(Environment.NewLine);
                for (int i = 0; i < all.Length && i < 400; i++)
                {
                    try
                    {
                        sb.Append("  ").Append(all[i].GetName().Name).Append(Environment.NewLine);
                    }
                    catch (Exception)
                    {
                    }
                }
                File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
            }
            catch (Exception)
            {
            }
        }

        // AtmosRows labels double as settings keys: the caller drops a row when
        // UiOn(u, "readings", AtmosRowKey(label)) is false, and the fallback in
        // AtmosRowKey is label.ToLowerInvariant(). A renamed label therefore has to
        // map back to the original key or the row disappears from the list.
        private static void AtmosRowKeyPostfix(ref string __result)
        {
            if (__result == "объём")
            {
                __result = "volume";
            }
        }

        private static IEnumerable<CodeInstruction> GasVolumeTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            foreach (CodeInstruction ci in instructions)
            {
                if (ci.opcode == OpCodes.Ldstr && ci.operand is string s && s == "Volume")
                {
                    ci.operand = "Объём";
                }
                yield return ci;
            }
        }

        // Device Scanner "Управление" panel (PadOs.ControlPlate): the row
        // title and the LOCK command button share one literal "LOCK" (title
        // first, button second in IL order), and the free button is "FREE".
        // Russian "Блокировка" is too long for the command button (~6-7
        // glyphs), so split them here: first LOCK -> "Блокировка" (title),
        // second LOCK -> "Блок" (button), FREE -> "Разблок". The logic-name
        // line under the title ("Замок") comes from T("Lock") - untouched.
        private static IEnumerable<CodeInstruction> ControlPlateTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            int locks = 0;
            foreach (CodeInstruction ci in instructions)
            {
                if (ci.opcode == OpCodes.Ldstr && ci.operand is string s)
                {
                    if (s == "LOCK")
                    {
                        locks++;
                        ci.operand = locks == 1 ? "Блокировка" : "Блок";
                    }
                    else if (s == "FREE")
                    {
                        ci.operand = "Разблок";
                    }
                }
                yield return ci;
            }
        }

        // DbDetail body pitch: original draws Describe() paragraphs with
        // 7px line pitch (tuned for the 3x5 SmallText font). SmallTextPrefix
        // draws Russian in the 5x7 font, so lines touched and long texts
        // ran under the pay table. Replace the pitch constant only after
        // the Describe wrap loop starts (num += 7); the title loop keeps
        // its own 10px pitch and is untouched.
        private static IEnumerable<CodeInstruction> DbDetailTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            bool inBody = false;
            foreach (CodeInstruction ci in instructions)
            {
                if (ci.opcode == OpCodes.Callvirt || ci.opcode == OpCodes.Call)
                {
                    MethodInfo mi = ci.operand as MethodInfo;
                    if (mi != null && mi.Name == "Describe")
                        inBody = true;
                }
                if (inBody)
                {
                    // pitch is emitted as ldc.i4.7 (OpCodes.Ldc_I4_7), not ldc.i4
                    if (ci.opcode == OpCodes.Ldc_I4 && ci.operand is int v && v == 7)
                        ci.operand = 9;
                    else if (ci.opcode == OpCodes.Ldc_I4_7)
                    {
                        ci.opcode = OpCodes.Ldc_I4;
                        ci.operand = 9;
                    }
                    else if (ci.opcode == OpCodes.Ldc_I4_S && ci.operand is sbyte sv && sv == 7)
                        ci.operand = (sbyte)9;
                }
                yield return ci;
            }
        }

        private static MethodInfo M(string name)
        {
            return typeof(Plugin).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic);
        }

        private bool PatchSafe(MethodInfo target, MethodInfo pre, MethodInfo post, MethodInfo transpiler, string label)
        {
            try
            {
                _harmony.Patch(target,
                    prefix: pre == null ? null : new HarmonyMethod(pre),
                    postfix: post == null ? null : new HarmonyMethod(post),
                    transpiler: transpiler == null ? null : new HarmonyMethod(transpiler));
                Logger.LogInfo("FieldPad RU Tweaks: patched " + label);
                return true;
            }
            catch (Exception e)
            {
                Logger.LogError("FieldPad RU Tweaks: " + label + " failed: " + e.Message);
                return false;
            }
        }

        private bool PatchSafe(MethodInfo target, MethodInfo pre, MethodInfo post, string label)
        {
            try
            {
                _harmony.Patch(target,
                    prefix: pre == null ? null : new HarmonyMethod(pre),
                    postfix: post == null ? null : new HarmonyMethod(post));
                Logger.LogInfo("FieldPad RU Tweaks: patched " + label);
                return true;
            }
            catch (Exception e)
            {
                Logger.LogError("FieldPad RU Tweaks: " + label + " failed: " + e.Message);
                return false;
            }
        }

        // PadGfx.Px(int,int,int) is an instance method. An open delegate with an
        // "object" first argument is rejected by the CLR ("method arguments are
        // incompatible"), so bind a closed delegate to the actual instance instead.
        private static Action<int, int, int> Px(object inst)
        {
            if (inst == null)
                return null;
            Action<int, int, int> a;
            if (PxCache.TryGetValue(inst, out a))
                return a;
            if (_px == null)
                return null;
            try
            {
                a = (Action<int, int, int>)Delegate.CreateDelegate(typeof(Action<int, int, int>), inst, _px);
            }
            catch (Exception)
            {
                return null;
            }
            if (PxCache.Count > 32)
                PxCache.Clear();
            PxCache[inst] = a;
            return a;
        }

        // Draws one 5x7 line of Cyrillic (or any glyph the tablet font has) at the
        // given top row. Returns the x after the last glyph, or -1 when it cannot draw.
        // Glyph offset cache: _gi(c) is a delegate call per char; the
        // tablet redraws the same labels every frame. Sized for the
        // Latin+Latin-1+Cyrillic ranges the font covers; -2 = unknown.
        private static readonly int[] GiCache = new int[0x500];
        private static byte[] _fontCached;

        static Plugin()
        {
            for (int i = 0; i < GiCache.Length; i++)
                GiCache[i] = -2;
        }

        private static int GiCached(char c)
        {
            if (c < GiCache.Length)
            {
                int v = GiCache[c];
                if (v != -2)
                    return v;
                v = _gi(c);
                GiCache[c] = v;
                return v;
            }
            return _gi(c);
        }

        private static int DrawRu(object gfx, int x, int top, string s, int rgb, int maxWidth)
        {
            Action<int, int, int> px = Px(gfx);
            if (px == null)
                return -1;
            byte[] font = _fontCached;
            if (font == null)
            {
                font = _fontAll();
                if (font == null)
                    return -1;
                _fontCached = font;
            }

            int cx = x;
            foreach (char c in s)
            {
                if (maxWidth != int.MaxValue && cx + 5 - x > maxWidth)
                    break;
                int off = GiCached(c);
                if (off < 0 || off + 5 > font.Length)
                    off = 155;
                for (int col = 0; col < 5; col++)
                {
                    int bits = font[off + col];
                    if (bits == 0)
                        continue;
                    for (int row = 0; row < 7; row++)
                    {
                        if ((bits & (1 << row)) != 0)
                            px(cx + col, top + row, rgb);
                    }
                }
                cx += 6;
            }
            return cx;
        }

        private static List<string> WrapRu(string s, int max)
        {
            var res = new List<string>();
            if (string.IsNullOrEmpty(s))
                return res;
            foreach (string para in s.Split('\n'))
            {
                string rest = para.Trim();
                while (rest.Length > max)
                {
                    int cut = rest.LastIndexOf(' ', max);
                    if (cut <= 0)
                        cut = max;
                    res.Add(rest.Substring(0, cut).TrimEnd());
                    rest = rest.Substring(cut).TrimStart();
                }
                res.Add(rest);
            }
            return res;
        }

        // Store item descriptions were wrapped for the 4 px micro font and passed
        // through Ascii(), which transliterates. Redo them for the 5x7 font.
        private static bool StoreLinesPrefix(object __instance, int x, int y, int w, string text, int rgb, int maxLines)
        {
            if (!_small5x7 || __instance == null || string.IsNullOrEmpty(text) || _t == null)
                return true;
            string tr = TCached(text);
            if (!HasCyr(tr))
                return true;
            List<string> lines = WrapRu(tr, Math.Max(4, (w + 1) / 6));
            if (lines.Count == 0)
                return true;
            int drawn = 0;
            foreach (string line in lines)
            {
                if (drawn >= maxLines)
                    break;
                if (DrawRu(__instance, x, y + drawn * 8, line, rgb, w) < 0)
                    return true;
                drawn++;
            }
            return false;
        }

        private static bool HasCyr(string s)
        {
            if (s == null)
                return false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c >= '\u0400' && c <= '\u04FF')
                    return true;
            }
            return false;
        }

        // The 3x5 caption font has no Cyrillic glyphs. Draw the caption with the
        // 5x7 glyph set instead (the one the rest of the tablet uses), one pixel
        // above the original baseline, as long as it fits the width the caller
        // gave us; otherwise fall back to the original 3x5 renderer.
        private static bool SmallTextPrefix(object __instance, int x, int y, string s, int rgb, int maxWidth, ref int __result)
        {
            // Action chips (ActChip in the notifications panel) draw their
            // label with PadLang.Off raised. The regular path below calls
            // _t(), which returns the string unchanged under Off, so fall
            // back to letting the ORIGINAL draw run and translate the label
            // ourselves in the postfix. But a postfix-only redraw paints
            // Russian OVER the English glyphs (chips have transparent
            // backing) — seen as "MUTEБез звука" garble. So instead:
            // suppress the original draw entirely (blank it) and draw the
            // translation here, once, at the same position. The chip's own
            // background rect is drawn by the caller before/after, untouched.
            if (!_small5x7 || __instance == null || string.IsNullOrEmpty(s) || HasCyr(s))
                return true;
            if (_offGet != null && _offGet() > 0)
            {
                string trOff = ChipLabel(s);
                if (trOff != s && HasCyr(trOff))
                {
                    // Draw with unlimited width: the chip rect is sized from
                    // ActChipW("SNOOZE 10 MIN" -> T -> hybrid), which can
                    // under-size vs the full fallback text, and DrawRu's
                    // maxWidth check would clip mid-word ("Отложить на 10…").
                    // Overflow to the right on the panel background is
                    // preferable to a cut word (user-accepted trade-off).
                    int endOff = DrawRu(__instance, x, y - 1, trOff, rgb, int.MaxValue);
                    if (endOff >= 0)
                    {
                        __result = endOff;
                        return false;
                    }
                }
                return true; // no translation available: let the original draw
            }
            // NotesPanel "SET" chip: a 14px clickable zone that opens the
            // notification source's setting (tooltip: "open their setting").
            // The source word means exactly that ("set" = settings). Draw
            // «Настроить» 18 px lower (into the body rows) and 25 px left: at
            // its natural baseline the 53 px word would run left under the
            // long Russian head and garble against it, and the 14 px zone
            // is only the hover/click rect — the glyphs may overflow it.
            // Only the exact 3-letter literal is replaced.
            if (s == "SET" && __instance != null && _small5x7)
            {
                int endSet = DrawRu(__instance, x - 25, y + 18, "Настроить", rgb, maxWidth);
                if (endSet >= 0)
                {
                    __result = endSet;
                    return false;
                }
            }
            if (!_small5x7 || __instance == null || string.IsNullOrEmpty(s) || _t == null || _gi == null || _fontAll == null)
                return true;
            // Forecast scale ends (13.12 night, user wording): WiStream draws
            // "NOW" into a hard 30px slot and "SETTLED" with maxWidth 60.
            // "Сейчас" (41px) can never fit the left slot and was clipped to
            // "Сейч~"; "Было" (23px) fits, and "Станет" (35px) fits the right
            // slot and reads as the settled end of the scale. Scoped to the
            // WiStream caller only: "NOW" elsewhere keeps its dictionary
            // meaning ("прямо сейчас"). Draw directly, bypassing the fit.
            if ((s == "NOW" || s == "SETTLED") && CallerIsWiStream())
            {
                string lbl = (s == "NOW") ? "Было" : "Станет";
                int endLbl = DrawRu(__instance, x, y - 1, lbl, rgb, maxWidth);
                if (endLbl >= 0)
                {
                    __result = endLbl;
                    return false;
                }
                return true;
            }
            string tr = TCached(s);
            if (!HasCyr(tr))
                return true;
            if (maxWidth != int.MaxValue && tr.Length * 6 - 1 > maxWidth)
            {
                // Russian does not fit the slot: fit whole words into the width
                // (the mod's own Clip cuts 3x5 counts, so Cyrillic lands mid-word).
                string fit = FitWords(tr, maxWidth, 6, true);
                if (fit != null)
                {
                    int endFit = DrawRu(__instance, x, y - 1, fit, rgb, maxWidth);
                    if (endFit >= 0)
                    {
                        __result = endFit;
                        return false;
                    }
                }
                // Russian does not fit the slot: show the English original in the
                // 5x7 font (clipped by the caller) instead of the transliteration
                // the ASCII renderer would produce.
                string en = null;
                string rev;
                if (Rev.TryGetValue(tr, out rev) && !HasCyr(rev))
                    en = rev;
                else if (!HasCyr(s))
                    en = s;
                if (en != null && en.Length * 6 - 1 <= maxWidth)
                {
                    int endEn = DrawRu(__instance, x, y - 1, en, rgb, maxWidth);
                    if (endEn >= 0)
                    {
                        __result = endEn;
                        return false;
                    }
                }
                return true;
            }
            int end = DrawRu(__instance, x, y - 1, tr, rgb, maxWidth);
            if (end < 0)
                return true;
            __result = end;
            return false;
        }

        // ActChip (notification action chips) draws its label with PadLang.T
        // under PadLang.Off++ "to disable translation for this draw" — but
        // this patch IS the translation, so under Off the label stayed
        // English ("SNOOZE 10 MIN" / "MUTE"). Calling _t() here still goes
        // through TPostfix (rules run when the dictionary leaves it unchanged).
        // Only for strings that have no Cyrillic yet, so an already-localised
        // label is never re-translated, and only when the look-up changes it.
        // Harmony allows only ONE prefix per target unless priorities are
        // set, so SmallTextOffPrefix is registered as the POSTFIX (it runs
        // after the original draw; if the original already drew Cyrillic via
        // SmallTextPrefix, HasCyr(s) in the caller is still false on the
        // source string, so guard on the drawn result via the second
        // SmallTextPrefix pass: it already translated, and TrLabel on the
        // source would translate again — hence check Rev first).
        // Known ActChip labels (NoteActRow): fallback when PadLang.T returns
        // the source unchanged on the Off++ path (its result cache can hold
        // the identity from a lookup made before our dictionary was active).
        // Values mirror Lang/ru-mod.txt.
        private static readonly Dictionary<string, string> ChipFallback = new Dictionary<string, string>
        {
            { "SNOOZE 10 MIN", "Отложить на 10 мин" },
            { "MUTE", "Без звука" },
            { "MUTED", "Без звука" },
        };
        private static readonly HashSet<string> ChipLog = new HashSet<string>();

        private static string TrLabel(string s)
        {
            if (string.IsNullOrEmpty(s) || HasCyr(s) || _t == null)
                return s;
            // Under PadLang.Off++ (ActChip) _t() returns s unchanged, so
            // lower Off for this one look-up and restore the SAVED value
            // afterwards (never a hardcoded 1: the host may have raised it
            // more than once, and restoring the wrong number silently
            // re-enables translation for the rest of the host's draw).
            int saved = -1;
            if (_off != null)
            {
                saved = (int)_off.GetValue(null);
                if (saved > 0)
                    _off.SetValue(null, 0);
            }
            string tr;
            try
            {
                tr = _t(s);
            }
            finally
            {
                if (saved > 0)
                    _off.SetValue(null, saved);
            }
            return (!string.IsNullOrEmpty(tr) && HasCyr(tr)) ? tr : s;
        }

        // TrLabel result, with the hardcoded chip fallback applied when the
        // dictionary lookup leaves the English label untouched. Logs once
        // per label so the LogOutput shows whether the fallback fired.
        private static string ChipLabel(string s)
        {
            // Known chips: the hardcoded value wins outright. PadLang.T can
            // return a PARTIALLY translated label ("SNOOZE 10 МИН" — the MIN
            // token translated, SNOOZE left English), which HasCyr would
            // accept as success and show the hybrid. The fallback strings
            // mirror ru-mod.txt, so preferring them loses nothing.
            string fb;
            if (ChipFallback.TryGetValue(s, out fb))
            {
                if (ChipLog.Add(s))
                {
                    try { LogW("FieldPad RU Tweaks: chip fallback '" + s + "' -> '" + fb + "'"); }
                    catch { }
                }
                return fb;
            }
            string tr = TrLabel(s);
            return tr;
        }

        // Postfix on PadGfx.SmallText: fires only on the Off++ path (ActChip
        // draws its label with PadLang.Off raised, so SmallTextPrefix — which
        // calls _t() — draws nothing). When Off is not raised the prefix
        // already handled (or correctly skipped) the string, so do nothing.
        // (the SET-chip shift lives inside SmallTextPrefix itself — see its
        // first lines — so no second prefix is needed here.)
        private static void SmallTextOffPostfix(object __instance, int x, int y, string s, int rgb, int maxWidth)
        {
            // No-op now: the Off++ chip labels are suppressed and drawn by
            // SmallTextPrefix itself (see its first block). A postfix redraw
            // would paint Russian over the still-drawn English glyphs.
        }

        // The StockHead TEAM pill is drawn left-aligned at a fixed x in a
        // 90 px pill (PadOs.StockHead): "TEAM ON" / "TEAM +2" / "TEAM OFF".
        // The dictionary values are sentence-case ("Обмен вкл"), but the host
        // upper-cases them because the source is all-caps (PadLang.Case).
        // CasePrefix already returns tr as-is for ru/ru-mod, so the caps must
        // come from somewhere else: TextPrefix/TextWidthPrefix re-look-up the
        // label. De-cap the three TEAM variants here, at the draw, and keep
        // the width patch on the de-capped length so the pill does not clip.
        private static string DecapTeam(string s)
        {
            if (s == null || s.Length < 5 || s[0] != 'О')
                return s;
            if (s == "ОБМЕН ВКЛ" || s.StartsWith("ОБМЕН +"))
                return "Обмен" + s.Substring(5);
            if (s == "ОБМЕН ВЫКЛ")
                return "Обмен выкл";
            return s;
        }


        // NotesPanel draws the grey "SET" chip label at (num7+3, +1) — row+4
        // baseline, i.e. the SAME y as the right-aligned clock at row+4. When
        // the head is long (Russian "Чс: инструкция: …" up to ~250 px), the
        // head text runs under the clock and the two garble ("Задано"+"04:5x"
        // read as one smudge). Shift only the short "SET" label down into the
        // body area (row+12, where the body lines start) — it stays clickable
        // (the Tip/Clicked rect is separate and keeps its own coordinates),
        // and the clock keeps a clean right edge. Matches the exact literal
        // the host passes for both the drawn string and its width.

        // Fits a Russian string into maxWidth px at advance px per char: whole
        // words first ("Количество" in a 40 px slot -> "Колич~"), like the mod's
        // Clip but on the real 5x7 advance instead of the 3x5/bold count.
        private static string FitWords(string s, int maxWidth, int advance, bool allowTilde)
        {
            if (string.IsNullOrEmpty(s))
                return s;
            int maxChars = (maxWidth + 1) / advance;
            if (s.Length <= maxChars)
                return s;
            if (maxChars < 2)
                return null;
            int words = 0;
            for (int i = 0; i < maxChars; i++)
            {
                if (s[i] == ' ')
                    words = i;
            }
            if (allowTilde)
            {
                if (words >= 2)
                    return s.Substring(0, words) + "~";
                return s.Substring(0, maxChars - 1) + "~";
            }
            if (words >= 1)
                return s.Substring(0, words);
            return null;
        }

        private static bool SmallWidthPrefix(string s, ref int __result)
        {
            if (!_small5x7 || string.IsNullOrEmpty(s) || _t == null)
                return true;
            // Must agree with the draw override in SmallTextPrefix: WiStream
            // right-aligns "SETTLED" via SmallWidth(s), so the measured width
            // has to be the override label's, or the label shifts/jumps.
            if ((s == "NOW" || s == "SETTLED") && CallerIsWiStream())
            {
                string lbl = (s == "NOW") ? "Было" : "Станет";
                __result = lbl.Length * 6 - 1;
                return false;
            }
            string tr = _t(s);
            if (!HasCyr(tr))
                return true;
            __result = tr.Length * 6 - 1;
            return false;
        }

        // HazardList draws the verdict banner left-bold and the count
        // ("3 findings" / translated "3 находок") right-aligned on the SAME
        // line of the 220 px panel, with no overlap check. Russian banners
        // (28 chars vs 17 in English, 7 px/char bold) spill under the count:
        // "Смертельно: не снимайте шлем" ends at ~209 px, "3 находок" starts
        // at ~157 px. The count itself adds nothing the list below does not
        // show, so hide it entirely (user decision): blank the string in
        // Text and zero its width in TextWidth, so TextRight draws nothing.
        // Match both the assembled English source and the RU-mod templates
        // ("# finding"/"# findings -> находка/находок") — the latter check
        // also catches the translated form reaching us via TextRight.
        private static readonly Regex FindingsCount = new Regex(@"^\d+ findings?$|^# findings?$|^\d+ наход\w*$", RegexOptions.Compiled);

        private static bool IsFindingsCount(string s)
        {
            // Cheap shape gate before the regex: the count label looks
            // like "12 findings", "# findings" or "12 находок" — trimmed
            // length <= 20 and either a leading digit or '#'. Ordinary
            // captions (the per-frame majority) must not pay a regex.
            if (string.IsNullOrEmpty(s))
                return false;
            string t = s.Trim();
            if (t.Length == 0 || t.Length > 20)
                return false;
            char c0 = t[0];
            if (!((c0 >= '0' && c0 <= '9') || c0 == '#'))
                return false;
            return FindingsCount.IsMatch(t);
        }

        private static bool TextWidthPrefix(string s, ref int __result)
        {
            if (IsFindingsCount(s))
            {
                __result = 0;
                return false;
            }
            string dc = DecapTeam(s);
            if (dc != s)
            {
                __result = dc.Length * 7 - 1; // bold advance, matches TextPrefix __4
                return false;
            }
            return true;
        }

        // PadGfx.Text draws with maxWidth bounds, but callers pass a char count
        // from the 3x5/bold advance: Cyrillic at 6px/char spills past the slot
        // ("Количе" runs into the input box). When the Russian string does not
        // fit, refit it to whole words inside the same pixel budget. Bold text
        // centres via TextCentre with that budget, so a fitting string keeps
        // its exact position; a longer one is trimmed before centring.
        // Stack guard for the Forecast header line: nearest non-plugin,
        // non-Harmony caller is WhatIfPanel. (Simplified copy of the
        // CallerBudgetsIn4pxChars walk; keep the skip rules identical.)
        private static bool CallerIsWhatIfHeader()
        {
            try
            {
                var frames = new System.Diagnostics.StackTrace(1, false).GetFrames();
                if (frames == null)
                    return false;
                foreach (var f in frames)
                {
                    System.Reflection.MethodBase m = f.GetMethod();
                    if (m == null)
                        continue;
                    Type dt = m.DeclaringType;
                    if (dt != null && dt == typeof(Plugin))
                        continue;
                    if (dt != null && dt.FullName != null
                        && dt.FullName.StartsWith("HarmonyLib", StringComparison.Ordinal))
                        continue;
                    return m.Name == "WhatIfPanel";
                }
            }
            catch
            {
            }
            return false;
        }

        // Same stack walk, scoped to the Forecast stream scale (WiStream):
        // only there do NOW/SETTLED become Было/Станет.
        private static bool CallerIsWiStream()
        {
            try
            {
                var frames = new System.Diagnostics.StackTrace(1, false).GetFrames();
                if (frames == null)
                    return false;
                foreach (var f in frames)
                {
                    System.Reflection.MethodBase m = f.GetMethod();
                    if (m == null)
                        continue;
                    Type dt = m.DeclaringType;
                    if (dt != null && dt == typeof(Plugin))
                        continue;
                    if (dt != null && dt.FullName != null
                        && dt.FullName.StartsWith("HarmonyLib", StringComparison.Ordinal))
                        continue;
                    return m.Name == "WiStream";
                }
            }
            catch
            {
            }
            return false;
        }

        // Short-circuit cache over PadLang.T for OUR prefixes. T takes the
        // host lock on every call; the Settings page redraws the same
        // labels every frame, so repeated lookups paid real FPS. Keyed by
        // the exact source string; cleared wholesale past 4000 entries
        // (dynamic device names never stabilise). Only used when
        // PadLang.Off == 0: under Off++ T returns the source unchanged,
        // and callers handle that path separately (ChipLabel).
        private static readonly ConcurrentDictionary<string, string> TCache =
            new ConcurrentDictionary<string, string>();

        // Whole-result cache for TipPrefix. Original Tip() fires every frame
        // while hovering, but the tooltip only appears after 0.35 s (see
        // PadOs.Tooltips: _tipSince); translating on every hover frame paid
        // Tip=680 calls/16.9 ms in the in-mod profiler even though the result
        // is shown once. Translate a given source string once and reuse it.
        // Same gates as TCached: never cache before rules are loaded
        // (identity poisoning, see ApplyRules), never under PadLang.Off>0
        // (ChipLabel path), cleared wholesale on language switch and past
        // 4000 entries (dynamic tips with live values never stabilise).
        private static readonly ConcurrentDictionary<string, string> TipCache =
            new ConcurrentDictionary<string, string>();

        private static string _tipCacheCode;

        private static string _tCacheCode;

        private static string TCached(string s)
        {
            if (string.IsNullOrEmpty(s) || _t == null)
                return s;
            // Pre-load: T's postfix would run ApplyRules against a
            // half-built rule set; mirror ApplyRules' own gate and never
            // cache the result (identity poisoning, see ApplyRules).
            if (!_rulesLoaded)
                return _t(s);
            if (_offGet != null && _offGet() > 0)
                return _t(s);
            // Language switch invalidates everything (the host clears its
            // own cache in Use; ours must follow).
            string code = _code != null ? _code() : null;
            if (code != _tCacheCode)
            {
                _tCacheCode = code;
                TCache.Clear();
            }
            string v;
            if (TCache.TryGetValue(s, out v))
                return v;
            v = _t(s);
            if (v == null)
                return s;
            if (TCache.Count > 4000)
                TCache.Clear();
            TCache[s] = v;
            return v;
        }

        private static void TextPrefix(ref string __2, bool __4, ref int __5)
        {
            try
            {
                if (IsFindingsCount(__2))
                {
                    __2 = "";
                    return;
                }
                // TEAM pill: de-cap before the width fit below (and so the
                // draw itself is sentence-case). TextWidthPrefix matches the
                // same forms so centred/right-aligned draws stay consistent.
                __2 = DecapTeam(__2);
                // Forecast header fix (13.12 night): WhatIfPanel clips
                // device.Name + WiVerb to 70 chars at 4px budgeting and draws
                // it with Text. Our translation is wider in 6px glyphs and
                // used to be refit word-wise, silently cutting the verb tail
                // off the header ("...внешн" with no "Если дверь открывается").
                // Allow this line to use the full panel width instead: the
                // header is one line under the title, a 40px overflow into the
                // (empty) panel background is preferable to a lost verb.
                // Cheap shape gate before the stack walk: the Forecast
                // header is Clip(name + "   " + verb, 70) — a long string
                // (>= 30) whose triple-space separator sits past char 5.
                // Start-menu labels like "Search   F6" (short, separator
                // at 6) must not pay a StackTrace per frame.
                if (__2 != null && __2.Length >= 30 && __2.IndexOf("   ", 5, StringComparison.Ordinal) >= 0 && CallerIsWhatIfHeader())
                {
                    string trH = TCached(__2);
                    if (!string.IsNullOrEmpty(trH) && HasCyr(trH) && trH.Length * 6 - 1 > __5)
                        __5 = trH.Length * 6 - 1;
                }
                if (string.IsNullOrEmpty(__2) || _t == null || __5 == int.MaxValue)
                    return;
                string tr = TCached(__2);
                if (!HasCyr(tr))
                    return;
                int adv = __4 ? 7 : 6;
                if (tr.Length * adv - 1 <= __5)
                    return;
                string fit = FitWords(tr, __5, adv, false);
                if (fit != null)
                    __2 = fit;
            }
            catch
            {
            }
        }

        // Cyrillic that reached the ASCII renderer is a translation: show the
        // English original instead of a transliteration.
        private static bool ShownSmallPrefix(string s, ref string __result)
        {
            __result = _ascii(s);
            return false;
        }

        private static bool AsciiPrefix(string s, ref string __result)
        {
            string en;
            if (!string.IsNullOrEmpty(s) && Rev.TryGetValue(s, out en))
            {
                __result = en;
                return false;
            }
            return true;
        }

        // Russian keeps the capitalisation written in the language file; every
        // other language keeps the mod's own rule (upper-case for caps sources).
        // Both Russian codes count: the author's built-in "ru" (1.7.7+) and our
        // mod "ru-mod" — the latter was missed when the dictionaries split, so
        // every caps-key in our file (Start-menu subtitles etc.) rendered in
        // ALL CAPS until this check learned the new code.
        private static bool CasePrefix(string tr, ref string __result)
        {
            if (_code != null)
            {
                string c = _code();
                if (c == "ru" || c == "ru-mod")
                {
                    __result = tr;
                    return false;
                }
            }
            return true;
        }

        // Strings the game builds at runtime ("Here: 95.54 kPa, 87 % of it.") have no
        // dictionary key. rules.txt next to the dll holds regex -> replacement lines.
        private static readonly List<KeyValuePair<Regex, string>> _rules = new List<KeyValuePair<Regex, string>>();

        // LoadRules builds into a local list and publishes by swapping the
        // list reference, all under _rulesGate. The startup race (main
        // thread + worker both calling TryPatchCoreLocked, with
        // AttemptOnce resetting _patching) used to run LoadRules twice:
        // _rules accumulated 703 entries (352 rules x2), and worse, the
        // first pass could run ApplyRules mid-load and poison RuleCache
        // with untranslated results that were then served forever.
        private static readonly object _rulesGate = new object();
        private static volatile bool _rulesLoaded;

        // Rules sorted once at load (longest pattern first). ApplyRules
        // used to re-sort the whole list on every cache miss — hundreds
        // of regexes re-ordered per frame on new strings (device names,
        // values). Sorting is a load-time property, not a call-time one.
        private static List<KeyValuePair<Regex, string>> _rulesOrdered;

        // Per-rule literal prefilter, parallel to _rulesOrdered: for each
        // pattern the longest literal run that MUST appear in any match
        // (extracted once at load), or null when no safe literal exists
        // (pattern starts with a class/alternation that covers it).
        // ApplyRules skips the regex entirely when the literal is absent
        // from the candidate string — the common case for the ~400 rules
        // against ordinary labels. Semantics unchanged: a rule whose
        // required literal is missing cannot match, by construction.
        private static List<string> _rulesLit;

        private static readonly ConcurrentDictionary<string, string> RuleCache = new ConcurrentDictionary<string, string>();

        private static string SelfDir()
        {
            try
            {
                string d = Path.GetDirectoryName(typeof(Plugin).Assembly.Location);
                if (!string.IsNullOrEmpty(d))
                    return d;
            }
            catch (Exception) { }
            try
            {
                if (_self != null)
                {
                    string d = Path.GetDirectoryName(_self.Info.Location);
                    if (!string.IsNullOrEmpty(d))
                        return d;
                }
            }
            catch (Exception) { }
            return ".";
        }

        // Workshop build: the dictionary ships inside THIS mod (Lang/ru-mod.txt
        // next to the dll). Since FieldPad 1.7.7 the original ships its own
        // Russian (Lang/ru.txt, code "ru"), so ours loads under the separate
        // code "ru-mod": the Start-menu button then reads RU-MOD, the settings
        // list shows "Русский (mod)" from the @name line, and the author's
        // built-in Russian stays untouched. Without the UsePrefix below,
        // PadOs.Frame/Background would call PadLang.Use(S.Lang) every frame,
        // and if a save still holds "ru" our dictionary would never activate
        // even though the user picked it... (see UsePrefix)
        private static void LoadOwnLanguage(Type lang)
        {
            try
            {
                MethodInfo load = lang.GetMethod("Load", BindingFlags.Public | BindingFlags.Static);
                if (load == null)
                {
                    LogW("FieldPad RU Tweaks: PadLang.Load not found");
                    return;
                }
                string p = Path.Combine(SelfDir(), "Lang", "ru-mod.txt");
                if (!File.Exists(p))
                {
                    // fallback for pre-rename installs still carrying ru.txt
                    p = Path.Combine(SelfDir(), "Lang", "ru.txt");
                }
                if (!File.Exists(p))
                {
                    LogW("FieldPad RU Tweaks: no own Lang/ru-mod.txt in " + SelfDir());
                    return;
                }
                load.Invoke(null, new object[] { "ru-mod", File.ReadAllText(p, Encoding.UTF8) });
                LogW("FieldPad RU Tweaks: own ru-mod.txt loaded from " + p);
            }
            catch (Exception e)
            {
                LogW("FieldPad RU Tweaks: own ru-mod.txt failed " + e.Message);
            }
        }

        private static void LoadRules()
        {
            // Idempotent and atomic: concurrent first calls (main thread +
            // worker) must not each append to _rules. Build locally,
            // publish by swapping the reference, set _rulesLoaded last.
            lock (_rulesGate)
            {
                if (_rulesLoaded)
                    return;
                try
                {
                    string dir = SelfDir();
                    string f = Path.Combine(dir, "rules.txt");
                    if (!File.Exists(f))
                    {
                        LogW("FieldPad RU Tweaks: no rules.txt in " + dir);
                        return;
                    }
                    var local = new List<KeyValuePair<Regex, string>>();
                    foreach (string raw in File.ReadAllLines(f, Encoding.UTF8))
                    {
                        string line = raw;
                        if (line.Length == 0 || line[0] == '#')
                            continue;
                        int tab = line.IndexOf('\t');
                        if (tab <= 0)
                            continue;
                        string pat = line.Substring(0, tab);
                        string rep = line.Substring(tab + 1).Replace("\\n", "\n");
                        try
                        {
                            local.Add(new KeyValuePair<Regex, string>(new Regex(pat, RegexOptions.Compiled), rep));
                        }
                        catch (Exception e)
                        {
                            LogW("FieldPad RU Tweaks: bad rule " + pat + " :: " + e.Message);
                        }
                    }
                    if (local.Count == 0)
                    {
                        LogW("FieldPad RU Tweaks: rules.txt parsed 0 rules in " + dir);
                        return;
                    }
                    var ordered = local
                        .OrderByDescending(kv => kv.Key.ToString().Length)
                        .ToList();
                    var lits = new List<string>(ordered.Count);
                    foreach (KeyValuePair<Regex, string> kv in ordered)
                        lits.Add(RequiredLiteral(kv.Key.ToString()));

                    // Publish: swap the list contents in place (readers hold
                    // no snapshot beyond _rulesOrdered/_rulesLit), then open
                    // the gate. _rulesLoaded is volatile and set last, so
                    // ApplyRules never sees a half-built set and never
                    // caches pre-load results.
                    _rules.Clear();
                    _rules.AddRange(local);
                    _rulesOrdered = ordered;
                    _rulesLit = lits;
                    RuleCache.Clear();
                    _rulesLoaded = true;
                    LogW("FieldPad RU Tweaks: rules loaded " + local.Count);
                }
                catch (Exception e)
                {
                    LogW("FieldPad RU Tweaks: rules failed " + e);
                }
            }
        }

        private static string ApplyRules(string s)
        {
            // Not loaded yet: return the string untouched WITHOUT caching.
            // Caching an early untranslated result here poisoned
            // RuleCache for the whole session (the POL tooltip stayed
            // English until restart) because the first pass ran while
            // LoadRules was still adding rules.
            if (!_rulesLoaded)
                return s;
            if (s == null || s.Length == 0)
                return s;
            string cached;
            if (RuleCache.TryGetValue(s, out cached))
                return cached;
            string res = s;
            // Longest patterns first: a specific description template
            // ("BUILD <n> <name> ANYWHERE ON THE WORLD...")
            // must win over the generic "^BUILD <n> <name>$" title rule that
            // is listed earlier in the file. Without this the generic rule
            // replaced the string first (replacement drops the tail into $2)
            // and the description rule never matched afterwards.
            // Sorted once at load (see _rulesOrdered); re-sorting per
            // cache miss cost measurable FPS on new strings each frame.
            List<KeyValuePair<Regex, string>> ordered = _rulesOrdered ?? _rules;
            List<string> lits = _rulesLit;
            for (int i = 0; i < ordered.Count; i++)
            {
                // Prefilter: the pattern's required literal must occur
                // in the candidate, else the regex cannot match. Most
                // rules against most labels die here without regex cost.
                if (lits != null && i < lits.Count)
                {
                    string need = lits[i];
                    if (need != null && !res.Contains(need))
                        continue;
                }
                if (ordered[i].Key.IsMatch(res))
                {
                    res = ordered[i].Key.Replace(res, ordered[i].Value);
                }
            }
            // cache misses too: Text() redraws the same strings every frame
            if (RuleCache.Count > 4000)
                RuleCache.Clear();
            RuleCache[s] = res;
            return res;
        }

        // Longest literal run in a regex pattern that every match must
        // contain, or null when no run is safe to require. Conservative
        // by design: scans for runs of ordinary characters (letters,
        // digits, space, common punctuation); a run ends at any regex
        // metacharacter, and a quantifier (*, +, ?) immediately after a
        // run invalidates that run (the quantified char may be absent).
        // Escapes: \\d-style classes end the run; \\. \\- etc. contribute
        // the escaped char as a literal. Alternation ends the run and,
        // if it appears before any literal, yields null — patterns like
        // "^(A|B) ..." get no prefilter rather than a wrong one.
        private static string RequiredLiteral(string pat)
        {
            if (string.IsNullOrEmpty(pat))
                return null;
            string best = null;
            int i = 0;
            // Anchors at the start do not affect literals.
            if (pat[0] == '^')
                i = 1;
            var run = new System.Text.StringBuilder();
            bool runKilled = false;
            while (i < pat.Length)
            {
                char c = pat[i];
                if (c == '\\' && i + 1 < pat.Length)
                {
                    char n = pat[i + 1];
                    if (n == 'd' || n == 'D' || n == 'w' || n == 'W' || n == 's' || n == 'S' || n == 'b' || n == 'B'
                        || n == 'n' || n == 't' || n == 'r')
                    {
                        // \n \t \r are whitespace classes too: three
                        // tip rules contain a literal "\n" newline, and
                        // treating it as the letter 'n' built a required
                        // literal (".nClick...") that no real string
                        // contains — those translations vanished.
                        FlushRun(run, ref best, runKilled);
                        runKilled = false;
                        i += 2;
                        continue;
                    }
                    // escaped literal char (\\. \\- \\/ \\\\ ...)
                    run.Append(n);
                    i += 2;
                    continue;
                }
                if (c == '*' || c == '+' || c == '?')
                {
                    // previous char may be absent -> run no longer required
                    runKilled = true;
                    i++;
                    continue;
                }
                if (c == '^' || c == '$' || c == '(' || c == ')' || c == '[' || c == ']' || c == '{' || c == '}' || c == '|')
                {
                    // Group/class/quantifier-brace interiors are NOT
                    // required literals: "(YES|NO)" must not yield "YES",
                    // "X{2,3}" must not yield "2,3". Entering any of
                    // ( [ { stops literal collection until the matching
                    // close (depth-counted); the run before it still
                    // counts if it was clean.
                    FlushRun(run, ref best, runKilled);
                    runKilled = false;
                    if (c == '|')
                    {
                        // Alternation outside a group: an earlier-branch
                        // literal is not required by the whole pattern.
                        // Keep a clean pre-'|' run only if long; this is
                        // the same conservative rule as before.
                        return best;
                    }
                    if (c == '(' || c == '[' || c == '{')
                    {
                        char open = c;
                        char close = (c == '(') ? ')' : (c == '[') ? ']' : '}';
                        int depth = 1;
                        i++;
                        bool esc = false;
                        while (i < pat.Length && depth > 0)
                        {
                            char d = pat[i];
                            if (esc) { esc = false; i++; continue; }
                            if (d == '\\') { esc = true; i++; continue; }
                            if (d == open) depth++;
                            else if (d == close) depth--;
                            i++;
                        }
                        // A run must not span a group/class: "FOO (BAR) QUX"
                        // holds "FOO " and " QUX" separately, never the
                        // concatenation. Flush (already empty here, the
                        // pre-group run was flushed on entry) and reset
                        // the killed flag so the next run starts clean.
                        FlushRun(run, ref best, runKilled);
                        runKilled = false;
                        continue;
                    }
                    i++;
                    continue;
                }
                if (c == '.')
                {
                    FlushRun(run, ref best, runKilled);
                    runKilled = false;
                    i++;
                    continue;
                }
                run.Append(c);
                i++;
            }
            FlushRun(run, ref best, runKilled);
            return best;
        }

        private static void FlushRun(System.Text.StringBuilder run, ref string best, bool killed)
        {
            // Threshold 3, not 2: two-char literals ("H$", " %") are
            // cheap to test but wrong more often on edge patterns; the
            // prefilter pays off on distinctive literals anyway.
            if (run.Length >= 3 && !killed)
            {
                string r = run.ToString();
                if (best == null || r.Length > best.Length)
                    best = r;
            }
            run.Length = 0;
        }

        private static void TPostfix(string s, ref string __result, bool __runOriginal)
        {
            if (!__runOriginal || string.IsNullOrEmpty(s) || __result == null)
                return;
            if (__result == s)
            {
                __result = ApplyRules(s);
                return;
            }
            if (Rev.Count > 20000)
                Rev.Clear();
            Rev[__result] = s;
        }

        // Logic-type names (Power, Pressure, Lock, RatioOxygen, ...) are IC10
        // identifiers: chips accept only the English enum names. The scanner
        // lists draw them via Text(logicLine.Name), so the dictionary used
        // to translate some ("Питание") and leave others English. Suppress
        // translation only for those list draws; the same words as ordinary
        // captions elsewhere (atmos analyzer, calculators, room scan) stay
        // Russian. Detection is a [ThreadStatic] depth counter set by
        // prefixes on ScanValueView/NetLinkView/OverridePanel themselves —
        // NOT a stack walk. The in-mod profiler proved the walk costs
        // ~12.5 us per T() call on single-token captions, which dominate
        // dense pages (Start menu: T=17833 calls/223 ms per sec, the single
        // biggest cost of the mod). All tablet draws run on the main thread
        // in one synchronous burst, so a thread-local flag set for the
        // duration of those three methods is exact. Depth (not a bool)
        // keeps a nested list-draw inside another one correct.
        [System.ThreadStatic]
        private static int _logicListDepth;

        private static void LogicListEnter()
        {
            _logicListDepth++;
        }

        private static void LogicListExit()
        {
            if (_logicListDepth > 0)
                _logicListDepth--;
        }

        private static bool CallerIsLogicNameList()
        {
            return _logicListDepth > 0;
        }

        private static void LogicListPrefix()
        {
            LogicListEnter();
        }

        private static void LogicListPostfix()
        {
            LogicListExit();
        }

        // Patch the three logic-name list draws so TPrefix can suppress
        // translation by the ThreadStatic flag instead of walking the stack.
        // Signatures (decompile of SDSFieldPad): ScanValueView(DeviceInfo,int),
        // NetLinkView(LinkInfo,int), OverridePanel(DeviceInfo,int,int,int,int,bool).
        // All are private PadMod.PadOs instance methods; resolve by name on
        // PadOs so this stays robust if the mod renames its internal types.
        private void BindLogicListPatches(Type os)
        {
            string[] names = { "ScanValueView", "NetLinkView", "OverridePanel" };
            foreach (string name in names)
            {
                MethodInfo found = null;
                Type[] paramTypes = null;
                foreach (MethodInfo cand in os.GetMethods(BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance))
                {
                    if (cand.Name != name)
                        continue;
                    found = cand;
                    paramTypes = Array.ConvertAll(cand.GetParameters(), p => p.ParameterType);
                    break;
                }
                if (found == null)
                {
                    Logger.LogWarning("FieldPad RU Tweaks: logic-list method not found: " + name);
                    continue;
                }
                _harmony.Patch(found,
                    new HarmonyMethod(M(nameof(LogicListPrefix))),
                    new HarmonyMethod(M(nameof(LogicListPostfix))));
                Logger.LogInfo("FieldPad RU Tweaks: patched logic-list " + name
                    + "(" + (paramTypes != null ? paramTypes.Length : -1) + " args)");
            }
        }

        private static bool TPrefix(string s, ref string __result)
        {
            try
            {
                // Suppress translation for short single-token captions while one of
                // the logic-name list draws (ScanValueView/NetLinkView/OverridePanel)
                // is running: _logicListDepth is set by prefixes on those three
                // methods (see LogicListEnter), so this is an O(1) check with no
                // stack walk. The shape pre-filter still rejects ordinary captions
                // with spaces/punctuation before the flag is even consulted.
                if (!string.IsNullOrEmpty(s) && s.Length <= 32 && !HasCyr(s)
                    && IsLogicIdentifierShape(s) && CallerIsLogicNameList())
                {
                    __result = s;
                    return false; // skip the original: draw the IC10 name as-is
                }
            }
            catch
            {
            }
            return true;
        }

        // Single-token ASCII identifier shape: letter followed by
        // letters/digits/underscore. Enum logic names match this;
        // captions and sentences do not.
        private static bool IsLogicIdentifierShape(string s)
        {
            if (s.Length == 0)
                return false;
            char c0 = s[0];
            if (!((c0 >= 'A' && c0 <= 'Z') || (c0 >= 'a' && c0 <= 'z') || c0 == '_'))
                return false;
            for (int i = 1; i < s.Length; i++)
            {
                char c = s[i];
                if (!((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z')
                    || (c >= '0' && c <= '9') || c == '_'))
                    return false;
            }
            return true;
        }

        // PadOs.Frame/Background call PadLang.Use(S.Lang) every frame. Once the
        // user picked our "ru-mod" in settings, S.Lang holds "ru-mod" and the
        // original Use activates our dictionary by itself. This prefix only
        // guards the transition: if the CURRENT code is already ru-mod but the
        // caller asks for "ru" (a save written before the split, where "ru"
        // meant our dictionary), keep ru-mod instead of silently switching to
        // the author's built-in Russian. A deliberate switch to "ru" from the
        // settings list goes through the same Use("ru") call, so the user
        // would have to pick ru-mod again — but the per-frame restore makes a
        // deliberate pick impossible to distinguish from the restore. Trade-off
        // accepted: our language, once active, sticks until changed in
        // settings to something else (en/de/fr also pass through untouched).
        private static void UsePrefix(ref string __0)
        {
            try
            {
                if (__0 == "ru" && _code != null && _code() == "ru-mod")
                    __0 = "ru-mod";
            }
            catch
            {
            }
        }

        // Tooltips are built by joining pieces ("Here: " + kPa + " kPa, " + pct + " % of it.")
        // and then wrapped line by line, so a dictionary key never matches. Fix the whole
        // string once, before it is wrapped.
        private static void NameOfPostfix(ref string __result)
        {
            if (_t == null || string.IsNullOrEmpty(__result))
                return;
            try
            {
                string v = _t(__result);
                // Item names are also glued into descriptions ("OUR STOCK OF " + name)
                // and into "SUPPLY <n> <name>" titles. Keep the translated name, but
                // do NOT upper-case it here: PadLang.Case() already leaves ru text
                // as written, and the title rules in rules.txt produce the final
                // casing. Many()/OneOf() are patched separately below, so the
                // English plural logic no longer runs on Russian text at all.
                if (!string.IsNullOrEmpty(v))
                    __result = v;
            }
            catch
            {
            }
        }

        // EntJobs.OneOf/Many build the singular/plural by trimming/adding English
        // "S". On a Russian name that produced "ФИТОЛАМПЫS" and "ФИТОЛАМП" (n=1).
        // Replace both with the dictionary name and a simple Cyrillic plural rule:
        // names already ending in a plural-looking letter (Ы/И/А/Я/О/Е/У/Ю) are
        // returned unchanged; otherwise append Ы (or И after a hard consonant is
        // wrong, so use Ы for most, И after Г/К/Х/Ж/Ч/Ш/Щ).
        // OneOf receives the *good id* ("furnace", "ItemIronOre"), not the display
        // name (verified in EntRules.OneOf: it calls NameOf(id) first). So resolve
        // id -> English name -> Russian name, then do a Russian singular. For goods
        // already in plural form (Фабрикаторы, Печи) the dictionary singular key
        // ("ФАБРИКАТОР", "Печь") wins when present; otherwise fall back to ending.
        // Goods whose dictionary form is already singular (Уголь, Рис, Соевые бобы)
        // are returned unchanged.
        private static readonly Dictionary<string, string> SingularMap = new Dictionary<string, string>
        {
            { "FABRICATORS", "Фабрикатор" }, { "FURNACES", "Печь" }, { "GROW LIGHTS", "Фитолампа" },
            { "SOLAR PANELS", "Солнечная панель" }, { "WIND TURBINES", "Ветрогенератор" },
            { "STATION BATTERIES", "Аккумуляторная батарея" }, { "HYDROPONICS TRAYS", "Гидропонный лоток" },
            { "AIRLOCKS", "Дверь шлюза" }, { "COMPUTERS", "Компьютер" }, { "GENERATORS", "Генератор" },
            { "VENDING MACHINES", "Торговый автомат" }, { "IRON INGOTS", "Железный слиток" },
            { "COPPER INGOTS", "Медный слиток" }, { "STEEL INGOTS", "Стальной слиток" },
            { "SILICON INGOTS", "Кремниевый слиток" }, { "GOLD INGOTS", "Золотой слиток" },
            { "SILVER INGOTS", "Серебряный слиток" }, { "SOLDER INGOTS", "Припойный слиток" },
            { "IRON SHEETS", "Железный лист" }, { "STEEL SHEETS", "Стальной лист" },
            { "IRON FRAMES", "Железная рама" }, { "STEEL FRAMES", "Стальная рама" },
        };

        private static bool OneOfPrefix(string __0, ref string __result)
        {
            if (_t == null || string.IsNullOrEmpty(__0))
                return true;
            try
            {
                string en = EnglishNameOf(__0);
                if (en == null)
                    en = __0;
                string baseName = RussianNameOf(en);
                if (baseName == null)
                    return true;
                string sing;
                if (en != null && SingularMap.TryGetValue(en.ToUpperInvariant(), out sing))
                    __result = sing;
                else
                    __result = SingularRu(baseName);
                return false;
            }
            catch
            {
                return true;
            }
        }

        private static void ManyArgsPrefix(ref string __0, ref int __1)
        {
            if (__0 == null || __1 <= 1)
                return;
            try
            {
                string en = EnglishNameOf(__0);
                if (en == null)
                    en = __0;
                string baseName = RussianNameOf(en);
                if (baseName == null)
                    return;
                __0 = PluralRu(baseName);
                __1 = 1;
            }
            catch
            {
            }
        }

        // EntRules.NameOf(id) resolves a good id ("furnace", "ItemIronOre",
        // "ItemKitChuteUmbilical") to its English display name. Reuse it via the
        // reflected _t? No: _t translates a key, it does not resolve ids. We
        // keep a direct call through a cached MethodInfo filled at patch time
        // is overkill; instead match the id against the known Goods table
        // (EntRules.Goods) reconstructed in EnglishNameTable below.
        private static string EnglishNameOf(string id)
        {
            if (string.IsNullOrEmpty(id))
                return null;
            string en;
            return EnglishNameTable.TryGetValue(id, out en) ? en : null;
        }

        private static readonly Dictionary<string, string> EnglishNameTable = new Dictionary<string, string>
        {
            { "ItemIronOre", "IRON ORE" }, { "ItemCopperOre", "COPPER ORE" }, { "ItemCoalOre", "COAL" },
            { "ItemIce", "WATER ICE" }, { "ItemSiliconOre", "SILICON ORE" }, { "ItemGoldOre", "GOLD ORE" },
            { "ItemSilverOre", "SILVER ORE" }, { "ItemLeadOre", "LEAD ORE" }, { "ItemNickelOre", "NICKEL ORE" },
            { "ItemIronIngot", "IRON INGOTS" }, { "ItemCopperIngot", "COPPER INGOTS" }, { "ItemSteelIngot", "STEEL INGOTS" },
            { "ItemSiliconIngot", "SILICON INGOTS" }, { "ItemGoldIngot", "GOLD INGOTS" }, { "ItemSilverIngot", "SILVER INGOTS" },
            { "ItemLeadIngot", "LEAD INGOTS" }, { "ItemNickelIngot", "NICKEL INGOTS" }, { "ItemSolderIngot", "SOLDER INGOTS" },
            { "ItemConstantanIngot", "CONSTANTAN INGOTS" }, { "ItemElectrumIngot", "ELECTRUM INGOTS" },
            { "ItemInvarIngot", "INVAR INGOTS" }, { "ItemAstroloyIngot", "ASTROLOY INGOTS" },
            { "ItemHastelloyIngot", "HASTELLOY INGOTS" }, { "ItemInconelIngot", "INCONEL INGOTS" },
            { "ItemStelliteIngot", "STELLITE INGOTS" }, { "ItemWaspaloyIngot", "WASPALOY INGOTS" },
            { "ItemIronSheets", "IRON SHEETS" }, { "ItemSteelSheets", "STEEL SHEETS" },
            { "ItemPlasticSheets", "PLASTIC SHEETS" }, { "ItemGlassSheets", "GLASS SHEETS" },
            { "ItemCableCoil", "CABLE COILS" }, { "ItemIronFrames", "IRON FRAMES" }, { "ItemSteelFrames", "STEEL FRAMES" },
            { "ItemTomato", "TOMATOES" }, { "ItemPotato", "POTATOES" }, { "ItemCorn", "CORN" },
            { "ItemWheat", "WHEAT" }, { "ItemRice", "RICE" }, { "ItemSoybean", "SOYBEANS" },
            { "ItemPumpkin", "PUMPKINS" }, { "ItemMushroom", "MUSHROOMS" }, { "ItemTomatoSoup", "TOMATO SOUP" },
            { "ItemBreadLoaf", "BREAD LOAVES" }, { "ItemPumpkinPie", "PUMPKIN PIES" },
            { "ItemIntegratedCircuit10", "IC10 CHIPS" }, { "ItemKitSolarPanel", "SOLAR PANEL KITS" },
            { "ItemKitBattery", "BATTERY KITS" }, { "ItemUraniumOre", "URANIUM ORE" },
            { "ItemCobaltOre", "COBALT ORE" }, { "ItemBiomass", "BIOMASS" }, { "ItemOxite", "OXITE ICE" },
            { "ItemVolatiles", "VOLATILES ICE" }, { "ItemNitrice", "NITRICE" },
            { "solar", "SOLAR PANELS" }, { "wind", "WIND TURBINES" }, { "battery", "STATION BATTERIES" },
            { "hydro", "HYDROPONICS TRAYS" }, { "growlight", "GROW LIGHTS" }, { "airlock", "AIRLOCKS" },
            { "furnace", "FURNACES" }, { "printer", "FABRICATORS" }, { "vending", "VENDING MACHINES" },
            { "generator", "GENERATORS" }, { "pad", "LANDING PAD" }, { "dish", "SATELLITE DISH" },
            { "computer", "COMPUTERS" }, { "deepminer", "DEEP MINER" }, { "kwh", "ENERGY EXPORTED" },
        };

        private static string RussianNameOf(string english)
        {
            if (_t == null || string.IsNullOrEmpty(english))
                return null;
            string v = _t(english);
            return (!string.IsNullOrEmpty(v) && HasCyr(v)) ? v : null;
        }

        private static string PluralRu(string s)
        {
            if (string.IsNullOrEmpty(s))
                return s;
            char last = char.ToUpperInvariant(s[s.Length - 1]);
            if (last == 'Ы' || last == 'И' || last == 'А' || last == 'Я'
                || last == 'О' || last == 'Е' || last == 'У' || last == 'Ю'
                || last == 'S')
                return s;
            if (last == 'Г' || last == 'К' || last == 'Х' || last == 'Ж'
                || last == 'Ч' || last == 'Ш' || last == 'Щ')
                return s + "И";
            return s + "Ы";
        }

        private static string SingularRu(string s)
        {
            // Many plural dictionary forms do NOT come from dropping Ы/И:
            // Печи -> Печь, Фабрикаторы -> Фабрикатор, Ветрогенераторы -> Ветрогенератор.
            // Only known-irregular endings are handled here; everything else is
            // returned unchanged (the SingularMap in OneOfPrefix covers the
            // common build/ingot goods explicitly).
            if (string.IsNullOrEmpty(s) || s.Length < 3)
                return s;
            if (s.EndsWith("ЧИ", StringComparison.OrdinalIgnoreCase))
            {
                string stem = s.Substring(0, s.Length - 2);
                // "Печи" -> "Печь", "ПЕЧИ" -> "Печь", "печи" -> "печь": suffix is
                // always lowercase "чь"; never produce mixed case like "ПеЧь".
                bool allUpper = stem.Length > 0;
                for (int i = 0; i < stem.Length; i++)
                    if (char.IsLetter(stem[i]) && !char.IsUpper(stem[i])) { allUpper = false; break; }
                if (allUpper)
                    stem = stem.Substring(0, 1) + stem.Substring(1).ToLowerInvariant();
                return stem + "чь";
            }
            if (s.EndsWith("Ы", StringComparison.OrdinalIgnoreCase) && s.Length > 4)
                return s.Substring(0, s.Length - 1);
            return s;
        }

        // Wrap() counts characters to decide the breaks, then the line is drawn
        // in Russian (6 px/char) and would spill past the panel, so translate
        // BEFORE wrapping. The char budget of many callers is already in 6 px
        // chars ((w-20)/6): HazardList passes (w-20)/6, but an old blanket
        // "*4/6" there cut the advice column to half width (7 short lines).
        // The 4-to-6 shrink is only correct for callers that budget in 3x5-font
        // chars ((w-12)/4), where the wrapped lines are drawn with SmallText:
        // without the shrink the Russian lines run onto the next block.
        //
        // The divisor cannot be recovered from the budget value, so ask the
        // caller: walk the stack for the nearest frame outside this class and
        // look at its name. The set below is the per-call-site map of PadOs.Wrap
        // (decompiled 3820568523): methods whose ONLY Wrap budget is /4, plus
        // the /4 sites of mixed methods are excluded — DbDetail's /7 title and
        // /4 body lines share one method, so name alone cannot tell them apart;
        // the shrink there is applied to the /7 call too, which is harmless
        // (bold title at 7px, budget shrunk by 4/6 just wraps a title earlier).
        // ContractsApp/DsProjects/EnLetter mix /6 and /4: they keep the budget
        // unshrunk, and any /4 line that overflows is refit word-wise at draw
        // by SmallTextPrefix/TextPrefix instead of spilling.
        //
        // Guard against a second pass: if the input is already translated
        // (Cyrillic), leave both text and budget untouched. That makes the
        // prefix idempotent even if Harmony ever installs it twice.
        private static readonly HashSet<string> FourPxWrapCallers = new HashSet<string>
        {
            "DbMine", "DbDispatch", "DsCodeTab", "DsDeviceList", "DsGalModal",
            "DsInspector", "DsVarEditor", "DsWatchPicker", "EcDetail", "EcStepRow",
            "EfDebt", "EfSummary", "EmOverview", "EmailView", "EnCloseCo",
            "EnDuties", "EnDutyDetail", "EnFreightPanel", "EnIndustryTab",
            "EnInvitePanel", "EnPartners", "EnRanking", "EnRegister", "PaperDoc",
            "StoreLines", "DbDetail", "EnDetailBody", "EnCv"
        };
        private static void WrapPrefix(ref string __0, ref int __1)
        {
            if (string.IsNullOrEmpty(__0) || HasCyr(__0))
                return;
            try
            {
                string tr = _t != null ? _t(__0) : __0;
                if (string.IsNullOrEmpty(tr) || tr == __0)
                    tr = ApplyRules(__0);
                if (string.IsNullOrEmpty(tr))
                    return;
                // Contract detail body: Describe() sentences arrive
                // ALL-CAPS and PadLang.T may serve a cached caps variant
                // (the Case bypass only runs on a fresh lookup). The
                // dictionary translations are sentence-case, so lower
                // an all-caps Cyrillic result for DbDetail draws only;
                // Latin acronyms (SDS, UTOPIA...) stay untouched.
                // The stack walk runs only for Cyrillic results (never
                // for plain-English wraps), and one walk serves both
                // this and the budget shrink below. Even then, walk only
                // when a decision can actually change: the decap applies
                // only to ALL-CAPS Cyrillic (the common sentence-case
                // translation makes it a no-op), and the /4 budget shrink
                // matters only for long wraps — a short string fits its
                // budget either way. Ordinary short captions skip the
                // walk entirely.
                if (!HasCyr(tr))
                    return;
                __0 = tr;
                bool needsDecap = IsAllCapsCyrBody(tr);
                if (!needsDecap && tr.Length <= 40)
                    return;
                string wrapCaller = WrapCallerName();
                if (wrapCaller == "DbDetail")
                    __0 = DecapBody(tr);
                if (wrapCaller != null && FourPxWrapCallers.Contains(wrapCaller))
                    __1 = Math.Max(8, __1 * 4 / 6);
            }
            catch
            {
            }
        }

        // True when DecapBody would actually change the string: at least
        // one uppercase Cyrillic letter and no lowercase Cyrillic letter.
        // Cheap linear scan, no allocation — gates the WrapPrefix stack
        // walk (sentence-case translations are the vast majority).
        private static bool IsAllCapsCyrBody(string s)
        {
            if (string.IsNullOrEmpty(s))
                return false;
            bool anyUpper = false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c >= '\u0400' && c <= '\u04FF')
                {
                    if (char.IsLower(c))
                        return false;
                    anyUpper = true;
                }
            }
            return anyUpper;
        }

        // Lower an ALL-CAPS Cyrillic sentence to sentence case: capitals
        // after ". " (and the first letter) are restored, Latin letters
        // are never touched (SDS, UTOPIA DEPOT, CR stay as-is). Strings
        // that are not all-caps Cyrillic pass through unchanged.
        private static string DecapBody(string s)
        {
            if (string.IsNullOrEmpty(s))
                return s;
            bool anyCyrUpper = false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c >= '\u0400' && c <= '\u04FF')
                {
                    if (char.IsLower(c))
                        return s; // already mixed case
                    anyCyrUpper = true;
                }
            }
            if (!anyCyrUpper)
                return s;
            char[] a = s.ToCharArray();
            bool capNext = true;
            for (int i = 0; i < a.Length; i++)
            {
                char c = a[i];
                if (char.IsLetter(c))
                {
                    if (c >= '\u0400' && c <= '\u04FF')
                        a[i] = capNext ? char.ToUpperInvariant(c) : char.ToLowerInvariant(c);
                    capNext = false;
                }
                else if ((c == '.' || c == '!' || c == '?') && i + 1 < a.Length && a[i + 1] == ' ')
                {
                    // sentence break only on ". " — decimals ("14.525")
                    // and "5. THE MOON" must not capitalise what follows
                    capNext = true;
                }
                else if (c == '\n')
                {
                    capNext = true;
                }
            }
            return new string(a);
        }

        // Name of the nearest caller frame outside this class / Harmony
        // (same skip rules as the other CallerIs* walks). WrapPrefix uses
        // ONE walk for both the DbDetail decap and the /4 budget shrink;
        // walking twice per Wrap call measurably cost FPS.
        private static string WrapCallerName()
        {
            try
            {
                var frames = new System.Diagnostics.StackTrace(1, false).GetFrames();
                if (frames == null)
                    return null;
                foreach (var f in frames)
                {
                    System.Reflection.MethodBase m = f.GetMethod();
                    if (m == null)
                        continue;
                    Type dt = m.DeclaringType;
                    if (dt != null && dt == typeof(Plugin))
                        continue;
                    if (dt != null && dt.FullName != null
                        && dt.FullName.StartsWith("HarmonyLib", StringComparison.Ordinal))
                        continue;
                    // the patched Wrap itself sits between the prefix and
                    // its caller; DbDetail is the frame after it
                    if (dt != null && dt.Name == "PadOs" && m.Name == "Wrap")
                        continue;
                    return m.Name;
                }
            }
            catch
            {
            }
            return null;
        }

        // True when the nearest caller frame of PadOs.Wrap budgets its width in
        // 3x5-font chars (/4). Those callers draw the wrapped lines with
        // SmallText, so a Russian line at 6px advance needs the budget shrunk
        // instead of overflowing into the next block.
        private static bool CallerBudgetsIn4pxChars()
        {
            try
            {
                var frames = new System.Diagnostics.StackTrace(1, false).GetFrames();
                if (frames == null)
                    return false;
                foreach (var f in frames)
                {
                    System.Reflection.MethodBase m = f.GetMethod();
                    if (m == null)
                        continue;
                    Type dt = m.DeclaringType;
                    if (dt != null && dt == typeof(Plugin))
                        continue;
                    if (dt != null && dt.FullName != null
                        && dt.FullName.StartsWith("HarmonyLib", StringComparison.Ordinal))
                        continue;
                    return FourPxWrapCallers.Contains(m.Name);
                }
            }
            catch
            {
            }
            return false;
        }

        private static void TipPrefix(ref string __4)
        {
            if (string.IsNullOrEmpty(__4))
                return;
            // Whole-result cache: the same tooltip text is re-presented every
            // hover frame; the translation is computed once per distinct
            // source string. Skip caching entirely under the same unsafe
            // conditions as TCached (before rules load, while Off>0).
            bool cacheable = _rulesLoaded && !(_offGet != null && _offGet() > 0);
            if (cacheable)
            {
                string code = _code != null ? _code() : null;
                if (code != _tipCacheCode)
                {
                    _tipCacheCode = code;
                    TipCache.Clear();
                }
                string cached;
                if (TipCache.TryGetValue(__4, out cached))
                {
                    __4 = cached;
                    return;
                }
            }
            string src = __4;
            try
            {
                string bar = TranslateTaskBarTip(__4);
                if (!string.IsNullOrEmpty(bar))
                {
                    // Consolidated 1.1.8: the taskbar path used to skip rules,
                    // so "Почему: ..." tails and other assembled sentences
                    // stayed English. Run the same picture as the other
                    // branches now (dictionary already done inside).
                    __4 = ApplyRules(bar);
                    return;
                }
                // Split first, translate second: hazard titles are translated by
                // TextPrefix BEFORE Tip() is called, so a whole-string lookup on
                // "Мало кислорода (0.03 кПа).\nMostly carbon dioxide..." can
                // never match. TranslateComposite handles only the untranslated
                // (English) parts and leaves Cyrillic parts alone.
                string joined = TranslateComposite(__4);
                if (!string.IsNullOrEmpty(joined))
                {
                    __4 = ApplyRules(joined);
                    return;
                }
                string tr = _t != null ? _t(__4) : __4;
                if (string.IsNullOrEmpty(tr))
                    tr = __4;
                __4 = ApplyRules(tr);
            }
            catch
            {
                __4 = ApplyRules(__4);
            }
            finally
            {
                if (cacheable && !string.IsNullOrEmpty(__4))
                {
                    if (TipCache.Count > 4000)
                        TipCache.Clear();
                    TipCache[src] = __4;
                }
            }
        }

        // The taskbar group tooltip is assembled in code
        // (GroupNames[j] + ": " + comma-joined Title()s + tail), and Title()
        // returns raw English. PadLang.Find splits on ": " only once, so the
        // app list inside stays English ("Датчики: Atmos Analyzer, ...").
        // Translate each list item through the dictionary here; the tail
        // sentences ("Click to pick one of them." / "Click to open X, click
        // again for the list.") already have rules and go through
        // ApplyRules. Returns null when the string is not a group tooltip.
        private static string TranslateTaskBarTip(string s)
        {
            try
            {
                int nl = s.IndexOf("\n", StringComparison.Ordinal);
                if (nl < 0)
                    return null;
                int colon = s.IndexOf(": ", StringComparison.Ordinal);
                if (colon <= 0 || colon > nl)
                    return null;
                string head = s.Substring(0, colon);
                string headRu = _t != null ? _t(head) : head;
                if (headRu == null)
                    return null;
                // The SDS group head stays "SDS" in the dictionary (no
                // Cyrillic), so HasCyr alone would let its list through
                // untranslated. Require the head to be a known group title,
                // translated or the SDS acronym itself.
                if (!HasCyr(headRu) && head != "SDS")
                    return null;
                string listPart = s.Substring(colon + 2, nl - colon - 2);
                if (listPart.EndsWith(".", StringComparison.Ordinal))
                    listPart = listPart.Substring(0, listPart.Length - 1);
                string tail = s.Substring(nl + 1);
                string[] items = listPart.Split(new[] { ", " }, StringSplitOptions.None);
                for (int i = 0; i < items.Length; i++)
                {
                    string it = items[i].Trim();
                    string tr = _t != null ? _t(it) : it;
                    if (!string.IsNullOrEmpty(tr))
                        items[i] = tr;
                }
                string tailRu = ApplyRules(tail);
                // "Клик - открыть App Library, ...": the app name inside the
                // tail stays English after ApplyRules, so translate it via
                // the dictionary too.
                Match mOpen = Regex.Match(tailRu, @"^Клик - открыть (.+), ещё клик - список\.$");
                if (mOpen.Success && _t != null)
                {
                    string appRu = _t(mOpen.Groups[1].Value.Trim());
                    if (!string.IsNullOrEmpty(appRu) && HasCyr(appRu))
                        tailRu = "Клик - открыть " + appRu + ", ещё клик - список.";
                }
                return headRu + ": " + string.Join(", ", items) + ".\n" + tailRu;
            }
            catch
            {
            }
            return null;
        }

        // Splits a code-built tooltip on ".\n" or " — " and translates each part
        // through the dictionary (then rules). Returns null when nothing was
        // translated, so the caller keeps the original string.
        private static string TranslateComposite(string s)
        {
            try
            {
                string[] seps = new[] { ".\n", " — " };
                foreach (string sep in seps)
                {
                    if (s.IndexOf(sep, StringComparison.Ordinal) < 0)
                        continue;
                    string[] parts = s.Split(new[] { sep }, StringSplitOptions.None);
                    bool any = false;
                    for (int i = 0; i < parts.Length; i++)
                    {
                        string p = parts[i].Trim();
                        if (p.Length == 0)
                            continue;
                        if (HasCyr(p))
                        {
                            // Already translated (hazard title): keep as-is.
                            parts[i] = p;
                            continue;
                        }
                        string t = _t != null ? _t(p) : null;
                        if (string.IsNullOrEmpty(t) || t == p)
                            t = ApplyRules(p);
                        if (!string.IsNullOrEmpty(t) && t != p)
                        {
                            parts[i] = t;
                            any = true;
                        }
                        else
                        {
                            parts[i] = p;
                        }
                    }
                    return any ? string.Join(sep, parts) : null;
                }
            }
            catch
            {
            }
            return null;
        }

        // HudAuto.Where returns a runtime-assembled prompt ("THIRSTY 11%: WATER ON YOU: ...")
        // that never goes through PadLang.T, so expand it via dictionary + rules afterwards.
        private static void HudWherePostfix(ref string __result)
        {
            if (string.IsNullOrEmpty(__result))
                return;
            try
            {
                string tr = TranslateWithRules(__result);
                if (!string.IsNullOrEmpty(tr))
                    __result = tr;
            }
            catch
            {
            }
        }

        // Dictionary first; if that left English, run the rules on the ORIGINAL
        // string exactly once. Running rules on an already-translated result
        // lets a short catch-all (e.g. "^THIRSTY ...$" -> "Жажда") erase the
        // details the long rule just produced.
        private static string TranslateWithRules(string s)
        {
            if (string.IsNullOrEmpty(s))
                return s;
            string tr = _t != null ? _t(s) : s;
            if (string.IsNullOrEmpty(tr) || tr == s)
                return ApplyRules(s);
            return tr;
        }

        // WiNotesPrefix: translate every note in the outcome before WiNotes
        // cuts it into at most two lines. WiNote is a class with public fields
        // (Level/Text/Side), so mutating Text in place is safe and visible to
        // the original body. Already-Russian notes are skipped (idempotent).
        private static void WiNotesPrefix(object __4)
        {
            if (__4 == null)
                return;
            try
            {
                FieldInfo fNotes = __4.GetType().GetField("Notes", BindingFlags.Public | BindingFlags.Instance);
                if (fNotes == null)
                    return;
                System.Collections.IList notes = fNotes.GetValue(__4) as System.Collections.IList;
                if (notes == null)
                    return;
                for (int i = 0; i < notes.Count; i++)
                {
                    object note = notes[i];
                    if (note == null)
                        continue;
                    FieldInfo fText = note.GetType().GetField("Text", BindingFlags.Public | BindingFlags.Instance);
                    if (fText == null)
                        continue;
                    string cur = fText.GetValue(note) as string;
                    if (string.IsNullOrEmpty(cur) || HasCyr(cur))
                        continue;
                    string tr = TranslateWithRules(cur);
                    if (!string.IsNullOrEmpty(tr) && tr != cur)
                        fText.SetValue(note, tr);
                }
            }
            catch
            {
            }
        }

        // HudAuto.Banners fills List<HudRow> with Name = Title + Value ("THIRSTY 11%")
        // and Value = Where(i). Translate both fields after the list is built.
        private static void HudBannersPostfix(object __1)
        {
            if (__1 == null)
                return;
            try
            {
                System.Collections.IList list = __1 as System.Collections.IList;
                if (list == null)
                    return;
                for (int i = 0; i < list.Count; i++)
                {
                    object row = list[i];
                    if (row == null)
                        continue;
                    Type rt = row.GetType();
                    FieldInfo fName = rt.GetField("Name", BindingFlags.Public | BindingFlags.Instance);
                    FieldInfo fVal = rt.GetField("Value", BindingFlags.Public | BindingFlags.Instance);
                    if (fName != null)
                    {
                        string cur = fName.GetValue(row) as string;
                        string tr = TranslateWithRules(cur);
                        if (!string.IsNullOrEmpty(tr) && tr != cur)
                            fName.SetValue(row, tr);
                    }
                    if (fVal != null)
                    {
                        string cur = fVal.GetValue(row) as string;
                        string tr = TranslateWithRules(cur);
                        if (!string.IsNullOrEmpty(tr) && tr != cur)
                            fVal.SetValue(row, tr);
                    }
                    // HudRow is a struct: write the mutated copy back.
                    list[i] = row;
                }
            }
            catch
            {
            }
        }

        // Only the suit-header UNPLUG button: AppSuit passes x = W-200 = 440, y = 38,
        // w = 84, h = 18. Move it 24 px left so the right-aligned Russian caption
        // "Кабель: задний порт" (3 chars longer than "CABLE: BACK PORT") is not
        // covered by it. The other UnplugButton call (AppLinkBody, 88x20) is untouched.
        // PadApp order: Atmos, Scanner, Network, Rooms, Link, Library, Watch, Notes,
        // Tools, Settings, Sync, Waypoints, Emergency, Suit, Hud, Plants, Camera,
        // Support, Manual, Mining, Store, Comms, Maint, Flow, Radio, Map, Hotkeys, Usb, Home.
        // Short labels must fit 6 chars at 6 px in the 37 px caption slot.
        private static readonly string[] TaskShortRu = new string[29]
        {
            "Газ", "Скан", "Сеть", "Комн", "Связь", "Код", "Смотр", "Замет", "Инстр",
            "Настр", "Синх", "Пути", "ЧС", "Скаф", "HUD", "Раст", "Камера", "Помощь",
            "Руков", "Добыча", "Магаз", "Сооб", "Ремонт", "Поток", "Радио", "Карта", "Клави", "USB", "Старт"
        };
        private static readonly string[] TaskMidRu = new string[29]
        {
            "Газ", "Сканер", "Сеть", "Комнаты", "Связь с чипом", "Код", "Список", "Заметки", "Инструменты",
            "Настройки", "Синхронизация", "Маршруты", "Авария", "Связь со скафандром", "SDS HUD", "Растения", "Камера", "Служба",
            "Руководство", "Добыча", "Магазин", "Сообщения", "Обслуживание", "Поток", "Радио", "Карта", "Горячие клавиши", "USB", "Главная"
        };

        private static void LooksPostfix(object __instance)
        {
            try
            {
                if (__instance == null)
                    return;
                Type t = __instance.GetType();
                FieldInfo fShort = t.GetField("_effShort", BindingFlags.NonPublic | BindingFlags.Instance);
                FieldInfo fMid = t.GetField("_effMid", BindingFlags.NonPublic | BindingFlags.Instance);
                FieldInfo fStd = t.GetField("StdShort", BindingFlags.NonPublic | BindingFlags.Static);
                if (fShort == null)
                    return;
                string[] sh = fShort.GetValue(__instance) as string[];
                string[] mid = fMid != null ? (fMid.GetValue(__instance) as string[]) : null;
                string[] std = fStd != null ? (fStd.GetValue(null) as string[]) : null;
                if (sh == null || sh.Length < 29)
                    return;
                for (int i = 0; i < 29; i++)
                {
                    // Respect a name the user customised in the app settings.
                    if (std != null && sh[i] != null && sh[i] != std[i])
                        continue;
                    sh[i] = TaskShortRu[i];
                    if (mid != null && mid.Length == 29 && (std == null || mid[i] == null || std[i] == null))
                        mid[i] = TaskMidRu[i];
                }
            }
            catch
            {
            }
        }

        private static readonly Dictionary<string, string> EmShort = new Dictionary<string, string>
        {
            { "LOAD SHED", "Откл. нагр" },
            { "CHIP HALT", "Стоп чипа" },
            { "ALL STOP", "Всё стоп" },
            { "BLACK START", "Холод. пуск" },
            { "PIPE DUMP", "Сброс трубы" },
            { "SCRAM", "Сброс печи" },
            { "ALARM", "Тревога" },
            { "BEACON", "Маяк" },
            { "ALL CLEAR", "Отбой" },
        };
        private static readonly Regex DevRe = new Regex(@"^(\d+) DEVICES$");

        private static void TilePrefix(string code, ref string name, ref string state)
        {
            try
            {
                string sn;
                if (name == null || !EmShort.TryGetValue(name, out sn))
                    return;
                name = sn;
                if (state == null)
                    return;
                switch (state)
                {
                    case "ALARM ON": state = "Тревога вкл"; break;
                    case "OFF": state = "Выкл"; break;
                    case "SENT": state = "Отправлено"; break;
                    case "READY": state = "Готово"; break;
                    case "SEND": state = "Отправить"; break;
                    case "NOTHING ON": state = "Ничего нет"; break;
                    case "NO TARGET": state = "Нет цели"; break;
                    default:
                        Match m = DevRe.Match(state);
                        if (m.Success)
                            state = m.Groups[1].Value + " устр.";
                        else if (state.StartsWith("PIPE "))
                            state = "Труба " + state.Substring(5);
                        else if (state.StartsWith("NET "))
                            state = "Сеть " + state.Substring(4);
                        break;
                }
            }
            catch
            {
            }
        }

        private static void SuitUnplugPrefix(ref int __0, int __2, int __3)
        {
            if (__2 == 84 && __3 == 18 && __0 == 440)
                __0 -= 24;
        }

        // Store screens draw with the 5x7 glyph set, which is ASCII only: switch
        // translation off around them (PadLang.Off) so they show the original.
        private static void MutePrefix()
        {
            if (_off != null)
                _off.SetValue(null, (int)_off.GetValue(null) + 1);
        }

        private static void MutePostfix()
        {
            if (_off != null)
            {
                int v = (int)_off.GetValue(null);
                if (v > 0)
                    _off.SetValue(null, v - 1);
            }
        }

        // Collect the mod's own truncation log so overflowing labels can be found
        // without guessing.
        private void DumpTruncations()
        {
            if (!_done || _trunc == null || _dumped >= 4000)
                return;
            var set = _trunc.GetValue(null) as HashSet<string>;
            if (set == null)
            {
                set = new HashSet<string>();
                _trunc.SetValue(null, set);
            }
            if (set.Count == 0)
                return;
            try
            {
                string path = Path.Combine(Paths.BepInExRootPath, "FieldPadRuTweaks.trunc.log");
                using (var w = new StreamWriter(path, true, Encoding.UTF8))
                {
                    lock (set)
                    {
                        foreach (string line in set)
                        {
                            w.WriteLine(line);
                            _dumped++;
                        }
                        set.Clear();
                    }
                }
            }
            catch (Exception)
            {
                _dumped = 4000;
            }
        }
    }
}
