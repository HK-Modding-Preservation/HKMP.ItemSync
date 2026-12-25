using System;
using System.Collections.Generic;

namespace HkmpItemSync.Shared
{
    public enum RoomStatus : byte
    {
        Created,
        Lobby,
        Starting,
        Running,
        Completed,
        Closed
    }

    public enum RoomActionKind : byte
    {
        Refresh,
        Create,
        Join,
        Leave,
        SetReady,
        Start,
        Stop,
        Close,
        UpdateSettings,
        RequestSnapshot,
        ListRooms,
        LockSaveBaseline,
        PublishSaveReference,
        KickMember
    }

    public enum RoomSyncScope : byte
    {
        RoomWide,
        TeamWithinRoom
    }

    public enum InitialProgressPolicy : byte
    {
        FreshSession,
        HostBaseline,
        MergeProgress
    }

    public enum SyncCategory : byte
    {
        Items,
        Collectibles,
        Switches,
        Breakables,
        Doors,
        Bosses,
        Transitions,
        WorldProgress,
        ItemChangerVisit
    }

    public enum SyncSubcategory : byte
    {
        None,
        Items,
        Charms,
        Skills,
        KeysAndRelics,
        Geo,
        GrubsAndEssence,
        BreakableWalls,
        LeversAndSwitches,
        DoorsAndGates,
        Bosses,
        DreamersAndWorldEvents,
        Transitions,
        MapVisits
    }

    public enum SaveAccessPolicy : byte
    {
        AllowAnySave,
        AdminSharedSave,
        StrictSave
    }

    public enum SaveSyncMode : byte
    {
        PersonalSave,
        HostSharedSave,
        StrictSessionSave
    }

    public enum SaveTransferPurpose : byte
    {
        HostReference,
        MemberSession
    }

    public enum SyncOperation : byte
    {
        Grant,
        SetState,
        AddVisitFlags
    }

    public sealed class RoomSettingsDto
    {
        public bool Items { get; set; } = true;
        public bool Collectibles { get; set; } = true;
        public bool Switches { get; set; } = true;
        public bool Breakables { get; set; } = true;
        public bool Doors { get; set; }
        public bool Bosses { get; set; } = true;
        public bool Transitions { get; set; }
        public bool WorldProgress { get; set; } = true;
        public bool ItemChangerVisit { get; set; } = true;
        public RoomSyncScope Scope { get; set; } = RoomSyncScope.RoomWide;
        public InitialProgressPolicy InitialProgress { get; set; } = InitialProgressPolicy.FreshSession;
        public int MaxPlayers { get; set; } = 8;
        public bool TeamLockEnabled { get; set; }
        public byte LockedTeamId { get; set; }
        public bool TeamLockAdminLocked { get; set; }
        public bool ItemsDetail { get; set; } = true;
        public bool Charms { get; set; } = true;
        public bool Skills { get; set; } = true;
        public bool KeysAndRelics { get; set; } = true;
        public bool Geo { get; set; } = true;
        public bool GrubsAndEssence { get; set; } = true;
        public bool GrubRewards { get; set; } = true;
        public bool BreakableWalls { get; set; } = true;
        public bool LeversAndSwitches { get; set; } = true;
        public bool DoorsAndGates { get; set; }
        public bool DreamersAndWorldEvents { get; set; } = true;
        public bool MapVisits { get; set; } = true;
        public SaveAccessPolicy SavePolicy { get; set; } = SaveAccessPolicy.AllowAnySave;
        public string RequiredSaveFingerprint { get; set; } = string.Empty;
        public string SaveReferenceSetBy { get; set; } = string.Empty;
        public bool SavePolicyAdminLocked { get; set; }
        public SaveSyncMode SaveSyncMode { get; set; } = global::HkmpItemSync.Shared.SaveSyncMode.PersonalSave;
        public bool SaveSyncModeAdminLocked { get; set; }

        internal void ApplyWorldRules()
        {
            Switches = LeversAndSwitches = Breakables = BreakableWalls = true;
            WorldProgress = DreamersAndWorldEvents = MapVisits = true;
            Doors = DoorsAndGates = Transitions = false;
        }

        public bool IsEnabled(SyncCategory category)
        {
            switch (category)
            {
                case SyncCategory.Items: return Items;
                case SyncCategory.Collectibles: return Collectibles;
                case SyncCategory.Switches: return true;
                case SyncCategory.Breakables: return true;
                case SyncCategory.Doors: return false;
                case SyncCategory.Bosses: return Bosses;
                case SyncCategory.Transitions: return false;
                case SyncCategory.WorldProgress: return true;
                case SyncCategory.ItemChangerVisit: return ItemChangerVisit;
                default: return false;
            }
        }

        internal static bool IsLocalEquipment(string stateId)
        {
            return stateId != null && (stateId.StartsWith("playerdata/equippedCharm", StringComparison.OrdinalIgnoreCase) ||
                stateId.StartsWith("playerdata/charmCost_", StringComparison.OrdinalIgnoreCase) ||
                stateId == "playerdata/charmSlotsFilled" || stateId == "playerdata/overcharmed" ||
                stateId == "playerdata/charmBenchMsg");
        }

        internal static bool IsLogOnly(SyncCategory category, SyncSubcategory detail)
        {
            return category == SyncCategory.Transitions || category == SyncCategory.Doors ||
                detail == SyncSubcategory.Transitions || detail == SyncSubcategory.DoorsAndGates;
        }

        internal bool CanReport(SyncCategory category, SyncSubcategory detail, string itemId, string stateId)
        {
            return IsEnabled(category, detail, itemId, stateId) ||
                IsLogOnly(category, detail) && category != SyncCategory.Items && category != SyncCategory.Collectibles &&
                category != SyncCategory.ItemChangerVisit && !IsLocalEquipment(stateId);
        }

        public bool IsEnabled(SyncCategory category, SyncSubcategory subcategory, string itemId, string stateId)
        {
            if (IsLocalEquipment(stateId)) return false;
            if (subcategory == SyncSubcategory.None)
                subcategory = InferSubcategory(category, itemId, stateId);
            if (IsLogOnly(category, subcategory)) return false;
            if (category == SyncCategory.Switches || category == SyncCategory.Breakables) return true;
            if (IsGrubfatherReward(itemId, stateId)) return IsDetailedCategoryEnabled(category) && GrubRewards;
            if (!IsEnabled(category)) return false;
            switch (subcategory)
            {
                case SyncSubcategory.Items: return Items && ItemsDetail;
                case SyncSubcategory.Charms: return IsDetailedCategoryEnabled(category) && Charms;
                case SyncSubcategory.Skills: return IsDetailedCategoryEnabled(category) && Skills;
                case SyncSubcategory.KeysAndRelics: return IsDetailedCategoryEnabled(category) && KeysAndRelics;
                case SyncSubcategory.Geo: return IsDetailedCategoryEnabled(category) && Geo;
                case SyncSubcategory.GrubsAndEssence: return IsDetailedCategoryEnabled(category) && GrubsAndEssence;
                case SyncSubcategory.Bosses: return Bosses;
                default: return IsEnabled(category);
            }
        }

        private bool IsDetailedCategoryEnabled(SyncCategory category)
        {
            switch (category)
            {
                case SyncCategory.Items: return Items;
                case SyncCategory.Collectibles: return Collectibles;
                default: return true;
            }
        }

        private static bool IsGrubfatherReward(string itemId, string stateId)
        {
            var value = ((itemId ?? string.Empty) + "/" + (stateId ?? string.Empty)).ToLowerInvariant()
                .Replace("_", string.Empty).Replace("-", string.Empty).Replace(" ", string.Empty);
            return value.Contains("grubfather") || value.Contains("grubreward");
        }

        public static SyncSubcategory InferSubcategory(SyncCategory category, string itemId, string stateId)
        {
            var value = ((itemId ?? string.Empty) + "/" + (stateId ?? string.Empty)).ToLowerInvariant();
            if (category == SyncCategory.Switches) return SyncSubcategory.LeversAndSwitches;
            if (category == SyncCategory.Doors) return SyncSubcategory.DoorsAndGates;
            if (category == SyncCategory.Transitions) return SyncSubcategory.Transitions;
            if (value.Contains("dreamgate") || value.Contains("dream_gate") || value.Contains("walljump"))
                return SyncSubcategory.Skills;
            if (value.Contains("trampass") || value.Contains("tram_pass") || value.Contains("godfinder"))
                return SyncSubcategory.KeysAndRelics;
            if (value.Contains("charm")) return SyncSubcategory.Charms;
            if (value.Contains("spell") || value.Contains("nailart") || value.Contains("dash") || value.Contains("claw") ||
                value.Contains("wing") || value.Contains("skill") || value.Contains("cyclone_slash") ||
                value.Contains("great_slash") || value.Contains("hascyclone") || value.Contains("hasupwardslash"))
                return SyncSubcategory.Skills;
            if (value.Contains("relic") || value.Contains("journal") || value.Contains("idol") || value.Contains("seal") || value.Contains("key") || value.Contains("crest") || value.Contains("godtuner")) return SyncSubcategory.KeysAndRelics;
            if (value.Contains("geo") || value.Contains("money")) return SyncSubcategory.Geo;
            if (value.Contains("grub") || value.Contains("essence") || value.Contains("root")) return SyncSubcategory.GrubsAndEssence;
            if (value.Contains("wall") || value.Contains("break") || value.Contains("barricade") || value.Contains("debris")) return SyncSubcategory.BreakableWalls;
            if (value.Contains("lever") || value.Contains("switch") || value.Contains("button") || value.Contains("activator")) return SyncSubcategory.LeversAndSwitches;
            if (value.Contains("door") || value.Contains("gate") || value.Contains("bridge") || value.Contains("tram") || value.Contains("shortcut") || value.Contains("passage")) return SyncSubcategory.DoorsAndGates;
            if (value.Contains("boss") || value.Contains("defeat") || value.Contains("killed") || value.Contains("pantheon") || value.Contains("godhome") || value.Contains("dreamwarrior")) return SyncSubcategory.Bosses;
            if (value.Contains("dreamer") || value.Contains("worldevent") || value.Contains("blackegg") || value.Contains("sealofbinding")) return SyncSubcategory.DreamersAndWorldEvents;
            if (value.Contains("transition") || value.Contains("door_")) return SyncSubcategory.Transitions;
            if (value.Contains("map") || value.Contains("visit") || value.Contains("visited")) return SyncSubcategory.MapVisits;
            if (category == SyncCategory.Items) return SyncSubcategory.Items;
            return SyncSubcategory.None;
        }

        public RoomSettingsDto Copy()
        {
            return new RoomSettingsDto
            {
                Items = Items,
                Collectibles = Collectibles,
                Switches = Switches,
                Breakables = Breakables,
                Doors = Doors,
                Bosses = Bosses,
                Transitions = Transitions,
                WorldProgress = WorldProgress,
                ItemChangerVisit = ItemChangerVisit,
                Scope = Scope,
                InitialProgress = InitialProgress,
                MaxPlayers = MaxPlayers,
                TeamLockEnabled = TeamLockEnabled,
                LockedTeamId = LockedTeamId,
                TeamLockAdminLocked = TeamLockAdminLocked,
                ItemsDetail = ItemsDetail,
                Charms = Charms,
                Skills = Skills,
                KeysAndRelics = KeysAndRelics,
                Geo = Geo,
                GrubsAndEssence = GrubsAndEssence,
                GrubRewards = GrubRewards,
                BreakableWalls = BreakableWalls,
                LeversAndSwitches = LeversAndSwitches,
                DoorsAndGates = DoorsAndGates,
                DreamersAndWorldEvents = DreamersAndWorldEvents,
                MapVisits = MapVisits,
                SavePolicy = SavePolicy,
                RequiredSaveFingerprint = RequiredSaveFingerprint ?? string.Empty,
                SaveReferenceSetBy = SaveReferenceSetBy ?? string.Empty,
                SavePolicyAdminLocked = SavePolicyAdminLocked,
                SaveSyncMode = SaveSyncMode,
                SaveSyncModeAdminLocked = SaveSyncModeAdminLocked,
            };
        }
    }

    public sealed class RoomActionDto
    {
        public RoomActionKind Action { get; set; }
        public bool AcceptCompressedSaveDownload { get; set; }
        public string RoomCode { get; set; } = string.Empty;
        public string RoomName { get; set; } = string.Empty;
        public bool Ready { get; set; }
        public RoomSettingsDto Settings { get; set; } = new RoomSettingsDto();
        public string SaveFingerprint { get; set; } = string.Empty;
        public string SaveSyncFingerprint { get; set; } = string.Empty;
        public bool IsAtTitleScreen { get; set; }
        public string RoomPassword { get; set; } = string.Empty;
        public int ProfileId { get; set; } = -1;
        public string RecoverySessionId { get; set; } = string.Empty;
        public string PersonalSaveFingerprint { get; set; } = string.Empty;
        public ushort TargetPlayerId { get; set; }
    }

    public sealed class SaveTransferRequestDto
    {
        public string RoomId { get; set; } = string.Empty;
        public string SessionId { get; set; } = string.Empty;
        public SaveTransferPurpose Purpose { get; set; }
    }

    public sealed class RoomMemberDto
    {
        public ushort PlayerId { get; set; }
        public string Username { get; set; } = string.Empty;
        public byte TeamId { get; set; }
        public bool IsOwner { get; set; }
        public bool IsSelf { get; set; }
        public bool Ready { get; set; }
        public bool HasSaveFingerprint { get; set; }
        public bool SaveMatchesReference { get; set; }
    }

    public sealed class RoomSummaryDto
    {
        public string RoomId { get; set; } = string.Empty;
        public string RoomCode { get; set; } = string.Empty;
        public string RoomName { get; set; } = string.Empty;
        public string OwnerName { get; set; } = string.Empty;
        public string SessionId { get; set; } = string.Empty;
        public bool CanManage { get; set; }
        public bool IsServerAdmin { get; set; }
        public RoomStatus Status { get; set; }
        public int PlayerCount { get; set; }
        public int MaxPlayers { get; set; }
        public bool IsJoinable { get; set; }
        public bool RequiresPassword { get; set; }
        public bool CanJoinWithoutPassword { get; set; }
        public RoomSettingsDto Settings { get; set; } = new RoomSettingsDto();
        public List<RoomMemberDto> Members { get; set; } = new List<RoomMemberDto>();
    }

    public sealed class RoomDirectoryDto
    {
        [Newtonsoft.Json.JsonProperty]
        internal string ReturnRoomId { get; set; }
        public List<RoomSummaryDto> Rooms { get; set; } = new List<RoomSummaryDto>();
        public bool CanManageGlobalSaveSettings { get; set; }
        public bool IsServerAdmin { get; set; }
        public RoomSettingsDto GlobalSaveSettings { get; set; } = new RoomSettingsDto();
        public long GeneratedUtcTicks { get; set; }
    }

    public sealed class RoomInfoDto
    {
        public bool IsInRoom { get; set; }
        public bool CanManage { get; set; }
        public bool IsServerAdmin { get; set; }
        public string RoomId { get; set; } = string.Empty;
        public string RoomCode { get; set; } = string.Empty;
        public string RoomName { get; set; } = string.Empty;
        public string OwnerName { get; set; } = string.Empty;
        public ushort OwnerId { get; set; }
        public RoomStatus Status { get; set; }
        public string SessionId { get; set; } = string.Empty;
        public long EventSequence { get; set; }
        public bool SnapshotPending { get; set; }
        public RoomSettingsDto Settings { get; set; } = new RoomSettingsDto();
        public bool SaveMismatch { get; set; }
        public string SavePolicyMessage { get; set; } = string.Empty;
        public bool HasHostSave { get; set; }
        public bool HasMemberSave { get; set; }
        public List<RoomMemberDto> Members { get; set; } = new List<RoomMemberDto>();
    }

    public sealed class SyncEventDto
    {
        public string EventId { get; set; } = Guid.NewGuid().ToString("N");
        public string RoomId { get; set; } = string.Empty;
        public string SessionId { get; set; } = string.Empty;
        public ushort SenderId { get; set; }
        public string SenderName { get; set; } = string.Empty;
        public byte SenderTeamId { get; set; }
        public long Sequence { get; set; }
        public int SchemaVersion { get; set; } = Identifier.ProtocolVersion;
        public SyncCategory Category { get; set; }
        public SyncSubcategory Subcategory { get; set; }
        public SyncOperation Operation { get; set; }
        public string StateId { get; set; } = string.Empty;
        public string ItemSyncId { get; set; } = string.Empty;
        public string Persistence { get; set; } = "Single";
        public string Payload { get; set; } = string.Empty;
        public long CreatedUtcTicks { get; set; } = DateTime.UtcNow.Ticks;
    }

    public sealed class WorldStateDto
    {
        public SyncCategory Category { get; set; }
        public SyncSubcategory Subcategory { get; set; }
        public string StateId { get; set; } = string.Empty;
        public string Payload { get; set; } = string.Empty;
        public SyncOperation Operation { get; set; } = SyncOperation.SetState;
        public string EventId { get; set; } = Guid.NewGuid().ToString("N");
        public byte TeamId { get; set; }
        public long Sequence { get; set; }
        public ushort SenderId { get; set; }
        public string SenderName { get; set; } = string.Empty;
    }

    public sealed class VisitStatePayloadDto
    {
        public int Flags { get; set; }
        public byte PreviewType { get; set; }
        public string[] PreviewTexts { get; set; } = new string[0];
    }

    public sealed class RoomSnapshotDto
    {
        public int SchemaVersion { get; set; } = Identifier.ProtocolVersion;
        public string RoomId { get; set; } = string.Empty;
        public string SessionId { get; set; } = string.Empty;
        public long LastSequence { get; set; }
        public List<SyncEventDto> ItemHistory { get; set; } = new List<SyncEventDto>();
        public List<WorldStateDto> WorldStates { get; set; } = new List<WorldStateDto>();
        public List<string> ProcessedEventIds { get; set; } = new List<string>();
    }

    public sealed class OperationResultDto
    {
        public bool Success { get; set; }
        public string Message { get; set; } = string.Empty;
        public bool DisconnectClient { get; set; }
        public string EventId { get; set; } = string.Empty;
    }

    public sealed class BaselineRequestDto
    {
        public string RoomId { get; set; } = string.Empty;
        public string SessionId { get; set; } = string.Empty;
        public InitialProgressPolicy Policy { get; set; }
    }

    public sealed class BaselineFailureDto
    {
        public string RoomId { get; set; } = string.Empty;
        public string SessionId { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
    }
}
