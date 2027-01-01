using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Tools;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace Horrd.Editor
{
    /// <summary>Opt-in custom tool. Copy into Assets/Editor with glTFast installed.</summary>
    [McpForUnityTool("horrd_models", Description =
        "Search horrd.com for CC0 models by generic object name, or import one selected GLB into Assets using glTFast.")]
    public static class HorrdModels
    {
        public class Parameters
        {
            [ToolParameter("search or import")]
            public string action { get; set; }
            [ToolParameter("Public object name for search", Required = false)]
            public string query { get; set; }
            [ToolParameter("Zero-based search offset from nextOffset", Required = false, DefaultValue = "0")]
            public int offset { get; set; }
            [ToolParameter("Catalog revision from the previous page, required for nonzero offsets", Required = false)]
            public string revision { get; set; }
            [ToolParameter("Model ID from search for import", Required = false)]
            public string id { get; set; }
        }

        private const string Origin = "https://horrd.com";
        private const int MaxBytes = 128 * 1024 * 1024;
        private static readonly HttpClient Client = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false
        }) { Timeout = TimeSpan.FromSeconds(60) };

        private static bool ValidId(string id) => Regex.IsMatch(id ?? "", @"\A[a-zA-Z0-9_-]{1,160}\z");

        private static bool Eligible(JToken item) =>
            (string)item["provider"] == "horrd" && (string)item["kind"] == "Model"
            && (string)item["license"] == "CC0-1.0" && ValidId((string)item["id"]);

        private static async Task<byte[]> Fetch(string path, int limit = 1024 * 1024)
        {
            using var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(60));
            using var response = await Client.GetAsync(Origin + path, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if ((int)response.StatusCode == 409)
                throw new IOException("Catalog changed. Restart the search without offset or revision.");
            if ((int)response.StatusCode == 429)
                throw new IOException("Horrd quota reached. Check https://horrd.com/v1/quota.");
            if ((int)response.StatusCode != 200)
                throw new IOException($"Horrd HTTP {(int)response.StatusCode}");
            using var input = await response.Content.ReadAsStreamAsync();
            using var output = new MemoryStream();
            var buffer = new byte[65536];
            int count;
            while ((count = await input.ReadAsync(buffer, 0, buffer.Length, timeout.Token).ConfigureAwait(false)) > 0)
            {
                if (output.Length + count > limit) throw new IOException("Response exceeds size limit.");
                output.Write(buffer, 0, count);
            }
            return output.ToArray();
        }

        internal static void Verify(byte[] bytes, string hash)
        {
            using var sha = SHA256.Create();
            if (BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant() != hash)
                throw new IOException("GLB checksum mismatch.");
            if (bytes.Length < 20 || BitConverter.ToUInt32(bytes, 0) != 0x46546C67 ||
                BitConverter.ToUInt32(bytes, 4) != 2 || BitConverter.ToUInt32(bytes, 8) != bytes.Length ||
                BitConverter.ToUInt32(bytes, 16) != 0x4E4F534A || BitConverter.ToUInt32(bytes, 12) > bytes.Length - 20)
                throw new IOException("Invalid GLB header.");
            var doc = JObject.Parse(Encoding.UTF8.GetString(bytes, 20, BitConverter.ToInt32(bytes, 12)));
            foreach (string key in new[] { "buffers", "images" })
            {
                if (doc[key] == null) continue;
                foreach (var item in doc[key])
                {
                    var uri = item["uri"];
                    if (uri == null) continue;
                    if (uri.Type != JTokenType.String ||
                        !((string)uri).StartsWith("data:", StringComparison.OrdinalIgnoreCase) ||
                        ((string)uri).IndexOf(',') < 5)
                        throw new IOException("Expected embedded GLB data or a data URI.");
                }
            }
        }

        public static async Task<object> HandleCommand(JObject args)
        {
            try
            {
                var p = args.ToObject<Parameters>();
                if (p.action == "search")
                {
                    if (string.IsNullOrWhiteSpace(p.query) || p.query.Length > 160)
                        return new ErrorResponse("Provide a short object name.");
                    if (p.offset < 0 || p.offset > 1000000 || (p.offset > 0 && p.revision == null) ||
                        (p.revision != null && !Regex.IsMatch(p.revision, @"\A[0-9a-f]{64}\z")))
                        return new ErrorResponse("Use the previous nextOffset and revision, or omit both for a new search.");
                    var query = Uri.EscapeDataString(p.query.Trim());
                    var paging = $"&offset={p.offset}" + (p.revision == null ? "" : "&revision=" + p.revision);
                    var json = await Fetch("/v1/assets?provider=horrd&kind=Model&limit=10&q=" + query + paging);
                    var page = JObject.Parse(Encoding.UTF8.GetString(json));
                    var items = page["items"];
                    var models = items.Where(item => Eligible(item) && item["files"].Values<string>().Contains("GLB"))
                        .Select(item => new { id = (string)item["id"], title = (string)item["title"],
                            license = "CC0-1.0", source = Origin + "/asset/" + (string)item["id"] }).ToArray();
                    return new SuccessResponse("Horrd models", new
                    {
                        models, offset = p.offset, nextOffset = (int?)page["nextOffset"],
                        revision = (string)page["revision"]
                    });
                }
                if (p.action != "import" || !ValidId(p.id))
                    return new ErrorResponse("Use search with a query or import with a model ID.");

                var asset = $"Assets/horrd-{p.id}.glb";
                var destination = Path.Combine(Application.dataPath, Path.GetFileName(asset));
                if (File.Exists(destination) || File.Exists(destination + ".meta"))
                    return new ErrorResponse($"Asset or metadata already exists at {asset}. Check the Project window and reimport the existing GLB if needed.");
                var record = JObject.Parse(Encoding.UTF8.GetString(await Fetch("/v1/assets/" + p.id)));
                var file = record["files"]?["GLB"];
                var path = $"/assets/files/{p.id}-model.glb";
                int size = (int?)file?["bytes"] ?? 0;
                if (!Eligible(record) || (string)record["id"] != p.id || size < 20 || size > MaxBytes
                    || (string)file?["url"] != Origin + path)
                    return new ErrorResponse("Missing, oversized or unexpected GLB.");
                var data = await Fetch(path, size);
                if (data.Length != size) return new ErrorResponse("GLB size mismatch.");
                Verify(data, (string)file["sha256"]);

                // Stage outside Assets so the editor never sees a partially written model.
                string temp = Path.Combine(Application.temporaryCachePath, Guid.NewGuid() + ".tmp");
                try
                {
                    File.WriteAllBytes(temp, data);
                    File.Move(temp, destination);
                }
                finally { File.Delete(temp); }
                AssetDatabase.ImportAsset(asset, ImportAssetOptions.ForceSynchronousImport);
                if (AssetDatabase.LoadAssetAtPath<GameObject>(asset) == null)
                    return new ErrorResponse($"Saved {asset} but Unity could not load it as a GameObject. Check glTFast, then right-click the saved GLB in the Project window and choose Reimport.");
                return new SuccessResponse("Imported Horrd model", new
                {
                    asset, license = "CC0-1.0", source = Origin + "/asset/" + p.id
                });
            }
            catch (Exception error)
            {
                return new ErrorResponse(error.Message);
            }
        }
    }
}
