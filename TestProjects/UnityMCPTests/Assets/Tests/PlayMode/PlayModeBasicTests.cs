using System.Collections;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace MCPForUnityTests.PlayMode
{
    public class PlayModeBasicTests
    {
        [UnityTest]
        public IEnumerator GameObjectAndComponent_FollowPlayModeLifetime()
        {
            var go = new GameObject("TestObject");
            try
            {
                Assert.AreEqual("TestObject", go.name);
                yield return null;
                Assert.IsTrue(go != null);

                var body = go.AddComponent<Rigidbody>();
                Assert.IsNotNull(body);
                Assert.AreSame(body, go.GetComponent<Rigidbody>());
                yield return null;

                Object.Destroy(body);
                yield return null;
                Assert.IsTrue(go.GetComponent<Rigidbody>() == null);
            }
            finally
            {
                Object.Destroy(go);
            }
        }

        [UnityTest]
        public IEnumerator WaitForSeconds_CompletesAfterDelay()
        {
            float startTime = Time.time;
            yield return new WaitForSeconds(0.1f);
            Assert.GreaterOrEqual(Time.time - startTime, 0.09f);
        }

        [UnityTest]
        public IEnumerator YieldingAcrossFiveFrames_AdvancesFrameCount()
        {
            int start = Time.frameCount;
            for (int i = 0; i < 5; i++)
                yield return null;
            Assert.GreaterOrEqual(Time.frameCount - start, 5);
        }
    }
}
