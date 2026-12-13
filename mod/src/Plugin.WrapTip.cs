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
            long _pt0 = ProfNow();
            try
            {
            if (string.IsNullOrEmpty(__0) || HasCyr(__0))
                return;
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
                long _ws0 = ProfNow();
                string wrapCaller = WrapCallerName();
                ProfTick(ProfWrapStack, _ws0);
                if (wrapCaller == "DbDetail")
                    __0 = DecapBody(tr);
                if (wrapCaller != null && FourPxWrapCallers.Contains(wrapCaller))
                    __1 = Math.Max(8, __1 * 4 / 6);
            }
            catch
            {
            }
            }
            finally
            {
                ProfEnd(ProfWrap, _pt0);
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
