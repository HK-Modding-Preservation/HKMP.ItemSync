using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using HkmpItemSync.Extensions;
using HkmpItemSync.Diagnostics;
using ItemChanger;
using ItemChanger.Modules;
using Newtonsoft.Json;
using HkmpItemSync.Shared;

namespace HkmpItemSync.World
{
    internal sealed class PlayerDataWorldProvider
    {
        private sealed class CatalogEntry
        {
            public string field { get; set; }
            public string category { get; set; }
            public bool consumeSimpleKey { get; set; }
        }

        private static readonly HashSet<string> BossBattleScenes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Crossroads_09",
            "Crossroads_10",
            "Fungus1_04",
            "Fungus2_31",
            "Fungus3_23",
            "Ruins1_24",
            "Waterways_02",
            "Waterways_13",
            "Mines_23",
            "Deepnest_East_14",
            "Hive_05",
            "Abyss_20"
        };
        private readonly List<WorldStateBinding> _bindings = new List<WorldStateBinding>();
        private readonly Dictionary<FieldInfo, string> _pendingBossValues = new Dictionary<FieldInfo, string>();
        private readonly HashSet<string> _captureIssuesLogged = new HashSet<string>(StringComparer.Ordinal);
        private readonly FieldInfo _simpleKeysField;

        public PlayerDataWorldProvider()
        {
            _simpleKeysField = typeof(PlayerData).GetField("simpleKeys", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            LoadCatalog();
        }

        public IEnumerable<WorldStateBinding> Bindings => _bindings;

        public void Poll()
        {
            if (_pendingBossValues.Count == 0 || IsBossBattleScene()) return;
            foreach (var entry in _pendingBossValues.ToArray())
            {
                if (ApplyField(entry.Key, true, false))
                {
                    _pendingBossValues.Remove(entry.Key);
                    ItemSyncDiagnostics.Record("WORLD", "PENDING_BOSS_STATE_APPLIED", "field=" + entry.Key.Name + "; value=" + entry.Value);
                }
            }
        }

        public void ResetSession()
        {
            _pendingBossValues.Clear();
            _captureIssuesLogged.Clear();
        }

        private void LoadCatalog()
        {
            var assembly = Assembly.GetExecutingAssembly();
            using (var stream = assembly.GetManifestResourceStream("HkmpItemSync.Resources.world-state-catalog.json"))
            {
                if (stream == null) throw new InvalidOperationException("World state catalog resource is missing.");
                using (var reader = new StreamReader(stream))
                {
                    var entries = JsonConvert.DeserializeObject<List<CatalogEntry>>(reader.ReadToEnd()) ?? new List<CatalogEntry>();
                    var registered = new HashSet<string>(StringComparer.Ordinal);
                    var missingFields = new List<string>();
                    var incompatibleFields = new List<string>();
                    foreach (var entry in entries)
                    {
                        if (entry == null || string.IsNullOrWhiteSpace(entry.field)) continue;
                        var field = typeof(PlayerData).GetField(entry.field, BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                        if (field == null)
                        {
                            missingFields.Add(entry.field);
                            continue;
                        }
                        if (field.FieldType != typeof(bool) && field.FieldType != typeof(int))
                        {
                            incompatibleFields.Add(entry.field + ":" + field.FieldType.FullName);
                            continue;
                        }
                        SyncCategory category;
                        if (!Enum.TryParse(entry.category, true, out category)) category = SyncCategory.WorldProgress;
                        var subcategory = ClassifySubcategory(field.Name, category);
                        if (subcategory == SyncSubcategory.Charms || subcategory == SyncSubcategory.Skills ||
                            subcategory == SyncSubcategory.KeysAndRelics || subcategory == SyncSubcategory.DreamersAndWorldEvents)
                            category = SyncCategory.WorldProgress;
                        else if (category == SyncCategory.WorldProgress && subcategory != SyncSubcategory.None)
                            category = CategoryFor(subcategory);
                        AddBinding(field, category, entry.consumeSimpleKey, subcategory);
                        registered.Add(field.Name);
                    }

                    var allFields = typeof(PlayerData).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    var fields = allFields
                        .Where(field => (field.FieldType == typeof(bool) || field.FieldType == typeof(int)) && !field.IsStatic)
                        .OrderBy(field => field.Name, StringComparer.Ordinal);
                    foreach (var field in fields)
                    {
                        if (registered.Contains(field.Name)) continue;
                        var subcategory = ClassifySubcategory(field.Name, SyncCategory.WorldProgress);
                        if (subcategory == SyncSubcategory.None) continue;
                        var category = CategoryFor(subcategory);
                        AddBinding(field, category, false, subcategory);
                    }
                    if (missingFields.Count > 0) ItemSyncDiagnostics.Warn("PlayerData catalog fields missing from this game build: " + string.Join(",", missingFields));
                    if (incompatibleFields.Count > 0) ItemSyncDiagnostics.Warn("Unsupported PlayerData catalog field types: " + string.Join(",", incompatibleFields));
                }
            }
        }

        private void AddBinding(FieldInfo field, SyncCategory category, bool consumeSimpleKey, SyncSubcategory subcategory)
        {
            if (field == null || (field.FieldType != typeof(bool) && field.FieldType != typeof(int))) return;
            var stateId = "playerdata/" + field.Name;
            if (RoomSettingsDto.IsLocalEquipment(stateId) || IsDerivedSlyState(stateId)) return;
            if (_bindings.Any(binding => string.Equals(binding.StateId, stateId, StringComparison.Ordinal))) return;
            _bindings.Add(new WorldStateBinding
            {
                StateId = stateId,
                Category = category,
                Subcategory = subcategory,
                Monotonic = field.FieldType == typeof(bool) && category != SyncCategory.Switches && subcategory != SyncSubcategory.DoorsAndGates,
                Capture = () => Capture(field),
                Apply = value => Apply(field, value, category, subcategory, consumeSimpleKey)
            });
        }

        internal static bool IsDerivedSlyState(string stateId)
        {
            return stateId == "playerdata/hasNailArt" || stateId == "playerdata/hasAllNailArts" ||
                stateId == "playerdata/gotSlyCharm";
        }

        internal static void ReconcileSlyProgress()
        {
            if (!(PlayerDataReflection.GetInstance() is PlayerData data)) return;
            var rescue = ItemChanger.Internal.Ref.Settings == null ? null : ItemChangerMod.Modules?.Get<SlyRescuedEvent>();
            ReconcileSlyProgress(data, rescue);
        }

        private static void ReconcileSlyProgress(PlayerData data, SlyRescuedEvent rescue)
        {
            data.hasNailArt = data.hasCyclone || data.hasDashSlash || data.hasUpwardSlash;
            data.hasAllNailArts = data.hasCyclone && data.hasDashSlash && data.hasUpwardSlash;
            if (!data.gotCharm_26) data.gotSlyCharm = false;
            if (rescue == null) return;
            data.slyRescued |= rescue.SlyRescued;
            rescue.SlyRescued = data.slyRescued;
        }

        private static SyncSubcategory ClassifySubcategory(string fieldName, SyncCategory fallback)
        {
            if (string.IsNullOrWhiteSpace(fieldName)) return SyncSubcategory.None;
            var name = fieldName.ToLowerInvariant();
            if (name == "citygateclosed") return SyncSubcategory.DoorsAndGates;
            if (fallback == SyncCategory.Switches || name.Contains("lever") || name.Contains("switch"))
                return SyncSubcategory.LeversAndSwitches;
            if (name == "haswalljump" || name == "hasdreamgate" || name == "hascyclone" || name == "hasupwardslash")
                return SyncSubcategory.Skills;
            if (name == "hastrampass" || name == "hasgodfinder") return SyncSubcategory.KeysAndRelics;
            if (name.Contains("rescued") || name.Contains("encounter") || name == "hornet_f19" ||
                name == "hornetcitybridge_ready" || name == "openedslyshop" || name == "openedmappershop" ||
                name == "hornetcitybridge_completed" || name == "quirrelepiloguecompleted" || name == "godseekerunlocked")
                return SyncSubcategory.DreamersAndWorldEvents;
            if (name.StartsWith("visited", StringComparison.Ordinal)) return SyncSubcategory.MapVisits;
            if (name.Contains("defeated") || name.Contains("killed") || name.Contains("bossdead") || name.Contains("bossdefeated") || name.Contains("bossdestroyed") || name.Contains("pantheon") || name.Contains("godhome") || name.Contains("dreamwarrior")) return SyncSubcategory.Bosses;
            if (name.Contains("dreamer") || name.Contains("lurien") || name.Contains("monomon") || name.Contains("herrah") || name.Contains("worldevent") || name.Contains("blackegg")) return SyncSubcategory.DreamersAndWorldEvents;
            if (name.Contains("break") || name.Contains("broken") || name.Contains("wall") || name.Contains("barricade") || name.Contains("debris") || name.Contains("destroyed")) return SyncSubcategory.BreakableWalls;
            if (name.Contains("orb") || name.Contains("activated") || name.Contains("activator")) return SyncSubcategory.LeversAndSwitches;
            if (name.Contains("door") || name.Contains("gate") || name.Contains("passage") || name.Contains("bridge") || name.Contains("tram") || name.Contains("shortcut")) return SyncSubcategory.DoorsAndGates;
            if (name.Contains("geo")) return SyncSubcategory.Geo;
            if (name.Contains("grub") || name.Contains("essence") || name.Contains("root")) return SyncSubcategory.GrubsAndEssence;
            if (name.Contains("charm")) return SyncSubcategory.Charms;
            if (name.Contains("spell") || name.Contains("dash") || name.Contains("claw") || name.Contains("wing") || name.Contains("nailart") || name.Contains("dreamnail") || name.Contains("skill")) return SyncSubcategory.Skills;
            if (name.Contains("key") || name.Contains("relic") || name.Contains("journal") || name.Contains("idol") || name.Contains("seal") || name.Contains("crest") || name.Contains("godtuner")) return SyncSubcategory.KeysAndRelics;
            if (name.Contains("map") || name.Contains("visit") || name.Contains("visited")) return SyncSubcategory.MapVisits;
            if (fallback == SyncCategory.Transitions) return SyncSubcategory.Transitions;
            if (fallback == SyncCategory.Bosses) return SyncSubcategory.Bosses;
            if (fallback == SyncCategory.Breakables) return SyncSubcategory.BreakableWalls;
            if (fallback == SyncCategory.Switches) return SyncSubcategory.LeversAndSwitches;
            if (fallback == SyncCategory.Doors) return SyncSubcategory.DoorsAndGates;
            return SyncSubcategory.None;
        }

        private static SyncCategory CategoryFor(SyncSubcategory subcategory)
        {
            switch (subcategory)
            {
                case SyncSubcategory.Bosses: return SyncCategory.Bosses;
                case SyncSubcategory.BreakableWalls: return SyncCategory.Breakables;
                case SyncSubcategory.LeversAndSwitches: return SyncCategory.Switches;
                case SyncSubcategory.DoorsAndGates: return SyncCategory.Doors;
                case SyncSubcategory.Transitions: return SyncCategory.Transitions;
                case SyncSubcategory.Items: return SyncCategory.Items;
                case SyncSubcategory.Charms:
                case SyncSubcategory.Skills:
                case SyncSubcategory.KeysAndRelics: return SyncCategory.WorldProgress;
                default: return SyncCategory.WorldProgress;
            }
        }

        private string Capture(FieldInfo field)
        {
            var target = GetTarget(field);
            if (!field.IsStatic && target == null)
            {
                if (_captureIssuesLogged.Add(field.Name))
                    ItemSyncDiagnostics.Record("WORLD", "PLAYERDATA_CAPTURE_WAITING", "field=" + field.Name + "; reason=PlayerData.instance-unavailable");
                return null;
            }
            try
            {
                var value = field.GetValue(target);
                if (field.FieldType == typeof(bool)) return ((bool)value) ? "true" : "false";
                if (field.FieldType == typeof(int)) return ((int)value).ToString(System.Globalization.CultureInfo.InvariantCulture);
                return null;
            }
            catch (Exception exception)
            {
                if (_captureIssuesLogged.Add(field.Name))
                    ItemSyncDiagnostics.Warn("Could not capture PlayerData field '" + field.Name + "': " + exception);
                return null;
            }
        }

        private void Apply(FieldInfo field, string value, SyncCategory category, SyncSubcategory subcategory, bool consumeSimpleKey)
        {
            if (field.FieldType == typeof(int))
            {
                int parsedInteger;
                if (!int.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out parsedInteger)) return;
                if (!ApplyField(field, parsedInteger, consumeSimpleKey))
                    throw new InvalidOperationException("PlayerData is not ready to receive the synchronized numeric field.");
                return;
            }
            bool parsed;
            if (!bool.TryParse(value, out parsed)) return;
            if (category != SyncCategory.Switches && category != SyncCategory.Doors &&
                subcategory != SyncSubcategory.DoorsAndGates && !parsed) return;
            if (category == SyncCategory.Bosses && parsed && IsBossBattleScene())
            {
                _pendingBossValues[field] = value;
                return;
            }
            if (!ApplyField(field, parsed, consumeSimpleKey))
                throw new InvalidOperationException("PlayerData is not ready to receive the synchronized field.");
        }

        private bool ApplyField(FieldInfo field, object value, bool consumeSimpleKey)
        {
            var target = GetTarget(field);
            if (!field.IsStatic && target == null) return false;
            try
            {
                var current = field.GetValue(target);
                if (value is bool parsed && parsed && current is bool currentValue && !currentValue && consumeSimpleKey && _simpleKeysField != null)
                {
                    var keyCount = Convert.ToInt32(_simpleKeysField.GetValue(target));
                    if (keyCount > 0) _simpleKeysField.SetValue(target, keyCount - 1);
                }
                field.SetValue(target, value);
                if (field.Name == nameof(PlayerData.slyRescued) || field.Name == nameof(PlayerData.hasCyclone) ||
                    field.Name == nameof(PlayerData.hasDashSlash) || field.Name == nameof(PlayerData.hasUpwardSlash))
                    ReconcileSlyProgress();
                if (field.Name == "geo" && target is PlayerData data)
                    Client.SessionSaveSlotService.QueueGeoRefresh(data);
                if ((field.Name == "cityBridge1" || field.Name == "cityBridge2") && value is bool opened && opened &&
                    !Equals(current, value))
                {
                    foreach (var lever in UnityEngine.Object.FindObjectsOfType<BridgeLever>())
                    {
                        if (lever.playerDataBool != field.Name) continue;
                        typeof(BridgeLever).GetMethod("Start", BindingFlags.NonPublic | BindingFlags.Instance)?.Invoke(lever, null);
                    }
                }
                return true;
            }
            catch (Exception exception)
            {
                ItemSyncDiagnostics.Warn("Could not apply PlayerData field '" + field.Name + "': " + exception.Message);
                return false;
            }
        }

        private static bool IsBossBattleScene()
        {
            var sceneName = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name ?? string.Empty;
            return BossBattleScenes.Contains(sceneName) ||
                sceneName.IndexOf("GG_", StringComparison.OrdinalIgnoreCase) >= 0 ||
                sceneName.IndexOf("Battle", StringComparison.OrdinalIgnoreCase) >= 0 ||
                sceneName.IndexOf("Boss", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private object GetTarget(FieldInfo field)
        {
            if (field.IsStatic) return null;
            if (!PlayerDataReflection.HasInstanceAccessor)
            {
                if (_captureIssuesLogged.Add("PlayerData.instance"))
                    ItemSyncDiagnostics.Error("PlayerData.instance is not exposed as a static field or property; PlayerData world-state capture is unavailable.");
                return null;
            }
            try
            {
                var instance = PlayerDataReflection.GetInstance();
                if (instance == null && _captureIssuesLogged.Add("PlayerData.instance-null"))
                    ItemSyncDiagnostics.Record("WORLD", "PLAYERDATA_CAPTURE_WAITING", "reason=PlayerData.instance-null");
                return instance;
            }
            catch (Exception exception)
            {
                if (_captureIssuesLogged.Add("PlayerData.instance"))
                    ItemSyncDiagnostics.Error("Could not read PlayerData.instance: " + exception);
                return null;
            }
        }
    }
}
