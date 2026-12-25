using System;
using System.Reflection;
using HkmpItemSync.Diagnostics;

namespace HkmpItemSync.Client
{
    internal static class RoundsCharmCompatibility
    {
        private const BindingFlags Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        private static IDisposable _charmHook;

        private static Type FindController()
        {
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                var type = assembly.GetType("HKMP.Rounds.Client.PvpModeClientController", false);
                if (type != null) return type;
            }
            return null;
        }

        internal static void RestoreBeforePersonalSave()
        {
            if (_charmHook != null) return;
            try
            {
                var controller = FindController();
                if (controller == null || controller.GetField("_roundActive", Static)?.GetValue(null) is true) return;
                controller.GetMethod("RestoreModeRemovedCharms", Static, null, Type.EmptyTypes, null)?.Invoke(null, null);
            }
            catch (Exception error)
            {
                ItemSyncDiagnostics.Warn("Could not restore the pre-Rounds charm inventory: " + error.GetBaseException().Message);
            }
        }

        internal static void EnterSharedSlot()
        {
            if (_charmHook != null) return;
            try
            {
                var controller = FindController();
                if (controller == null) return;
                var ready = controller.GetMethod("IsGameplayReady", Static, null, new[] { typeof(PlayerData) }, null);
                var restore = controller.GetMethod("RestoreModeRemovedCharms", Static, null, Type.EmptyTypes, null);
                if (ready?.ReturnType != typeof(bool) || restore == null ||
                    controller.GetMethod("ApplyCharmPolicy", Static, null, Type.EmptyTypes, null) == null)
                    throw new MissingMethodException("Unsupported HKMP.Rounds charm controller.");

                var hook = Type.GetType("MonoMod.RuntimeDetour.Hook, MonoMod.RuntimeDetour", true);
                _charmHook = (IDisposable)Activator.CreateInstance(hook, ready, new Func<PlayerData, bool>(RejectCharmOverride));
                restore.Invoke(null, null);
            }
            catch (Exception error)
            {
                ItemSyncDiagnostics.Warn("Could not isolate the shared save from HKMP.Rounds charms: " + error.GetBaseException().Message);
            }
        }

        private static bool RejectCharmOverride(PlayerData data) => false;

        internal static void ExitSharedSlot()
        {
            if (_charmHook == null) return;
            try
            {
                _charmHook.Dispose();
                _charmHook = null;
            }
            catch (Exception error)
            {
                ItemSyncDiagnostics.Warn("Could not release the HKMP.Rounds charm hook: " + error.GetBaseException().Message);
            }
        }
    }
}
