using Chat.Core.Client;

namespace Chat.Cli;

/// <summary>Run uploads/downloads without blocking the input prompt.</summary>
public sealed class JobRunner
{
    private readonly object _gate = new();
    private readonly HashSet<Thread> _jobs = new();
    private readonly ConsoleOutput _console;

    public JobRunner(ConsoleOutput console)
    {
        _console = console;
    }

    public void Start(string label, Action work)
    {
        var thread = new Thread(() =>
        {
            try
            {
                work();
            }
            catch (ClientError ex)
            {
                _console.PrintLine($"[{label}] failed: {ex.Detail}");
            }
            catch (Exception ex)
            {
                _console.PrintLine($"[{label}] failed: {ex.Message}");
            }
            finally
            {
                lock (_gate)
                {
                    _jobs.Remove(Thread.CurrentThread);
                }
            }
        })
        {
            IsBackground = true,
            Name = $"cli-{label}",
        };

        lock (_gate)
        {
            _jobs.Add(thread);
        }
        thread.Start();
    }

    public bool Wait(double timeoutSeconds)
    {
        var deadline = Environment.TickCount64 + (long)(timeoutSeconds * 1000);
        while (true)
        {
            List<Thread> jobs;
            lock (_gate)
            {
                jobs = _jobs.ToList();
            }
            if (jobs.Count == 0)
            {
                return true;
            }

            foreach (var job in jobs)
            {
                var remaining = deadline - Environment.TickCount64;
                if (remaining <= 0)
                {
                    return false;
                }
                job.Join((int)Math.Min(remaining, int.MaxValue));
            }

            if (Environment.TickCount64 >= deadline)
            {
                lock (_gate)
                {
                    return _jobs.Count == 0;
                }
            }
        }
    }
}
