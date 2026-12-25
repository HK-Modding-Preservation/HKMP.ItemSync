using System.Reflection;

namespace HkmpItemSync.World
{
    internal static class PlayerDataReflection
    {
        private const BindingFlags StaticFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        private static readonly FieldInfo InstanceField = FindInstanceField();
        private static readonly PropertyInfo InstanceProperty = FindInstanceProperty();

        internal static bool HasInstanceAccessor
        {
            get
            {
                if (InstanceField != null && InstanceField.IsStatic) return true;
                var getter = InstanceProperty == null ? null : InstanceProperty.GetGetMethod(true);
                return getter != null && getter.IsStatic && InstanceProperty.GetIndexParameters().Length == 0;
            }
        }

        internal static object GetInstance()
        {
            if (InstanceField != null && InstanceField.IsStatic) return InstanceField.GetValue(null);
            var getter = InstanceProperty == null ? null : InstanceProperty.GetGetMethod(true);
            if (getter == null || !getter.IsStatic || InstanceProperty.GetIndexParameters().Length != 0) return null;
            return getter.Invoke(null, null);
        }

        private static FieldInfo FindInstanceField()
        {
            for (var type = typeof(PlayerData); type != null; type = type.BaseType)
            {
                var field = type.GetField("instance", StaticFlags | BindingFlags.DeclaredOnly);
                if (field != null) return field;
            }
            return null;
        }

        private static PropertyInfo FindInstanceProperty()
        {
            for (var type = typeof(PlayerData); type != null; type = type.BaseType)
            {
                var property = type.GetProperty("instance", StaticFlags | BindingFlags.DeclaredOnly);
                if (property != null) return property;
            }
            return null;
        }
    }
}
