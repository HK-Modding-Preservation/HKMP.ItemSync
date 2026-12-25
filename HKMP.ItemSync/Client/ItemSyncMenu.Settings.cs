using System;
using System.Collections.Generic;
using System.Linq;
using HkmpItemSync.Shared;
using HkmpItemSync.Teams;
using UnityEngine;

namespace HkmpItemSync.UI
{
    public sealed partial class ItemSyncMenu
    {
        private static IEnumerable<(string Label, bool Enabled, Action<bool> Set)> Categories(RoomSettingsDto settings)
        {
            yield return ("Items", settings.Items, v => settings.Items = v);
            yield return ("Charms", settings.Charms, v => settings.Charms = v);
            yield return ("Skills", settings.Skills, v => settings.Skills = v);
            yield return ("Keys & relics", settings.KeysAndRelics, v => settings.KeysAndRelics = v);
            yield return ("Geo", settings.Geo, v => settings.Geo = v);
            yield return ("Grubs & essence", settings.GrubsAndEssence, v => settings.GrubsAndEssence = v);
            yield return ("Grub rewards", settings.GrubRewards, v => settings.GrubRewards = v);
            yield return ("Bosses", settings.Bosses, v => settings.Bosses = v);
        }

        private void BuildActiveRoomSettings()
        {
            if (!CanEdit) Hint(_client.CurrentRoom.CanManage ? "Stop sync to edit settings." : "Only the host or an admin can edit settings.");
            BuildSettings(_client.CurrentRoom.Settings.Copy());
        }

        private void BuildSettings(RoomSettingsDto settings)
        {
            var links = CreateHorizontal(_pauseContent, 32f);
            AddButton(links, "Teams", () => Navigate(Page.Teams), 0f, 32f);
            if (!InRoom || _client.CurrentRoom.CanManage)
                AddButton(links, "Presets", () => Navigate(Page.Presets), 0f, 32f);
            Rule(_pauseContent);
            AddSectionHeader(_pauseContent, "Shared progress");
            Transform row = null;
            var count = 0;
            foreach (var option in Categories(settings))
            {
                if (count++ % 2 == 0) row = CreateHorizontal(_pauseContent, 38f);
                AddToggle(row, option.Label, option.Enabled, value =>
                {
                    option.Set(value);
                    if (InRoom) _client.SendAction(RoomActionKind.UpdateSettings, settings: settings);
                }, CanEdit);
            }
        }

        private bool TeamLocked => InRoom && (!string.IsNullOrEmpty(_client.CurrentRoom.SessionId) ||
            _client.CurrentRoom.Settings.TeamLockAdminLocked && !_client.CurrentRoom.IsServerAdmin);

        private void BuildTeams()
        {
            var settings = InRoom ? _client.CurrentRoom.Settings.Copy() : _createSettings;
            var teams = MoreTeamsCompatibility.GetAvailableTeams();
            var canEdit = CanEdit && !TeamLocked;
            void SetTeam(byte id)
            {
                settings.LockedTeamId = id;
                settings.TeamLockEnabled = id != 0;
                if (InRoom) _client.SendAction(RoomActionKind.UpdateSettings, settings: settings);
                else _dirty = true;
            }

            if (TeamLocked) Hint(!string.IsNullOrEmpty(_client.CurrentRoom.SessionId)
                ? "The team cannot change after the first session starts." : "The server admin has locked the team.");
            if (teams.Length == 0) Hint("No teams available.");
            AddToggle(_pauseContent, "Require one team", settings.TeamLockEnabled,
                enabled => SetTeam(enabled ? (byte)teams[0].Id : (byte)0),
                canEdit && (teams.Length > 0 || settings.TeamLockEnabled));
            if (settings.TeamLockEnabled)
            {
                if (InRoom) Hint("Your team · " + MoreTeamsCompatibility.GetTeamName(_client.CurrentTeamId));
                foreach (var option in teams)
                {
                    var row = CreateHorizontal(_pauseContent, 32f);
                    var active = settings.LockedTeamId == option.Id;
                    AddText(row, option.Name, 12, TextAnchor.MiddleLeft, active ? SectionHeaderColor : TextColor);
                    var select = AddButton(row, active ? "Selected" : "Select", () => SetTeam((byte)option.Id), 88f, 32f);
                    select.name = "Team " + option.Id;
                    select.interactable = canEdit && !active;
                }
            }
            else if (InRoom && teams.Length > 0)
            {
                AddSectionHeader(_pauseContent, "Your team");
                var index = Array.FindIndex(teams, team => team.Id == _client.CurrentTeamId);
                void Choose(int step)
                {
                    var next = index < 0 ? (step < 0 ? teams.Length - 1 : 0) : (index + step + teams.Length) % teams.Length;
                    if (!_client.TrySelectRoomTeam(teams[next].Id)) SetStatus(_client.LastResult);
                }
                var row = CreateHorizontal(_pauseContent, 34f);
                AddButton(row, "‹", () => Choose(-1), 36f, 32f).name = "Previous team";
                AddText(row, MoreTeamsCompatibility.GetTeamName(_client.CurrentTeamId), 12, TextAnchor.MiddleCenter, TextColor);
                AddButton(row, "›", () => Choose(1), 36f, 32f).name = "Next team";
            }
            if (!MoreTeamsCompatibility.CanManageTeams) return;
            var custom = teams.Where(t => t.Id >= 13).ToArray();
            if (custom.Length == 0) return;
            Rule(_pauseContent);
            AddSectionHeader(_pauseContent, "Custom teams");
            foreach (var team in custom)
            {
                var row = CreateHorizontal(_pauseContent, 36f);
                var identity = Stack(row, "Team");
                AddText(identity, team.Name, 12, TextAnchor.MiddleLeft, TextColor);
                AddText(identity, team.TextColor + (team.OutlineEnabled ? "  ·  " + team.OutlineColor : ""),
                    11, TextAnchor.MiddleLeft, MutedTextColor);
                AddButton(row, "Delete", () =>
                {
                    SetStatus(MoreTeamsCompatibility.TryDeleteTeam((byte)team.Id)
                        ? "Deletion requested." : "Could not delete the team.");
                    _dirty = true;
                }, 72f, 32f).name = "Delete " + team.Id;
            }
        }

    }
}
