using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;

namespace MCP.Core.Server
{
    /// <summary>
    /// Calls that were still running in Revit when their tools/call had to answer. The client gets
    /// status "running" with a job id and reads the outcome later with get_job_result, so a long
    /// operation is never sent twice. Jobs live in memory: finished ones are kept for an hour, and
    /// none survive the Revit session.
    /// </summary>
    internal sealed class JobTable
    {
        internal sealed class Job
        {
            public string Id;
            public string Tool;
            public Task<McpResponse> Work;
            public DateTime StartedUtc;
            public DateTime? FinishedUtc;
        }

        private static readonly TimeSpan Kept = TimeSpan.FromHours(1);
        private readonly ConcurrentDictionary<string, Job> _jobs = new ConcurrentDictionary<string, Job>();

        public Job Add(string tool, Task<McpResponse> work)
        {
            Prune();
            var job = new Job { Id = Guid.NewGuid().ToString("N").Substring(0, 12), Tool = tool, Work = work, StartedUtc = DateTime.UtcNow };
            _jobs[job.Id] = job;
            work.ContinueWith(_ => job.FinishedUtc = DateTime.UtcNow, TaskScheduler.Default);
            return job;
        }

        public bool TryGet(string id, out Job job)
        {
            Prune();
            job = null;
            return !string.IsNullOrEmpty(id) && _jobs.TryGetValue(id.Trim(), out job);
        }

        private void Prune()
        {
            var cutoff = DateTime.UtcNow - Kept;
            foreach (var old in _jobs.Values.Where(j => j.FinishedUtc.HasValue && j.FinishedUtc.Value < cutoff).ToList())
                _jobs.TryRemove(old.Id, out _);
        }
    }
}
