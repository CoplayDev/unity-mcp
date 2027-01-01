using System;
using System.IO;
using MCPForUnity.Editor.Tools;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using static MCPForUnityTests.Editor.TestUtilities;

namespace MCPForUnityTests.Editor.Tools
{
    public class ManageShaderDiagnosticsTests
    {
        private static JObject ReadDiagnostics(string path) =>
            ToJObject(ManageShader.HandleCommand(new JObject
            {
                ["action"] = "diagnostics",
                ["path"] = path,
            }));

        [Test]
        public void DiagnosticsReturnsEmptyMessagesForCleanShader()
        {
            string path = $"Assets/Diagnostics {Guid.NewGuid():N}.shader";
            try
            {
                File.WriteAllText(path, "Shader \"Hidden/MCPForUnity/DiagnosticsTest\" { SubShader { Pass {} } }");
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);

                var result = ReadDiagnostics(path);

                Assert.IsTrue(result.Value<bool>("success"), result.ToString());
                Assert.AreEqual(path, result["data"].Value<string>("path"));
                Assert.IsEmpty((JArray)result["data"]["messages"]);
            }
            finally
            {
                AssetDatabase.DeleteAsset(path);
            }
        }

        [TestCase("Assets/../Outside.shader", "Provide a shader asset path")]
        [TestCase("Assets/MissingShaderDiagnosticsTest.shader", "Shader asset not found")]
        public void DiagnosticsDistinguishesInvalidAndMissingAssets(string path, string error)
        {
            var result = ReadDiagnostics(path);

            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            StringAssert.Contains(error, result.ToString());
        }
    }
}
