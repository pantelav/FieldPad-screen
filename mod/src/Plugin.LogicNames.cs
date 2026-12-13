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

    }
}
