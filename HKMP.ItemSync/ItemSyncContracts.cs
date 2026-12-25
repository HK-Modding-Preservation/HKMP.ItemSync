using System;
using HkmpItemSync.Shared;
using ItemChanger;

namespace HkmpItemSync.Extensions
{
    public interface IItemSyncProvider
    {
        string ProviderId { get; }
        void Register(IItemSyncRegistry registry);
    }

    public interface IItemSyncRegistry
    {
        void RegisterPlacement(string placementId, AbstractPlacement placement);
        void RegisterItem(string itemSyncId, string placementId, SyncCategory category, AbstractPlacement placement, AbstractItem item);
        void RegisterWorldState(WorldStateBinding binding);
    }

    public sealed class WorldStateBinding
    {
        public string StateId { get; set; }
        public SyncCategory Category { get; set; }
        public SyncSubcategory Subcategory { get; set; }
        public bool Monotonic { get; set; } = true;
        public Func<string> Capture { get; set; }
        public Action<string> Apply { get; set; }
    }

    public sealed class FsmStateRegistration
    {
        public string StateId { get; set; }
        public string SceneName { get; set; }
        public string ObjectPath { get; set; }
        public string FsmName { get; set; }
        public string BoolVariable { get; set; }
        public SyncCategory Category { get; set; } = SyncCategory.Switches;
        public SyncSubcategory Subcategory { get; set; } = SyncSubcategory.LeversAndSwitches;
    }
}
