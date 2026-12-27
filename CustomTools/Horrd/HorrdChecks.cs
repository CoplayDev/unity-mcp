using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using MCPForUnity.Editor.Helpers;
using Newtonsoft.Json.Linq;
using UnityEditor;

namespace Horrd.Editor
{
    /// <summary>Optional offline checks. Run with -executeMethod Horrd.Editor.HorrdChecks.Run.</summary>
    public static class HorrdChecks
    {
        private static void ExpectRejection(Action verify)
        {
            try { verify(); }
            catch (IOException) { return; }
            throw new Exception("Expected invalid GLB to be rejected.");
        }

        private static string Digest(byte[] bytes)
        {
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }

        private static byte[] Fixture(string json)
        {
            using var buffer = new MemoryStream();
            using var writer = new BinaryWriter(buffer);
            var data = Encoding.UTF8.GetBytes(json.PadRight(((json.Length + 3) / 4) * 4));
            writer.Write(0x46546C67);
            writer.Write(2);
            writer.Write(20 + data.Length);
            writer.Write(data.Length);
            writer.Write(0x4E4F534A);
            writer.Write(data);
            return buffer.ToArray();
        }

        [MenuItem("Tools/Horrd/Run offline checks")]
        public static void Run()
        {
            var good = Fixture("{\"asset\":{\"version\":\"2.0\"}}");
            HorrdModels.Verify(good, Digest(good));
            ExpectRejection(() => HorrdModels.Verify(good, "bad"));
            var invalid = new byte[20];
            ExpectRejection(() => HorrdModels.Verify(invalid, Digest(invalid)));
            var external = Fixture("{\"images\":[{\"uri\":\"../other.png\"}]}");
            ExpectRejection(() => HorrdModels.Verify(external, Digest(external)));
            var embedded = Fixture("{\"buffers\":[{\"uri\":\"data:application/octet-stream;base64,AAAAAA==\"}]," +
                                   "\"images\":[{\"uri\":\"DATA:image/png;base64,iVBORw0KGgo=\"}]}");
            HorrdModels.Verify(embedded, Digest(embedded));
            var mixed = Fixture("{\"buffers\":[{\"uri\":\"data:application/octet-stream;base64,AAAAAA==\"}," +
                                "{\"uri\":\"https://example.org/other.bin\"}]}");
            ExpectRejection(() => HorrdModels.Verify(mixed, Digest(mixed)));
            var malformed = Fixture("{\"images\":[{\"uri\":42}]}");
            ExpectRejection(() => HorrdModels.Verify(malformed, Digest(malformed)));
            foreach (var request in new[]
            {
                new JObject { ["action"] = "search", ["query"] = " " },
                new JObject { ["action"] = "import", ["id"] = "../file" },
                new JObject { ["action"] = "search", ["query"] = "chair", ["offset"] = -1 },
                new JObject { ["action"] = "search", ["query"] = "chair", ["offset"] = 10 },
                new JObject { ["action"] = "search", ["query"] = "chair", ["revision"] = "bad&limit=5" },
                new JObject { ["action"] = "search", ["query"] = "chair", ["offset"] = 1000001, ["revision"] = new string('a', 64) },
                new JObject { ["action"] = "delete" }
            })
            {
                var task = HorrdModels.HandleCommand(request);
                if (!task.IsCompleted || !(task.Result is ErrorResponse))
                    throw new Exception("Invalid command must fail before networking.");
            }
            UnityEngine.Debug.Log("Horrd offline checks passed.");
        }
    }
}
