using System;
using System.Collections.Generic;
using System.Threading;

namespace FileStorage.Api.Host.Services
{
    public sealed partial class HttpUploadSessions
    {
        private readonly DiskWorkers _disk = new();

        // Flush(true) has no asynchronous equivalent. Admission is bounded by
        // _flushSlots plus one drain per metadata file. Never run these disk
        // barriers on a request worker or make a worker wait for another job.
        private sealed class DiskWorkers : IDisposable
        {
            private const int Limit = 4;
            private readonly Queue<Action> _jobs = new();
            private readonly List<Worker> _idle = new(Limit);
            private int _threads;
            private bool _closing;

            private sealed class Worker
            {
                internal readonly AutoResetEvent Ready = new(false);
                internal Action Next;
            }

            internal void Enqueue(Action job)
            {
                Worker idle;
                lock (_jobs)
                {
                    if (_closing) throw new ObjectDisposedException(nameof(DiskWorkers));
                    if (_idle.Count != 0)
                    {
                        // Hand off directly. The worker need not reacquire the queue
                        // monitor on wakeup. Removal prevents timeout retirement.
                        int last = _idle.Count - 1;
                        idle = _idle[last];
                        _idle.RemoveAt(last);
                        idle.Next = job;
                    }
                    else if (_threads < Limit)
                    {
                        var worker = new Worker { Next = job };
                        try
                        {
                            var thread = new Thread(() => Run(worker))
                            {
                                IsBackground = true,
                                Name = "FileStorage HTTP flush"
                            };
                            thread.UnsafeStart();
                            _threads++;
                        }
                        catch { worker.Ready.Dispose(); throw; }
                        return;
                    }
                    else { _jobs.Enqueue(job); return; }
                }
                idle.Ready.Set();
            }

            private void Run(Worker worker)
            {
                using var ready = worker.Ready;
                while (worker.Next != null)
                {
                    // Both job types report failures through their completion sources.
                    worker.Next();
                    lock (_jobs)
                    {
                        if (_jobs.TryDequeue(out worker.Next)) continue;
                        if (_closing) { _threads--; return; }
                        _idle.Add(worker);
                    }
                    if (!ready.WaitOne(TimeSpan.FromSeconds(15)))
                    {
                        lock (_jobs)
                        {
                            if (_idle.Remove(worker)) { _threads--; return; }
                        }
                        // Assignment or shutdown won the timeout race. Consume
                        // its signal before advertising this worker as idle again.
                        ready.WaitOne();
                    }
                }
                lock (_jobs) _threads--;
            }

            public void Dispose()
            {
                lock (_jobs)
                {
                    _closing = true;
                    foreach (var worker in _idle) worker.Ready.Set();
                    _idle.Clear();
                }
            }
        }
    }
}
