using System;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine.UIElements;

namespace MCPForUnity.Editor.Helpers
{
    /// <summary>Runs bounded read-only work off-thread and applies current results on editor update.</summary>
    internal sealed class EditorAsyncRefresh<T>
    {
        private readonly double ttlSeconds;
        private Task<T> task;
        private Func<T> pendingWork;
        private Action<T, bool> apply;
        private Action<Exception> onFailure;
        private Action onOutdated;
        private Func<bool> isCurrent;
        private string requestedKey, runningKey, cachedKey;
        private int generation, runningGeneration;
        private double completedAt;
        private T cached;
        private bool attached = true;

        internal EditorAsyncRefresh(VisualElement root, double ttlSeconds)
        {
            this.ttlSeconds = ttlSeconds;
            root.RegisterCallback<DetachFromPanelEvent>(_ =>
            {
                attached = false;
                Invalidate();
                EditorApplication.update -= Poll;
            });
            root.RegisterCallback<AttachToPanelEvent>(_ => attached = true);
        }

        /// <summary>Discards the last result, the running check and the queued one.</summary>
        internal void Invalidate(bool retryIfOutdated = true)
        {
            generation++;
            cachedKey = null;
            pendingWork = null;
            if (!retryIfOutdated) onOutdated = null;
        }

        /// <summary>True while a request for this key starts no new work.</summary>
        internal bool Covers(string key) =>
            HasResult(key) || IsRunning(key) || (pendingWork != null && requestedKey == key);

        internal bool HasResult(string key) =>
            cachedKey == key && EditorApplication.timeSinceStartup - completedAt < ttlSeconds;

        private bool IsRunning(string key) => task != null && runningKey == key && runningGeneration == generation;

        internal void Request(string key, Func<T> work, Action<T, bool> onResult,
            Func<bool> stillCurrent, bool force = false, Action<Exception> onFailure = null, Action onOutdated = null)
        {
            if (!attached) return;
            if (requestedKey != key || force) Invalidate();
            requestedKey = key;
            apply = onResult;
            isCurrent = stillCurrent;
            this.onFailure = onFailure;
            this.onOutdated = onOutdated;
            if (!force && HasResult(key))
            {
                if (stillCurrent()) onResult(cached, false);
                return;
            }
            // A focus event with the same inputs joins the running or queued request.
            if (!IsRunning(key)) pendingWork ??= work;
            if (task == null) Start();
            else
            {
                EditorApplication.update -= Poll;
                EditorApplication.update += Poll;
            }
        }

        private void Start()
        {
            var work = pendingWork;
            pendingWork = null;
            runningKey = requestedKey;
            runningGeneration = generation;
            task = Task.Run(work);
            EditorApplication.update -= Poll;
            EditorApplication.update += Poll;
        }

        private void Poll()
        {
            if (task == null || !task.IsCompleted) return;
            EditorApplication.update -= Poll;
            var completed = task;
            task = null;
            bool current = attached && runningGeneration == generation && isCurrent();
            try
            {
                T result = completed.GetAwaiter().GetResult();
                if (current)
                {
                    cached = result;
                    cachedKey = runningKey;
                    completedAt = EditorApplication.timeSinceStartup;
                    apply(result, true);
                }
            }
            catch (Exception ex)
            {
                // Avoid including private file contents, paths or credentials in refresh logs.
                if (current) McpLog.Warn("Window refresh failed; retry the refresh after checking your settings.");
                // A result that could not be shown is not kept, so the next request checks again.
                if (current) cachedKey = null;
                if (current && onFailure != null)
                {
                    try { onFailure(ex); }
                    catch (Exception)
                    {
                        McpLog.Warn("Window refresh failure handler failed; retry the refresh after checking your settings.");
                    }
                }
            }
            // Nothing else may ask again after this check was discarded, so the display would keep waiting.
            if (attached && !current && pendingWork == null) onOutdated?.Invoke();
            if (attached && pendingWork != null) Start();
        }
    }
}
