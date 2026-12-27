using System.Collections.Generic;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Runtime.Serialization;
using NUnit.Framework;
using UnityEngine;

namespace MCPForUnityTests.Editor.Helpers
{
    public class TransformHandleConverterTests
    {
        [Test]
        public void CanConvert_RejectsUnrelatedTypes()
        {
            var converter = new TransformHandleConverter();

            Assert.That(converter.CanConvert(typeof(Vector3)), Is.False);
            Assert.That(converter.CanConvert(typeof(Transform)), Is.False);
            Assert.That(converter.CanConvert(typeof(Matrix4x4)), Is.False);
        }

        [Test]
        public void GetComponentData_Terrain_WritesNullForTransformHandle()
        {
            if (typeof(Terrain).GetProperty("transformHandle") == null)
                Assert.Ignore("Terrain has no transformHandle on this Unity version.");

            // Transform itself uses a special serializer. Terrain exercises the reflection path.
            var data = new TerrainData { heightmapResolution = 33 };
            GameObject terrain = null;
            try
            {
                terrain = Terrain.CreateTerrainGameObject(data);
                var properties = GetProperties(terrain.GetComponent<Terrain>());
                Assert.That(properties["transformHandle"], Is.Null);
            }
            finally
            {
                Object.DestroyImmediate(terrain);
                Object.DestroyImmediate(data);
            }
        }

        [Test]
        public void GetComponentData_HandleOfDestroyedObject_WritesNull()
        {
            var property = typeof(Component).GetProperty("transformHandle");
            if (property == null)
                Assert.Ignore("Component has no transformHandle on this Unity version.");

            var owner = new GameObject("HandleOwner");
            try
            {
                var holder = owner.AddComponent<TransformHandleHolder>();
                var target = new GameObject("HandleTarget");
                target.transform.SetParent(owner.transform);
                holder.handle = property.GetValue(target.transform);
                Assert.That(holder.handle, Is.Not.Null);
                Object.DestroyImmediate(target);

                Assert.That(GetProperties(holder)[nameof(holder.handle)], Is.Null);
            }
            finally
            {
                Object.DestroyImmediate(owner);
            }
        }

        private static Dictionary<string, object> GetProperties(Component component)
        {
            var result = (Dictionary<string, object>)GameObjectSerializer.GetComponentData(component);
            return (Dictionary<string, object>)result["properties"];
        }
    }

    public sealed class TransformHandleHolder : MonoBehaviour
    {
        public object handle;
    }
}
