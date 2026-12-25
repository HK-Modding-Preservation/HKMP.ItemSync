using System;
using System.Collections.Generic;
using ItemChanger;
using ItemChanger.Tags;
using HkmpItemSync.Shared;
namespace HkmpItemSync.ItemChangerIntegration
{
    internal sealed class RegisteredItem
    {
        public string ItemSyncId;
        public string PlacementId;
        public SyncCategory Category;
        public AbstractPlacement Placement;
        public AbstractItem Item;
        public string Persistence;
    }

    internal sealed class ItemRegistry
    {
        private readonly Dictionary<string, RegisteredItem> _byId = new Dictionary<string, RegisteredItem>(StringComparer.Ordinal);
        private readonly Dictionary<AbstractItem, RegisteredItem> _byItem = new Dictionary<AbstractItem, RegisteredItem>();

        public IEnumerable<RegisteredItem> Items => _byId.Values;

        public bool Register(string id, string placementId, SyncCategory category, AbstractPlacement placement, AbstractItem item)
        {
            if (string.IsNullOrWhiteSpace(id) || id.Length > 256 || placement == null || item == null) return false;
            if (!Enum.IsDefined(typeof(SyncCategory), category) || category == SyncCategory.ItemChangerVisit || category == SyncCategory.Transitions || category == SyncCategory.Switches || category == SyncCategory.Breakables || category == SyncCategory.Doors || category == SyncCategory.Bosses || category == SyncCategory.WorldProgress) return false;
            if (_byId.ContainsKey(id) || _byItem.ContainsKey(item)) return false;
            var persistence = "Single";
            if (item.GetTag(out IPersistenceTag persistenceTag))
            {
                if (persistenceTag.Persistence == Persistence.Persistent) persistence = "Persistent";
                else if (persistenceTag.Persistence == Persistence.SemiPersistent) persistence = "SemiPersistent";
            }
            var registration = new RegisteredItem
            {
                ItemSyncId = id,
                PlacementId = placementId ?? placement.Name,
                Category = category,
                Placement = placement,
                Item = item,
                Persistence = persistence
            };
            _byId.Add(id, registration);
            _byItem.Add(item, registration);
            return true;
        }

        public bool TryGet(string id, out RegisteredItem item)
        {
            return _byId.TryGetValue(id ?? string.Empty, out item);
        }

        public bool TryGet(AbstractItem item, out RegisteredItem registration)
        {
            registration = null;
            if (item == null) return false;

            if (_byItem.TryGetValue(item, out registration)) return true;

            ItemSyncIdentityTag identity;
            if (!item.GetTag(out identity) || string.IsNullOrWhiteSpace(identity.ItemSyncId)) return false;
            if (!_byId.TryGetValue(identity.ItemSyncId, out registration)) return false;

            if (!string.Equals(identity.PlacementId, registration.PlacementId, StringComparison.Ordinal) ||
                identity.Category != (int)registration.Category)
            {
                registration = null;
                return false;
            }

            return true;
        }

        public void Clear()
        {
            _byId.Clear();
            _byItem.Clear();
        }
    }
}
