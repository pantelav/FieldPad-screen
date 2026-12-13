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
        // HudAuto.Banners fills List<HudRow> with Name = Title + Value ("THIRSTY 11%")
        // and Value = Where(i). Translate both fields after the list is built.
        private static void HudBannersPostfix(object __1)
        {
            if (__1 == null)
                return;
            try
            {
                System.Collections.IList list = __1 as System.Collections.IList;
                if (list == null)
                    return;
                for (int i = 0; i < list.Count; i++)
                {
                    object row = list[i];
                    if (row == null)
                        continue;
                    Type rt = row.GetType();
                    FieldInfo fName = rt.GetField("Name", BindingFlags.Public | BindingFlags.Instance);
                    FieldInfo fVal = rt.GetField("Value", BindingFlags.Public | BindingFlags.Instance);
                    if (fName != null)
                    {
                        string cur = fName.GetValue(row) as string;
                        string tr = TranslateWithRules(cur);
                        if (!string.IsNullOrEmpty(tr) && tr != cur)
                            fName.SetValue(row, tr);
                    }
                    if (fVal != null)
                    {
                        string cur = fVal.GetValue(row) as string;
                        string tr = TranslateWithRules(cur);
                        if (!string.IsNullOrEmpty(tr) && tr != cur)
                            fVal.SetValue(row, tr);
                    }
                    // HudRow is a struct: write the mutated copy back.
                    list[i] = row;
                }
            }
            catch
            {
            }
        }

        // Only the suit-header UNPLUG button: AppSuit passes x = W-200 = 440, y = 38,
        // w = 84, h = 18. Move it 24 px left so the right-aligned Russian caption
        // "Кабель: задний порт" (3 chars longer than "CABLE: BACK PORT") is not
        // covered by it. The other UnplugButton call (AppLinkBody, 88x20) is untouched.
        // PadApp order: Atmos, Scanner, Network, Rooms, Link, Library, Watch, Notes,
        // Tools, Settings, Sync, Waypoints, Emergency, Suit, Hud, Plants, Camera,
        // Support, Manual, Mining, Store, Comms, Maint, Flow, Radio, Map, Hotkeys, Usb, Home.
        // Short labels must fit 6 chars at 6 px in the 37 px caption slot.
        private static readonly string[] TaskShortRu = new string[29]
        {
            "Газ", "Скан", "Сеть", "Комн", "Связь", "Код", "Смотр", "Замет", "Инстр",
            "Настр", "Синх", "Пути", "ЧС", "Скаф", "HUD", "Раст", "Камера", "Помощь",
            "Руков", "Добыча", "Магаз", "Сооб", "Ремонт", "Поток", "Радио", "Карта", "Клави", "USB", "Старт"
        };
        private static readonly string[] TaskMidRu = new string[29]
        {
            "Газ", "Сканер", "Сеть", "Комнаты", "Связь с чипом", "Код", "Список", "Заметки", "Инструменты",
            "Настройки", "Синхронизация", "Маршруты", "Авария", "Связь со скафандром", "SDS HUD", "Растения", "Камера", "Служба",
            "Руководство", "Добыча", "Магазин", "Сообщения", "Обслуживание", "Поток", "Радио", "Карта", "Горячие клавиши", "USB", "Главная"
        };

        private static void LooksPostfix(object __instance)
        {
            try
            {
                if (__instance == null)
                    return;
                Type t = __instance.GetType();
                FieldInfo fShort = t.GetField("_effShort", BindingFlags.NonPublic | BindingFlags.Instance);
                FieldInfo fMid = t.GetField("_effMid", BindingFlags.NonPublic | BindingFlags.Instance);
                FieldInfo fStd = t.GetField("StdShort", BindingFlags.NonPublic | BindingFlags.Static);
                if (fShort == null)
                    return;
                string[] sh = fShort.GetValue(__instance) as string[];
                string[] mid = fMid != null ? (fMid.GetValue(__instance) as string[]) : null;
                string[] std = fStd != null ? (fStd.GetValue(null) as string[]) : null;
                if (sh == null || sh.Length < 29)
                    return;
                for (int i = 0; i < 29; i++)
                {
                    // Respect a name the user customised in the app settings.
                    if (std != null && sh[i] != null && sh[i] != std[i])
                        continue;
                    sh[i] = TaskShortRu[i];
                    if (mid != null && mid.Length == 29 && (std == null || mid[i] == null || std[i] == null))
                        mid[i] = TaskMidRu[i];
                }
            }
            catch
            {
            }
        }

        private static readonly Dictionary<string, string> EmShort = new Dictionary<string, string>
        {
            { "LOAD SHED", "Откл. нагр" },
            { "CHIP HALT", "Стоп чипа" },
            { "ALL STOP", "Всё стоп" },
            { "BLACK START", "Холод. пуск" },
            { "PIPE DUMP", "Сброс трубы" },
            { "SCRAM", "Сброс печи" },
            { "ALARM", "Тревога" },
            { "BEACON", "Маяк" },
            { "ALL CLEAR", "Отбой" },
        };
        private static readonly Regex DevRe = new Regex(@"^(\d+) DEVICES$");

    }
}
