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
                    else if (s == "POWER")
                    {
                        ci.operand = "Питание";
                    }
                    else if (s == "DOOR")
                    {
                        ci.operand = "Дверь";
                    }
                    else if (s == "TRIGGER")
                    {
                        ci.operand = "Триггер";
                    }
                    else if (s == "ON")
                    {
                        ci.operand = "Вкл";
                    }
                    else if (s == "OFF")
                    {
                        ci.operand = "Выкл";
                    }
                    else if (s == "OPEN")
                    {
                        ci.operand = "Открыть";
                    }
                    else if (s == "SHUT")
                    {
                        ci.operand = "Закрыть";
                    }
                    else if (s == "PULSE")
                    {
                        ci.operand = "Импульс";
                    }
                    else if (s == "POWER ON")
                    {
                        ci.operand = "Питание Вкл";
                    }
                    else if (s == "POWER OFF")
                    {
                        ci.operand = "Питание Выкл";
                    }
                    else if (s == "DOOR OPEN")
                    {
                        ci.operand = "Дверь Открыть";
                    }
                    else if (s == "DOOR SHUT")
                    {
                        ci.operand = "Дверь Закрыть";
                    }
                    else if (s == "LOCK LOCK")
                    {
                        ci.operand = "Блокировка Блок";
                    }
                    else if (s == "LOCK FREE")
                    {
                        ci.operand = "Блокировка Разблок";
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
