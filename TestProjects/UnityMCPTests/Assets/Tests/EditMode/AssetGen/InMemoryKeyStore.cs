using System.Collections.Generic;
using MCPForUnity.Editor.Security;

namespace MCPForUnityTests.Editor.AssetGen
{
    internal sealed class InMemoryKeyStore : ISecureKeyStore
    {
        private readonly Dictionary<string, string> _keys = new();

        public bool TryGet(string providerId, out string apiKey) => _keys.TryGetValue(providerId, out apiKey);
        public bool Has(string providerId) => _keys.ContainsKey(providerId);
        public void Delete(string providerId) => _keys.Remove(providerId);

        public void Set(string providerId, string apiKey)
        {
            if (string.IsNullOrEmpty(apiKey)) Delete(providerId);
            else _keys[providerId] = apiKey;
        }
    }
}
