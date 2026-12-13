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
            try { _offGet = () => { if (_profiling) { long t0 = System.Diagnostics.Stopwatch.GetTimestamp(); int v = (int)offField.GetValue(null); System.Threading.Interlocked.Increment(ref _profOffGetCalls); System.Threading.Interlocked.Add(ref _profOffGetTicks, System.Diagnostics.Stopwatch.GetTimestamp() - t0); return v; } return (int)offField.GetValue(null); }; } catch { _offGet = null; }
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
            BindWrapCallerPatches(os);
            BindForecastFlags(os);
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
    }
}
