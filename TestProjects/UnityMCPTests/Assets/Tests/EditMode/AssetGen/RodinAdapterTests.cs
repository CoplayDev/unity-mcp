using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using MCPForUnity.Editor.Services.AssetGen.Http;
using MCPForUnity.Editor.Services.AssetGen.Providers;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace MCPForUnityTests.Editor.AssetGen
{
    public class RodinAdapterTests
    {
        private const string Key = "fake-secret";
        private const string Submitted = "{'uuid':'task','jobs':{'subscription_key':'sub','uuids':['mesh','pack']}}";
        private const string Complete = "{'jobs':[{'uuid':'mesh','status':'Done'},{'uuid':'pack','status':'Done'}]}";
        private readonly List<int> _waits = new List<int>();
        private FakeHttpTransport _http;
        private RodinAdapter _adapter;
        private ModelGenRequest _req;

        [SetUp]
        public void SetUp()
        {
            _waits.Clear();
            _http = new FakeHttpTransport();
            _adapter = new RodinAdapter
            {
                Delay = (time, ct) => { _waits.Add((int)time.TotalSeconds); return Task.CompletedTask; }
            };
            _req = new ModelGenRequest { Provider = "rodin", Mode = "text", Prompt = "oak stool" };
            _http.ByUrlSubstring["/rodin"] = Json(Submitted);
        }

        private static HttpResult Json(string text) => new HttpResult { Status = 201, Text = text };
        private string Submit() => _adapter.SubmitAsync(_req, Key, _http, default).GetAwaiter().GetResult();
        private ProviderPollResult Poll() => _adapter.PollAsync("task", Key, _http, default).GetAwaiter().GetResult();

        [Test]
        public void SubmitAndPoll_UsesDistinctIds_WaitsForEveryJob_AndSelectsGlb()
        {
            Assert.AreEqual("task", Submit());
            var calls = _http.RecordedRequests;
            var submit = calls[0];
            StringAssert.StartsWith("multipart/form-data; boundary=", submit.ContentType);
            string body = Encoding.UTF8.GetString(submit.Body);
            StringAssert.Contains("name=\"prompt\"\r\n\r\noak stool", body);
            StringAssert.Contains("name=\"tier\"\r\n\r\nGen-2.5-Low", body);
            StringAssert.Contains("name=\"geometry_file_format\"\r\n\r\nglb", body);
            StringAssert.Contains("name=\"material\"\r\n\r\nPBR", body);
            StringAssert.DoesNotContain(Key, body);
            _http.ByUrlSubstring["/status"] = Json("{'jobs':[{'uuid':'mesh','status':'Done'},{'uuid':'pack','status':'Generating'}]}");
            Assert.AreEqual(ProviderPollState.Running, Poll().State);
            Assert.AreEqual(2, calls.Count);
            Assert.AreEqual("sub", (string)JObject.Parse(Encoding.UTF8.GetString(calls[1].Body))["subscription_key"]);
            _http.ByUrlSubstring["/status"] = Json(Complete);
            _http.ByUrlSubstring["/download"] = Json("{'list':[{'name':'preview.png','url':'https://example.org/a'}," +
                "{'name':'stool.GLB','url':'https://example.org/b?sig=test'}]}");
            var result = Poll();
            Assert.AreEqual(ProviderPollState.Succeeded, result.State);
            Assert.AreEqual("https://example.org/b?sig=test", result.DownloadUrl);
            Assert.AreEqual("glb", result.ResultExt);
            Assert.AreEqual("task", (string)JObject.Parse(Encoding.UTF8.GetString(calls[3].Body))["task_uuid"]);
            CollectionAssert.AreEqual(new[] { 5, 10 }, _waits);
            foreach (var call in calls)
            {
                Assert.AreEqual("POST", call.Method);
                StringAssert.StartsWith("https://api.hyper3d.com/api/v2/", call.Url);
                StringAssert.StartsWith("Bearer ", call.Headers["Authorization"]);
            }
        }

        [TestCase("{'jobs':[{'uuid':'mesh','status':'Generating'},{'uuid':'pack','status':'Waiting'},{'status':'Failed'}]}")]
        [TestCase("{'jobs':[{'status':'Unknown'}]}")]
        [TestCase("{'jobs':[{}]}")]
        public void InvalidOrFailedJobs_NeverDownload(string status)
        {
            Submit();
            _http.ByUrlSubstring["/status"] = Json(status);
            Assert.AreEqual(ProviderPollState.Failed, Poll().State);
            Assert.AreEqual(2, _http.RecordedRequests.Count);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void EmptyDownloadListWithoutJobIds_RechecksOnlyTheAcceptedTask(bool ready)
        {
            _http.ByUrlSubstring["/rodin"] = Json("{'uuid':'task','jobs':{'subscription_key':'sub'}}");
            Submit();
            _http.ByUrlSubstring["/status"] = Json("{'jobs':[{'uuid':'mesh','status':'Done'}]}");
            _http.ByUrlSubstring["/download"] = Json("{'list':[]}");
            Assert.AreEqual(ProviderPollState.Running, Poll().State);
            Assert.AreEqual(ProviderPollState.Running, Poll().State);
            if (ready)
            {
                _http.ByUrlSubstring["/status"] = Json(Complete);
                _http.ByUrlSubstring["/download"] = Json("{'list':[{'name':'a.glb','url':'https://example.org/a'}]}");
            }
            Assert.AreEqual(ready ? ProviderPollState.Succeeded : ProviderPollState.Failed, Poll().State);
            Assert.AreEqual(1, _http.RecordedRequests.FindAll(r => r.Url.EndsWith("/rodin")).Count);
        }

        [TestCase("file:///tmp/a.glb", "a.glb")]
        [TestCase("https://example.org/a", "a.zip")]
        [TestCase("http://example.org/a", "a.glb")]
        public void UnsafeOrMissingGlb_Fails(string url, string name)
        {
            Submit();
            _http.ByUrlSubstring["/status"] = Json(Complete);
            _http.ByUrlSubstring["/download"] = Json("{'list':[{'url':'" + url + "','name':'" + name + "'}]}");
            Assert.AreEqual(ProviderPollState.Failed, Poll().State);
        }

        [TestCase(201, "{'error':'fake-secret','uuid':'task','jobs':{'subscription_key':'sub','uuids':['mesh','pack']}}")]
        [TestCase(201, "{'uuid':'task'}")]
        [TestCase(201, "fake-secret")]
        [TestCase(429, "fake-secret")]
        [TestCase(401, "fake-secret")]
        [TestCase(503, "fake-secret")]
        public void RejectedSubmit_NeverRetriesOrEchoesBody(int status, string text)
        {
            _http.Handler = _ => new HttpResult { Status = status, Text = text };
            var error = Assert.Throws<InvalidOperationException>(() => Submit());
            StringAssert.DoesNotContain(Key, error.Message);
            Assert.AreEqual(1, _http.RecordedRequests.Count);
        }

        [Test]
        public void ThrottledStatus_WaitsAndRetriesOnlyStatus()
        {
            _req.Texture = false;
            Submit();
            StringAssert.Contains("name=\"material\"\r\n\r\nNone", Encoding.UTF8.GetString(_http.RecordedRequests[0].Body));
            _http.Handler = _ => _http.RecordedRequests.Count == 2
                ? new HttpResult { Status = 429, RetryAfterSeconds = 42 }
                : Json("{'jobs':[{'uuid':'mesh','status':'Generating'},{'uuid':'pack','status':'Waiting'}]}");
            Assert.AreEqual(ProviderPollState.Running, Poll().State);
            CollectionAssert.AreEqual(new[] { 5, 42 }, _waits);
            StringAssert.EndsWith("/status", _http.RecordedRequests[2].Url);
        }

        [Test]
        public void TransportException_DoesNotEchoCredential()
        {
            _http.Handler = _ => throw new Exception(Key);
            var error = Assert.Throws<InvalidOperationException>(() => Submit());
            StringAssert.DoesNotContain(Key, error.Message);
            Assert.AreEqual(1, _http.RecordedRequests.Count);
        }

        [TestCase("{'jobs':[]}")]
        [TestCase("{'jobs':[{'uuid':'mesh','status':'Done'}]}")]
        [TestCase("{'jobs':[{'uuid':'mesh','status':'Done'},{'uuid':'mesh','status':'Done'}]}")]
        public void MissingPack_BoundedRecheckWithoutDownload(string status)
        {
            Submit();
            _http.ByUrlSubstring["/status"] = Json(status);
            Assert.AreEqual(ProviderPollState.Running, Poll().State);
            Assert.AreEqual(ProviderPollState.Running, Poll().State);
            Assert.AreEqual(ProviderPollState.Failed, Poll().State);
            Assert.IsTrue(_http.RecordedRequests.GetRange(1, 3).TrueForAll(r => r.Url.EndsWith("/status")));
        }

        [TestCase("INVALID_REQUEST", "prompt")]
        [TestCase("API_INSUFFICIENT_FUNDS", "credits")]
        [TestCase("IMAGE_CONTENT_VIOLATION", "content")]
        public void BusinessError_IsActionableAndRedacted(string code, string hint)
        {
            _http.Handler = _ => Json("{'error':'" + code + "','message':'fake-secret'}");
            var error = Assert.Throws<InvalidOperationException>(() => Submit());
            StringAssert.Contains(hint, error.Message);
            StringAssert.DoesNotContain(Key, error.Message);
            Assert.AreEqual(1, _http.RecordedRequests.Count);
        }

        [Test]
        public void TransientFailures_RetryOnlyReads()
        {
            _http.Handler = r =>
            {
                switch (_http.RecordedRequests.Count)
                {
                    case 1: return Json(Submitted);
                    case 2: throw new Exception(Key);
                    case 3: return Json(Complete);
                    case 4: case 6: return new HttpResult { Status = 502 };
                    case 5: return Json("{'list':[{'name':'mesh.glb','url':'https://example.org/model'}]}");
                    default: return new HttpResult { Status = 200, IsSuccess = true };
                }
            };
            Submit();
            var result = Poll();
            Assert.IsTrue(_adapter.Download(result.DownloadUrl, _http, default).Result.Ok);
            CollectionAssert.AreEqual(new[] { "rodin", "status", "status", "download", "download", "model", "model" },
                _http.RecordedRequests.ConvertAll(r => r.Url.Substring(r.Url.LastIndexOf('/') + 1)));
            Assert.IsTrue(_http.RecordedRequests.GetRange(5, 2).TrueForAll(r => r.Binary && r.Headers.Count == 0));
        }

        [Test]
        public void CancellationDuringBackoff_DoesNotSendAgain()
        {
            Submit();
            using var cts = new System.Threading.CancellationTokenSource();
            _http.Handler = r => new HttpResult { Status = 429 };
            _adapter.Delay = (delay, token) => { if (delay.TotalSeconds == 30) cts.Cancel(); return Task.CompletedTask; };
            var poll = _adapter.PollAsync("task", Key, _http, cts.Token);
            Assert.IsTrue(poll.IsCanceled);
            Assert.AreEqual(2, _http.RecordedRequests.Count);
        }

        [Test]
        public void Prompt_ChecksUtf16Length()
        {
            _req.Prompt = new string('x', 1023) + "🌳";
            Assert.Throws<ArgumentException>(() => Submit());
            Assert.IsEmpty(_http.RecordedRequests);
            _req.Prompt = new string('x', 1024);
            Submit();
        }

        [Test]
        public void UnsupportedInputs_DoNotSubmit()
        {
            _req.Provider = null;
            Assert.Throws<ArgumentException>(() => Submit());
            _req.Provider = "rodin";
            _req.ImagePath = "Assets/ref.png";
            Assert.Throws<ArgumentException>(() => Submit());
            _req.ImagePath = null;
            _req.Format = "fbx";
            Assert.Throws<ArgumentException>(() => Submit());
            _req.Format = "glb";
            _req.Tier = "Gen-2.5-High";
            Assert.Throws<ArgumentException>(() => Submit());
            Assert.IsEmpty(_http.RecordedRequests);
        }
    }
}
