namespace Yf.Api.Modules.Outsource;

internal enum SpecRefresh { Added, Updated, Unchanged, Cached, Absent, Removed }

/// <summary>One run, one outcome per work order. Specification results count listings, not asynchronous file downloads.</summary>
internal sealed class OutsourceSyncProgress
{
    private readonly Dictionary<SpecRefresh, int> specs = [];
    private readonly Dictionary<string, OutsourceSyncIssue> failures = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<OutsourceSyncIssue> missing = [];
    private readonly HashSet<string> pending = new(StringComparer.OrdinalIgnoreCase);
    private int succeeded;
    // Specification listings are read by several work orders at once while the live report is serialized.
    private readonly object sync = new();
    internal int Total { get; set; }
    internal int TaskCount { get; set; }
    internal int Failed { get { lock (sync) return failures.Count; } }
    internal string Stage { get; set; } = "生产任务单";

    internal string? CurrentOrder { get; set; }
    internal OutsourceSyncLive Live()
    {
        lock (sync)
            return new(Stage, CurrentOrder, succeeded + failures.Count + missing.Count, Total, succeeded, failures.Count, missing.Count);
    }

    internal void Restore(OutsourceSyncReport saved)
    {
        Total = saved.Total;
        succeeded = saved.Succeeded;
        TaskCount = saved.TaskCount;
        specs[SpecRefresh.Added] = saved.SpecsAdded;
        specs[SpecRefresh.Updated] = saved.SpecsUpdated;
        specs[SpecRefresh.Unchanged] = saved.SpecsUnchanged;
        specs[SpecRefresh.Cached] = saved.SpecsCached;
        specs[SpecRefresh.Absent] = saved.SpecsAbsent;
        specs[SpecRefresh.Removed] = saved.SpecsRemoved;
        foreach (var issue in saved.Issues)
        {
            if (issue.Stage == "工令匹配") missing.Add(issue);
            else failures[issue.WorkOrderNo] = issue;
        }
    }

    internal void BeginBatch(string[] numbers)
    {
        lock (sync) pending.UnionWith(numbers);
        CurrentOrder = null;
        Stage = "生产任务单";
    }

    internal void RecordSpec(SpecRefresh result) { lock (sync) specs[result] = specs.GetValueOrDefault(result) + 1; }
    internal bool HasFailed(string no) { lock (sync) return failures.ContainsKey(no); }
    internal void Fail(string no, string stage, string reason)
    {
        var suggestion = reason switch
        {
            _ when reason.Contains("登录") || reason.Contains("账号") || reason.Contains("403") || reason.Contains("401")
                => "请管理员检查 IPMS 账号和访问权限，再同步所选工令",
            _ when reason.Contains("地址") || reason.Contains("404") => "核对 IPMS 接口地址和资料关联后重试",
            _ when reason.Contains("超时") || reason.Contains("连接") => "检查 IPMS 网络和服务状态，恢复后同步所选工令",
            _ when reason.Contains("无法识别") || reason.Contains("不完整") => "核对 IPMS 返回资料，确认完整后重试",
            _ when reason.Contains("尚未从 IPMS") => "先在 IPMS 资料页抓取工令，再同步所选工令",
            _ => "重新同步所选工令，若仍失败请联系管理员",
        };
        lock (sync) failures.TryAdd(no, new(no, stage, reason, suggestion));
    }

    internal void Complete(string no, bool found)
    {
        lock (sync)
        {
            pending.Remove(no);
            if (failures.ContainsKey(no)) return;
            if (found) succeeded++;
            else missing.Add(new(no, "工令匹配", "工令资料及研发任务单均未匹配", "核对工令编号和 IPMS 资料后重新同步"));
        }
    }

    internal void FailBatch(string reason)
    {
        string[] open;
        lock (sync) open = [.. pending];
        foreach (var no in open) Fail(no, Stage, reason);
    }

    internal OutsourceSyncReport Report()
    {
        lock (sync) return Snapshot();
    }

    private OutsourceSyncReport Snapshot()
    {
        var attempted = succeeded + failures.Count + missing.Count;
        return new(Math.Max(Total, attempted), succeeded, failures.Count, Math.Max(0, Total - attempted), TaskCount,
            specs.GetValueOrDefault(SpecRefresh.Added), specs.GetValueOrDefault(SpecRefresh.Updated),
            specs.GetValueOrDefault(SpecRefresh.Unchanged), specs.GetValueOrDefault(SpecRefresh.Cached),
            specs.GetValueOrDefault(SpecRefresh.Absent), specs.GetValueOrDefault(SpecRefresh.Removed),
            [.. failures.Values, .. missing]);
    }
}
