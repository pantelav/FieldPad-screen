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
        // Kept invocations-only for BindWrapCallerPatches (the enter/
        // exit pairs below read this set). WrapCallerName() itself is
        // gone: the in-mod profiler measured the stack walk at
        // 90-364 calls/sec and up to 16 ms/sec on contract pages —
        // context now comes from [ThreadStatic] flags on the callers.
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
        [System.ThreadStatic]
        private static int _fourPxWrapDepth;
        [System.ThreadStatic]
        private static int _dbDetailWrapDepth;

        // Whole-result cache for WrapPrefix. The same paragraph is
        // re-wrapped every frame on text-heavy pages; with the menu open
        // the page underneath still redraws, so the translation, the
        // decap decision and the budget shrink were recomputed per line
        // per frame (profiler: Wrap=180 calls/6.3 ms per sec, the stack
        // walk alone 90 calls/5.1 ms). Keyed by (source, budget) and
        // storing the final (text, budget) pair, plus the caller-class
        // bits (_fourPxWrapDepth/_dbDetailWrapDepth) that select them:
        // the flags are part of the key, so one cached entry never
        // serves a different caller's shrink. Gates mirror TCached:
        // never before rules load, never under PadLang.Off>0, cleared
        // wholesale on language switch and past 2000 entries (dynamic
        // strings with live values never stabilise).
        private sealed class WrapResult
        {
            public string Text;
            public int Budget;
        }

        private static readonly ConcurrentDictionary<string, WrapResult> WrapCache =
            new ConcurrentDictionary<string, WrapResult>();
        private static string _wrapCacheCode;

        private static void WrapPrefix(ref string __0, ref int __1)
        {
            long _pt0 = ProfNow();
            if (string.IsNullOrEmpty(__0) || HasCyr(__0))
                return;
            // Cache gate (mirrors TCached): only after rules load and
            // with translation on. The key carries the caller-class bits
            // and the budget, so a hit can only serve the exact decision
            // the miss below would make.
            bool cacheable = _rulesLoaded && !(_offGet != null && _offGet() > 0);
            string cacheKey = null;
            if (cacheable)
            {
                string code = _code != null ? _code() : null;
                if (code != _wrapCacheCode)
                {
                    _wrapCacheCode = code;
                    WrapCache.Clear();
                }
                int cls = (_fourPxWrapDepth > 0 ? 1 : 0) | (_dbDetailWrapDepth > 0 ? 2 : 0);
                cacheKey = cls + "|" + __1 + "|" + __0;
                WrapResult hit;
                if (WrapCache.TryGetValue(cacheKey, out hit))
                {
                    __0 = hit.Text;
                    __1 = hit.Budget;
                    return;
                }
            }
            string src0 = __0;
            int srcBudget = __1;
            try
            {
                long _wt0 = ProfNow();
                string tr = _t != null ? _t(__0) : __0;
                ProfTick(ProfWrapT, _wt0);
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
                // Caller context comes from the [ThreadStatic] flags
                // set by FourPxWrapEnter/DbDetailWrapEnter prefixes on
                // the calling methods themselves (see BindWrapCallerPatches)
                // — no stack walk, per the LogicNames precedent. The
                // profiler showed the walk at 90-364 calls/sec costing
                // up to 16 ms/sec on contract pages.
                if (!HasCyr(tr))
                    return;
                __0 = tr;
                if (_dbDetailWrapDepth > 0)
                    __0 = DecapBody(tr);
                if (_fourPxWrapDepth > 0)
                    __1 = Math.Max(8, __1 * 4 / 6);
            }
            catch
            {
            }
            finally
            {
                if (cacheable && cacheKey != null && !string.IsNullOrEmpty(__0))
                {
                    if (WrapCache.Count > 2000)
                        WrapCache.Clear();
                    WrapCache[cacheKey] = new WrapResult { Text = __0, Budget = __1 };
                }
                ProfEnd(ProfWrap, _pt0);
            }
        }
        // Context flags for WrapPrefix: set by prefixes on the calling
        // methods themselves (Mirror of LogicListEnter/Exit). Depth
        // counters keep nested draws correct. DbDetail is in both sets
        // (its body is a /4 budget and its text gets decapped); StoreLines
        // keeps its own prefix and gets the flag from a second patch.
        private static void FourPxWrapEnter()
        {
            _fourPxWrapDepth++;
        }

        private static void FourPxWrapExit()
        {
            if (_fourPxWrapDepth > 0)
                _fourPxWrapDepth--;
        }

        private static void DbDetailWrapEnter()
        {
            _dbDetailWrapDepth++;
        }

        private static void DbDetailWrapExit()
        {
            if (_dbDetailWrapDepth > 0)
                _dbDetailWrapDepth--;
        }

        // Patch every method in FourPxWrapCallers with enter/exit pairs
        // so WrapPrefix reads context from the flags, not the stack.
        // All are private PadMod.PadOs instance methods; resolve by name
        // and log each miss, so a host rename degrades to the old
        // unshrunk budget instead of failing silently.
        private void BindWrapCallerPatches(Type os)
        {
            foreach (string name in FourPxWrapCallers)
            {
                MethodInfo found = null;
                foreach (MethodInfo cand in os.GetMethods(BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance))
                {
                    if (cand.Name != name)
                        continue;
                    found = cand;
                    break;
                }
                if (found == null)
                {
                    Logger.LogWarning("FieldPad RU Tweaks: wrap-caller method not found: " + name);
                    continue;
                }
                if (name == "DbDetail")
                {
                    _harmony.Patch(found,
                        new HarmonyMethod(M(nameof(FourPxWrapEnter))),
                        new HarmonyMethod(M(nameof(FourPxWrapExit))));
                    // Second patch on the same method for the decap flag:
                    // Harmony composes both postfixes, order irrelevant
                    // (independent counters).
                    _harmony.Patch(found,
                        new HarmonyMethod(M(nameof(DbDetailWrapEnter))),
                        new HarmonyMethod(M(nameof(DbDetailWrapExit))));
                }
                else
                {
                    _harmony.Patch(found,
                        new HarmonyMethod(M(nameof(FourPxWrapEnter))),
                        new HarmonyMethod(M(nameof(FourPxWrapExit))));
                }
                Logger.LogInfo("FieldPad RU Tweaks: patched wrap-caller " + name);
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
            long _pt0 = ProfNow();
            try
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
            finally
            {
                ProfEnd(ProfTip, _pt0);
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

    }
}
