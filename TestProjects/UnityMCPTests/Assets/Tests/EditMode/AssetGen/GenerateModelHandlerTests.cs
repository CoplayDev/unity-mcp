using System;
using System.IO;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Security;
using MCPForUnity.Editor.Services.AssetGen;
using MCPForUnity.Editor.Services.AssetGen.Http;
using MCPForUnity.Editor.Tools.AssetGen;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace MCPForUnityTests.Editor.AssetGen
{
    public class GenerateModelHandlerTests
    {
        private string _dir;
        private ISecureKeyStore _store;

        [SetUp]
        public void SetUp()
        {
            AssetGenJobManager.ResetForTests();
            _dir = Path.Combine(Path.GetTempPath(), "mcp_handler_" + Guid.NewGuid().ToString("N"));
            _store = new InMemoryKeyStore();
            SecureKeyStore.OverrideForTests(_store);
            AssetGenJobManager.TransportOverrideForTests = new FakeHttpTransport();
        }

        [TearDown]
        public void TearDown()
        {
            AssetGenJobManager.ResetForTests();
            SecureKeyStore.ResetForTests();
            try { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); } catch { }
            try { Directory.Delete(Path.Combine(ProjectRoot(), "Assets/Generated/__assetgen_model_handler"), true); } catch { }
        }

        private static JObject Call(JObject p)
            => JObject.Parse(JsonConvert.SerializeObject(GenerateModel.HandleCommand(p)));

        private static string ProjectRoot()
        {
            string dp = Application.dataPath.Replace('\\', '/');
            return dp.Substring(0, dp.Length - "Assets".Length);
        }

        private static string WriteProjectFile(string rel, byte[] bytes)
        {
            string abs = Path.Combine(ProjectRoot(), rel).Replace('\\', '/');
            Directory.CreateDirectory(Path.GetDirectoryName(abs));
            File.WriteAllBytes(abs, bytes);
            return rel;
        }

        [Test]
        public void Generate_WithKey_ReturnsPendingJobId_AndStatusReportsState()
        {
            _store.Set("tripo", "handlerkey123");

            JObject gen = Call(new JObject { ["action"] = "generate", ["provider"] = "tripo", ["mode"] = "text", ["prompt"] = "a tree" });
            Assert.AreEqual("pending", (string)gen["_mcp_status"]);
            string jobId = (string)gen["data"]["job_id"];
            Assert.IsFalse(string.IsNullOrEmpty(jobId));

            JObject st = Call(new JObject { ["action"] = "status", ["job_id"] = jobId });
            Assert.AreEqual("pending", (string)st["_mcp_status"]);
            Assert.IsNotNull(st["data"]["state"]);
        }

        [Test]
        public void Generate_NoKey_ReturnsError()
        {
            JObject resp = Call(new JObject { ["action"] = "generate", ["provider"] = "tripo", ["mode"] = "text", ["prompt"] = "a tree" });
            Assert.AreEqual(false, (bool)resp["success"]);
            StringAssert.Contains("No API key", (string)resp["error"]);
        }

        [Test]
        public void Generate_UnimplementedProvider_ReturnsError()
        {
            _store.Set("hunyuan", "k");
            JObject resp = Call(new JObject { ["action"] = "generate", ["provider"] = "hunyuan", ["mode"] = "text", ["prompt"] = "a tree" });
            Assert.AreEqual(false, (bool)resp["success"]);
        }

        [Test]
        public void Generate_ImageMode_MissingFile_ReturnsError()
        {
            // Use a provider that supports local images (Meshy) so we exercise the file-existence
            // check; Tripo short-circuits on any local path (covered separately).
            _store.Set("meshy", "k");
            JObject resp = Call(new JObject { ["action"] = "generate", ["provider"] = "meshy", ["mode"] = "image", ["imagePath"] = "Assets/does_not_exist_zzz.png" });
            Assert.AreEqual(false, (bool)resp["success"]);
            StringAssert.Contains("not found", ((string)resp["error"]).ToLowerInvariant());
        }

        [Test]
        public void Generate_ImageMode_PathOutsideAssets_ReturnsError()
        {
            _store.Set("meshy", "k");
            string tmp = Path.Combine(Path.GetTempPath(), "mcp_imgin_" + Guid.NewGuid().ToString("N") + ".png");
            File.WriteAllBytes(tmp, new byte[] { 137, 80, 78, 71 });
            try
            {
                JObject resp = Call(new JObject { ["action"] = "generate", ["provider"] = "meshy", ["mode"] = "image", ["imagePath"] = tmp });
                Assert.AreEqual(false, (bool)resp["success"]);
                StringAssert.Contains("Assets", (string)resp["error"]);
            }
            finally { try { File.Delete(tmp); } catch { } }
        }

        [Test]
        public void Generate_ImageMode_ProjectLocalPath_Accepted_ReturnsPending()
        {
            _store.Set("meshy", "k");
            string rel = WriteProjectFile("Assets/Generated/__assetgen_model_handler/ref.png", new byte[] { 137, 80, 78, 71 });

            JObject gen = Call(new JObject { ["action"] = "generate", ["provider"] = "meshy", ["mode"] = "image", ["imagePath"] = rel });

            Assert.AreEqual("pending", (string)gen["_mcp_status"]);
        }

        [Test]
        public void Generate_ImageMode_Tripo_LocalPath_ReturnsErrorSynchronously()
        {
            _store.Set("tripo", "k");
            string tmp = Path.Combine(Path.GetTempPath(), "mcp_tripoimg_" + Guid.NewGuid().ToString("N") + ".png");
            File.WriteAllBytes(tmp, new byte[] { 137, 80, 78, 71 });
            try
            {
                JObject resp = Call(new JObject { ["action"] = "generate", ["provider"] = "tripo", ["mode"] = "image", ["imagePath"] = tmp });
                Assert.AreEqual(false, (bool)resp["success"]);                 // synchronous error, not a fake 'pending'
                StringAssert.Contains("Tripo", (string)resp["error"]);
            }
            finally { try { File.Delete(tmp); } catch { } }
        }

        [Test]
        public void Generate_TextMode_RequiresPrompt()
        {
            _store.Set("tripo", "k");
            JObject resp = Call(new JObject { ["action"] = "generate", ["provider"] = "tripo", ["mode"] = "text" });
            Assert.AreEqual(false, (bool)resp["success"]);
            StringAssert.Contains("prompt", ((string)resp["error"]).ToLowerInvariant());
        }

        [TestCase(null)]
        [TestCase("tripo")]
        public void Rodin_TrialConfirmationCannotStartAnotherProvider(string provider)
        {
            _store.Set("tripo", "handlerkey123");
            var request = new JObject { ["action"] = "generate", ["authMode"] = "public_trial", ["prompt"] = "a tree" };
            if (provider != null) request["provider"] = provider;
            var response = Call(request);
            Assert.IsNull(response["data"]?["job_id"], response.ToString());
            StringAssert.Contains("auth_mode", (string)response["error"]);
        }

        [Test]
        public void Rodin_PreflightAndUnsupportedSize_AreLocalOnly()
        {
            // This case exercises an unreadable saved credential on disk.
            _store = new EncryptedFileKeyStore(_dir);
            SecureKeyStore.OverrideForTests(_store);
            var providers = Call(new JObject { ["action"] = "list_providers" });
            const string mode = "data.providers[?(@.id=='rodin')].auth_mode";
            Assert.AreEqual("public_trial", (string)providers.SelectToken(mode));
            _store.Set("rodin", "private-value");
            providers = Call(new JObject { ["action"] = "list_providers" });
            Assert.AreEqual("personal", (string)providers.SelectToken(mode));
            StringAssert.DoesNotContain("private-value", providers.ToString());
            File.WriteAllText(Path.Combine(_dir, "key_rodin.bin"), "corrupt");
            providers = Call(new JObject { ["action"] = "list_providers" });
            Assert.AreEqual("unavailable", (string)providers.SelectToken(mode));
            var error = Call(new JObject { ["action"] = "generate", ["provider"] = "rodin",
                ["prompt"] = "stool", ["targetSize"] = 1.1 });
            StringAssert.Contains("target_size", (string)error["error"]);
            Assert.IsEmpty(((FakeHttpTransport)AssetGenJobManager.TransportOverrideForTests).RecordedRequests);
        }

        [TestCase(false, "Enable Rodin")]
        [TestCase(true, "glTFast")]
        public void Rodin_RequiresOptInAndImporterBeforeSubmission(bool enabled, string message)
        {
            // The test project has no optional glTFast dependency.
            string key = EditorPrefKeys.AssetGenProviderEnabledPrefix + "rodin";
            bool existed = EditorPrefs.HasKey(key);
            bool previous = AssetGenPrefs.IsProviderEnabled("rodin");
            try
            {
                AssetGenPrefs.SetProviderEnabled("rodin", enabled);
                // No personal key required to reach the opt-in and importer checks.
                JObject resp = Call(new JObject { ["action"] = "generate", ["provider"] = "rodin", ["prompt"] = "stool" });
                Assert.IsFalse((bool)resp["success"]);
                StringAssert.Contains(message, (string)resp["error"]);
            }
            finally
            {
                if (existed) AssetGenPrefs.SetProviderEnabled("rodin", previous);
                else EditorPrefs.DeleteKey(key);
            }
        }

        [Test]
        public void Rodin_AdvertisesTextOnly_AndRejectsImageBeforeStarting()
        {
            _store.Set("rodin", "fake-key");
            JObject models = Call(new JObject { ["action"] = "list_models", ["provider"] = "rodin" });
            var model = models["data"]["models"][0];
            Assert.AreEqual("Gen-2.5-Low", (string)model["id"]);
            CollectionAssert.AreEqual(new[] { "text" }, model["capabilities"].ToObject<string[]>());
            JObject resp = Call(new JObject { ["action"] = "generate", ["provider"] = "rodin",
                ["mode"] = "image", ["imagePath"] = "Assets/ref.png" });
            Assert.IsFalse((bool)resp["success"]);
            StringAssert.Contains("Rodin", (string)resp["error"]);
        }

        [Test]
        public void ListProviders_IncludesTripoModel()
        {
            JObject resp = Call(new JObject { ["action"] = "list_providers" });
            Assert.AreEqual(true, (bool)resp["success"]);
            string s = resp.ToString();
            StringAssert.Contains("tripo", s);
            StringAssert.Contains("model", s);
        }

        [Test]
        public void UnknownAction_ReturnsError()
        {
            JObject resp = Call(new JObject { ["action"] = "frobnicate" });
            Assert.AreEqual(false, (bool)resp["success"]);
        }
    }
}
