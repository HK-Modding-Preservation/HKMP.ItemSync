using System;
using HkmpItemSync.Diagnostics;
using System.Collections.Generic;
using System.Linq;
using HkmpItemSync.Shared;

namespace HkmpItemSync.Extensions
{
    public static class ItemSyncApi
    {
        private static readonly object Gate = new object();
        private static readonly Dictionary<string, IItemSyncProvider> Providers = new Dictionary<string, IItemSyncProvider>(StringComparer.Ordinal);
        private static readonly Dictionary<string, FsmStateRegistration> FsmRegistrations = new Dictionary<string, FsmStateRegistration>(StringComparer.Ordinal);

        public static event Action<IItemSyncProvider> ProviderRegistered;
        public static event Action<FsmStateRegistration> FsmStateRegistered;
        public static event Action<WorldStateDto> WorldStateReceived;

        public static void RegisterProvider(IItemSyncProvider provider)
        {
            if (provider == null) throw new ArgumentNullException(nameof(provider));
            if (string.IsNullOrWhiteSpace(provider.ProviderId) || provider.ProviderId.Length > 96)
                throw new ArgumentException("ProviderId must contain 1 to 96 characters.", nameof(provider));
            lock (Gate)
            {
                if (Providers.ContainsKey(provider.ProviderId)) throw new InvalidOperationException("A provider with this ID is already registered.");
                Providers.Add(provider.ProviderId, provider);
            }
            ItemSyncDiagnostics.Record("API", "ITEMSYNC_PROVIDER_REGISTERED", "provider=" + provider.ProviderId);
            ProviderRegistered?.Invoke(provider);
        }


        public static void RegisterFsmState(FsmStateRegistration registration)
        {
            if (registration == null) throw new ArgumentNullException(nameof(registration));
            if (string.IsNullOrWhiteSpace(registration.StateId) || registration.StateId.Length > 256)
                throw new ArgumentException("StateId must contain 1 to 256 characters.", nameof(registration));
            if (string.IsNullOrWhiteSpace(registration.FsmName) || string.IsNullOrWhiteSpace(registration.BoolVariable))
                throw new ArgumentException("FsmName and BoolVariable are required.", nameof(registration));
            if (!Enum.IsDefined(typeof(SyncCategory), registration.Category) ||
                registration.Category == SyncCategory.Items ||
                registration.Category == SyncCategory.Collectibles ||
                registration.Category == SyncCategory.ItemChangerVisit)
                throw new ArgumentException("FSM states must use a world-state category.", nameof(registration));
            var descriptor = new FsmStateRegistration
            {
                StateId = registration.StateId,
                SceneName = registration.SceneName,
                ObjectPath = registration.ObjectPath,
                FsmName = registration.FsmName,
                BoolVariable = registration.BoolVariable,
                Subcategory = registration.Subcategory,
                Category = registration.Category
            };
            lock (Gate)
            {
                if (FsmRegistrations.ContainsKey(descriptor.StateId)) throw new InvalidOperationException("This FSM state is already registered.");
                FsmRegistrations.Add(descriptor.StateId, descriptor);
            }
            ItemSyncDiagnostics.Record("API", "FSM_STATE_REGISTERED", "id=" + descriptor.StateId + "; category=" + descriptor.Category + "; fsm=" + descriptor.FsmName + "; variable=" + descriptor.BoolVariable);
            FsmStateRegistered?.Invoke(descriptor);
        }



        internal static void NotifyWorldStateReceived(WorldStateDto state)
        {
            if (state == null) return;
            var handlers = WorldStateReceived;
            if (handlers == null) return;
            foreach (Action<WorldStateDto> handler in handlers.GetInvocationList())
            {
                try
                {
                    handler(state);
                }
                catch (Exception exception)
                {
                    ItemSyncDiagnostics.Warn("An ItemSync world-state listener failed: " + exception.Message);
                }
            }
        }

        internal static IItemSyncProvider[] GetProviders()
        {
            lock (Gate) return Providers.Values.ToArray();
        }

        internal static FsmStateRegistration[] GetFsmRegistrations()
        {
            lock (Gate) return FsmRegistrations.Values.ToArray();
        }
    }
}
