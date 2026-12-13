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
            long _pt0 = ProfNow();
            try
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
            finally
            {
                ProfEnd(ProfRules, _pt0);
            }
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

    }
}
