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
            long _pt0 = ProfNow();
            try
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
            finally
            {
                ProfEnd(ProfDrawRu, _pt0);
            }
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
            long _pt0 = ProfNow();
            try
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
            // Caller context is the _wiStreamDepth flag (prefix on
            // PadOs.WiStream), not a stack walk.
            if ((s == "NOW" || s == "SETTLED") && _wiStreamDepth > 0)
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
            TCacheEntry sce = TCachedEntry(s);
            string tr = sce != null ? sce.Text : s;
            if (sce == null || !sce.HasCyr)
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
            finally
            {
                ProfEnd(ProfSmall, _pt0);
            }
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
    }
}
