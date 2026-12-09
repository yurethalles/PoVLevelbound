using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using BepInEx.Configuration;
using HarmonyLib;

namespace PoVLevelbound
{
    internal static class PoVBalance
    {
        static Plugin plugin;
        static ConfigEntry<string> nodesConfig, tunablesConfig, statsConfig;
        static ConfigEntry<int> boltsConfig;
        static Type tree, classes, povPlugin, progress, tunables;
        static readonly Dictionary<string, float> knobs = new Dictionary<string, float>(StringComparer.Ordinal);
        // Retain the actual node instance so separately rebuilt trees cannot invalidate each other's originals.
        static readonly Dictionary<object, Dictionary<int, float>> originals = new Dictionary<object, Dictionary<int, float>>();
        static bool applying;
        static bool nodesPending, statsRecomputePending, retryRunning;
        static MethodInfo peekProgress;
        static object CachedProgress()
        {
            if (Player.m_localPlayer == null || peekProgress == null) return null;
            return peekProgress.Invoke(null, new object[] { Player.m_localPlayer });
        }
        static void RetryWhenReady()
        {
            if (retryRunning || plugin == null) return;
            retryRunning = true;
            plugin.StartCoroutine(WaitForProgress());
        }
        static IEnumerator WaitForProgress()
        {
            while (nodesPending || statsRecomputePending)
            {
                yield return null;
                // Do not initialize PoV progress: Server Characters may still be loading player data.
                if (Player.m_localPlayer == null || peekProgress == null) continue;
                object cached;
                try { cached = CachedProgress(); }
                catch (Exception e) { Warn("Progress readiness check failed: " + e.Message); continue; }
                if (cached == null) continue;
                if (nodesPending) { nodesPending = false; ApplyNodes(); }
                if (statsRecomputePending)
                {
                    statsRecomputePending = false;
                    try { recompute?.Invoke(cached, null); }
                    catch (Exception e) { Warn("Could not recompute stat rules: " + e.Message); }
                }
            }
            retryRunning = false;
        }
        static FieldInfo Field(Type type, string name) { return type == null ? null : AccessTools.Field(type, name); }
        static object Get(object obj, string name) { var f = obj == null ? null : Field(obj.GetType(), name); return f == null ? null : f.GetValue(obj); }
        static void Warn(string message) { plugin.Warn("[PoV Balance] " + message); }
        internal static void Initialize(Plugin owner, ConfigEntry<string> nodes, ConfigEntry<string> tunable, ConfigEntry<int> bolts, ConfigEntry<string> stats)
        {
            plugin = owner; nodesConfig = nodes; tunablesConfig = tunable; boltsConfig = bolts; statsConfig = stats;
            nodes.SettingChanged += (s, e) => ApplyNodes();
            tunable.SettingChanged += (s, e) => ParseTunables();
            stats.SettingChanged += (s, e) => ParseStats();
        }
        internal static IEnumerator Install()
        {
            for (int i = 0; i < 300; i++)
            {
                tree = AccessTools.TypeByName("PassiveTree.Tree");
                classes = AccessTools.TypeByName("PassiveTree.ClassTrees");
                povPlugin = AccessTools.TypeByName("PassiveTree.Plugin");
                progress = AccessTools.TypeByName("PassiveTree.Progress");
                tunables = AccessTools.TypeByName("PassiveTree.Tunables");
                if (tree != null && classes != null && povPlugin != null && tunables != null) break;
                yield return null;
            }
            Patch(povPlugin, "RebuildTree", "TreeRebuilt");
            Patch(classes, "Load", "ClassesLoaded");
            Patch(tunables, "Of", "TunablePostfix");
            Patch(AccessTools.TypeByName("PassiveTree.Ballista"), "Take", "BallistaPostfix");
            peekProgress = progress == null ? null : AccessTools.Method(progress, "Peek", new[] { typeof(Player) });
            if (peekProgress == null) Warn("PoV progress readiness check unavailable; node updates with a player present will be deferred.");
            InstallStatOverrides();
            ParseTunables(); ApplyNodes(); ParseStats();
        }
        static void Patch(Type type, string method, string patch)
        {
            try
            {
                var target = type == null ? null : AccessTools.Method(type, method);
                var postfix = AccessTools.Method(typeof(PoVBalance), patch);
                if (target == null || postfix == null) { Warn("Integration unavailable: " + method); return; }
                var harmony = new Harmony(Plugin.Guid + ".PoVBalance." + patch);
                var hm = new HarmonyMethod(postfix);
                // Preserve the existing encounter-disabling postfix after our tunable override.
                if (patch == "TunablePostfix") hm.priority = Priority.First;
                // ClassTrees.Load is also called for ordinary lookups, even after it
                // has already loaded. Only reapply after a real load or reload.
                var prefix = patch == "ClassesLoaded" ? new HarmonyMethod(AccessTools.Method(typeof(PoVBalance), "ClassesLoading")) : null;
                if (patch == "ClassesLoaded" && Field(classes, "loaded") == null)
                { Warn("Class tree load state unavailable; class tree integration skipped."); return; }
                harmony.Patch(target, prefix: prefix, postfix: hm);
            }
            catch (Exception e) { Warn("Could not patch " + method + ": " + e.Message); }
        }
        static void TreeRebuilt() { ForgetTree(false); ApplyNodes(); }
        static void ClassesLoading(out bool __state)
        {
            __state = !(bool)Field(classes, "loaded").GetValue(null);
        }
        static void ClassesLoaded(bool __state)
        {
            if (!__state || !(bool)Field(classes, "loaded").GetValue(null)) return;
            ForgetTree(true); ApplyNodes();
        }
        static void ForgetTree(bool classTree)
        {
            // Remove only stale objects: current dictionaries contain newly constructed nodes.
            var live = new HashSet<object>();
            foreach (var n in EnumerateNodes(classTree)) live.Add(n.Value);
            var remove = new List<object>();
            foreach (var n in originals.Keys) if (!live.Contains(n) && IsClassNode(n) == classTree) remove.Add(n);
            foreach (var n in remove) { originals.Remove(n); classNodes.Remove(n); }
        }
        static readonly HashSet<object> classNodes = new HashSet<object>();
        static bool IsClassNode(object n) { return classNodes.Contains(n); }
        static IEnumerable<KeyValuePair<string, object>> EnumerateNodes(bool classTree)
        {
            if (!classTree)
            {
                var f = Field(tree, "Nodes"); var dict = f == null ? null : f.GetValue(null) as IDictionary;
                if (dict != null) foreach (DictionaryEntry e in dict) if (e.Value != null) yield return new KeyValuePair<string, object>((string)e.Key, e.Value);
            }
            else
            {
                var f = Field(classes, "defs"); var defs = f == null ? null : f.GetValue(null) as IDictionary;
                if (defs != null) foreach (DictionaryEntry d in defs)
                {
                    var byId = Get(d.Value, "ById") as IDictionary;
                    if (byId == null) continue;
                    foreach (DictionaryEntry e in byId) { var node = Get(e.Value, "Node"); if (node != null) yield return new KeyValuePair<string, object>((string)e.Key, node); }
                }
            }
        }
        static IEnumerable<KeyValuePair<string, float>> Parse(string input)
        {
            var warned = new HashSet<string>();
            foreach (string raw in (input ?? "").Split(';'))
            {
                string item = raw.Trim(); if (item.Length == 0) continue;
                int eq = item.IndexOf('='); float value;
                if (eq <= 0 || !float.TryParse(item.Substring(eq + 1).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) || float.IsNaN(value) || float.IsInfinity(value))
                { if (warned.Add(item)) Warn("Invalid entry: " + item); continue; }
                yield return new KeyValuePair<string, float>(item.Substring(0, eq).Trim(), value);
            }
        }
        static void ParseTunables()
        {
            try
            {
                var next = new Dictionary<string, float>(StringComparer.Ordinal);
                var f = Field(tunables, "byId"); var known = f == null ? null : f.GetValue(null) as IDictionary;
                var warned = new HashSet<string>();
                foreach (var e in Parse(tunablesConfig.Value))
                {
                    if (known == null) { if (warned.Add("unavailable")) Warn("Tunable key list unavailable; overrides skipped."); continue; }
                    if (!known.Contains(e.Key)) { if (warned.Add(e.Key)) Warn("Unknown tunable: " + e.Key); continue; }
                    next[e.Key] = e.Value;
                }
                knobs.Clear(); foreach (var e in next) knobs[e.Key] = e.Value;
            }
            catch (Exception e) { Warn("Could not apply tunables: " + e.Message); }
        }
        static void TunablePostfix(string __0, ref float __result)
        { float value; if (__0 != null && knobs.TryGetValue(__0, out value)) __result = value; }
        static void BallistaPostfix(object __result)
        {
            try { if (__result == null || boltsConfig.Value < 0) return; var f = Field(__result.GetType(), "Extra"); if (f != null) f.SetValue(__result, Math.Min((float)f.GetValue(__result), boltsConfig.Value)); }
            catch (Exception e) { Warn("Could not limit ballista bolts: " + e.Message); }
        }
        sealed class StatRule
        {
            internal char Operation;
            internal float Value;
            internal object Subject;
        }
        // Published as a complete immutable snapshot so hot-path readers never see a partial update.
        static volatile Dictionary<int, StatRule[]> statRules = new Dictionary<int, StatRule[]>();
        static Type statType, subjectType, subjectsType;
        static MethodInfo subjectHas, recompute;
        static FieldInfo progressStats;
        static bool statIntegrationReady;
        static bool statErrorWarned;
        [ThreadStatic] static int statDepth;

        static void InstallStatOverrides()
        {
            MethodInfo get = null, flat = null;
            Harmony harmony = null;
            try
            {
                var set = AccessTools.TypeByName("PassiveTree.StatSet");
                statType = AccessTools.TypeByName("PassiveTree.Stat");
                subjectType = AccessTools.TypeByName("PassiveTree.Subject");
                subjectsType = AccessTools.TypeByName("PassiveTree.Subjects");
                if (set == null || statType == null || subjectType == null || subjectsType == null || progress == null || !statType.IsEnum || !subjectType.IsEnum)
                    throw new InvalidOperationException("required types not found");
                get = AccessTools.Method(set, "Get", new[] { statType, subjectsType });
                flat = AccessTools.Method(set, "Flat", new[] { statType, subjectsType });
                subjectHas = AccessTools.Method(subjectsType, "Has", new[] { subjectType });
                progressStats = Field(progress, "Stats");
                recompute = AccessTools.Method(progress, "RecomputeStats", Type.EmptyTypes);
                if (get == null || flat == null || get.ReturnType != typeof(float) || flat.ReturnType != typeof(float) ||
                    subjectHas == null || peekProgress == null || progressStats == null || recompute == null)
                    throw new InvalidOperationException("required methods or fields not found");
                var patch = typeof(StatPatch<,>).MakeGenericType(statType, subjectsType);
                harmony = new Harmony(Plugin.Guid + ".PoVBalance.StatOverrides");
                var prefix = new HarmonyMethod(AccessTools.Method(patch, "Prefix"));
                var postfix = new HarmonyMethod(AccessTools.Method(patch, "Postfix"));
                var finalizer = new HarmonyMethod(AccessTools.Method(patch, "Finalizer"));
                harmony.Patch(get, prefix: prefix, postfix: postfix, finalizer: finalizer);
                harmony.Patch(flat, prefix: prefix, postfix: postfix, finalizer: finalizer);
                statIntegrationReady = true;
            }
            catch (Exception e)
            {
                // Avoid leaving only one half of the Get/Flat integration installed.
                if (harmony != null)
                {
                    try { if (get != null) harmony.Unpatch(get, HarmonyPatchType.All, harmony.Id); if (flat != null) harmony.Unpatch(flat, HarmonyPatchType.All, harmony.Id); }
                    catch (Exception cleanup) { Warn("Stat patch cleanup failed: " + cleanup.Message); }
                }
                Warn("Stat overrides unavailable: " + e.Message);
            }
        }
        static void ParseStats()
        {
            if (statsConfig == null || !statIntegrationReady) return;
            try
            {
                var pending = new Dictionary<int, List<StatRule>>();
                var warned = new HashSet<string>(StringComparer.Ordinal);
                foreach (string raw in (statsConfig.Value ?? "").Split(';'))
                {
                    string rule = raw.Trim(); if (rule.Length == 0) continue;
                    int at = rule.IndexOf("<=", StringComparison.Ordinal); char op = '<'; int width = 2;
                    if (at < 0) { at = rule.IndexOf(">=", StringComparison.Ordinal); op = '>'; }
                    if (at < 0) { at = rule.IndexOf('*'); op = '*'; width = 1; }
                    float value;
                    if (at <= 0 || !float.TryParse(rule.Substring(at + width).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) || float.IsNaN(value) || float.IsInfinity(value))
                    { if (warned.Add(rule)) Warn("Invalid stat rule: " + rule); continue; }
                    string selector = rule.Substring(0, at).Trim();
                    int subjectAt = selector.IndexOf('@');
                    string name = (subjectAt < 0 ? selector : selector.Substring(0, subjectAt)).Trim();
                    string subjectName = subjectAt < 0 ? null : selector.Substring(subjectAt + 1).Trim();
                    if (Array.IndexOf(Enum.GetNames(statType), name) < 0)
                    { if (warned.Add("stat:" + name)) Warn("Unknown stat: " + name); continue; }
                    object subject = null;
                    if (subjectName != null)
                    {
                        if (Array.IndexOf(Enum.GetNames(subjectType), subjectName) < 0)
                        { if (warned.Add("subject:" + subjectName)) Warn("Unknown subject: " + subjectName); continue; }
                        subject = Enum.Parse(subjectType, subjectName, false);
                    }
                    int key = Convert.ToInt32(Enum.Parse(statType, name, false), CultureInfo.InvariantCulture);
                    List<StatRule> list;
                    if (!pending.TryGetValue(key, out list)) pending[key] = list = new List<StatRule>();
                    list.Add(new StatRule { Operation = op, Value = value, Subject = subject });
                }
                var next = new Dictionary<int, StatRule[]>();
                foreach (var entry in pending) next.Add(entry.Key, entry.Value.ToArray());
                statErrorWarned = false;
                statRules = next;
                var player = CachedProgress();
                if (player != null) recompute.Invoke(player, null);
                else if (Player.m_localPlayer != null) { statsRecomputePending = true; RetryWhenReady(); }
            }
            catch (Exception e) { Warn("Could not apply stat rules: " + e.Message); }
        }
        static class StatPatch<TStat, TSubjects>
        {
            static void Prefix(out bool __state)
            {
                __state = statRules.Count != 0;
                if (__state) ++statDepth;
            }
            static void Postfix(object __instance, TStat __0, TSubjects __1, ref float __result, bool __state)
            {
                if (!__state || statDepth != 1) return;
                try
                {
                    StatRule[] rules;
                    if (!statRules.TryGetValue(Convert.ToInt32(__0, CultureInfo.InvariantCulture), out rules)) return;
                    object player = CachedProgress();
                    if (player == null || !ReferenceEquals(__instance, progressStats.GetValue(player))) return;
                    foreach (var rule in rules)
                    {
                        if (rule.Subject != null && !(bool)subjectHas.Invoke(__1, new[] { rule.Subject })) continue;
                        if (rule.Operation == '<') __result = Math.Min(__result, rule.Value);
                        else if (rule.Operation == '>') __result = Math.Max(__result, rule.Value);
                        else __result *= rule.Value;
                    }
                }
                catch (Exception e) { if (!statErrorWarned) { statErrorWarned = true; Warn("Stat rule failed: " + e.Message); } }
            }
            static Exception Finalizer(Exception __exception, bool __state)
            {
                if (__state) --statDepth;
                return __exception;
            }
        }
        static void ApplyNodes()
        {
            if (applying || tree == null || nodesConfig == null || (originals.Count == 0 && string.IsNullOrWhiteSpace(nodesConfig.Value))) return;
            try
            {
                if (Player.m_localPlayer != null && CachedProgress() == null)
                {
                    if (!nodesPending) Warn("Node overrides deferred until PoV progress has finished loading.");
                    nodesPending = true; RetryWhenReady(); return;
                }
            }
            catch (Exception e) { Warn("Node overrides deferred: progress readiness check failed: " + e.Message); nodesPending = true; RetryWhenReady(); return; }
            nodesPending = false;
            applying = true;
            try
            {
                var reapply = AccessTools.Method(tree, "Reapply", new[] { typeof(float) });
                var snapshot = AccessTools.Method(tree, "Resnapshot");
                var refresh = povPlugin == null ? null : AccessTools.Method(povPlugin, "RefreshNumbers");
                if (reapply == null || snapshot == null || refresh == null) { Warn("Tree refresh methods unavailable; node overrides skipped."); return; }
                var treeNodesField = Field(tree, "Nodes");
                var treeNodes = treeNodesField == null ? null : treeNodesField.GetValue(null) as IDictionary;
                if (treeNodes == null || treeNodes.Count == 0) return; // RebuildTree postfix will retry.
                var cached = CachedProgress();
                if (cached != null)
                {
                    var allocated = Get(cached, "Allocated") as IEnumerable;
                    if (allocated == null) { Warn("Node overrides skipped: allocated nodes are unavailable."); return; }
                    int count = 0;
                    foreach (var id in allocated)
                    {
                        count++;
                        if (id is string && !treeNodes.Contains(id))
                        { Warn("Node overrides skipped: an allocated node is missing from the PoV tree: " + id); return; }
                    }
                    UnityEngine.Debug.Log("[PoV Balance] Updating node overrides for a loaded player; allocated nodes: " + count);
                }
                // Work in unscaled base values before recording and snapshotting.
                reapply.Invoke(null, new object[] { 1f });
                foreach (var entry in originals)
                {
                    var mods = Get(entry.Key, "Mods") as IList; if (mods == null) continue;
                    foreach (var original in entry.Value) if (original.Key < mods.Count)
                    { object mod = mods[original.Key]; var value = Field(mod.GetType(), "Value"); value.SetValue(mod, original.Value); mods[original.Key] = mod; }
                }
                originals.Clear(); classNodes.Clear();
                var all = new Dictionary<string, object>(StringComparer.Ordinal); var classSet = new HashSet<object>();
                foreach (var n in EnumerateNodes(false)) if (!all.ContainsKey(n.Key)) all.Add(n.Key, n.Value);
                foreach (var n in EnumerateNodes(true)) { classSet.Add(n.Value); if (!all.ContainsKey(n.Key)) all.Add(n.Key, n.Value); }
                var warned = new HashSet<string>();
                foreach (var entry in Parse(nodesConfig.Value))
                {
                    int split = entry.Key.LastIndexOf('#'); bool indexed = split >= 0;
                    if (!indexed) split = entry.Key.LastIndexOf('.');
                    int index = -1;
                    if (split <= 0 || split == entry.Key.Length - 1 || (indexed && (!int.TryParse(entry.Key.Substring(split + 1), out index) || index < 0)))
                    { if (warned.Add(entry.Key)) Warn("Invalid node selector: " + entry.Key); continue; }
                    string id = entry.Key.Substring(0, split).Trim(), selector = entry.Key.Substring(split + 1).Trim(); object node;
                    if (!all.TryGetValue(id, out node)) { if (warned.Add(id)) Warn("Node not found: " + id); continue; }
                    var mods = Get(node, "Mods") as IList; bool hit = false;
                    if (mods != null) for (int i = 0; i < mods.Count; i++)
                    {
                        object mod = mods[i]; var key = Field(mod.GetType(), "Key"); var value = Field(mod.GetType(), "Value");
                        if (key == null || value == null || (indexed ? i != index : key.GetValue(mod).ToString() != selector)) continue;
                        Dictionary<int, float> saved; if (!originals.TryGetValue(node, out saved)) originals[node] = saved = new Dictionary<int, float>();
                        if (!saved.ContainsKey(i)) saved[i] = (float)value.GetValue(mod);
                        if (classSet.Contains(node)) classNodes.Add(node);
                        value.SetValue(mod, entry.Value); mods[i] = mod; hit = true;
                    }
                    if (!hit && warned.Add(entry.Key)) Warn("Mod not found: " + entry.Key);
                }
                snapshot.Invoke(null, null); refresh.Invoke(null, null);
                var player = CachedProgress();
                if (player != null) AccessTools.Method(progress, "RecomputeStats")?.Invoke(player, null);
            }
            catch (Exception e) { Warn("Could not apply node overrides: " + e); }
            finally { applying = false; }
        }
    }
}
