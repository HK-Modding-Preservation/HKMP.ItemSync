using System;
using ItemChanger;
using UnityEngine.SceneManagement;
using HkmpItemSync.Client;
using HkmpItemSync.Diagnostics;
using HkmpItemSync.Shared;

namespace HkmpItemSync.World
{
    internal sealed class TransitionStateAdapter : IDisposable
    {
        private struct PendingTransition
        {
            public string SceneName;
            public string GateName;
        }

        private readonly WorldStateEngine _engine;
        private PendingTransition? _pendingTransition;
        private string _sourceScene;

        public TransitionStateAdapter(WorldStateEngine engine)
        {
            _engine = engine;
            On.GameManager.BeginSceneTransition += OnBeginSceneTransition;
            Events.OnBeginSceneTransition += OnItemChangerBeginSceneTransition;
            UnityEngine.SceneManagement.SceneManager.activeSceneChanged += OnSceneChanged;
        }

        public void ResetSession()
        {
            _pendingTransition = null;
            _sourceScene = null;
        }

        public void Dispose()
        {
            On.GameManager.BeginSceneTransition -= OnBeginSceneTransition;
            Events.OnBeginSceneTransition -= OnItemChangerBeginSceneTransition;
            UnityEngine.SceneManagement.SceneManager.activeSceneChanged -= OnSceneChanged;
            _pendingTransition = null;
            _sourceScene = null;
        }

        private void OnBeginSceneTransition(On.GameManager.orig_BeginSceneTransition orig, GameManager self, GameManager.SceneLoadInfo info)
        {
            var sourceScene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
            _sourceScene = sourceScene;
            _pendingTransition = new PendingTransition
            {
                SceneName = info.SceneName ?? string.Empty,
                GateName = info.EntryGateName ?? string.Empty
            };
            orig(self, info);
            if (_pendingTransition.HasValue && string.Equals(_sourceScene, sourceScene, StringComparison.Ordinal))
            {
                _pendingTransition = new PendingTransition
                {
                    SceneName = info.SceneName ?? string.Empty,
                    GateName = info.EntryGateName ?? string.Empty
                };
            }
            var transition = _pendingTransition;
            if (transition.HasValue)
                ItemSyncDiagnostics.Record("WORLD.TRANSITION", "TRANSITION_BEGIN", "source=" + sourceScene + "; target=" + transition.Value.SceneName + "; gate=" + transition.Value.GateName);
        }

        private void OnItemChangerBeginSceneTransition(Transition transition)
        {
            _pendingTransition = new PendingTransition
            {
                SceneName = transition.SceneName ?? string.Empty,
                GateName = transition.GateName ?? string.Empty
            };
        }

        private void OnSceneChanged(Scene oldScene, Scene newScene)
        {
            if (!_pendingTransition.HasValue) return;
            var transition = _pendingTransition.Value;
            var source = _sourceScene ?? oldScene.name;
            ResetSession();
            var client = SyncClient.Instance;
            var room = client?.CurrentRoom;
            if (room?.Status != RoomStatus.Running || !room.IsInRoom) return;
            var target = string.IsNullOrEmpty(newScene.name) ? transition.SceneName : newScene.name;
            var stateId = "transition/" + Uri.EscapeDataString(source ?? string.Empty) + "/" +
                Uri.EscapeDataString(target ?? string.Empty) + "/" + Uri.EscapeDataString(transition.GateName);
            _engine.PublishLocalState(SyncCategory.Transitions, stateId, "true", SyncOperation.SetState,
                room, client.LocalPlayerId, client.Username);
        }
    }
}
