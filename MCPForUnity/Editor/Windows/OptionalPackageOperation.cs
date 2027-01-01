using System;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEditor.PackageManager.Requests;
using UnityEngine;

namespace MCPForUnity.Editor.Windows
{
    // UPM requests survive assembly reloads. Keep the original request for this editor
    // session only, independently of whether the MCP window is open.
    internal sealed class OptionalPackageOperation : ScriptableSingleton<OptionalPackageOperation>
    {
        [SerializeField] private AddAndRemoveRequest request;
        [SerializeField] private string verb;
        [SerializeField] private string error;

        internal bool IsBusy => !string.IsNullOrEmpty(verb);
        internal string Status => IsBusy
            ? (verb == "install" ? "Installing packages…" : "Removing packages…")
            : error;

        internal event Action Changed;

        private void OnEnable()
        {
            if (IsBusy) EditorApplication.update += Poll;
        }

        private void OnDisable() => EditorApplication.update -= Poll;

        internal void Run(bool install, Func<AddAndRemoveRequest> start)
        {
            if (IsBusy) return;
            verb = install ? "install" : "remove";
            error = null;
            try
            {
                request = start();
            }
            catch (Exception e)
            {
                Finish(e.Message);
                return;
            }

            // A Roslyn-only change or an already satisfied selection needs no UPM request.
            if (request == null)
            {
                Finish(null);
                return;
            }
            EditorApplication.update += Poll;
            Changed?.Invoke();
        }

        private void Poll()
        {
            string failure;
            try
            {
                if (request != null && !request.IsCompleted) return;
                failure = request?.Status == StatusCode.Success ? null
                    : request?.Error?.message ?? "Unity Package Manager returned no result.";
            }
            catch (Exception e)
            {
                failure = e.Message;
            }
            Finish(failure);
        }

        internal void RecordFailure(string failure)
        {
            if (string.IsNullOrEmpty(failure)) return;
            error = string.IsNullOrEmpty(error) ? $"Package {verb} failed: {failure}" : $"{error}\n{failure}";
        }

        private void Finish(string failure)
        {
            EditorApplication.update -= Poll;
            RecordFailure(failure);
            request = null;
            verb = null;
            if (!string.IsNullOrEmpty(failure)) Debug.LogError($"[MCP] {error}");
            Changed?.Invoke();
        }
    }
}
