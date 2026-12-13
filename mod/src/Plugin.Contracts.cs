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

    }
}
