using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HkmpItemSync.Extensions;
using HkmpItemSync.Diagnostics;
using HkmpItemSync.Shared;

namespace HkmpItemSync.World
{
    internal sealed class FsmStateAdapter : IDisposable
    {
        private readonly WorldStateEngine _engine;
        private readonly List<PlayMakerFSM> _activeFsms = new List<PlayMakerFSM>();
        private readonly Dictionary<string, PlayMakerFSM> _activeFsmsByIdentity = new Dictionary<string, PlayMakerFSM>(StringComparer.Ordinal);
        private readonly Dictionary<string, PlayMakerFSM> _fsmsByStateId = new Dictionary<string, PlayMakerFSM>(StringComparer.Ordinal);
        private readonly Dictionary<string, PlayMakerFSM> _fsmsByNamedStateId = new Dictionary<string, PlayMakerFSM>(StringComparer.Ordinal);
        private int _nextCleanupFrame;
        private int _scannedScene = int.MinValue;
        private sealed class NamedStateRegistration
        {
            public string StateId;
            public string SceneName;
            public string ObjectPath;
            public string FsmName;
            public string StateName;
            public SyncCategory Category;
            public SyncSubcategory Subcategory;
        }

        private readonly Dictionary<string, FsmStateRegistration> _registrations = new Dictionary<string, FsmStateRegistration>(StringComparer.Ordinal);
        private readonly Dictionary<string, List<FsmStateRegistration>> _registrationsByIdentity = new Dictionary<string, List<FsmStateRegistration>>(StringComparer.Ordinal);
        private readonly List<FsmStateRegistration> _unscopedRegistrations = new List<FsmStateRegistration>();
        private readonly Dictionary<string, NamedStateRegistration> _namedRegistrations = new Dictionary<string, NamedStateRegistration>(StringComparer.Ordinal);
        private readonly Dictionary<string, List<NamedStateRegistration>> _namedRegistrationsByIdentity = new Dictionary<string, List<NamedStateRegistration>>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _pendingValues = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _pendingNamedValues = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly HashSet<string> _missingVariableLogged = new HashSet<string>(StringComparer.Ordinal);
        private bool _disposed;

        public FsmStateAdapter(WorldStateEngine engine)
        {
            _engine = engine;
            On.PlayMakerFSM.OnEnable += OnFsmEnable;
            ItemSyncApi.FsmStateRegistered += Register;
            foreach (var registration in ItemSyncApi.GetFsmRegistrations()) Register(registration);
            foreach (var fsm in UnityEngine.Object.FindObjectsOfType<PlayMakerFSM>()) TrackFsm(fsm);
        }

        public void Register(FsmStateRegistration registration)
        {
            if (_disposed || registration == null || string.IsNullOrWhiteSpace(registration.StateId)) return;
            if (_registrations.ContainsKey(registration.StateId)) return;
            _registrations.Add(registration.StateId, registration);
            var identity = CreateIdentity(registration.SceneName, registration.ObjectPath, registration.FsmName);
            if (string.IsNullOrEmpty(registration.SceneName) || string.IsNullOrEmpty(registration.ObjectPath))
            {
                _unscopedRegistrations.Add(registration);
            }
            else
            {
                if (!_registrationsByIdentity.TryGetValue(identity, out var registrations))
                {
                    registrations = new List<FsmStateRegistration>();
                    _registrationsByIdentity.Add(identity, registrations);
                }
                registrations.Add(registration);
            }
            ItemSyncDiagnostics.Record("WORLD.FSM", "FSM_STATE_TRACKED", "id=" + registration.StateId + "; category=" + registration.Category + "; fsm=" + registration.FsmName + "; variable=" + registration.BoolVariable);
            _engine.RegisterBinding(new WorldStateBinding
            {
                StateId = registration.StateId,
                Category = registration.Category,
                Subcategory = registration.Subcategory == SyncSubcategory.None ? RoomSettingsDto.InferSubcategory(registration.Category, null, registration.FsmName + "/" + registration.ObjectPath + "/" + registration.BoolVariable) : registration.Subcategory,
                Monotonic = registration.Category != SyncCategory.Switches && registration.Category != SyncCategory.Doors &&
                    registration.Subcategory != SyncSubcategory.DoorsAndGates,
                Capture = () => Capture(registration),
                Apply = value => Apply(registration, value)
            });
            if (_activeFsmsByIdentity.TryGetValue(identity, out var activeFsm) && activeFsm != null)
                _fsmsByStateId[registration.StateId] = activeFsm;
            if (_pendingValues.TryGetValue(registration.StateId, out var pending) &&
                _fsmsByStateId.TryGetValue(registration.StateId, out var fsm) && fsm != null)
                ApplyToFsm(fsm, registration, pending);
        }

        public void Poll()
        {
            var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
            if (scene.isLoaded && scene.handle != _scannedScene)
            {
                _scannedScene = scene.handle;
                foreach (var fsm in UnityEngine.Object.FindObjectsOfType<PlayMakerFSM>())
                {
                    if (!IsEligibleFsm(fsm)) continue;
                    try
                    {
                        TrackFsm(fsm);
                        var identity = CreateIdentity(scene.name, GetObjectPath(fsm.transform), fsm.FsmName);
                        if (_registrationsByIdentity.TryGetValue(identity, out var registrations))
                            ApplyPendingValues(fsm, registrations);
                    }
                    catch (Exception error)
                    {
                        ItemSyncDiagnostics.Warn("Could not inspect a scene FSM: " + error.Message);
                    }
                }
            }
            if (UnityEngine.Time.frameCount >= _nextCleanupFrame)
            {
                _nextCleanupFrame = UnityEngine.Time.frameCount + 120;
                _activeFsms.RemoveAll(fsm => !IsEligibleFsm(fsm));
                foreach (var identity in _activeFsmsByIdentity.Where(entry => !IsEligibleFsm(entry.Value)).Select(entry => entry.Key).ToArray())
                    _activeFsmsByIdentity.Remove(identity);
                foreach (var stateId in _fsmsByStateId.Where(entry => !IsEligibleFsm(entry.Value)).Select(entry => entry.Key).ToArray())
                    _fsmsByStateId.Remove(stateId);
                foreach (var stateId in _fsmsByNamedStateId.Where(entry => !IsEligibleFsm(entry.Value)).Select(entry => entry.Key).ToArray())
                    _fsmsByNamedStateId.Remove(stateId);
            }

            if (_pendingNamedValues.Count == 0) return;
            foreach (var stateId in _pendingNamedValues.Keys.ToArray())
            {
                if (!_pendingNamedValues.ContainsKey(stateId) || !_namedRegistrations.TryGetValue(stateId, out var registration)) continue;
                var fsm = FindNamedFsm(registration);
                if (fsm != null) TryApplyPendingNamedState(fsm, registration);
            }
        }

        public void ResetSession()
        {
            _pendingValues.Clear();
            _pendingNamedValues.Clear();
            _missingVariableLogged.Clear();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            On.PlayMakerFSM.OnEnable -= OnFsmEnable;
            ItemSyncApi.FsmStateRegistered -= Register;
            _activeFsms.Clear();
            _activeFsmsByIdentity.Clear();
            _fsmsByStateId.Clear();
            _fsmsByNamedStateId.Clear();
            _registrations.Clear();
            _registrationsByIdentity.Clear();
            _unscopedRegistrations.Clear();
            _namedRegistrations.Clear();
            _namedRegistrationsByIdentity.Clear();
            _pendingValues.Clear();
            _pendingNamedValues.Clear();
            _missingVariableLogged.Clear();
        }

        private void OnFsmEnable(On.PlayMakerFSM.orig_OnEnable original, PlayMakerFSM fsm)
        {
            original(fsm);
            if (_disposed || !IsEligibleFsm(fsm)) return;
            try
            {
                ItemSyncDiagnostics.Record("WORLD.FSM", "FSM_ENABLED", "scene=" + fsm.gameObject.scene.name + "; object=" + fsm.gameObject.name + "; fsm=" + fsm.FsmName);
                TrackFsm(fsm);
                ApplyPendingNamedStates(fsm);
                var identity = CreateIdentity(fsm.gameObject.scene.name, GetObjectPath(fsm.transform), fsm.FsmName);
                if (_registrationsByIdentity.TryGetValue(identity, out var registrations))
                    ApplyPendingValues(fsm, registrations);
                if (_unscopedRegistrations.Count > 0)
                    ApplyPendingValues(fsm, _unscopedRegistrations);
            }
            catch (Exception exception)
            {
                ItemSyncDiagnostics.Error("PlayMaker FSM discovery failed: " + exception);
            }
        }

        private void TrackFsm(PlayMakerFSM fsm)
        {
            if (!IsEligibleFsm(fsm)) return;
            var identity = CreateIdentity(fsm.gameObject.scene.name, GetObjectPath(fsm.transform), fsm.FsmName);
            if (!_activeFsmsByIdentity.TryGetValue(identity, out var previous) || !ReferenceEquals(previous, fsm))
                _activeFsms.Add(fsm);
            _activeFsmsByIdentity[identity] = fsm;
            if (_registrationsByIdentity.TryGetValue(identity, out var registrations))
                foreach (var registration in registrations) _fsmsByStateId[registration.StateId] = fsm;
            if (_namedRegistrationsByIdentity.TryGetValue(identity, out var namedRegistrations))
                foreach (var registration in namedRegistrations) _fsmsByNamedStateId[registration.StateId] = fsm;
            RegisterDiscoveredStates(fsm);
            RegisterDiscoveredNamedStates(fsm);
        }

        private void ApplyPendingValues(PlayMakerFSM fsm, IEnumerable<FsmStateRegistration> registrations)
        {
            foreach (var registration in registrations)
            {
                if (!Matches(fsm, registration) || !_pendingValues.TryGetValue(registration.StateId, out var value)) continue;
                ApplyToFsm(fsm, registration, value);
            }
        }

        private void RegisterDiscoveredStates(PlayMakerFSM fsm)
        {
            if (!IsEligibleFsm(fsm) || fsm.FsmVariables == null) return;
            var variables = ReadMember(fsm.FsmVariables, "BoolVariables") as IEnumerable;
            if (variables == null) return;
            var sceneName = fsm.gameObject.scene.name ?? string.Empty;
            var objectPath = GetObjectPath(fsm.transform);
            var fsmName = fsm.FsmName ?? string.Empty;
            foreach (var variable in variables)
            {
                if (variable == null) continue;
                var variableName = ReadMember(variable, "Name") as string;
                if (string.IsNullOrWhiteSpace(variableName)) continue;
                var category = ClassifyFsmState(fsmName, fsm.gameObject.name, variableName);
                if (!category.HasValue) continue;
                var stateId = "fsm/" + Uri.EscapeDataString(sceneName) + "/" + Uri.EscapeDataString(objectPath) + "/" +
                    Uri.EscapeDataString(fsmName) + "/" + Uri.EscapeDataString(variableName);
                Register(new FsmStateRegistration
                {
                    StateId = stateId,
                    SceneName = sceneName,
                    ObjectPath = objectPath,
                    FsmName = fsmName,
                    BoolVariable = variableName,
                    Category = category.Value,
                    Subcategory = RoomSettingsDto.InferSubcategory(category.Value, null, fsmName + "/" + objectPath + "/" + variableName)
                });
            }
        }

        private void RegisterDiscoveredNamedStates(PlayMakerFSM fsm)
        {
            if (!IsEligibleFsm(fsm)) return;
            var fsmCore = ReadMember(fsm, "Fsm") ?? fsm;
            var hasActivationFlag = fsm.FsmVariables?.FindFsmBool("Activated") != null;
            var stateCollection = ReadMember(fsm, "FsmStates") ?? ReadMember(fsmCore, "States");
            var states = stateCollection as IEnumerable;
            if (states == null) return;

            var sceneName = fsm.gameObject.scene.name ?? string.Empty;
            var objectPath = GetObjectPath(fsm.transform);
            var fsmName = fsm.FsmName ?? string.Empty;
            foreach (var state in states)
            {
                if (state == null) continue;
                var stateName = ReadMember(state, "Name") as string;
                if (string.IsNullOrWhiteSpace(stateName)) continue;
                var category = ClassifyNamedState(fsmName, fsm.gameObject.name, sceneName, stateName);
                if (!category.HasValue || category == SyncCategory.Switches && hasActivationFlag) continue;
                var subcategory = RoomSettingsDto.InferSubcategory(category.Value, null, fsmName + "/" + objectPath + "/" + stateName);
                if (subcategory == SyncSubcategory.None)
                {
                    if (category.Value == SyncCategory.Breakables) subcategory = SyncSubcategory.BreakableWalls;
                    else if (category.Value == SyncCategory.Bosses) subcategory = SyncSubcategory.Bosses;
                    else if (category.Value == SyncCategory.Switches) subcategory = SyncSubcategory.LeversAndSwitches;
                    else if (category.Value == SyncCategory.Doors) subcategory = SyncSubcategory.DoorsAndGates;
                }
                var stateId = "fsmstate/" + Uri.EscapeDataString(sceneName) + "/" + Uri.EscapeDataString(objectPath) + "/" +
                    Uri.EscapeDataString(fsmName) + "/" + Uri.EscapeDataString(stateName);
                if (_namedRegistrations.ContainsKey(stateId)) continue;
                var registration = new NamedStateRegistration
                {
                    StateId = stateId,
                    SceneName = sceneName,
                    ObjectPath = objectPath,
                    FsmName = fsmName,
                    StateName = stateName,
                    Category = category.Value,
                    Subcategory = subcategory
                };
                _namedRegistrations.Add(stateId, registration);
                var identity = CreateIdentity(registration.SceneName, registration.ObjectPath, registration.FsmName);
                if (!_namedRegistrationsByIdentity.TryGetValue(identity, out var registrations))
                {
                    registrations = new List<NamedStateRegistration>();
                    _namedRegistrationsByIdentity.Add(identity, registrations);
                }
                registrations.Add(registration);
                _fsmsByNamedStateId[stateId] = fsm;
                _engine.RegisterBinding(new WorldStateBinding
                {
                    StateId = registration.StateId,
                    Category = registration.Category,
                    Subcategory = registration.Subcategory,
                    Monotonic = registration.Category != SyncCategory.Switches && registration.Category != SyncCategory.Doors,
                    Capture = () => CaptureNamedState(registration),
                    Apply = value => ApplyNamedState(registration, value)
                });
                ItemSyncDiagnostics.Record("WORLD.FSM", "FSM_NAMED_STATE_TRACKED", "id=" + stateId + "; category=" + category.Value + "; fsm=" + fsmName + "; state=" + stateName);
            }
        }

        private static SyncCategory? ClassifyNamedState(string fsmName, string objectName, string sceneName, string stateName)
        {
            var context = ((fsmName ?? string.Empty) + " " + (objectName ?? string.Empty)).ToLowerInvariant();
            var scene = (sceneName ?? string.Empty).ToLowerInvariant();
            var state = (stateName ?? string.Empty).ToLowerInvariant();
            if (ContainsAny(context, "lever", "switch", "activator", "orb", "button") &&
                (state == "on" || state == "off" || state == "hit" || state == "active" ||
                 state == "pressed" || state == "unpressed" || state == "activated" || state == "activate" ||
                 state == "switch" || state == "triggered" || state == "used" || state == "enabled"))
                return SyncCategory.Switches;
            if (ContainsAny(state, "break", "broken", "destroy", "shatter") &&
                ContainsAny(context, "wall", "breakable", "barricade", "debris", "gate"))
                return SyncCategory.Breakables;
            if (ContainsAny(state, "dead", "defeat", "killed", "beaten", "victory", "won", "complete") &&
                (context.Contains("boss") || context.Contains("dreamwarrior") || scene.StartsWith("gg_", StringComparison.Ordinal) || scene.Contains("boss")))
                return SyncCategory.Bosses;
            if (ContainsAny(context, "door", "gate", "passage", "bridge", "tram", "shortcut") &&
                ContainsAny(state, "open", "opened", "unlock", "unlocked", "close", "closed", "locked", "activated", "idle"))
                return SyncCategory.Doors;
            return null;
        }

        private string CaptureNamedState(NamedStateRegistration registration)
        {
            var fsm = FindNamedFsm(registration);
            if (fsm == null) return null;
            var activeState = ReadActiveStateName(fsm);
            if (activeState == null) return null;
            return string.Equals(activeState, registration.StateName, StringComparison.Ordinal) ? "true" : "false";
        }

        private void ApplyNamedState(NamedStateRegistration registration, string value)
        {
            bool active;
            if (!bool.TryParse(value, out active)) return;
            if (!active)
            {
                _pendingNamedValues.Remove(registration.StateId);
                return;
            }
            var fsm = FindNamedFsm(registration);
            if (fsm == null || !TrySetActiveState(fsm, registration.StateName))
            {
                _pendingNamedValues[registration.StateId] = "true";
                return;
            }
            _pendingNamedValues.Remove(registration.StateId);
            ItemSyncDiagnostics.Record("WORLD.FSM", "FSM_NAMED_STATE_APPLIED", "id=" + registration.StateId + "; state=" + registration.StateName);
        }

        private void ApplyPendingNamedStates(PlayMakerFSM fsm)
        {
            if (!IsEligibleFsm(fsm) || _pendingNamedValues.Count == 0) return;
            var identity = CreateIdentity(fsm.gameObject.scene.name, GetObjectPath(fsm.transform), fsm.FsmName);
            if (!_namedRegistrationsByIdentity.TryGetValue(identity, out var registrations)) return;
            foreach (var registration in registrations.ToArray())
                if (_pendingNamedValues.ContainsKey(registration.StateId)) TryApplyPendingNamedState(fsm, registration);
        }

        private void TryApplyPendingNamedState(PlayMakerFSM fsm, NamedStateRegistration registration)
        {
            if (!_pendingNamedValues.Remove(registration.StateId)) return;
            if (!TrySetActiveState(fsm, registration.StateName))
                _pendingNamedValues[registration.StateId] = "true";
        }

        private PlayMakerFSM FindNamedFsm(NamedStateRegistration registration)
        {
            if (_fsmsByNamedStateId.TryGetValue(registration.StateId, out var fsm) && IsEligibleFsm(fsm)) return fsm;
            var identity = CreateIdentity(registration.SceneName, registration.ObjectPath, registration.FsmName);
            if (_activeFsmsByIdentity.TryGetValue(identity, out fsm) && IsEligibleFsm(fsm))
            {
                _fsmsByNamedStateId[registration.StateId] = fsm;
                return fsm;
            }
            return null;
        }

        private static string ReadActiveStateName(PlayMakerFSM fsm)
        {
            var core = ReadMember(fsm, "Fsm") ?? fsm;
            var active = ReadMember(fsm, "ActiveStateName") ?? ReadMember(core, "ActiveStateName") ??
                ReadMember(fsm, "ActiveState") ?? ReadMember(core, "ActiveState");
            if (active is string name) return name;
            return ReadMember(active, "Name") as string;
        }

        private static bool TrySetActiveState(PlayMakerFSM fsm, string stateName)
        {
            if (fsm == null || string.IsNullOrWhiteSpace(stateName)) return false;
            var core = ReadMember(fsm, "Fsm") ?? fsm;
            foreach (var target in new[] { core, (object)fsm })
            {
                if (target == null) continue;
                var methods = target.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                var method = methods.FirstOrDefault(candidate =>
                {
                    if (!string.Equals(candidate.Name, "SetState", StringComparison.Ordinal)) return false;
                    var parameters = candidate.GetParameters();
                    return parameters.Length == 1 && parameters[0].ParameterType == typeof(string);
                });
                if (method == null) continue;
                try
                {
                    method.Invoke(target, new object[] { stateName });
                    return true;
                }
                catch (TargetInvocationException exception)
                {
                    ItemSyncDiagnostics.Warn("PlayMaker could not enter state '" + stateName + "': " + (exception.InnerException ?? exception).Message);
                }
                catch (Exception exception)
                {
                    ItemSyncDiagnostics.Warn("PlayMaker could not enter state '" + stateName + "': " + exception.Message);
                }
            }
            return false;
        }

        private static bool IsEligibleFsm(PlayMakerFSM fsm)
        {
            try
            {
                if (fsm == null || fsm.gameObject == null || !fsm.gameObject.activeInHierarchy)
                    return false;

                var scene = fsm.gameObject.scene;
                var activeScene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
                if (!scene.IsValid() || !scene.isLoaded || !activeScene.IsValid() || !activeScene.isLoaded ||
                    string.Equals(scene.name, "DontDestroyOnLoad", StringComparison.OrdinalIgnoreCase) ||
                    scene.name.StartsWith("Menu_", StringComparison.OrdinalIgnoreCase) ||
                    scene.handle != activeScene.handle)
                    return false;

                var objectContext = GetObjectPath(fsm.transform) + "/" + fsm.gameObject.name + "/" + (fsm.FsmName ?? string.Empty);
                return !ContainsAny(objectContext.ToLowerInvariant(), "_gamecameras", "hud", "hero", "knight", "camera", "audio", "inventory", "charm") &&
                    !ContainsUiMarker(objectContext);
            }
            catch
            {
                return false;
            }
        }

        private static bool ContainsUiMarker(string value)
        {
            if (string.IsNullOrEmpty(value)) return false;
            if (value.IndexOf("UI", StringComparison.Ordinal) >= 0) return true;
            return value.Split(new[] { '/', '\\', '.', '_', '-', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                .Any(segment => string.Equals(segment, "ui", StringComparison.OrdinalIgnoreCase));
        }

        private static SyncCategory? ClassifyFsmState(string fsmName, string objectName, string variableName)
        {
            var context = ((fsmName ?? string.Empty) + " " + (objectName ?? string.Empty)).ToLowerInvariant();
            var variable = (variableName ?? string.Empty).ToLowerInvariant();
            if (ContainsAny(context, "lever", "switch", "orb", "activator", "button") &&
                (variable == "on" || ContainsAny(variable, "active", "activated", "pressed", "triggered", "used", "switched", "enabled", "state")))
                return SyncCategory.Switches;
            if (ContainsAny(variable, "defeat", "killed", "dead", "beaten", "victory", "won", "complete"))
                return SyncCategory.Bosses;
            if (ContainsAny(variable, "break", "broken", "destroy", "shatter") ||
                ContainsAny(context, "wall", "breakable", "barricade", "debris") && ContainsAny(variable, "open", "inactive", "broken", "destroyed", "state"))
                return SyncCategory.Breakables;
            if (ContainsAny(context, "door", "gate", "passage", "bridge", "tram", "shortcut") &&
                ContainsAny(variable, "open", "opened", "unlock", "unlocked", "state", "activated", "broken"))
                return SyncCategory.Doors;
            return null;
        }

        private static bool ContainsAny(string value, params string[] markers)
        {
            if (string.IsNullOrEmpty(value)) return false;
            return markers.Any(marker => value.Contains(marker));
        }

        private static object ReadMember(object instance, string name)
        {
            if (instance == null) return null;
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var type = instance.GetType();
            try
            {
                var property = type.GetProperty(name, flags);
                if (property != null && property.GetIndexParameters().Length == 0) return property.GetValue(instance, null);
                var field = type.GetField(name, flags);
                return field == null ? null : field.GetValue(instance);
            }
            catch (Exception exception)
            {
                ItemSyncDiagnostics.Warn("Could not read PlayMaker member '" + name + "' from '" + type.FullName + "': " + exception.Message);
                return null;
            }
        }

        private string Capture(FsmStateRegistration registration)
        {
            var fsm = FindFsm(registration);
            if (fsm == null || fsm.FsmVariables == null) return null;
            try
            {
                var variable = fsm.FsmVariables.GetFsmBool(registration.BoolVariable);
                if (variable == null)
                {
                    if (_missingVariableLogged.Add(registration.StateId))
                        ItemSyncDiagnostics.Record("WORLD.FSM", "FSM_CAPTURE_SKIPPED", "id=" + registration.StateId + "; reason=boolean-variable-not-found");
                    return null;
                }
                return variable.Value ? "true" : "false";
            }
            catch (Exception exception)
            {
                ItemSyncDiagnostics.Warn("Could not capture PlayMaker state '" + registration.StateId + "': " + exception);
                return null;
            }
        }

        private void Apply(FsmStateRegistration registration, string value)
        {
            bool parsed;
            if (!bool.TryParse(value, out parsed)) return;
            if (registration.Category != SyncCategory.Switches && registration.Category != SyncCategory.Doors &&
                registration.Subcategory != SyncSubcategory.DoorsAndGates && !parsed) return;
            var fsm = FindFsm(registration);
            if (fsm == null)
            {
                _pendingValues[registration.StateId] = value;
                ItemSyncDiagnostics.Record("WORLD.FSM", "FSM_STATE_QUEUED", "id=" + registration.StateId + "; value=" + value + "; reason=fsm-not-loaded");
                return;
            }
            ApplyToFsm(fsm, registration, value);
        }

        private void ApplyToFsm(PlayMakerFSM fsm, FsmStateRegistration registration, string value)
        {
            if (fsm == null || fsm.FsmVariables == null) return;
            bool parsed;
            if (!bool.TryParse(value, out parsed)) return;
            try
            {
                var variable = fsm.FsmVariables.GetFsmBool(registration.BoolVariable);
                if (variable == null)
                {
                    _pendingValues[registration.StateId] = value;
                    if (_missingVariableLogged.Add(registration.StateId))
                        ItemSyncDiagnostics.Record("WORLD.FSM", "FSM_STATE_QUEUED", "id=" + registration.StateId + "; value=" + value + "; reason=boolean-variable-not-found");
                    return;
                }
                if (registration.Category == SyncCategory.Switches || registration.Category == SyncCategory.Doors ||
                    registration.Subcategory == SyncSubcategory.DoorsAndGates || parsed)
                {
                    var activate = parsed && !variable.Value && registration.Category == SyncCategory.Switches &&
                        string.Equals(registration.BoolVariable, "Activated", StringComparison.OrdinalIgnoreCase);
                    variable.Value = parsed;
                    if (activate)
                    {
                        var persistent = fsm.GetComponent<PersistentBoolItem>();
                        if (persistent?.persistentBoolData != null) persistent.persistentBoolData.activated = true;
                        var states = fsm.FsmStates;
                        var next = new[] { "Hit", "Activate", "Activated", "On" }
                            .FirstOrDefault(name => states != null && states.Any(state => state.Name == name));
                        if (next != null && fsm.ActiveStateName != next) TrySetActiveState(fsm, next);
                    }
                }
                _pendingValues.Remove(registration.StateId);
                ItemSyncDiagnostics.Record("WORLD.FSM", "FSM_STATE_APPLIED", "id=" + registration.StateId + "; value=" + parsed);
            }
            catch (Exception exception)
            {
                _pendingValues[registration.StateId] = value;
                ItemSyncDiagnostics.Warn("Could not apply PlayMaker state '" + registration.StateId + "': " + exception);
            }
        }

        private PlayMakerFSM FindFsm(FsmStateRegistration registration)
        {
            if (_fsmsByStateId.TryGetValue(registration.StateId, out var fsm) && IsEligibleFsm(fsm)) return fsm;
            if (string.IsNullOrEmpty(registration.SceneName) || string.IsNullOrEmpty(registration.ObjectPath))
            {
                for (var index = _activeFsms.Count - 1; index >= 0; index--)
                {
                    fsm = _activeFsms[index];
                    if (IsEligibleFsm(fsm) && Matches(fsm, registration))
                    {
                        _fsmsByStateId[registration.StateId] = fsm;
                        return fsm;
                    }
                }
                return null;
            }

            var identity = CreateIdentity(registration.SceneName, registration.ObjectPath, registration.FsmName);
            if (_activeFsmsByIdentity.TryGetValue(identity, out fsm) && IsEligibleFsm(fsm))
            {
                _fsmsByStateId[registration.StateId] = fsm;
                return fsm;
            }
            return null;
        }

        private static string CreateIdentity(string sceneName, string objectPath, string fsmName)
        {
            return (sceneName ?? string.Empty) + "\0" + (objectPath ?? string.Empty) + "\0" + (fsmName ?? string.Empty);
        }

        private static bool Matches(PlayMakerFSM fsm, FsmStateRegistration registration)
        {
            if (!IsEligibleFsm(fsm) || !string.Equals(fsm.FsmName, registration.FsmName, StringComparison.Ordinal)) return false;
            if (!string.IsNullOrEmpty(registration.SceneName) && !string.Equals(fsm.gameObject.scene.name, registration.SceneName, StringComparison.Ordinal)) return false;
            if (!string.IsNullOrEmpty(registration.ObjectPath) && !string.Equals(GetObjectPath(fsm.transform), registration.ObjectPath, StringComparison.Ordinal)) return false;
            return true;
        }

        private static string GetObjectPath(UnityEngine.Transform transform)
        {
            var parts = new Stack<string>();
            var current = transform;
            while (current != null)
            {
                parts.Push(current.name);
                current = current.parent;
            }
            return string.Join("/", parts.ToArray());
        }
    }
}
