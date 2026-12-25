using System;
using System.Linq;
using System.Reflection;
using Hkmp.Api.Client;

namespace HkmpItemSync.Teams
{
    internal static class MoreTeamsCompatibility
    {
        private static Type _bridgeType;
        private static MethodInfo _teamNameMethod;
        private static MethodInfo _teamColorMethod;
        private static MethodInfo _playableIdsMethod;
        private static PropertyInfo _addonInstanceProperty;
        private static MethodInfo _selectTeamMethod;
        private static PropertyInfo _currentTeamIdProperty;
        private static PropertyInfo _canManageTeamsProperty;
        private static MethodInfo _currentTeamsMethod;
        private static MethodInfo _deleteTeamMethod;
        private static int? _lastBridgeLookup;
        private const uint CurrentTeamIdCacheIntervalMilliseconds = 100;
        private static readonly object CurrentTeamIdCacheLock = new object();
        private static IClientManager _cachedCurrentTeamManager;
        private static int _cachedCurrentTeamId;
        private static int _lastCurrentTeamIdLookup;
        private static bool _hasCachedCurrentTeamId;

        internal sealed class TeamOption
        {
            public int Id { get; set; }
            public string Name { get; set; }
            public string TextColor { get; set; }
            public string OutlineColor { get; set; }
            public bool OutlineEnabled { get; set; }
        }

        public static string GetTeamName(int teamId)
        {
            EnsureBridge();
            if (teamId == 0) return "No team";
            var catalog = ReadTeamCatalog();
            var name = catalog?.FirstOrDefault(team => team.Id == teamId)?.Name;
            if (!string.IsNullOrWhiteSpace(name)) return name;
            return GetFallbackTeamName(teamId, catalog == null);
        }

        private static string GetFallbackTeamName(int teamId, bool useBridge)
        {
            if (useBridge && _teamNameMethod != null)
            {
                try
                {
                    var value = _teamNameMethod.Invoke(null, new object[] { teamId }) as string;
                    if (!string.IsNullOrWhiteSpace(value) &&
                        !string.Equals(value, "NO TEAM", StringComparison.OrdinalIgnoreCase)) return value;
                }
                catch
                {
                }
            }
            switch (teamId)
            {
                case 0: return "No team";
                case 1: return "MOSS";
                case 2: return "HIVE";
                case 3: return "GRIMM";
                case 4: return "LIFEBLOOD";
                default: return "Team " + teamId;
            }
        }

        public static string GetTeamColor(int teamId)
        {
            EnsureBridge();
            var catalog = ReadTeamCatalog();
            if (catalog != null) return catalog.FirstOrDefault(team => team.Id == teamId)?.TextColor ?? string.Empty;
            if (_teamColorMethod == null) return string.Empty;
            try
            {
                var value = _teamColorMethod.Invoke(null, new object[] { teamId });
                return value == null ? string.Empty : value.ToString();
            }
            catch
            {
                return string.Empty;
            }
        }

        public static int[] GetPlayableTeamIds()
        {
            EnsureBridge();
            var catalog = ReadTeamCatalog();
            if (catalog != null)
                return new[] { 1, 2, 3, 4 }.Concat(catalog.Select(team => team.Id)).Distinct().OrderBy(id => id).ToArray();
            return ReadBridgeTeamIds();
        }

        private static int[] ReadBridgeTeamIds()
        {
            var ids = new System.Collections.Generic.SortedSet<int> { 1, 2, 3, 4 };
            if (_playableIdsMethod != null)
            {
                try
                {
                    var value = _playableIdsMethod.Invoke(null, null) as System.Collections.IEnumerable;
                    if (value != null)
                    {
                        foreach (var item in value)
                        {
                            if (item == null) continue;
                            var id = Convert.ToInt32(item);
                            if (id > 0 && id <= byte.MaxValue) ids.Add(id);
                        }
                    }
                }
                catch
                {
                }
            }
            return ids.ToArray();
        }


        public static bool IsAvailable
        {
            get { EnsureBridge(); return _playableIdsMethod != null || _currentTeamsMethod != null && GetAddonInstance() != null; }
        }

        public static bool CanManageTeams
        {
            get
            {
                EnsureBridge();
                try
                {
                    var addon = GetAddonInstance();
                    var value = _canManageTeamsProperty == null || addon == null ? null : _canManageTeamsProperty.GetValue(addon, null);
                    return value is bool enabled && enabled;
                }
                catch { return false; }
            }
        }

        public static TeamOption[] GetAvailableTeams()
        {
            EnsureBridge();
            var catalog = ReadTeamCatalog();
            var ids = catalog == null ? ReadBridgeTeamIds() : new[] { 1, 2, 3, 4 };
            var teams = (catalog ?? Array.Empty<TeamOption>()).ToDictionary(team => team.Id);
            foreach (var id in ids)
            {
                if (teams.ContainsKey(id)) continue;
                teams.Add(id, new TeamOption
                {
                    Id = id, Name = GetFallbackTeamName(id, catalog == null),
                    TextColor = catalog == null ? GetTeamColor(id) : string.Empty, OutlineColor = "#000000"
                });
            }
            return teams.Values.OrderBy(team => team.Id).ToArray();
        }

        private static TeamOption[] ReadTeamCatalog()
        {
            var addon = GetAddonInstance();
            if (addon == null || _currentTeamsMethod == null) return null;
            try
            {
                var list = _currentTeamsMethod.Invoke(addon, null) as System.Collections.IEnumerable;
                if (list == null) return null;
                var result = new System.Collections.Generic.Dictionary<int, TeamOption>();
                foreach (var team in list)
                {
                    if (team == null) continue;
                    var type = team.GetType();
                    var id = Convert.ToInt32(ReadTeamMember(type, team, "Id"));
                    if (id < 1 || id > byte.MaxValue || result.ContainsKey(id)) continue;
                    result.Add(id, new TeamOption
                    {
                        Id = id,
                        Name = Convert.ToString(ReadTeamMember(type, team, "Name")) ?? string.Empty,
                        TextColor = Convert.ToString(ReadTeamMember(type, team, "TextColor")) ?? string.Empty,
                        OutlineColor = Convert.ToString(ReadTeamMember(type, team, "OutlineColor")) ?? string.Empty,
                        OutlineEnabled = Convert.ToBoolean(ReadTeamMember(type, team, "OutlineEnabled") ?? false)
                    });
                }
                return result.Values.OrderBy(team => team.Id).ToArray();
            }
            catch
            {
                return null;
            }
        }

        public static bool TryDeleteTeam(byte teamId)
        {
            EnsureBridge();
            var addon = GetAddonInstance();
            if (addon == null || _deleteTeamMethod == null || !CanManageTeams) return false;
            try { _deleteTeamMethod.Invoke(addon, new object[] { teamId }); return true; }
            catch { return false; }
        }

        internal static int GetCurrentTeamId(IClientManager clientManager)
        {
            EnsureBridge(true);
            lock (CurrentTeamIdCacheLock)
            {
                var now = Environment.TickCount;
                if (_hasCachedCurrentTeamId && ReferenceEquals(clientManager, _cachedCurrentTeamManager) &&
                    unchecked((uint)(now - _lastCurrentTeamIdLookup)) < CurrentTeamIdCacheIntervalMilliseconds)
                    return _cachedCurrentTeamId;

                _lastCurrentTeamIdLookup = now;
                try
                {
                    var addon = GetAddonInstance();
                    if (addon != null && _currentTeamIdProperty?.GetValue(addon, null) is int teamId &&
                        teamId >= 0 && teamId <= byte.MaxValue)
                    {
                        _cachedCurrentTeamManager = clientManager;
                        _cachedCurrentTeamId = teamId;
                        _hasCachedCurrentTeamId = true;
                        return teamId;
                    }
                }
                catch { }

                _hasCachedCurrentTeamId = false;
                _cachedCurrentTeamManager = null;
            }

            return clientManager == null ? 0 : Convert.ToInt32(clientManager.Team);
        }

        private static void InvalidateCurrentTeamIdCache()
        {
            lock (CurrentTeamIdCacheLock)
            {
                _hasCachedCurrentTeamId = false;
                _cachedCurrentTeamManager = null;
            }
        }

        public static bool TrySelectTeam(int teamId, IClientManager clientManager, object netClient)
        {
            if (teamId < 1 || teamId > byte.MaxValue || clientManager == null || netClient == null) return false;
            EnsureBridge(true);
            InvalidateCurrentTeamIdCache();
            if (GetCurrentTeamId(clientManager) == teamId) return true;
            if (teamId <= 4)
            {
                try
                {
                    clientManager.ChangeTeam((Hkmp.Game.Team)teamId);
                    InvalidateCurrentTeamIdCache();
                    return true;
                }
                catch (InvalidOperationException) { return false; }
            }

            EnsureBridge();
            var addon = GetAddonInstance();
            if (addon == null || _selectTeamMethod == null) return false;
            try
            {
                _selectTeamMethod.Invoke(addon, new object[] { (byte)teamId });
                InvalidateCurrentTeamIdCache();
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static object GetAddonInstance()
        {
            if (_addonInstanceProperty == null) return null;
            try
            {
                return _addonInstanceProperty.GetValue(null, null);
            }
            catch
            {
                return null;
            }
        }

        private static object ReadTeamMember(Type type, object instance, string name)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            try
            {
                var property = type.GetProperty(name, flags);
                if (property != null) return property.GetValue(instance, null);
                var field = type.GetField(name, flags);
                return field == null ? null : field.GetValue(instance);
            }
            catch { return null; }
        }

        private static void EnsureBridge(bool throttle = false)
        {
            if (_addonInstanceProperty != null) return;
            var now = Environment.TickCount;
            if (throttle && _lastBridgeLookup.HasValue && unchecked((uint)(now - _lastBridgeLookup.Value)) < 1000) return;
            _lastBridgeLookup = now;
            Type addonType = null;
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (_bridgeType == null) _bridgeType = assembly.GetType("HKMP.MoreTeams.MoreTeamsBridge", false);
                if (addonType == null) addonType = assembly.GetType("HKMP.MoreTeams.MoreTeamsClientAddon", false);
                if (_bridgeType != null && addonType != null) break;
            }
            if (addonType != null)
            {
                _addonInstanceProperty = addonType.GetProperty("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                _selectTeamMethod = addonType.GetMethod("SelectTeamFromInGameMenu", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(byte) }, null);
                _currentTeamIdProperty = addonType.GetProperty("CurrentTeamId", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _canManageTeamsProperty = addonType.GetProperty("CanManageTeams", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _currentTeamsMethod = addonType.GetMethod("GetCurrentTeams", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                _deleteTeamMethod = addonType.GetMethod("DeleteTeam", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(byte) }, null);
            }
            if (_bridgeType == null) return;
            _teamNameMethod = _bridgeType.GetMethod("GetTeamName", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(int) }, null);
            _teamColorMethod = _bridgeType.GetMethod("GetTeamTextColor", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(int) }, null);
            _playableIdsMethod = _bridgeType.GetMethod("GetPlayableTeamIds", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
        }
    }
}
