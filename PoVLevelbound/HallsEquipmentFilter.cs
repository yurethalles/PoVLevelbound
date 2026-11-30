using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace PoVLevelbound
{
    // PoV 6.0.16: intercept newly generated rewards, never stored inventories.
    internal static class HallsEquipmentFilter
    {
        static readonly HashSet<string> EquipmentTypes = new HashSet<string>(new[] {
            "OneHandedWeapon", "TwoHandedWeapon", "TwoHandedWeaponLeft", "Bow",
            "Shield", "Helmet", "Chest", "Legs", "Torch", "Shoulder", "Utility",
            "Tool", "Hands", "Trinket"
        }, StringComparer.OrdinalIgnoreCase);
        static MethodInfo isGem, isJewel, hallAt, mapAt;
        static bool warnedLocation;
        static bool Enabled { get { return Plugin.Instance != null && Plugin.Instance.BlockHallsEquipmentDrops; } }

        internal static IEnumerator Install()
        {
            for (int frame = 0; frame < 300; frame++)
            {
                Type hallsLoot = AccessTools.TypeByName("PassiveTree.Encounters.Halls.HallsLoot");
                Type vault = AccessTools.TypeByName("PassiveTree.Encounters.Halls.HallsVault");
                Type mapRun = AccessTools.TypeByName("PassiveTree.Encounters.HallMaps.HallMapRun");
                Type hallsRun = AccessTools.TypeByName("PassiveTree.Encounters.Halls.HallsRun");
                Type bossRules = AccessTools.TypeByName("PassiveTree.Encounters.HallMaps.HallMapBossRules");
                Type gems = AccessTools.TypeByName("PassiveTree.Gems.GemItems");
                Type jewels = AccessTools.TypeByName("PassiveTree.Jewels");
                if (hallsLoot == null || vault == null || mapRun == null || hallsRun == null || bossRules == null || gems == null || jewels == null)
                {
                    yield return null;
                    continue;
                }
                isGem = AccessTools.Method(gems, "IsGem", new[] { typeof(ItemDrop.ItemData) });
                isJewel = AccessTools.Method(jewels, "Is", new[] { typeof(ItemDrop.ItemData) });
                hallAt = AccessTools.Method(hallsRun, "At", new[] { typeof(Vector3) });
                mapAt = AccessTools.Method(mapRun, "At", new[] { typeof(Vector3) });
                if (isGem == null || isJewel == null || hallAt == null || mapAt == null)
                {
                    Plugin.Instance.Warn("Halls equipment filter unavailable: required PoV 6.0.16 methods are missing.");
                    yield break;
                }
                Harmony h = new Harmony(Plugin.Guid + ".HallsEquipmentFilter");
                int count = 0;
                count += PatchResult(h, hallsLoot, "Roll");
                count += PatchResult(h, hallsLoot, "RackGift");
                count += PatchResult(h, vault, "Roll");
                count += PatchResult(h, mapRun, "Roll");
                count += PatchCallback(h, hallsLoot, "<Hook>b__");
                count += PatchCallback(h, mapRun, "<HookLoot>b__");
                count += PatchCallback(h, bossRules, "<Hook>b__");
                MethodInfo dropItems = AccessTools.Method(typeof(CharacterDrop), "DropItems", new[] {
                    typeof(List<KeyValuePair<GameObject, int>>), typeof(Vector3), typeof(float), typeof(bool)
                });
                if (dropItems != null)
                {
                    h.Patch(dropItems, prefix: new HarmonyMethod(AccessTools.Method(typeof(HallsEquipmentFilter), "DropItemsPrefix")));
                    count++;
                }
                if (count != 8)
                    Plugin.Instance.Warn("Halls equipment filter: installed " + count + "/8 expected hooks; check PoV compatibility before relying on it.");
                else
                    Debug.Log("[PoVLevelbound] Halls equipment filter: all 8 hooks installed.");
                yield break;
            }
            if (Plugin.Instance != null)
                Plugin.Instance.Warn("Halls equipment filter unavailable: PoV Halls types were not found.");
        }

        static int PatchResult(Harmony h, Type type, string name)
        {
            MethodInfo method = AccessTools.Method(type, name);
            if (method == null || method.ReturnType != typeof(List<ItemDrop.ItemData>)) return 0;
            h.Patch(method, postfix: new HarmonyMethod(AccessTools.Method(typeof(HallsEquipmentFilter), "FilterResult")));
            return 1;
        }

        static int PatchCallback(Harmony h, Type owner, string marker)
        {
            Type nested = owner.GetNestedType("<>c", BindingFlags.Public | BindingFlags.NonPublic);
            if (nested == null) return 0;
            int count = 0;
            foreach (MethodInfo method in nested.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public))
            {
                ParameterInfo[] args = method.GetParameters();
                if (!method.Name.StartsWith(marker, StringComparison.Ordinal) || method.ReturnType != typeof(void)
                    || args.Length != 2 || args[1].ParameterType != typeof(List<ItemDrop.ItemData>)) continue;
                h.Patch(method,
                    prefix: new HarmonyMethod(AccessTools.Method(typeof(HallsEquipmentFilter), "BeforeExtra")),
                    postfix: new HarmonyMethod(AccessTools.Method(typeof(HallsEquipmentFilter), "AfterExtra")));
                count++;
            }
            return count;
        }

        static bool IsEquipment(ItemDrop.ItemData item, string prefabName = null)
        {
            if (item == null || item.m_shared == null || !EquipmentTypes.Contains(item.m_shared.m_itemType.ToString())) return false;
            if (string.IsNullOrEmpty(prefabName) && item.m_dropPrefab != null)
                prefabName = item.m_dropPrefab.name;
            if (Plugin.Instance != null && Plugin.Instance.IsHallsEquipmentException(prefabName)) return false;
            try
            {
                if ((bool)isGem.Invoke(null, new object[] { item }) || (bool)isJewel.Invoke(null, new object[] { item })) return false;
            }
            catch (Exception e)
            {
                if (Plugin.Instance != null) Plugin.Instance.Warn("Halls equipment filter could not check jewel type: " + e.Message);
                return false;
            }
            return true;
        }

        static void FilterResult(ref List<ItemDrop.ItemData> __result)
        {
            if (Enabled && __result != null) __result.RemoveAll(item => IsEquipment(item));
        }

        static void BeforeExtra(List<ItemDrop.ItemData> __1, out int __state)
        {
            __state = Enabled && __1 != null ? __1.Count : -1;
        }

        static void AfterExtra(List<ItemDrop.ItemData> __1, int __state)
        {
            if (__state < 0 || __1 == null) return;
            for (int i = __1.Count - 1; i >= __state; i--)
                if (IsEquipment(__1[i])) __1.RemoveAt(i);
        }

        static void DropItemsPrefix(List<KeyValuePair<GameObject, int>> __0, Vector3 __1)
        {
            if (!Enabled || __0 == null || !InsideHalls(__1)) return;
            __0.RemoveAll(pair => pair.Key != null && IsEquipment(pair.Key.GetComponent<ItemDrop>()?.m_itemData, pair.Key.name));
        }

        static bool InsideHalls(Vector3 position)
        {
            try { return hallAt.Invoke(null, new object[] { position }) != null || mapAt.Invoke(null, new object[] { position }) != null; }
            catch (Exception e)
            {
                if (!warnedLocation && Plugin.Instance != null)
                {
                    warnedLocation = true;
                    Plugin.Instance.Warn("Halls equipment filter could not check drop location: " + e.Message);
                }
                return false;
            }
        }
    }
}
