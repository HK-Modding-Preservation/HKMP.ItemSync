using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using HkmpItemSync.Extensions;
using HkmpItemSync.Shared;

namespace HkmpItemSync.World
{
    internal sealed class SceneDataWorldProvider
    {
        private const BindingFlags InstanceFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private const BindingFlags StaticFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        private readonly Action<WorldStateBinding> _register;
        private readonly Dictionary<string, EntryBinding> _entries = new Dictionary<string, EntryBinding>(StringComparer.Ordinal);
        private int _lastScanFrame = -120;

        private sealed class EntryBinding
        {
            public WorldStateBinding Registration;
            public object Owner;
            public MemberInfo ListMember;
            public MemberInfo ValueMember;
            public string Scene;
            public string Id;
            public string ValueName;
            public bool BooleanList;
            public int Index;
        }

        public SceneDataWorldProvider(Action<WorldStateBinding> register)
        {
            _register = register ?? throw new ArgumentNullException(nameof(register));
        }

        internal Action<WorldStateBinding> Unregister { get; set; }

        public void ResetSession()
        {
            foreach (var binding in _entries.Values) Unregister?.Invoke(binding.Registration);
            _entries.Clear();
            _lastScanFrame = UnityEngine.Time.frameCount - 120;
        }

        internal static void ApplySwitch(WorldStateDto state)
        {
            const string prefix = "scenedata/bool/";
            if (!state.StateId.StartsWith(prefix, StringComparison.Ordinal) ||
                !bool.TryParse(state.Payload, out var active)) return;
            var parts = state.StateId.Substring(prefix.Length).Split(new[] { '/' }, 2);
            if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0 ||
                Classify(parts[1], parts[0]).Category != SyncCategory.Switches) return;
            var data = SceneData.instance;
            if (data == null || data.persistentBoolItems == null) return;
            var entry = new PersistentBoolData { sceneName = parts[0], id = parts[1] };
            var existing = data.FindMyState(entry);
            if (existing != null) entry = existing;
            entry.activated = active;
            data.SaveMyState(entry);
        }

        public void Poll()
        {
            if (UnityEngine.Time.frameCount - _lastScanFrame < 120) return;
            _lastScanFrame = UnityEngine.Time.frameCount;
            var type = FindType("SceneData");
            if (type == null) return;
            var instance = ReadMember(type, null, "instance");
            if (instance == null) return;
            RegisterList(instance, "persistentBoolItems", true);
            RegisterList(instance, "persistentIntItems", false);
        }

        private void RegisterList(object owner, string listName, bool booleanList)
        {
            var member = FindMember(owner.GetType(), listName);
            if (member == null) return;
            var list = ReadMember(member, owner) as IList;
            if (list == null) return;
            for (var index = 0; index < list.Count; index++)
            {
                var boxed = list[index];
                if (boxed == null) continue;
                var id = Convert.ToString(ReadMember(boxed.GetType(), boxed, "id", "Id"), CultureInfo.InvariantCulture) ?? string.Empty;
                var scene = Convert.ToString(ReadMember(boxed.GetType(), boxed, "sceneName", "SceneName"), CultureInfo.InvariantCulture) ?? string.Empty;
                var valueName = booleanList ? "activated" : "value";
                var valueMember = FindMember(boxed.GetType(), valueName);
                if (valueMember == null) continue;
                var rawValue = ReadMember(valueMember, boxed);
                if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(scene) || rawValue == null) continue;
                var stateId = "scenedata/" + (booleanList ? "bool/" : "int/") + scene + "/" + id;
                if (_entries.TryGetValue(stateId, out var existing))
                {
                    existing.Owner = owner;
                    existing.ListMember = member;
                    existing.ValueMember = valueMember;
                    existing.Index = index;
                    continue;
                }

                var descriptor = Classify(id, scene);
                var binding = new EntryBinding
                {
                    Owner = owner,
                    ListMember = member,
                    ValueMember = valueMember,
                    Scene = scene,
                    Id = id,
                    ValueName = valueName,
                    BooleanList = booleanList,
                    Index = index
                };
                _entries.Add(stateId, binding);
                binding.Registration = new WorldStateBinding
                {
                    StateId = stateId,
                    Category = descriptor.Category,
                    Subcategory = descriptor.Subcategory,
                    Monotonic = false,
                    Capture = () => CaptureValue(binding),
                    Apply = payload => ApplyValue(binding, payload)
                };
                _register(binding.Registration);
            }
        }

        private static string CaptureValue(EntryBinding binding)
        {
            if (!TryGetEntry(binding, out _, out var entry)) return null;
            var current = ReadMember(binding.ValueMember, entry);
            if (current == null) return null;
            if (current is bool boolean) return boolean ? "true" : "false";
            return Convert.ToString(current, CultureInfo.InvariantCulture);
        }

        private static void ApplyValue(EntryBinding binding, string payload)
        {
            if (!TryGetEntry(binding, out var list, out var entry))
                throw new InvalidOperationException("Persistent SceneData entry is not present: " + binding.Scene + "/" + binding.Id);

            object converted;
            if (binding.BooleanList)
            {
                if (!bool.TryParse(payload, out var parsed)) return;
                converted = parsed;
            }
            else
            {
                if (!int.TryParse(payload, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) return;
                converted = parsed;
            }

            if (!TryWriteMember(binding.ValueMember, entry, converted))
                throw new InvalidOperationException("SceneData persistent value is not writable: " + binding.ValueName);
            if (entry.GetType().IsValueType) list[binding.Index] = entry;
        }

        private static bool TryGetEntry(EntryBinding binding, out IList list, out object entry)
        {
            list = binding.Owner == null ? null : ReadMember(binding.ListMember, binding.Owner) as IList;
            entry = null;
            if (list == null) return false;

            if (binding.Index >= 0 && binding.Index < list.Count)
            {
                var candidate = list[binding.Index];
                if (candidate != null && Matches(candidate, binding.Scene, binding.Id))
                {
                    entry = candidate;
                    return true;
                }
            }

            for (var index = 0; index < list.Count; index++)
            {
                var candidate = list[index];
                if (candidate == null || !Matches(candidate, binding.Scene, binding.Id)) continue;
                binding.Index = index;
                entry = candidate;
                return true;
            }
            return false;
        }

        private static bool Matches(object value, string scene, string id)
        {
            var entryId = Convert.ToString(ReadMember(value.GetType(), value, "id", "Id"), CultureInfo.InvariantCulture);
            var entryScene = Convert.ToString(ReadMember(value.GetType(), value, "sceneName", "SceneName"), CultureInfo.InvariantCulture);
            return string.Equals(entryId, id, StringComparison.Ordinal) && string.Equals(entryScene, scene, StringComparison.Ordinal);
        }

        private static (SyncCategory Category, SyncSubcategory Subcategory) Classify(string id, string scene)
        {
            var subcategory = RoomSettingsDto.InferSubcategory(SyncCategory.WorldProgress, id, null);
            if (subcategory == SyncSubcategory.None)
            {
                var value = id.ToLowerInvariant();
                if (value.Contains("boss") || value.Contains("defeat") || value.Contains("killed")) subcategory = SyncSubcategory.Bosses;
                else if (value.Contains("break") || value.Contains("wall") || value.Contains("barricade")) subcategory = SyncSubcategory.BreakableWalls;
                else if (value.Contains("lever") || value.Contains("switch") || value.Contains("button") || value.Contains("activated")) subcategory = SyncSubcategory.LeversAndSwitches;
                else if (value.Contains("door") || value.Contains("gate") || value.Contains("bridge") || value.Contains("tram")) subcategory = SyncSubcategory.DoorsAndGates;
                else if (value.Contains("map") || value.Contains("visit")) subcategory = SyncSubcategory.MapVisits;
            }
            SyncCategory category;
            switch (subcategory)
            {
                case SyncSubcategory.Bosses: category = SyncCategory.Bosses; break;
                case SyncSubcategory.BreakableWalls: category = SyncCategory.Breakables; break;
                case SyncSubcategory.LeversAndSwitches: category = SyncCategory.Switches; break;
                case SyncSubcategory.DoorsAndGates: category = SyncCategory.Doors; break;
                case SyncSubcategory.Transitions: category = SyncCategory.Transitions; break;
                default: category = SyncCategory.WorldProgress; break;
            }
            return (category, subcategory);
        }

        private static Type FindType(string fullName)
        {
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                var type = assembly.GetType(fullName, false);
                if (type != null) return type;
            }
            return null;
        }

        private static MemberInfo FindMember(Type type, string name)
        {
            for (var current = type; current != null; current = current.BaseType)
            {
                var field = current.GetField(name, InstanceFlags | StaticFlags | BindingFlags.DeclaredOnly | BindingFlags.IgnoreCase);
                if (field != null) return field;
                var property = current.GetProperty(name, InstanceFlags | StaticFlags | BindingFlags.DeclaredOnly | BindingFlags.IgnoreCase);
                if (property != null && property.GetIndexParameters().Length == 0) return property;
            }
            return null;
        }

        private static object ReadMember(Type type, object instance, params string[] names)
        {
            foreach (var name in names)
            {
                var member = FindMember(type, name);
                if (member != null) return ReadMember(member, instance);
            }
            return null;
        }

        private static object ReadMember(MemberInfo member, object instance)
        {
            try
            {
                if (member is FieldInfo field) return field.GetValue(instance);
                if (member is PropertyInfo property) return property.GetValue(instance, null);
            }
            catch { }
            return null;
        }


        private static bool TryWriteMember(MemberInfo member, object instance, object value)
        {
            try
            {
                if (member is FieldInfo field)
                {
                    field.SetValue(instance, Convert.ChangeType(value, field.FieldType, CultureInfo.InvariantCulture));
                    return true;
                }
                if (member is PropertyInfo property && property.CanWrite)
                {
                    property.SetValue(instance, Convert.ChangeType(value, property.PropertyType, CultureInfo.InvariantCulture), null);
                    return true;
                }
            }
            catch { }
            return false;
        }
    }
}
