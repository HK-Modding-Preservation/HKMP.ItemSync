using System;
using Hkmp.Api.Client;
using HkmpItemSync.Shared;
using HkmpItemSync.Diagnostics;

namespace HkmpItemSync.Client
{
    public sealed class SyncClientAddon : ClientAddon
    {
        public static SyncClientAddon Instance { get; private set; }
        protected override string Name => Identifier.Name;
        protected override string Version => Identifier.Version;
        public override bool NeedsNetwork => true;

        public override void Initialize(IClientApi clientApi)
        {
            Instance?.DisposeClient();
            Instance = this;
            try
            {
                ItemSyncDiagnostics.InitializeClient(clientApi, Logger);
                var client = new SyncClient(this, clientApi);
                HkmpItemSync.ItemSyncMod.Instance.Client = client;
                client.Initialize();
            }
            catch (Exception exception)
            {
                ItemSyncDiagnostics.Error("Could not initialize ItemSync client: " + exception);
                DisposeClient();
                throw;
            }
        }

        public void DisposeClient()
        {
            if (Instance != this) return;
            if (ItemSyncMod.Instance?.Client != null)
            {
                HkmpItemSync.ItemSyncMod.Instance.Client.Dispose();
                HkmpItemSync.ItemSyncMod.Instance.Client = null;
            }
            Instance = null;
        }
    }
}
