using System;
using System.Globalization;
using HkmpItemSync.Extensions;
using HkmpItemSync.Shared;
using UnityEngine;

namespace HkmpItemSync.World
{
    internal sealed class ElevatorWorldProvider
    {
        private sealed class ElevatorDefinition
        {
            public readonly string SceneName;
            public readonly string StateId;

            public ElevatorDefinition(string sceneName)
            {
                SceneName = sceneName;
                StateId = "elevator/" + sceneName + "/elev_main/position";
            }
        }

        private static readonly ElevatorDefinition[] Elevators =
        {
            new ElevatorDefinition("Crossroads_49"),
            new ElevatorDefinition("Crossroads_49b"),
            new ElevatorDefinition("Ruins2_10"),
            new ElevatorDefinition("Ruins2_10b")
        };

        public ElevatorWorldProvider(Action<WorldStateBinding> register)
        {
            if (register == null) throw new ArgumentNullException(nameof(register));

            foreach (var elevator in Elevators)
            {
                var definition = elevator;
                register(new WorldStateBinding
                {
                    StateId = definition.StateId,
                    Category = SyncCategory.Switches,
                    Subcategory = SyncSubcategory.LeversAndSwitches,
                    Monotonic = false,
                    Capture = () => CapturePosition(definition),
                    Apply = payload => ApplyPosition(definition, payload)
                });
            }
        }

        private static string CapturePosition(ElevatorDefinition definition)
        {
            var lift = FindLift(definition);
            if (lift == null) return null;

            var position = lift.transform.position;
            return position.x.ToString("R", CultureInfo.InvariantCulture) + "|" +
                   position.y.ToString("R", CultureInfo.InvariantCulture) + "|" +
                   position.z.ToString("R", CultureInfo.InvariantCulture) + "|" +
                   GetActive(lift.transform, "Inactive Block") + "|" +
                   GetActive(lift.transform, "Closed Block") + "|" +
                   GetActive(lift.transform, "Open Block");
        }

        private static void ApplyPosition(ElevatorDefinition definition, string payload)
        {
            if (string.IsNullOrWhiteSpace(payload))
                throw new InvalidOperationException("The synchronized elevator position is empty.");

            var components = payload.Split('|');
            if (components.Length != 6)
                throw new FormatException("The synchronized elevator state must contain position and three block states.");

            float x;
            float y;
            float z;
            bool inactive;
            bool closed;
            bool open;
            if (!float.TryParse(components[0], NumberStyles.Float, CultureInfo.InvariantCulture, out x) ||
                !float.TryParse(components[1], NumberStyles.Float, CultureInfo.InvariantCulture, out y) ||
                !float.TryParse(components[2], NumberStyles.Float, CultureInfo.InvariantCulture, out z) ||
                !bool.TryParse(components[3], out inactive) ||
                !bool.TryParse(components[4], out closed) ||
                !bool.TryParse(components[5], out open) ||
                float.IsNaN(x) || float.IsInfinity(x) ||
                float.IsNaN(y) || float.IsInfinity(y) ||
                float.IsNaN(z) || float.IsInfinity(z))
                throw new FormatException("The synchronized elevator state contains an invalid value.");

            var lift = FindLift(definition);
            if (lift == null)
                throw new InvalidOperationException("The elevator is not loaded in scene " + definition.SceneName + ".");

            lift.transform.position = new Vector3(x, y, z);
            SetActive(lift.transform, "Inactive Block", inactive);
            SetActive(lift.transform, "Closed Block", closed);
            SetActive(lift.transform, "Open Block", open);
        }

        private static bool GetActive(Transform root, string childName)
        {
            var child = root == null ? null : root.Find(childName);
            return child != null && child.gameObject.activeSelf;
        }

        private static void SetActive(Transform root, string childName, bool active)
        {
            var child = root == null ? null : root.Find(childName);
            if (child != null && child.gameObject.activeSelf != active)
                child.gameObject.SetActive(active);
        }

        private static GameObject FindLift(ElevatorDefinition definition)
        {
            var activeScene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
            if (!activeScene.IsValid() || !activeScene.isLoaded ||
                !string.Equals(activeScene.name, definition.SceneName, StringComparison.Ordinal))
                return null;

            return GameObject.Find("elev_main");
        }
    }
}
