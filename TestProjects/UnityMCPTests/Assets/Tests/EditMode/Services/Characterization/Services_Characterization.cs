using MCPForUnity.Editor.Services;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;

namespace MCPForUnityTests.Editor.Services.Characterization
{
    [TestFixture]
    public class ServicesCharacterizationTests
    {
        [Test]
        [Explicit("Stops the MCP server - kills connection")]
        public void ServerManagementService_StopLocalHttpServer_DoesNotThrow()
        {
            new ServerManagementService().StopLocalHttpServer();
        }

        [Test]
        public void EditorStateCache_InitializesOnLoad()
        {
            Assert.IsTrue(typeof(EditorStateCache).IsDefined(typeof(InitializeOnLoadAttribute), false));
        }

        [Test]
        public void EditorStateCache_ReturnsIndependentSnapshotsWithExpectedSections()
        {
            var first = EditorStateCache.GetSnapshot();
            foreach (var section in new[] { "unity", "editor", "activity", "compilation", "assets", "tests", "transport" })
                Assert.IsInstanceOf<JObject>(first[section], section);

            var second = EditorStateCache.GetSnapshot();
            Assert.AreNotSame(first, second);
            Assert.AreNotSame(first["editor"], second["editor"]);
        }

        [Test]
        public void ServiceLocator_ResolvesClientsAndReusesTheBridge()
        {
            Assert.IsNotNull(MCPServiceLocator.Client);
            var bridge = MCPServiceLocator.Bridge;
            Assert.IsNotNull(bridge);
            Assert.AreSame(bridge, MCPServiceLocator.Bridge);
        }
    }
}
