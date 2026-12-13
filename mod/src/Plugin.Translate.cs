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
            long _pt0 = ProfNow();
            try
            {
            if (!_small5x7 || string.IsNullOrEmpty(s) || _t == null)
                return true;
            // Must agree with the draw override in SmallTextPrefix: WiStream
            // right-aligns "SETTLED" via SmallWidth(s), so the measured width
            // has to be the override label's, or the label shifts/jumps.
            // Caller context is the _wiStreamDepth flag (set by a prefix on
            // PadOs.WiStream itself), not a stack walk: the walk built a
            // StackTrace with allocations on every matching call.
            if ((s == "NOW" || s == "SETTLED") && _wiStreamDepth > 0)
            {
                string lbl = (s == "NOW") ? "Было" : "Станет";
                __result = lbl.Length * 6 - 1;
                return false;
            }
            // Cached translation, same as the draw path: the width is
            // measured every frame for every micro-caption, so the bare
            // _t(s) here paid the full PadLang.T cost per line per frame
            // (profiler: SmallW=2158 calls/11-13 ms per sec on contract
            // pages, the largest remaining mod tax). TCached carries the
            // same gates (pre-load and Off>0 fall through to _t, cleared
            // on language switch), so the measured width is unchanged.
            // HasCyr comes from the cache entry: the probe (A/B with and
            // without the mod) showed Text at 6.85 us/call with the mod
            // vs 1.84 us in the original; the per-frame full-string scan
            // was part of that gap.
            TCacheEntry swe = TCachedEntry(s);
            if (swe == null || !swe.HasCyr)
                return true;
            __result = swe.Text.Length * 6 - 1;
            return false;
            }
            finally
            {
                ProfEnd(ProfSmallW, _pt0);
            }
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
            long _pt0 = ProfNow();
            try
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
            finally
            {
                ProfEnd(ProfTextW, _pt0);
            }
        }

        // PadGfx.Text draws with maxWidth bounds, but callers pass a char count
        // from the 3x5/bold advance: Cyrillic at 6px/char spills past the slot
        // ("Количе" runs into the input box). When the Russian string does not
        // fit, refit it to whole words inside the same pixel budget. Bold text
        // centres via TextCentre with that budget, so a fitting string keeps
        // its exact position; a longer one is trimmed before centring.
        // Caller context for the Forecast header and the WiStream scale
        // comes from [ThreadStatic] depth flags set by prefixes on
        // PadOs.WhatIfPanel / PadOs.WiStream themselves (BindForecastFlags),
        // replacing the old StackTrace walks: the probe A/B (mod off = 60,
        // mod on = 51) showed the walk's allocations sitting inside the
        // mod's Frame tax on contract pages. Depth counters keep nested
        // draws correct, mirroring FourPxWrapEnter in Plugin.WrapTip.cs.
        [System.ThreadStatic]
        private static int _whatIfPanelDepth;

        [System.ThreadStatic]
        private static int _wiStreamDepth;

        private static void WhatIfPanelEnter()
        {
            _whatIfPanelDepth++;
        }

        private static void WhatIfPanelExit()
        {
            if (_whatIfPanelDepth > 0)
                _whatIfPanelDepth--;
        }

        private static void WiStreamEnter()
        {
            _wiStreamDepth++;
        }

        private static void WiStreamExit()
        {
            if (_wiStreamDepth > 0)
                _wiStreamDepth--;
        }

        // Patch PadOs.WhatIfPanel() and PadOs.WiStream(int,int,int,int,
        // WhatIfInfo,WiOutcome,float,float) with enter/exit pairs so
        // TextPrefix/SmallWidthPrefix read caller context from the flags.
        // Signatures verified against the host decompile (PadOs.cs:
        // WhatIfPanel() line 67243, WiStream line 67488). A miss logs a
        // warning and degrades to the old behaviour (header refit stays
        // word-wise, NOW/SETTLED scale labels stay English) instead of
        // failing the whole bind.
        private void BindForecastFlags(Type os)
        {
            MethodInfo wi = os.GetMethod("WiStream",
                BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance,
                null,
                new[]
                {
                    typeof(int), typeof(int), typeof(int), typeof(int),
                    os.Assembly.GetType("PadMod.WhatIfInfo", false),
                    os.Assembly.GetType("PadMod.WiOutcome", false),
                    typeof(float), typeof(float)
                },
                null);
            PatchSafe(wi, M(nameof(WiStreamEnter)), M(nameof(WiStreamExit)), "PadOs.WiStream");
            MethodInfo panel = os.GetMethod("WhatIfPanel",
                BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
            PatchSafe(panel, M(nameof(WhatIfPanelEnter)), M(nameof(WhatIfPanelExit)), "PadOs.WhatIfPanel");
        }

        // Short-circuit cache over PadLang.T for OUR prefixes. T takes the
        // host lock on every call; the Settings page redraws the same
        // labels every frame, so repeated lookups paid real FPS. Keyed by
        // the exact source string; cleared wholesale past 4000 entries
        // (dynamic device names never stabilise). Only used when
        // PadLang.Off == 0: under Off++ T returns the source unchanged,
        // and callers handle that path separately (ChipLabel).
        // Cache entry for TCached plus the facts callers ask about the
        // translation every single frame (HasCyr full scan, length used
        // everywhere). Storing them beside the string turns the per-call
        // HasCyr + TCached double lookup into one dictionary read:
        // value is [translated string, hasCyr flag, length].
        private sealed class TCacheEntry
        {
            public string Text;
            public bool HasCyr;
        }

        private static readonly ConcurrentDictionary<string, TCacheEntry> TCache =
            new ConcurrentDictionary<string, TCacheEntry>();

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

        private static TCacheEntry TCachedEntry(string s)
        {
            if (string.IsNullOrEmpty(s) || _t == null)
                return null;
            // Pre-load: T's postfix would run ApplyRules against a
            // half-built rule set; mirror ApplyRules' own gate and never
            // cache the result (identity poisoning, see ApplyRules).
            if (!_rulesLoaded)
            {
                string v0 = _t(s);
                return new TCacheEntry { Text = v0, HasCyr = HasCyr(v0) };
            }
            if (_offGet != null && _offGet() > 0)
            {
                string v0 = _t(s);
                return new TCacheEntry { Text = v0, HasCyr = HasCyr(v0) };
            }
            // Language switch invalidates everything (the host clears its
            // own cache in Use; ours must follow).
            string code = _code != null ? _code() : null;
            if (code != _tCacheCode)
            {
                _tCacheCode = code;
                TCache.Clear();
            }
            TCacheEntry e;
            if (TCache.TryGetValue(s, out e))
            {
                if (_profiling)
                    System.Threading.Interlocked.Increment(ref _profCacheHit);
                return e;
            }
            if (_profiling)
                System.Threading.Interlocked.Increment(ref _profCacheMiss);
            string v = _t(s);
            if (v == null)
                return null;
            if (TCache.Count > 4000)
                TCache.Clear();
            e = new TCacheEntry { Text = v, HasCyr = HasCyr(v) };
            TCache[s] = e;
            return e;
        }

        private static string TCached(string s)
        {
            TCacheEntry e = TCachedEntry(s);
            // null entry: empty input or _t unavailable -> source as-is
            // (matches the pre-entry TCached contract).
            return e != null ? e.Text : s;
        }

        private static bool TCachedHasCyr(string s, TCacheEntry e)
        {
            // Hot path: entry already carries the flag for the exact
            // string TCachedEntry resolved (cache hit or fresh store),
            // so no second scan. The pre-load/Off fall-through entries
            // above compute HasCyr once at construction, same cost as
            // the old per-call scan but only on those rare paths.
            return e != null && e.HasCyr;
        }

        private static void TextPrefix(ref string __2, bool __4, ref int __5)
        {
            long _pt0 = ProfNow();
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
                // Cheap shape gate before the flag check: the Forecast
                // header is Clip(name + "   " + verb, 70) — a long string
                // (>= 30) whose triple-space separator sits past char 5.
                // Start-menu labels like "Search   F6" (short, separator
                // at 6) must not pay even the flag read per frame.
                // Caller context is the _whatIfPanelDepth flag, not a
                // stack walk (see BindForecastFlags).
                if (__2 != null && __2.Length >= 30 && __2.IndexOf("   ", 5, StringComparison.Ordinal) >= 0 && _whatIfPanelDepth > 0)
                {
                    TCacheEntry he = TCachedEntry(__2);
                    if (he != null && he.HasCyr && he.Text.Length * 6 - 1 > __5)
                        __5 = he.Text.Length * 6 - 1;
                }
                if (string.IsNullOrEmpty(__2) || _t == null || __5 == int.MaxValue)
                    return;
                TCacheEntry te = TCachedEntry(__2);
                if (te == null || !te.HasCyr)
                    return;
                string tr = te.Text;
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
            finally
            {
                ProfEnd(ProfText, _pt0);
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

        private static bool TPrefix(string s, ref string __result)
        {
            long _pt0 = ProfNow();
            try
            {
                // Suppress translation for short single-token captions while one of
                // the logic-name list draws (ScanValueView/NetLinkView/OverridePanel)
                // is running: _logicListDepth is set by prefixes on those three
                // methods (see LogicListEnter), so this is an O(1) check with no
                // stack walk. The shape pre-filter still rejects ordinary captions
                // with spaces/punctuation before the flag is even consulted.
                // Exceptions: frame captions drawn INSIDE those same views
                // (Group titles "Control"/"Device", ListBox columns, the
                // OverridePanel table header) are single-token too and were
                // suppressed with the values, leaving the Scanner/Service
                // screens half-English despite dictionary keys. They are not
                // IC10 identifiers — no chip accepts them — so let them
                // translate. Add a caption here, never a logic-name row.
                if (!string.IsNullOrEmpty(s) && s.Length <= 32 && !HasCyr(s)
                    && IsLogicIdentifierShape(s) && CallerIsLogicNameList()
                    && !IsLogicListCaption(s))
                {
                    __result = s;
                    return false; // skip the original: draw the IC10 name as-is
                }
            }
            catch
            {
            }
            finally
            {
                ProfEnd(ProfT, _pt0);
            }
            return true;
        }

        // Single-token ASCII identifier shape: letter followed by
        // letters/digits/underscore. Enum logic names match this;
        // captions and sentences do not.

        // Captions that TPrefix must NOT suppress inside logic lists.
        // Every row is a UI caption, never an IC10 logic name, so it is
        // safe to translate. Keep this list tight: a name that IS a logic
        // identifier must stay suppressed (chips accept only English).
        private static readonly System.Collections.Generic.HashSet<string> LogicListCaptions =
            new System.Collections.Generic.HashSet<string>(System.StringComparer.Ordinal)
            {
                // Scanner frame titles + ControlPlate column heads.
                "Control", "Device", "SIGNAL", "COMMAND", "COMMAND LOG",
                // Scanner list columns (ListBox goes through PadLang.In,
                // but plain Text draws of the same words pass here too).
                "Slot", "Holds", "Value", "Now",
                // OverridePanel table header + under-table caption.
                "Writable value", "Held", "HELD", "Hold at",
            };

        private static bool IsLogicListCaption(string s)
        {
            return s != null && LogicListCaptions.Contains(s);
        }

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

    }
}
