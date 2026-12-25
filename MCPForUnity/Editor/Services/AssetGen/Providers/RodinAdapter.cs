using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Security;
using MCPForUnity.Editor.Services.AssetGen.Http;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace MCPForUnity.Editor.Services.AssetGen.Providers
{
    /// <summary>One adapter per job. Only the task UUID is returned to the runner.</summary>
    public sealed class RodinAdapter : IModelProviderAdapter
    {
        internal const string DefaultModel = "Gen-2.5-Low";
        // Public evaluation credential documented by DeemosTech/rodin3d-skills. Never persist it.
        internal const string TrialKey = "vibecoding";

        internal static string ResolveKey()
        {
            try
            {
                return SecureKeyStore.Current.TryGet("rodin", out var key) && !string.IsNullOrWhiteSpace(key)
                    ? key.Trim() : TrialKey;
            }
            catch { throw new InvalidOperationException("Unable to read Rodin credentials. Check the editor key store."); }
        }

        internal static string GetAuthMode()
        {
            try { return ResolveKey() == TrialKey ? "public_trial" : "personal"; }
            catch (InvalidOperationException) { return "unavailable"; }
        }

        private const string BaseUrl = "https://api.hyper3d.com/api/v2/";
        internal RodinSession.Ticket Ticket = new();
        internal bool TerminalFailure { get; private set; }
        private int _incomplete;
        internal const string Unknown = "Rodin submission outcome unknown. Do not resubmit automatically.";
        internal const string ResumeHint = "Use resume with the same job_id in this editor session. Do not generate again.";
        private int _delaySeconds = 5;
        internal Func<TimeSpan, CancellationToken, Task> Delay = Task.Delay;

        public string Id => "rodin";

        internal static string Validate(ModelGenRequest req)
        {
            if (req.Provider != "rodin" || req.Mode != "text" || string.IsNullOrWhiteSpace(req.Prompt)
                || !string.IsNullOrEmpty(req.ImagePath) || !string.IsNullOrEmpty(req.ImageUrl))
                return "Select provider 'rodin' with text mode and a prompt only. Rodin image inputs are unsupported.";
            if (req.Prompt.Length > 1024)
                return "Rodin prompts must be at most 1024 UTF-16 code units.";
            if (req.Format != "glb")
                return "Rodin supports GLB output only.";
            if ((!string.IsNullOrEmpty(req.Model) && req.Model != DefaultModel)
                || (!string.IsNullOrEmpty(req.Tier) && req.Tier != DefaultModel))
                return $"Rodin supports only {DefaultModel}. Omit model and tier to use it.";
            return null;
        }

        public async Task<string> SubmitAsync(ModelGenRequest req, string apiKey, IHttpTransport http, CancellationToken ct)
        {
            string error = Validate(req);
            if (error != null) throw new ArgumentException(error);

            string boundary = "unity-" + Guid.NewGuid().ToString("N");
            string Field(string name, string value) =>
                $"--{boundary}\r\nContent-Disposition: form-data; name=\"{name}\"\r\n\r\n{value}\r\n";
            string body = Field("prompt", req.Prompt) + Field("tier", DefaultModel)
                + Field("geometry_file_format", "glb") + Field("material", req.Texture ? "PBR" : "None")
                + $"--{boundary}--\r\n";
            JObject result = await Post("rodin", body, apiKey, http, ct, "multipart/form-data; boundary=" + boundary);
            string uuid = (result["uuid"] as JValue)?.Value as string;
            var jobs = result["jobs"] as JObject;
            Ticket.Subscription = (jobs?["subscription_key"] as JValue)?.Value as string;
            if (string.IsNullOrWhiteSpace(uuid) || string.IsNullOrWhiteSpace(Ticket.Subscription))
                throw new InvalidOperationException(Unknown);
            Ticket.TaskId = uuid;
            Ticket.Expected = (jobs["uuids"] as JArray)?.Select(id => (id as JValue)?.Value as string).ToArray();
            if (Ticket.JobId != null)
            {
                Ticket.KeyFingerprint = RodinSession.Fingerprint(apiKey);
                RodinSession.instance.Add(Ticket);
            }
            return uuid;
        }

        public async Task<ProviderPollResult> PollAsync(string providerJobId, string apiKey, IHttpTransport http, CancellationToken ct)
        {
            // The API requires a five-second initial wait and backoff on repeated checks.
            await Delay(TimeSpan.FromSeconds(_delaySeconds), ct);
            _delaySeconds = Math.Min(30, _delaySeconds + 5);
            var status = await Post("status", JsonConvert.SerializeObject(new { subscription_key = Ticket.Subscription }),
                apiKey, http, ct);
            var jobs = status["jobs"] as JArray;
            var expected = Ticket.Expected;
            var seen = expected?.Length > 0 ? new HashSet<string>() : null;
            bool incomplete = jobs == null || jobs.Count == 0;
            int done = 0;
            foreach (var item in jobs ?? new JArray())
            {
                var job = item as JObject;
                string state = (job?["status"] as JValue)?.Value as string;
                if (state == "Failed")
                {
                    TerminalFailure = true;
                    return Failed("Rodin generation failed.");
                }
                if (state == "Done") done++;
                else if (state != "Waiting" && state != "Generating")
                    return Failed("Rodin returned an invalid job status.");
                if (seen != null)
                {
                    string id = (job["uuid"] as JValue)?.Value as string;
                    if (string.IsNullOrWhiteSpace(id) || !seen.Add(id)) incomplete = true;
                }
            }
            // A partial snapshot can omit the pack job even when everything shown is Done.
            if (incomplete || (seen != null && !seen.SetEquals(expected)))
                return Incomplete("Incomplete Rodin job statuses.");
            if (done < jobs.Count)
            {
                _incomplete = 0;
                return new ProviderPollResult { State = ProviderPollState.Running, Progress = (float)done / jobs.Count };
            }

            var download = await Post("download", JsonConvert.SerializeObject(new { task_uuid = providerJobId }),
                apiKey, http, ct);
            if (download["list"] is JArray files)
            {
                // Without a job manifest a Done snapshot may precede the packed file.
                if (files.Count == 0 && seen == null)
                    return Incomplete("Rodin returned an empty download list.");
                foreach (var file in files.OfType<JObject>())
                {
                    string url = file.Value<string>("url");
                    if (file.Value<string>("name")?.EndsWith(".glb", StringComparison.OrdinalIgnoreCase) == true
                        && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
                        && !uri.IsLoopback && string.IsNullOrEmpty(uri.UserInfo))
                        return new ProviderPollResult { State = ProviderPollState.Succeeded, Progress = 1f,
                            DownloadUrl = url, ResultExt = "glb" };
                }
            }
            return Failed("Rodin returned no HTTPS GLB download.");
        }

        private ProviderPollResult Incomplete(string error)
            => ++_incomplete >= 3 ? Failed(error) : new ProviderPollResult { State = ProviderPollState.Running };

        private static ProviderPollResult Failed(string error)
            => new ProviderPollResult { State = ProviderPollState.Failed, Error = error };

        private async Task<JObject> Post(string endpoint, string body, string apiKey, IHttpTransport http,
            CancellationToken ct, string contentType = "application/json")
        {
            var spec = new HttpRequestSpec
            {
                Method = "POST", Url = BaseUrl + endpoint, ContentType = contentType,
                Body = Encoding.UTF8.GetBytes(body), Headers = { ["Authorization"] = "Bearer " + apiKey }
            };
            var response = await Send(spec, http, ct, endpoint != "rodin");
            if (response == null || !response.Ok)
            {
                switch (response?.Status)
                {
                    case 400: throw new InvalidOperationException("Invalid Rodin request. Check the prompt and settings.");
                    case 401: case 403: throw AccessError(apiKey, "access denied");
                    case 429: throw AccessError(apiKey, "rate limit reached");
                    default: throw new InvalidOperationException(endpoint == "rodin" ? Unknown :
                        $"Rodin {endpoint} unavailable (HTTP {response?.Status}).");
                }
            }

            // A 201 can carry a business error. Never expose raw response text.
            JObject result;
            try { result = JObject.Parse(ProviderHttp.BodyText(response) ?? ""); }
            catch (JsonException) { throw new InvalidOperationException(endpoint == "rodin" ? Unknown : $"Invalid Rodin {endpoint} response."); }
            switch (result["error"]?.ToString())
            {
                case null: case "": return result;
                case "API_INSUFFICIENT_FUNDS": case "INSUFFICIENT_FUNDS": throw AccessError(apiKey, "insufficient credits");
                case "PERMISSION_DENIED": throw AccessError(apiKey, "access denied");
                case "INVALID_REQUEST": throw new InvalidOperationException("Invalid Rodin request. Check the prompt and settings.");
                case "IMAGE_CONTENT_VIOLATION": throw new InvalidOperationException("Rodin content check failed. Revise the prompt.");
                case "NO_SUCH_TASK": throw new InvalidOperationException("Rodin could not find this task. Check the original account.");
                default: throw new InvalidOperationException($"Rodin rejected {endpoint}.");
            }
        }

        private static Exception AccessError(string key, string reason)
            => new InvalidOperationException(key == TrialKey
                ? $"Rodin public trial: {reason}. Usage and rate limits apply. For a new job you may configure a personal key (charges may apply)."
                : $"Rodin personal key: {reason}. Check API access and credits.");

        internal static bool IsGlb(byte[] bytes)
            => bytes.Length >= 20 && BitConverter.ToUInt32(bytes, 0) == 0x46546C67
                && BitConverter.ToUInt32(bytes, 4) == 2 && BitConverter.ToUInt32(bytes, 8) == bytes.Length;

        internal Task<HttpResult> Download(string url, IHttpTransport http, CancellationToken ct)
            => Send(new HttpRequestSpec { Method = "GET", Url = url, Binary = true }, http, ct, true);

        // Retry only reads of an existing task. The runner owns the overall deadline.
        private async Task<HttpResult> Send(HttpRequestSpec spec, IHttpTransport http, CancellationToken ct, bool read)
        {
            for (int attempt = 0; ; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                HttpResult response;
                try { response = await http.SendAsync(spec, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception) { response = null; }
                ct.ThrowIfCancellationRequested();
                int code = response?.Status ?? 0;
                if (!read || attempt >= 2 || (code > 0 && code != 408 && code != 429 && code < 500))
                    return response;
                int wait = Math.Max(5, response?.RetryAfterSeconds ?? (code == 429 ? 30 : 5 * (attempt + 1)));
                if (wait > TimeSpan.FromMilliseconds(int.MaxValue).TotalSeconds) return response;
                await Delay(TimeSpan.FromSeconds(wait), ct);
            }
        }
    }
}
