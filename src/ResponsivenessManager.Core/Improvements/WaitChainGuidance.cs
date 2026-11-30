using ResponsivenessManager.Core.Collectors;

namespace ResponsivenessManager.Core.Improvements;

public sealed record WaitGuidance(string Summary, string NextStep, bool HasSupportedDependency = false);

public static class WaitChainGuidance
{
    public static WaitGuidance Describe(WaitChainSnapshot snapshot)
    {
        const string limits = "This shows the thread’s current wait. Capture it while the task is slow.";
        var ui = snapshot.UiThreadId > 0
            ? snapshot.Threads.FirstOrDefault(thread => thread.ThreadId == snapshot.UiThreadId) : null;
        if (ui is null || ui.Error is not null || ui.Nodes.Count == 0)
            return new("The current UI-thread wait could not be established.",
                "No setting change is justified by this inspection. Repeat the affected task and mark it while it is slow. " + limits);
        var root = ui.Nodes[0];
        var matchesUi = root.Type == 8 && root.ProcessId == snapshot.Subject.ProcessId && root.ThreadId == snapshot.UiThreadId;
        if (matchesUi && ui.Cycle)
            return new("Windows reported a current wait cycle involving the app's UI thread.",
                "The next lead is the blocked dependency, not general Windows tuning. Preserve unsaved work; export this evidence for the app's support or developer. Do not force-stop an owner from this snapshot. " + limits, true);
        if (!matchesUi || root.Status != 3 || ui.Nodes.Count < 2)
            return new("No supported UI-thread dependency was established by this snapshot.",
                "Short waits and some wait types can be missed. Repeat the task and capture it while slow. " + limits);
        var dependency = ui.Nodes.Skip(1).FirstOrDefault(node => node.Type != 8);
        if (dependency is null || dependency.Type is not (1 or 2 or 3 or 4 or 5 or 6 or 7 or 9 or 11 or 12) ||
            dependency.Status is 1 or 9 or 10)
            return new("The UI thread was reported blocked, but its dependency was not identified.",
                "Keep this evidence and repeat the task. A blocked thread alone does not identify an application to close or a setting to change. " + limits);
        var owner = ui.Nodes.Skip(1).FirstOrDefault(node => node.Type == 8 && node.ProcessId != 0 &&
            (node.ProcessId != root.ProcessId || node.ThreadId != root.ThreadId));
        var ownerText = owner is null ? "No owner was resolved." :
            owner.ProcessId == snapshot.Subject.ProcessId
                ? "The reported owner is another thread in the same app."
                : $"Windows reported owner PID {owner.ProcessId}; its lifetime at the wait time is not verified.";
        return new($"The UI thread was waiting on {dependency.TypeText.ToLowerInvariant()}. {ownerText}",
            "Investigate that dependency before changing unrelated settings. Let optional work finish or use the app's own cancel control if safe; do not terminate an owner solely from this snapshot. " + limits, true);
    }
}
