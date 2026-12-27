using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Island.Services;

public sealed record ExternalApprovalItem(
    string Id,
    string Title,
    string Detail,
    string Source,
    int TimeoutSec);

/// <summary>
/// Thread-safe FIFO queue for incoming external AI permission approval requests (MCP / /api/approval).
/// Eliminates the single-slot race where concurrent requests superseded and dropped each other.
/// </summary>
public sealed class ApprovalQueueService : IDisposable
{
    public const int MaxPendingRequests = 12;

    private sealed class Entry
    {
        public required ExternalApprovalItem Item { get; init; }
        public required TaskCompletionSource<(string Decision, string Reason)> Tcs { get; init; }
        public CancellationTokenRegistration ExternalCtReg { get; set; }
        public CancellationTokenSource? TimeoutCts { get; set; }
        public CancellationTokenRegistration TimeoutReg { get; set; }
        public bool Completed;

        public void DisposeTimers()
        {
            try { ExternalCtReg.Dispose(); } catch { }
            try { TimeoutReg.Dispose(); } catch { }
            try { TimeoutCts?.Dispose(); } catch { }
        }
    }

    private readonly object _lock = new();
    private readonly Queue<Entry> _waiting = new();
    private Entry? _active;
    private bool _disposed;

    public event Action<ExternalApprovalItem?, int>? ActiveChanged;

    public ExternalApprovalItem? CurrentActive
    {
        get { lock (_lock) return _active?.Item; }
    }

    public int PendingCount
    {
        get { lock (_lock) return (_active != null ? 1 : 0) + _waiting.Count; }
    }

    public Task<(string Decision, string Reason)> EnqueueAsync(
        string title,
        string detail,
        string source,
        int timeoutSec,
        CancellationToken ct)
    {
        int clampedTimeout = Math.Clamp(timeoutSec, 10, 60);
        var item = new ExternalApprovalItem(
            Guid.NewGuid().ToString("N")[..8],
            string.IsNullOrWhiteSpace(title) ? "外部 AI 请求权限" : title.Trim(),
            detail ?? "",
            string.IsNullOrWhiteSpace(source) ? "Antigravity" : source.Trim(),
            clampedTimeout);

        var tcs = new TaskCompletionSource<(string Decision, string Reason)>(TaskCreationOptions.RunContinuationsAsynchronously);
        Entry entry;
        bool emitChange = false;
        ExternalApprovalItem? nextActive = null;
        int waitingCount = 0;

        lock (_lock)
        {
            if (_disposed)
                return Task.FromResult(("fallback", "island_closed"));

            if (PendingCount >= MaxPendingRequests)
                return Task.FromResult(("fallback", "queue_full"));

            entry = new Entry { Item = item, Tcs = tcs };
            if (ct.CanBeCanceled)
                entry.ExternalCtReg = ct.Register(() => CancelEntry(entry, "cancelled"));

            if (_active == null)
            {
                _active = entry;
                StartTimeoutLocked(entry);
                emitChange = true;
                nextActive = _active.Item;
                waitingCount = _waiting.Count;
            }
            else
            {
                // Waiting requests also get a bounded overall timeout (wait + active window)
                entry.TimeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(clampedTimeout + 30));
                entry.TimeoutReg = entry.TimeoutCts.Token.Register(() => CancelEntry(entry, "timeout"));
                _waiting.Enqueue(entry);
                emitChange = true;
                nextActive = _active.Item;
                waitingCount = _waiting.Count;
            }
        }

        if (emitChange)
            ActiveChanged?.Invoke(nextActive, waitingCount);

        return tcs.Task;
    }

    public bool ResolveCurrent(string decision, string reason)
    {
        Entry? finished;
        ExternalApprovalItem? nextActive;
        int waitingCount;

        lock (_lock)
        {
            if (_active == null) return false;
            finished = _active;
            finished.Completed = true;
            _active = null;
            PromoteNextLocked();
            nextActive = _active?.Item;
            waitingCount = _waiting.Count;
        }

        finished.DisposeTimers();
        finished.Tcs.TrySetResult((decision, reason));
        ActiveChanged?.Invoke(nextActive, waitingCount);
        return true;
    }

    private void CancelEntry(Entry target, string reason)
    {
        bool shouldEmit = false;
        ExternalApprovalItem? nextActive = null;
        int waitingCount = 0;

        lock (_lock)
        {
            if (target.Completed) return;
            target.Completed = true;

            if (ReferenceEquals(_active, target))
            {
                _active = null;
                PromoteNextLocked();
                shouldEmit = true;
                nextActive = _active?.Item;
                waitingCount = _waiting.Count;
            }
            else if (_waiting.Count > 0)
            {
                int count = _waiting.Count;
                for (int i = 0; i < count; i++)
                {
                    var e = _waiting.Dequeue();
                    if (!ReferenceEquals(e, target))
                        _waiting.Enqueue(e);
                }
                shouldEmit = true;
                nextActive = _active?.Item;
                waitingCount = _waiting.Count;
            }
        }

        target.DisposeTimers();
        target.Tcs.TrySetResult(("fallback", reason));
        if (shouldEmit)
            ActiveChanged?.Invoke(nextActive, waitingCount);
    }

    private void PromoteNextLocked()
    {
        while (_waiting.Count > 0)
        {
            var next = _waiting.Dequeue();
            if (next.Completed) continue;
            next.DisposeTimers();
            _active = next;
            StartTimeoutLocked(next);
            return;
        }
    }

    private void StartTimeoutLocked(Entry entry)
    {
        entry.TimeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(entry.Item.TimeoutSec));
        entry.TimeoutReg = entry.TimeoutCts.Token.Register(() => CancelEntry(entry, "timeout"));
    }

    public void Dispose()
    {
        var toFail = new List<Entry>();
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            if (_active != null)
            {
                _active.Completed = true;
                toFail.Add(_active);
                _active = null;
            }
            while (_waiting.Count > 0)
            {
                var e = _waiting.Dequeue();
                if (!e.Completed)
                {
                    e.Completed = true;
                    toFail.Add(e);
                }
            }
        }

        foreach (var e in toFail)
        {
            e.DisposeTimers();
            e.Tcs.TrySetResult(("fallback", "island_closed"));
        }
        ActiveChanged?.Invoke(null, 0);
    }
}
