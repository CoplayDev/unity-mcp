using MCPForUnity.Editor.Services;
using NUnit.Framework;
using UnityEditor.TestTools.TestRunner.Api;
using UnityEngine;

namespace MCPForUnityTests.Editor.Services
{
    public class TestRunnerApiLeakTests
    {
        private static int CountInstances() => Resources.FindObjectsOfTypeAll<TestRunnerApi>().Length;

        [TestCase(false)]
        [TestCase(true)]
        public void Dispose_ReleasesOwnedApi_WithOrWithoutPriorReload(bool reload)
        {
            int before = CountInstances();
            using (var service = new TestRunnerService())
            {
                Assert.AreEqual(before + 1, CountInstances());
                if (reload)
                {
                    service.ReleaseTestRunnerApi();
                    Assert.AreEqual(before, CountInstances(), "Release must not depend on Dispose.");
                }
            }
            Assert.AreEqual(before, CountInstances());
        }
    }
}
