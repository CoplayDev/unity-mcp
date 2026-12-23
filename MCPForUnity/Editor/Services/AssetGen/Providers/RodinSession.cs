using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.Services.AssetGen.Providers
{
    // Survives a domain reload, but has no FilePath and is never saved to disk.
    // Keep remote identifiers out of job snapshots, tool responses and logs.
    internal sealed class RodinSession : ScriptableSingleton<RodinSession>
    {
        [Serializable]
        internal sealed class Ticket
        {
            public string JobId, TaskId, Subscription, Name, Folder, LocalPath;
            public string[] Expected;
            public byte[] KeyFingerprint;
        }

        [SerializeField] private List<Ticket> _tickets = new();

        internal static byte[] Fingerprint(string key)
        {
            using var hash = SHA256.Create();
            return hash.ComputeHash(Encoding.UTF8.GetBytes(key));
        }

        internal Ticket Find(string id) => _tickets.Find(t => t.JobId == id);
        internal void Add(Ticket ticket) => _tickets.Add(ticket);
        internal void Forget(string id) => _tickets.RemoveAll(t => t.JobId == id);
    }
}
