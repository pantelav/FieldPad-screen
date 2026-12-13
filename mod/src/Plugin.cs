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
    [BepInPlugin("pante.fieldpad.rutweaks", "FieldPad RU Tweaks", "1.2.2")]
    public partial class Plugin : BaseUnityPlugin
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

    }
}
