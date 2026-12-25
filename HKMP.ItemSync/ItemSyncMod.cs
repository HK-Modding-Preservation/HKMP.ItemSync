using Hkmp.Api.Client;
using System;
using Hkmp.Api.Server;
using HkmpItemSync.Client;
using HkmpItemSync.Shared;
using HkmpItemSync.Diagnostics;
using HkmpItemSync.Server;
using HkmpItemSync.UI;
using Modding;
using UnityEngine;

namespace HkmpItemSync
{
    public sealed class ItemSyncMod : Mod
    {
        public static ItemSyncMod Instance { get; private set; }
        public SyncClient Client { get; internal set; }

        public ItemSyncMod() : base("HKMP.ItemSync")
        {
        }

        public override string GetVersion()
        {
            return Identifier.Version;
        }

        public override void Initialize()
        {
            try
            {
                if (Instance == this) return;
                Instance = this;
                ModHooks.ApplicationQuitHook += OnApplicationQuit;
                ClientAddon.RegisterAddon(new SyncClientAddon());
                ServerAddon.RegisterAddon(new SyncServerAddon());
                var uiObject = new GameObject("HKMP.ItemSync.Menu");
                UnityEngine.Object.DontDestroyOnLoad(uiObject);
                uiObject.AddComponent<ItemSyncMenu>();
            }
            catch (Exception exception)
            {
                ModHooks.ApplicationQuitHook -= OnApplicationQuit;
                Instance = null;
                ItemSyncDiagnostics.Error("HKMP.ItemSync initialization failed: " + exception);
                throw;
            }
        }

        private static void OnApplicationQuit()
        {
            ModHooks.ApplicationQuitHook -= OnApplicationQuit;
            try
            {
                SyncClientAddon.Instance?.DisposeClient();
            }
            finally
            {
                SyncServerAddon.Shutdown();
            }
        }
    }
}
