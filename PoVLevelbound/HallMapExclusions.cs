using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Text.RegularExpressions;
using BepInEx.Configuration;
using HarmonyLib;

namespace PoVLevelbound
{
    internal static class HallMapExclusions
    {
        const string Message = "Este mapa esta desativado no servidor.";
        static Plugin plugin;
        static ConfigEntry<string> config;
        static Type catalog, merchants, finds;
        static FieldInfo currency, idField, weightField;
        static MethodInfo itemsMethod, unpackMethod, replyMethod, viewGetter;
        static Type opType, codeType;
        static Regex[] patterns = new Regex[0];
        static readonly Dictionary<object, float> originals = new Dictionary<object, float>();
        internal static void Initialize(Plugin owner, ConfigEntry<string> setting)
        {
            plugin = owner; config = setting;
            setting.SettingChanged += (s, e) => UpdateConfig();
            UpdateConfig();
        }
        static void Warn(string text) { if (plugin != null) plugin.Warn("[Hall map exclusions] " + text); }
        internal static IEnumerator Install()
        {
            for (int i = 0; i < 300; i++)
            {
                catalog = AccessTools.TypeByName("PassiveTree.Loot.LootCatalog");
                merchants = AccessTools.TypeByName("PassiveTree.Encounters.Merchants");
                finds = AccessTools.TypeByName("PassiveTree.Encounters.Finds");
                if (catalog != null && merchants != null && finds != null) break;
                yield return null;
            }
            try
            {
                var def = AccessTools.TypeByName("PassiveTree.Loot.LootCatalog+CurrencyDef");
                currency = catalog == null ? null : AccessTools.Field(catalog, "Currency");
                idField = def == null ? null : AccessTools.Field(def, "Id");
                weightField = def == null ? null : AccessTools.Field(def, "Weight");
                if (currency == null || idField == null || weightField == null || def.IsValueType)
                    Warn("Catalog fields unavailable; loot and new offers cannot be filtered.");
                else { Patch(catalog, "Load", null, "CatalogLoaded"); ApplyWeights(); }
            }
            catch (Exception e) { Warn("Catalog integration failed: " + e.Message); }
            try
            {
                opType = AccessTools.TypeByName("PassiveTree.Encounters.Merchants+Op");
                codeType = AccessTools.TypeByName("PassiveTree.Encounters.Merchants+Code");
                itemsMethod = finds == null ? null : AccessTools.Method(finds, "Items", new[] { typeof(ZDO) });
                unpackMethod = merchants == null ? null : AccessTools.Method(merchants, "Unpack", new[] { typeof(string) });
                replyMethod = merchants == null ? null : AccessTools.Method(merchants, "Reply");
                if (opType == null || codeType == null || itemsMethod == null || unpackMethod == null || replyMethod == null)
                    Warn("Server purchase validation unavailable.");
                else Patch(merchants, "OnAsk", "ServerPurchasePrefix", null);
            }
            catch (Exception e) { Warn("Server purchase integration failed: " + e.Message); }
            var window = AccessTools.TypeByName("PassiveTree.Encounters.HallMaps.HallMapWindow");
            Patch(window, "PlaceFrom", "PlacePrefix", null);
            var shop = AccessTools.TypeByName("PassiveTree.Encounters.HallMaps.HallMapShopWindow+RoomShop");
            viewGetter = shop == null ? null : AccessTools.PropertyGetter(shop, "V");
            if (viewGetter != null) Patch(shop, "Buy", "ClientBuyPrefix", null);
            else Warn("Shop client view unavailable.");
        }
        static void Patch(Type owner, string target, string prefix, string postfix)
        {
            try
            {
                var method = owner == null ? null : AccessTools.Method(owner, target);
                if (method == null) { Warn("Method unavailable: " + target); return; }
                new Harmony(Plugin.Guid + ".HallMaps." + target).Patch(method,
                    prefix: prefix == null ? null : new HarmonyMethod(AccessTools.Method(typeof(HallMapExclusions), prefix)),
                    postfix: postfix == null ? null : new HarmonyMethod(AccessTools.Method(typeof(HallMapExclusions), postfix)));
            }
            catch (Exception e) { Warn("Patch failed for " + target + ": " + e.Message); }
        }
        static void UpdateConfig()
        {
            try
            {
                var list = new List<Regex>();
                foreach (string part in (config.Value ?? "").Split(','))
                {
                    string pattern = part.Trim(); if (pattern.Length == 0) continue;
                    list.Add(new Regex("^" + Regex.Escape(pattern).Replace("\\*", ".*") + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
                }
                patterns = list.ToArray();
                ApplyWeights();
            }
            catch (Exception e) { Warn("Could not apply configuration: " + e.Message); }
        }
        static bool Excluded(string id)
        {
            if (string.IsNullOrEmpty(id)) return false;
            foreach (var pattern in patterns) if (pattern.IsMatch(id)) return true;
            return false;
        }
        static void CatalogLoaded() { originals.Clear(); ApplyWeights(); }
        static void ApplyWeights()
        {
            if (currency == null || idField == null || weightField == null) return;
            try
            {
                var list = currency.GetValue(null) as IList; if (list == null) return;
                var live = new HashSet<object>();
                foreach (object row in list) if (row != null) live.Add(row);
                foreach (var entry in originals) if (live.Contains(entry.Key)) weightField.SetValue(entry.Key, entry.Value);
                originals.Clear();
                foreach (object row in list)
                {
                    if (row == null || !Excluded(idField.GetValue(row) as string)) continue;
                    originals[row] = (float)weightField.GetValue(row);
                    weightField.SetValue(row, 0f);
                }
            }
            catch (Exception e) { Warn("Could not update catalog weights: " + e.Message); }
        }
        static string Prefab(ItemDrop.ItemData item)
        {
            if (item == null || item.m_dropPrefab == null) return null;
            string name = item.m_dropPrefab.name;
            return name.EndsWith("(Clone)", StringComparison.Ordinal) ? name.Substring(0, name.Length - 7) : name;
        }
        static bool PlacePrefix(ItemDrop.ItemData __2, ref bool __result)
        {
            if (!Excluded(Prefab(__2))) return true;
            if (Player.m_localPlayer != null) Player.m_localPlayer.Message(MessageHud.MessageType.Center, Message);
            __result = false; return false;
        }
        static bool ClientBuyPrefix(object __instance, int __0, Action<string, bool> __1)
        {
            try
            {
                object view = viewGetter.Invoke(__instance, null);
                var field = view == null ? null : AccessTools.Field(view.GetType(), "Items");
                var items = field == null ? null : field.GetValue(view) as IList;
                if (items == null || __0 < 0 || __0 >= items.Count || !Excluded(Prefab(items[__0] as ItemDrop.ItemData))) return true;
                if (__1 != null) __1(Message, true);
                return false;
            }
            catch (Exception e) { Warn("Shop validation failed: " + e.Message); return true; }
        }
        static bool ServerPurchasePrefix(long __0, ZPackage __1)
        {
            if (patterns.Length == 0 || __1 == null) return true;
            try
            {
                var copy = new ZPackage(__1.GetArray()); copy.SetPos(__1.GetPos());
                int op = copy.ReadInt(); if (op != Convert.ToInt32(Enum.Parse(opType, "Find"))) return true;
                var zdoId = copy.ReadZDOID(); string nonce = copy.ReadString(); copy.ReadLong();
                copy.ReadInt(); int slot = copy.ReadInt();
                var zdo = ZDOMan.instance == null ? null : ZDOMan.instance.GetZDO(zdoId);
                if (zdo == null) return true;
                var list = itemsMethod.Invoke(null, new object[] { zdo }) as IList;
                if (list == null || slot < 0 || slot >= list.Count) return true;
                var item = unpackMethod.Invoke(null, new object[] { list[slot] }) as ItemDrop.ItemData;
                if (!Excluded(Prefab(item))) return true;
                object gone = Enum.Parse(codeType, "Gone");
                replyMethod.Invoke(null, new[] { (object)__0, zdo, Enum.ToObject(opType, op), nonce, gone, null });
                return false;
            }
            catch (Exception e) { Warn("Server purchase validation failed: " + e.Message); return true; }
        }
    }
}
