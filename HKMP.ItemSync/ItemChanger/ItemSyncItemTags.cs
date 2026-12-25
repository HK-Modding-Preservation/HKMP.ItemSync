using ItemChanger;

namespace HkmpItemSync.ItemChangerIntegration
{
    internal sealed class ItemSyncIdentityTag : Tag
    {
        public string ItemSyncId;
        public string PlacementId;
        public int Category;
    }

    internal sealed class ItemSyncPlacementStateTag : Tag
    {
        public int VisitFlags;
        public int PreviewType;
        public string[] PreviewTexts;
    }
}
