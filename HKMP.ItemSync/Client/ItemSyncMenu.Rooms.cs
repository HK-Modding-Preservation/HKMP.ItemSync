using System;
using System.Linq;
using HkmpItemSync.Client;
using HkmpItemSync.Shared;
using HkmpItemSync.Teams;
using UnityEngine;
using UnityEngine.UI;

namespace HkmpItemSync.UI
{
    public sealed partial class ItemSyncMenu
    {
        private static bool IsActive(RoomStatus status) => status == RoomStatus.Running || status == RoomStatus.Starting;

        private bool CanEdit => _client.IsConnected && (!InRoom ||
            _client.CurrentRoom.CanManage && !IsActive(_client.CurrentRoom.Status));

        private static string RoomState(RoomSummaryDto room)
        {
            if (room.Status == RoomStatus.Starting) return "Starting";
            if (room.PlayerCount >= room.MaxPlayers) return "Full";
            if (!room.IsJoinable) return room.Status == RoomStatus.Running ? "In progress" : "Closed";
            if (room.RequiresPassword && !room.CanJoinWithoutPassword) return "Password required";
            return room.Status == RoomStatus.Running ? "In progress" : "Open";
        }

        private void BuildRoomBrowserContent()
        {
            if (!_client.IsConnected)
                Hint("Host or join a server in HKMP to browse rooms.");
            else
            {
                if (!InRoom)
                {
                    var quick = CreateHorizontal(_pauseContent, 36f);
                    var access = AddInput(quick, _joinCode, "Code or CODE:PASSWORD", 1f);
                    var join = AddButton(quick, "Join", () =>
                    {
                        if (!_client.JoinRoomWithAccessCode(_joinCode.Trim())) SetStatus(_client.LastResult);
                    }, 68f, 36f, true);
                    join.interactable = !string.IsNullOrWhiteSpace(_joinCode);
                    access.onValueChanged.AddListener(value =>
                    {
                        _joinCode = value;
                        join.interactable = !string.IsNullOrWhiteSpace(value);
                    });
                    var actions = CreateHorizontal(_pauseContent, 32f);
                    AddButton(actions, "Create room", () => Navigate(Page.Create), 0f, 32f);
                    if (_client.CanManageGlobalSaveSettings)
                        AddButton(actions, "Saves", () => Navigate(Page.Saves), 0f, 32f);
                    Rule(_pauseContent);
                }
                var refresh = CreateHorizontal(_pauseContent, 32f);
                AddSectionHeader(refresh, InRoom ? "Directory" : "Rooms");
                AddButton(refresh, "Refresh", _client.RequestRoomDirectory, 84f, 32f);
                if (_client.AvailableRooms.Count == 0)
                    Hint(_client.RoomDirectoryLoaded ? "No rooms yet." : "Loading rooms…");
                foreach (var room in _client.AvailableRooms)
                {
                    var row = CreateHorizontal(_pauseContent, 40f);
                    var summary = Stack(row, "Summary");
                    AddText(summary, room.RoomName, 13, TextAnchor.MiddleLeft, TextColor);
                    AddText(summary, room.PlayerCount + "/" + room.MaxPlayers + "  ·  " + RoomState(room), 11,
                        TextAnchor.MiddleLeft, MutedTextColor);
                    AddButton(row, "Details", () =>
                    {
                        _selectedRoomCode = room.RoomCode;
                        _roomPassword = string.Empty;
                        Navigate(Page.Details);
                    }, 76f, 32f).name = "Details " + room.RoomId;
                }
            }
        }

        private void BuildRoomDetails()
        {
            var room = _client.AvailableRooms.FirstOrDefault(candidate =>
                string.Equals(candidate.RoomCode, _selectedRoomCode, StringComparison.OrdinalIgnoreCase));
            if (room == null)
            {
                Hint("This room is no longer available.");
                return;
            }
            AddSectionHeader(_pauseContent, room.RoomName, 15);
            Hint(RoomState(room) + "  ·  " + SaveLabel(room.Settings.SaveSyncMode));
            if (!InRoom && (room.IsJoinable || room.Status == RoomStatus.Starting &&
                room.Settings.SaveSyncMode != SaveSyncMode.PersonalSave && room.PlayerCount < room.MaxPlayers))
            {
                var locked = room.RequiresPassword && !room.CanJoinWithoutPassword;
                var row = CreateHorizontal(_pauseContent, 36f);
                var password = locked ? AddInput(row, _roomPassword, "Password", 1f) : null;
                var join = AddButton(row, "Join room", () => _client.JoinRoom(room.RoomCode,
                    locked ? _roomPassword : string.Empty), locked ? 106f : 0f, 36f, true);
                if (password != null)
                {
                    password.contentType = InputField.ContentType.Password;
                    join.interactable = _roomPassword.Length >= 4;
                    password.onValueChanged.AddListener(value =>
                    {
                        _roomPassword = value;
                        join.interactable = value.Length >= 4;
                    });
                }
            }
            Rule(_pauseContent);
            AddSectionHeader(_pauseContent, "Shared progress");
            var enabled = Categories(room.Settings).Where(option => option.Enabled).Select(option => option.Label);
            Hint(string.Join(", ", enabled.DefaultIfEmpty("None")));
            AddSectionHeader(_pauseContent, "Players  " + room.PlayerCount + "/" + room.MaxPlayers);
            if (room.Members.Count == 0) Hint("No players listed.");
            foreach (var member in room.Members) BuildMember(member, !IsActive(room.Status), false);
        }

        private void BuildCreateRoomForm()
        {
            var name = AddInput(_pauseContent, _createName, "Room name", 1f);
            name.characterLimit = 32;
            var code = AddInput(_pauseContent, _createCode, "Optional code or CODE:PASSWORD", 1f);
            var create = Primary(_pauseContent, "Create and join", RequestCreateRoom);
            create.interactable = !string.IsNullOrWhiteSpace(_createName) && _client.IsConnected;
            name.onValueChanged.AddListener(value =>
            {
                _createName = value;
                create.interactable = !string.IsNullOrWhiteSpace(value) && _client.IsConnected;
            });
            code.onValueChanged.AddListener(value => _createCode = value);
            if (_presetMode.HasValue) Hint("Confirm the preset save for all rooms after joining.");
            BuildSettings(_createSettings);
        }

        private void RequestCreateRoom()
        {
            if (_client == null || !_client.IsConnected || string.IsNullOrWhiteSpace(_createName)) return;
            if (!_client.CreateRoomWithAccessCode(_createCode.Trim(), _createName.Trim(), _createSettings))
            {
                SetStatus(_client.LastResult);
                return;
            }
            _createCode = string.Empty;
            _dirty = true;
        }

        private void BuildActiveRoomContent()
        {
            var room = _client.CurrentRoom;
            var running = room.Status == RoomStatus.Running;
            var starting = room.Status == RoomStatus.Starting;
            var lobby = !running && !starting;
            var member = room.Members.FirstOrDefault(candidate => candidate.IsSelf);
            var ready = room.Members.Count(candidate => candidate.Ready);
            var allReady = ready > 0 && ready == room.Members.Count;
            var identity = CreateHorizontal(_pauseContent, 44f);
            var title = Stack(identity, "Room");
            AddText(title, room.RoomName, 15, TextAnchor.MiddleLeft, TextColor);
            AddText(title, room.RoomCode + "  ·  " + SaveLabel(room.Settings.SaveSyncMode), 11,
                TextAnchor.MiddleLeft, MutedTextColor);
            AddButton(identity, "Copy code", () =>
            {
                GUIUtility.systemCopyBuffer = room.RoomCode ?? string.Empty;
                SetStatus("Code copied.");
            }, 98f, 32f);

            BuildPendingSave();
            var status = _client.CanRetryRoomSave ? "The shared save could not be loaded." :
                !_client.IsRoomSaveReady ? "Waiting for the shared save…" :
                running ? (_client.IsProgressReady ? "Sync active" : "Loading progress…") :
                starting ? "Collecting progress…" : allReady && !room.CanManage ? "Waiting for the host" :
                ready + " of " + room.Members.Count + " ready";
            AddText(_pauseContent, _client.HasPendingSaveImport ? "Loading the shared save…" : status, 12, TextAnchor.MiddleLeft,
                _client.IsRoomSaveReady && (allReady && lobby || running && _client.IsProgressReady) ? ItemSyncGlass.Ready : SectionHeaderColor);
            if (_client.CanRetryRoomSave)
                AddButton(_pauseContent, "Retry shared save", _client.RetryRoomSave, 0f, 32f);
            var actions = CreateHorizontal(_pauseContent, 36f);
            if (lobby)
            {
                var isReady = member?.Ready == true;
                var readyButton = AddButton(actions, isReady ? "Unready" : "Ready", () =>
                    _client.SendAction(RoomActionKind.SetReady, ready: !isReady), 0f, 36f, !isReady);
                readyButton.name = "Ready";
                readyButton.interactable = member != null && (isReady || _client.IsRoomSaveReady);
                if (room.CanManage)
                    AddButton(actions, "Start sync", () => _client.SendAction(RoomActionKind.Start, settings: room.Settings),
                        0f, 36f, allReady).interactable = allReady && _client.IsRoomSaveReady;
            }
            else
            {
                if (running) Primary(actions, "Resync", _client.RequestSnapshot);
                if (room.CanManage)
                    AddButton(actions, starting ? "Cancel start" : "Stop sync",
                        () => _client.SendAction(RoomActionKind.Stop, settings: room.Settings), 0f, 36f);
                if (starting && !room.CanManage) actions.gameObject.SetActive(false);
            }
            Rule(_pauseContent);
            var pages = CreateHorizontal(_pauseContent, 32f);
            AddButton(pages, "Settings", () => Navigate(Page.Settings), 0f, 32f);
            AddButton(pages, "Activity", () => Navigate(Page.Activity), 0f, 32f);
            if (_client.CanManageGlobalSaveSettings)
                AddButton(pages, "Saves", () => Navigate(Page.Saves), 0f, 32f);

            AddSectionHeader(_pauseContent, "Players  " + room.Members.Count + "/" + room.Settings.MaxPlayers);
            foreach (var player in room.Members)
                BuildMember(player, lobby, room.CanManage && !player.IsSelf && (!player.IsOwner || room.IsServerAdmin));
            if (room.Settings.TeamLockEnabled && _client.CurrentTeamId != room.Settings.LockedTeamId)
            {
                var team = room.Settings.LockedTeamId;
                Hint("Required team · " + MoreTeamsCompatibility.GetTeamName(team));
                AddButton(_pauseContent, "Join team", () =>
                {
                    if (!_client.TrySelectRoomTeam(team)) SetStatus(_client.LastResult);
                }, 0f, 32f);
            }
            Rule(_pauseContent);
            var footer = CreateHorizontal(_pauseContent, 32f);
            AddButton(footer, "Rooms", () => Navigate(Page.Rooms), 0f, 32f);
            var canLeave = SaveProfileService.IsAtTitleScreen || room.Settings.SaveSyncMode == SaveSyncMode.PersonalSave;
            AddButton(footer, "Leave room", () => _client.SendAction(RoomActionKind.Leave), 0f, 32f).interactable = canLeave;
            if (!canLeave) Hint("Return to the title screen to save and leave.");
        }

        private void BuildMember(RoomMemberDto member, bool lobby, bool canKick)
        {
            var row = CreateHorizontal(_pauseContent, 38f);
            var identity = Stack(row, "Player");
            var name = member.Username + (member.IsSelf ? " (you)" : string.Empty);
            AddText(identity, name, 12, TextAnchor.MiddleLeft, member.IsSelf ? SectionHeaderColor : TextColor);
            var teamId = member.IsSelf ? _client.CurrentTeamId : member.TeamId;
            var team = teamId == 0 ? string.Empty : MoreTeamsCompatibility.GetTeamName(teamId);
            var detail = string.Join("  ·  ", new[] { member.IsOwner ? "Host" : "", team,
                lobby ? (member.Ready ? "Ready" : "Waiting") : "" }.Where(part => part.Length > 0));
            if (detail.Length > 0) AddText(identity, detail, 11, TextAnchor.MiddleLeft,
                lobby && member.Ready ? ItemSyncGlass.Ready : MutedTextColor);
            if (canKick)
                AddButton(row, "Kick", () => _client.KickRoomMember(member.PlayerId), 62f, 30f).name = "Kick " + member.PlayerId;
        }

        private void BuildActivity()
        {
            AddToggle(_pauseContent, "Show received items", _client.ShowReceivedItemMessages, _client.SetShowReceivedItemMessages);
            AddToggle(_pauseContent, "Include sender", _client.ShowReceivedItemSender, _client.SetShowReceivedItemSender);
            Rule(_pauseContent);
            if (_client.RecentEvents.Count == 0) Hint("No recent activity.");
            foreach (var item in _client.RecentEvents) AddText(_pauseContent, item, 11, TextAnchor.MiddleLeft, TextColor);
        }
    }
}
