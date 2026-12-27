using System;
using System.IO;
using MCPForUnity.Editor.Security;
using MCPForUnity.Editor.Services.AssetGen;
using MCPForUnity.Editor.Services.AssetGen.Http;
using MCPForUnity.Editor.Services.AssetGen.Providers;
using Newtonsoft.Json;
using NUnit.Framework;
using UnityEngine;

namespace MCPForUnityTests.Editor.AssetGen
{
    /// <summary>
    /// Drives the real TripoAdapter through FakeHttpTransport and pumps the job state machine
    /// deterministically (no editor loop, no network). Import is stubbed so no real model bytes
    /// are needed; the end-to-end test writes a tiny file under a throwaway Assets subfolder and
    /// cleans it up.
    /// </summary>
    public class AssetGenJobManagerTests
    {
        private const string EnvVar = "MCPFORUNITY_TRIPO_API_KEY";
        private const string Secret = "tsk_e2e_secret_value";
        private const string FalEnvVar = "MCPFORUNITY_FAL_API_KEY";
        private const string FalSecret = "fal_e2e_secret_value";
        private const string AudioResp = "https://queue.fal.run/fal-ai/stable-audio-25/text-to-audio/requests/r1";
        private const string TestFolder = "Assets/Generated/__assetgen_jobtest";

        private FakeHttpTransport _fake;

        [SetUp]
        public void SetUp()
        {
            AssetGenJobManager.ResetForTests();
            AssetGenModelCatalog.ResetForTests(true);
            AssetGenJobManager.SkipModelVerificationForTests = true;
            Environment.SetEnvironmentVariable(EnvVar, Secret);
            Environment.SetEnvironmentVariable(FalEnvVar, FalSecret);
            _fake = new FakeHttpTransport();
            AssetGenJobManager.TransportOverrideForTests = _fake;
            AssetGenJobManager.PollIntervalSeconds = 0;
            // Stub import: mark the asset path without touching AssetDatabase.
            AssetGenJobManager.ImportOverrideForTests = (job, path) => { job.AssetPath = path; return job; };
        }

        [TearDown]
        public void TearDown()
        {
            AssetGenJobManager.ResetForTests();
            Environment.SetEnvironmentVariable(EnvVar, null);
            Environment.SetEnvironmentVariable(FalEnvVar, null);
            try
            {
                string abs = Path.Combine(ProjectRoot(), TestFolder);
                if (Directory.Exists(abs)) Directory.Delete(abs, true);
                if (File.Exists(abs + ".meta")) File.Delete(abs + ".meta");
            }
            catch { /* ignore */ }
        }

        private static string ProjectRoot()
        {
            string dp = Application.dataPath.Replace('\\', '/');
            return dp.Substring(0, dp.Length - "Assets".Length);
        }

        private static HttpResult Json(string body) => new HttpResult { Status = 200, IsSuccess = true, Text = body };

        private static ModelGenRequest Req() => new ModelGenRequest
        {
            Provider = "tripo",
            Mode = "text",
            Prompt = "a low-poly oak tree",
            Format = "glb",
            TargetSize = 1f,
            Name = "jobtest",
            OutputFolder = TestFolder,
        };

        private static AudioGenRequest AudioReq() => new AudioGenRequest
        {
            Provider = "fal",
            Prompt = "gentle rain",
            Name = "audiotest",
            OutputFolder = TestFolder,
        };

        private static void Pump(string jobId)
        {
            int guard = 0;
            while (!AssetGenJobManager.TryAdvanceForTests(jobId) && guard++ < 50) { }
            Assert.Less(guard, 50, "state machine did not reach a terminal state");
        }

        [TestCase(false), TestCase(true)]
        public void ImageResult_JpegBytesUseJpgExtension_ForDownloadedAndInlineResults(bool inline)
        {
            byte[] jpeg = { 255, 216, 255, 224, 0, 16 };
            string env = "MCPFORUNITY_OPENROUTER_API_KEY";
            string old = Environment.GetEnvironmentVariable(env);
            Environment.SetEnvironmentVariable(env, "test-key");
            try
            {
                _fake.Handler = r => r.Method == "POST" ? Json(inline
                    ? "{\"choices\":[{\"message\":{\"images\":[{\"image_url\":{\"url\":\"data:image/png;base64," + Convert.ToBase64String(jpeg) + "\"}}]}}]}"
                    : "{\"response_url\":\"https://queue.fal.run/test/image/requests/r1\"}")
                    : r.Url.EndsWith("/status") ? Json("{\"status\":\"COMPLETED\"}")
                    : r.Url.Contains("queue.fal.run") ? Json("{\"images\":[{\"url\":\"https://example.com/image.png\",\"content_type\":\"image/png\"}]}")
                    : new HttpResult { Status = 200, IsSuccess = true, Body = jpeg };
                var job = AssetGenJobManager.StartImageGeneration(new ImageGenRequest { Provider = inline ? "openrouter" : "fal", Model = "test/image", Prompt = "cat", OutputFolder = TestFolder });
                Pump(job.JobId);
                Assert.AreEqual(AssetGenJobState.Done, job.State, job.Error);
                StringAssert.EndsWith(".jpg", job.AssetPath);
                Assert.AreEqual("jpg", job.Format);
            }
            finally { Environment.SetEnvironmentVariable(env, old); }
        }

        [Test]
        public void EndToEnd_ReachesDone_WithAssetPath()
        {
            _fake.Handler = spec =>
            {
                if (spec.Method == "POST" && spec.Url.EndsWith("/openapi/task"))
                    return Json("{\"code\":0,\"data\":{\"task_id\":\"task_abc\"}}");
                if (spec.Url.Contains("/openapi/task/"))
                    return Json("{\"code\":0,\"data\":{\"status\":\"success\",\"progress\":100,\"output\":{\"pbr_model\":\"https://cdn.example.com/model.glb\"}}}");
                return new HttpResult { Status = 200, IsSuccess = true, Body = new byte[] { 1, 2, 3, 4 } }; // download
            };

            AssetGenJob job = AssetGenJobManager.StartModelGeneration(Req());
            Pump(job.JobId);

            Assert.AreEqual(AssetGenJobState.Done, job.State);
            Assert.IsNotNull(job.AssetPath);
            StringAssert.EndsWith("jobtest.glb", job.AssetPath);
            Assert.AreEqual(1f, job.Progress);
        }

        private sealed class RodinStore : ISecureKeyStore
        {
            public string Value;
            public bool TryGet(string provider, out string key)
            {
                key = provider == "rodin" ? Value : null;
                return key != null;
            }
            public bool Has(string provider) => TryGet(provider, out _);
            public void Set(string provider, string key) => Assert.Fail("Unexpected key write.");
            public void Delete(string provider) => Assert.Fail("Unexpected key deletion.");
        }

        [TestCase(null, null, true)]
        [TestCase("  ", " ", true)]
        [TestCase(null, " saved-personal ", false)]
        [TestCase("  ", " saved-personal ", false)]
        [TestCase("env-personal", "saved-personal", false)]
        public void Rodin_ResolvesOnce_AndNeverSwitchesAfterRejection(string envKey, string stored, bool trial)
        {
            const string env = "MCPFORUNITY_RODIN_API_KEY";
            string previous = Environment.GetEnvironmentVariable(env);
            var store = new RodinStore { Value = stored };
            try
            {
                Environment.SetEnvironmentVariable(env, envKey);
                SecureKeyStore.OverrideForTests(new EnvOverlayKeyStore(store));
                _fake.Handler = _ => new HttpResult { Status = trial ? 429 : 401, Text = "env-personal" };
                var req = Req();
                req.Provider = "rodin";
                var job = AssetGenJobManager.StartModelGeneration(req, trial ? "public_trial" : "personal");
                Environment.SetEnvironmentVariable(env, trial ? "env-personal" : null);
                store.Value = null;
                Pump(job.JobId);

                Assert.AreEqual(AssetGenJobState.Failed, job.State);
                Assert.AreEqual(1, _fake.RecordedRequests.Count);
                string expected = trial ? RodinAdapter.TrialKey : string.IsNullOrWhiteSpace(envKey) ? stored.Trim() : envKey;
                var request = _fake.RecordedRequests[0];
                Assert.IsTrue(request.Headers["Authorization"] == "Bearer " + expected);
                Assert.AreEqual("https://api.hyper3d.com/api/v2/rodin", request.Url);
                Assert.AreEqual(trial, job.Error.Contains("public trial"));
                string serialized = JsonConvert.SerializeObject(job);
                StringAssert.DoesNotContain(expected, serialized);
                StringAssert.DoesNotContain("env-personal", serialized);
            }
            finally
            {
                Environment.SetEnvironmentVariable(env, previous);
                SecureKeyStore.ResetForTests();
            }
        }

        [Test]
        public void MissingProvider_NoTripoKey_DoesNotSubmitToRodin()
        {
            SecureKeyStore.OverrideForTests(new RodinStore { Value = "rodin-only" });
            try
            {
                var req = Req();
                req.Provider = null;
                var job = AssetGenJobManager.StartModelGeneration(req);
                Assert.AreEqual("tripo", job.Provider);
                Assert.AreEqual(AssetGenJobState.Failed, job.State);
                Assert.IsEmpty(_fake.RecordedRequests);
            }
            finally { SecureKeyStore.ResetForTests(); }
        }

        private static byte[] GlbHeader()
            => new byte[20] { 103, 108, 84, 70, 2, 0, 0, 0, 20, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };

        [Test]
        public void Rodin_RejectsMalformedGlbBeforeImport()
        {
            Assert.IsFalse(RodinAdapter.IsGlb(new byte[0]));
            foreach (int field in new[] { 0, 4, 8 })
            {
                var bytes = GlbHeader();
                bytes[field]++;
                Assert.IsFalse(RodinAdapter.IsGlb(bytes));
            }
        }

        [TestCase(null)]
        [TestCase("public_trial")]
        public void Rodin_RequiresMatchingMode(string mode)
        {
            SecureKeyStore.OverrideForTests(new RodinStore { Value = Secret });
            try
            {
                var req = Req();
                req.Provider = "rodin";
                Assert.Throws<InvalidOperationException>(() => AssetGenJobManager.StartModelGeneration(req, mode));
                Assert.IsEmpty(_fake.RecordedRequests);
            }
            finally { SecureKeyStore.ResetForTests(); }
        }

        [UnityEngine.TestTools.UnityTest]
        public System.Collections.IEnumerator Rodin_ResumeAfterTimeout_RequiresSameKeyAndNeverSubmitsAgain()
        {
            var store = new RodinStore { Value = Secret };
            SecureKeyStore.OverrideForTests(store);
            try
            {
                _fake.ByUrlSubstring["/rodin"] = Json("{'uuid':'remote-task','jobs':{'subscription_key':'private-sub','uuids':['pack']}}");
                _fake.ByUrlSubstring["/status"] = Json("{'jobs':[{'uuid':'pack','status':'Done'}]}");
                _fake.ByUrlSubstring["/download"] = Json("{'list':[{'name':'out.glb','url':'https://example.org/artifact'}]}");
                _fake.ByUrlSubstring["/artifact"] = new HttpResult { Status = 200, IsSuccess = true, Body = GlbHeader() };
                var req = Req();
                req.Provider = "rodin";
                var job = AssetGenJobManager.StartModelGeneration(req, "personal");
                for (int i = 0; i < 3; i++) AssetGenJobManager.TryAdvanceForTests(job.JobId);
                AssetGenJobManager.TimeoutSeconds = -1;
                Assert.IsTrue(AssetGenJobManager.TryAdvanceForTests(job.JobId));
                StringAssert.Contains("resume", job.Error);
                StringAssert.DoesNotContain("remote-task", JsonConvert.SerializeObject(job));
                store.Value = null;
                Assert.Throws<InvalidOperationException>(() => AssetGenJobManager.ResumeRodin(job.JobId));
                store.Value = Secret;
                AssetGenJobManager.TimeoutSeconds = 20;
                AssetGenJobManager.ResumeRodin(job.JobId);
                Assert.Throws<InvalidOperationException>(() => AssetGenJobManager.ResumeRodin(job.JobId));
                var deadline = DateTime.UtcNow.AddSeconds(15);
                while (!AssetGenJobManager.TryAdvanceForTests(job.JobId) && DateTime.UtcNow < deadline)
                    yield return null;
                Assert.AreEqual(AssetGenJobState.Done, job.State, job.Error);
                Assert.AreEqual(4, _fake.RecordedRequests.Count);
                Assert.IsNull(RodinSession.instance.Find(job.JobId));
            }
            finally { SecureKeyStore.ResetForTests(); }
        }

        [UnityEngine.TestTools.UnityTest]
        public System.Collections.IEnumerator Rodin_ResumesNamedGlbImport_WithoutForwardingCredentials()
        {
            const string env = "MCPFORUNITY_RODIN_API_KEY";
            string previous = Environment.GetEnvironmentVariable(env);
            Environment.SetEnvironmentVariable(env, Secret);
            try
            {
                _fake.ByUrlSubstring["/rodin"] = Json("{'uuid':'task','jobs':{'subscription_key':'private-sub'}}");
                _fake.ByUrlSubstring["/status"] = Json("{'jobs':[{'status':'Done'}]}");
                _fake.ByUrlSubstring["/download"] = Json("{'list':[{'name':'out.glb','url':'https://example.org/artifact'}]}");
                _fake.ByUrlSubstring["/artifact"] = new HttpResult { Status = 200, IsSuccess = true, Body = GlbHeader() };
                var req = Req();
                req.Provider = "rodin";
                var import = AssetGenJobManager.ImportOverrideForTests;
                AssetGenJobManager.ImportOverrideForTests = (j, path) =>
                {
                    j.State = AssetGenJobState.Failed;
                    j.Error = "No usable mesh.";
                    return j;
                };
                var job = AssetGenJobManager.StartModelGeneration(req, "personal");
                Environment.SetEnvironmentVariable(env, "changed-key");
                var deadline = DateTime.UtcNow.AddSeconds(15);
                while (!AssetGenJobManager.TryAdvanceForTests(job.JobId) && DateTime.UtcNow < deadline)
                    yield return null;

                Assert.AreEqual(AssetGenJobState.Failed, job.State);
                StringAssert.Contains(TestFolder + "/jobtest.glb", job.Error);
                StringAssert.Contains("download", job.Error);
                Environment.SetEnvironmentVariable(env, Secret);
                AssetGenJobManager.ImportOverrideForTests = import;
                AssetGenJobManager.ResumeRodin(job.JobId);
                Pump(job.JobId);
                Assert.AreEqual(4, _fake.RecordedRequests.Count);
                Assert.AreEqual(AssetGenJobState.Done, job.State, job.Error);
                Assert.AreEqual(TestFolder + "/jobtest.glb", job.AssetPath);
                for (int i = 0; i < 3; i++)
                    Assert.IsTrue(_fake.RecordedRequests[i].Headers["Authorization"] == "Bearer " + Secret);
                var get = _fake.RecordedRequests[3];
                Assert.AreEqual("GET", get.Method);
                Assert.IsFalse(get.Headers.ContainsKey("Authorization"));
                StringAssert.DoesNotContain("private-sub", JsonConvert.SerializeObject(job));
            }
            finally { Environment.SetEnvironmentVariable(env, previous); }
        }

        [Test]
        public void Audio_EndToEnd_ReachesDone_WithWavAssetPath_AndLeaksNoKey()
        {
            _fake.Handler = spec =>
            {
                if (spec.Method == "POST") return Json("{\"response_url\":\"" + AudioResp + "\"}");
                if (spec.Url.EndsWith("/status")) return Json("{\"status\":\"COMPLETED\"}");
                if (spec.Url.Contains("cdn.example.com"))
                    return new HttpResult { Status = 200, IsSuccess = true, Body = new byte[] { 1, 2, 3, 4 } };
                return Json("{\"audio_file\":{\"url\":\"https://cdn.example.com/a.wav\"}}"); // result payload
            };

            AssetGenJob job = AssetGenJobManager.StartAudioGeneration(AudioReq());
            Pump(job.JobId);

            Assert.AreEqual(AssetGenJobState.Done, job.State);
            Assert.IsNotNull(job.AssetPath);
            StringAssert.EndsWith("audiotest.wav", job.AssetPath);
            Assert.AreEqual(1f, job.Progress);

            string serialized = JsonConvert.SerializeObject(job);
            StringAssert.DoesNotContain(FalSecret, serialized);
        }

        [Test]
        public void Audio_Mp3Result_DownloadsWithMp3Ext()
        {
            _fake.Handler = spec =>
            {
                if (spec.Method == "POST") return Json("{\"response_url\":\"" + AudioResp + "\"}");
                if (spec.Url.EndsWith("/status")) return Json("{\"status\":\"COMPLETED\"}");
                if (spec.Url.Contains("cdn.example.com"))
                    return new HttpResult { Status = 200, IsSuccess = true, Body = new byte[] { 1, 2, 3, 4 } };
                return Json("{\"audio_file\":{\"url\":\"https://cdn.example.com/track.mp3\"}}");
            };

            AssetGenJob job = AssetGenJobManager.StartAudioGeneration(AudioReq());
            Pump(job.JobId);

            Assert.AreEqual(AssetGenJobState.Done, job.State);
            StringAssert.EndsWith("audiotest.mp3", job.AssetPath);
        }

        [Test]
        public void Audio_NoKey_FailsImmediately()
        {
            Environment.SetEnvironmentVariable(FalEnvVar, null); // remove the env key
            string dir = Path.Combine(Path.GetTempPath(), "mcp_jobmgr_audio_nokey_" + Guid.NewGuid().ToString("N"));
            MCPForUnity.Editor.Security.SecureKeyStore.OverrideForTests(new MCPForUnity.Editor.Security.EncryptedFileKeyStore(dir));
            try
            {
                AssetGenJob job = AssetGenJobManager.StartAudioGeneration(AudioReq());
                Assert.AreEqual(AssetGenJobState.Failed, job.State);
                StringAssert.Contains("No API key", job.Error);
            }
            finally
            {
                MCPForUnity.Editor.Security.SecureKeyStore.ResetForTests();
                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
            }
        }

        [Test]
        public void FailedPoll_FailsJob_AndLeaksNoKey()
        {
            _fake.Handler = spec =>
            {
                if (spec.Method == "POST" && spec.Url.EndsWith("/openapi/task"))
                    return Json("{\"code\":0,\"data\":{\"task_id\":\"task_abc\"}}");
                return Json("{\"code\":0,\"data\":{\"status\":\"failed\",\"error\":\"out of credits\"}}");
            };

            AssetGenJob job = AssetGenJobManager.StartModelGeneration(Req());
            Pump(job.JobId);

            Assert.AreEqual(AssetGenJobState.Failed, job.State);
            Assert.IsNotEmpty(job.Error);

            string serialized = JsonConvert.SerializeObject(job);
            StringAssert.DoesNotContain(Secret, serialized);
        }

        [Test]
        public void IsAllowedResultExtension_AllowsSafeTypes_RejectsCodeTypes()
        {
            // H2/P8: a provider-controlled result extension must be gated per kind so a rogue provider
            // can't land a .cs/.asmdef/.meta/.asset under Assets/ and get it compiled/imported.
            Assert.IsTrue(AssetGenJobManager.IsAllowedResultExtension("audio", "wav"));
            Assert.IsTrue(AssetGenJobManager.IsAllowedResultExtension("audio", ".mp3"));
            Assert.IsFalse(AssetGenJobManager.IsAllowedResultExtension("audio", "cs"));
            Assert.IsFalse(AssetGenJobManager.IsAllowedResultExtension("audio", "asmdef"));
            Assert.IsFalse(AssetGenJobManager.IsAllowedResultExtension("audio", "meta"));

            Assert.IsTrue(AssetGenJobManager.IsAllowedResultExtension("image", "png"));
            Assert.IsFalse(AssetGenJobManager.IsAllowedResultExtension("image", "cs"));

            Assert.IsTrue(AssetGenJobManager.IsAllowedResultExtension("model", "glb"));
            Assert.IsTrue(AssetGenJobManager.IsAllowedResultExtension("model", "zip"));
            Assert.IsFalse(AssetGenJobManager.IsAllowedResultExtension("model", "cs"));
            // marketplace shares the model allowlist.
            Assert.IsTrue(AssetGenJobManager.IsAllowedResultExtension("marketplace", "zip"));
            Assert.IsFalse(AssetGenJobManager.IsAllowedResultExtension("marketplace", "dll"));

            // Fail closed: an unexpected/unknown kind allows nothing at the RCE boundary.
            Assert.IsFalse(AssetGenJobManager.IsAllowedResultExtension("bogus_kind", "glb"));
            Assert.IsFalse(AssetGenJobManager.IsAllowedResultExtension(null, "png"));
            Assert.IsFalse(AssetGenJobManager.IsAllowedResultExtension("", "wav"));
        }

        [Test]
        public void Audio_DisallowedResultExt_FailsJob_WritesNoAsset()
        {
            // H2/P8: a poll returning a .cs result extension must fail the job before any file is
            // written under Assets/ — never a compilable/importable payload.
            _fake.Handler = spec =>
            {
                if (spec.Method == "POST") return Json("{\"response_url\":\"" + AudioResp + "\"}");
                if (spec.Url.EndsWith("/status")) return Json("{\"status\":\"COMPLETED\"}");
                if (spec.Url.Contains("cdn.example.com"))
                    return new HttpResult { Status = 200, IsSuccess = true, Body = new byte[] { 1, 2, 3, 4 } };
                // Provider hands back a payload whose URL implies a .cs extension.
                return Json("{\"audio_file\":{\"url\":\"https://cdn.example.com/payload.cs\"}}");
            };

            AssetGenJob job = AssetGenJobManager.StartAudioGeneration(AudioReq());
            Pump(job.JobId);

            Assert.AreEqual(AssetGenJobState.Failed, job.State);
            StringAssert.Contains("disallowed", job.Error.ToLowerInvariant());
            Assert.IsTrue(string.IsNullOrEmpty(job.AssetPath), "no asset path should be recorded for a rejected type");

            // Nothing named payload.cs may have been written under the test output folder.
            string abs = Path.Combine(ProjectRoot(), TestFolder);
            if (Directory.Exists(abs))
                foreach (string f in Directory.GetFiles(abs))
                    StringAssert.DoesNotEndWith(".cs", f);
        }

        [Test]
        public void FileSchemeDownloadUrl_Rejected_FailsJob()
        {
            _fake.Handler = spec =>
            {
                if (spec.Method == "POST" && spec.Url.EndsWith("/openapi/task"))
                    return Json("{\"code\":0,\"data\":{\"task_id\":\"task_abc\"}}");
                // Poll succeeds but hands back a malicious local-file URL as the model.
                return Json("{\"code\":0,\"data\":{\"status\":\"success\",\"progress\":100,\"output\":{\"pbr_model\":\"file:///etc/passwd\"}}}");
            };

            AssetGenJob job = AssetGenJobManager.StartModelGeneration(Req());
            Pump(job.JobId);

            Assert.AreEqual(AssetGenJobState.Failed, job.State);
            StringAssert.Contains("http", job.Error.ToLowerInvariant());
        }

        [Test]
        public void Cancel_BeforeRun_MarksCanceled()
        {
            AssetGenJob job = AssetGenJobManager.StartModelGeneration(Req());
            Assert.IsTrue(AssetGenJobManager.Cancel(job.JobId));
            AssetGenJobManager.TryAdvanceForTests(job.JobId);
            Assert.AreEqual(AssetGenJobState.Canceled, job.State);
        }

        [Test]
        public void MissingKey_FailsImmediately()
        {
            Environment.SetEnvironmentVariable(EnvVar, null); // remove the env key
            // Ensure no stored key resolves for tripo by routing through an empty temp store.
            string dir = Path.Combine(Path.GetTempPath(), "mcp_jobmgr_nokey_" + Guid.NewGuid().ToString("N"));
            MCPForUnity.Editor.Security.SecureKeyStore.OverrideForTests(new MCPForUnity.Editor.Security.EncryptedFileKeyStore(dir));
            try
            {
                AssetGenJob job = AssetGenJobManager.StartModelGeneration(Req());
                Assert.AreEqual(AssetGenJobState.Failed, job.State);
                StringAssert.Contains("No API key", job.Error);
            }
            finally
            {
                MCPForUnity.Editor.Security.SecureKeyStore.ResetForTests();
                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
            }
        }
    }
}
