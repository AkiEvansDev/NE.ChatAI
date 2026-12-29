using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace NE.ChatAI.Storage;

public static partial class AtomicFile
{
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly Lock GateTableLock = new();
    private static readonly Dictionary<string, PathGate> ActiveGates = [with(PathComparer)];

    private static string NormalizeGateKey(string path)
        => Path.GetFullPath(path);

    private static PathGate AcquireGate(string key)
    {
        lock (GateTableLock)
        {
            if (!ActiveGates.TryGetValue(key, out PathGate? gate))
            {
                gate = new PathGate();
                ActiveGates[key] = gate;
            }

            gate.References++;
            return gate;
        }
    }

    private static void ReleaseGate(string key, PathGate gate)
    {
        lock (GateTableLock)
        {
            gate.References--;

            if (gate.References == 0)
                _ = ActiveGates.Remove(key);
        }
    }

    private sealed class PathGate
    {
        private readonly object _sync = new();
        private readonly Queue<TaskCompletionSource<bool>> _asyncWaitingWriters = new();
        private readonly Queue<TaskCompletionSource<bool>> _asyncWaitingReaders = new();
        private int _activeReaders;
        private int _syncWaitingWriters;
        private int _syncWaitingReaders;
        private bool _writerActive;

        public int References { get; set; }

        public ValueTask EnterReadAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TaskCompletionSource<bool> waiter;

            lock (_sync)
            {
                if (!_writerActive && _syncWaitingWriters == 0 && _asyncWaitingWriters.Count == 0)
                {
                    _activeReaders++;
                    return ValueTask.CompletedTask;
                }

                waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _asyncWaitingReaders.Enqueue(waiter);
            }

            return AwaitReaderAsync(waiter, cancellationToken);
        }

        private async ValueTask AwaitReaderAsync(TaskCompletionSource<bool> waiter, CancellationToken cancellationToken)
        {
            CancellationTokenRegistration registration = cancellationToken.Register(
                state =>
                {
                    (PathGate owner, TaskCompletionSource<bool> pending, CancellationToken token) = ((PathGate, TaskCompletionSource<bool>, CancellationToken))state!;

                    lock (owner._sync)
                        _ = pending.TrySetCanceled(token);
                },
                (this, waiter, cancellationToken)
            );

            await using (registration.ConfigureAwait(false))
                _ = await waiter.Task.ConfigureAwait(false);
        }

        public void EnterRead()
        {
            lock (_sync)
            {
                if (!_writerActive && _syncWaitingWriters == 0 && _asyncWaitingWriters.Count == 0)
                {
                    _activeReaders++;
                    return;
                }

                _syncWaitingReaders++;

                try
                {
                    while (_writerActive || _syncWaitingWriters > 0 || _asyncWaitingWriters.Count > 0)
                        _ = Monitor.Wait(_sync);

                    _activeReaders++;
                }
                finally
                {
                    _syncWaitingReaders--;
                }
            }
        }

        public void ExitRead()
        {
            lock (_sync)
            {
                _activeReaders--;

                if (_activeReaders == 0)
                    ReleaseAfterExitLocked();
            }
        }

        public ValueTask EnterWriteAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TaskCompletionSource<bool> waiter;

            lock (_sync)
            {
                if (!_writerActive && _activeReaders == 0 && _syncWaitingWriters == 0 && _asyncWaitingWriters.Count == 0)
                {
                    _writerActive = true;
                    return ValueTask.CompletedTask;
                }

                waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _asyncWaitingWriters.Enqueue(waiter);
            }

            return AwaitWriterAsync(waiter, cancellationToken);
        }

        private async ValueTask AwaitWriterAsync(TaskCompletionSource<bool> waiter, CancellationToken cancellationToken)
        {
            CancellationTokenRegistration registration = cancellationToken.Register(
                state =>
                {
                    (PathGate owner, TaskCompletionSource<bool> pending, CancellationToken token) = ((PathGate, TaskCompletionSource<bool>, CancellationToken))state!;

                    lock (owner._sync)
                    {
                        if (pending.TrySetCanceled(token))
                            owner.ReleaseAfterExitLocked();
                    }
                },
                (this, waiter, cancellationToken)
            );

            await using (registration.ConfigureAwait(false))
                _ = await waiter.Task.ConfigureAwait(false);
        }

        public void EnterWrite()
        {
            lock (_sync)
            {
                if (!_writerActive && _activeReaders == 0 && _syncWaitingWriters == 0 && _asyncWaitingWriters.Count == 0)
                {
                    _writerActive = true;
                    return;
                }

                _syncWaitingWriters++;

                try
                {
                    while (_writerActive || _activeReaders > 0)
                        _ = Monitor.Wait(_sync);

                    _writerActive = true;
                }
                finally
                {
                    _syncWaitingWriters--;
                }
            }
        }

        public void ExitWrite()
        {
            lock (_sync)
            {
                _writerActive = false;
                ReleaseAfterExitLocked();
            }
        }

        private void ReleaseAfterExitLocked()
        {
            if (_writerActive || _activeReaders > 0)
                return;

            while (_asyncWaitingWriters.TryDequeue(out TaskCompletionSource<bool>? writer))
            {
                if (writer.TrySetResult(true))
                {
                    _writerActive = true;
                    return;
                }
            }

            if (_syncWaitingWriters > 0)
            {
                Monitor.PulseAll(_sync);
                return;
            }

            while (_asyncWaitingReaders.TryDequeue(out TaskCompletionSource<bool>? reader))
            {
                if (reader.TrySetResult(true))
                    _activeReaders++;
            }

            if (_syncWaitingReaders > 0)
                Monitor.PulseAll(_sync);
        }
    }

    private sealed class GatedReadStream(string path, string key, PathGate gate)
        : FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, MinWriteBufferSize)
    {
        private int _armed;

        public GatedReadStream Arm()
        {
            _armed = 1;
            return this;
        }

        protected override void Dispose(bool disposing)
        {
            try
            {
                base.Dispose(disposing);
            }
            finally
            {
                ReleaseOnce();
            }
        }

        public override async ValueTask DisposeAsync()
        {
            try
            {
                await base.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                ReleaseOnce();
            }
        }

        private void ReleaseOnce()
        {
            if (Interlocked.Exchange(ref _armed, 0) == 0)
                return;

            gate.ExitRead();
            ReleaseGate(key, gate);
        }
    }
}
