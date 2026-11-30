using System.Diagnostics.Eventing.Reader;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Xml;

namespace ResponsivenessManager.Core.Startup;

internal sealed record StartupRecordingTaskInfo(string Name, string Description, int State);

internal static class StartupRecordingPlatform
{
    private const int TaskCreateOrUpdate = 6;
    private const int TaskLogonServiceAccount = 5;
    private const int TaskTriggerBoot = 8;
    private const int TaskTriggerLogon = 9;
    private const int TaskActionExec = 0;
    private const int TaskRunLevelHighest = 1;
    private const int TaskMultipleInstancesIgnoreNew = 2;

    public static long ReadLatestBootRecordId()
    {
        EnsureWindows();
        using var reader = new EventLogReader(new EventLogQuery("System", PathType.LogName,
            "*[System[Provider[@Name='Microsoft-Windows-Kernel-Boot'] and EventID=27]]") { ReverseDirection = true });
        using var record = reader.ReadEvent();
        return record?.RecordId is > 0 and { } id
            ? id : throw new InvalidOperationException("The current Kernel-Boot identity is unavailable; the next-boot recording was not armed.");
    }

    internal static void RegisterObservationTask(string name, string description, string directory, string sid, string kind)
    {
        object? serviceObject = null, folderObject = null, definitionObject = null, registered = null;
        try
        {
            if (FindTasks(name).Any(task => task.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("The observation task name is already occupied.");
            serviceObject = CreateService();
            dynamic service = serviceObject;
            service.Connect();
            folderObject = service.GetFolder("\\");
            dynamic folder = folderObject;
            definitionObject = service.NewTask(0);
            dynamic definition = definitionObject;
            definition.RegistrationInfo.Description = description;
            definition.Principal.UserId = kind == "memory" ? "SYSTEM" : sid;
            definition.Principal.LogonType = kind == "memory" ? 5 : 3;
            definition.Principal.RunLevel = 1;
            definition.Settings.Hidden = true;
            definition.Settings.Enabled = true;
            definition.Settings.DisallowStartIfOnBatteries = false;
            definition.Settings.StopIfGoingOnBatteries = false;
            definition.Settings.ExecutionTimeLimit = "PT21M";
            definition.Settings.MultipleInstances = 2;
            dynamic trigger = definition.Triggers.Create(kind == "memory" ? TaskTriggerBoot : TaskTriggerLogon);
            trigger.Enabled = true;
            if (kind != "memory") trigger.UserId = sid;
            dynamic action = definition.Actions.Create(TaskActionExec);
            action.Path = Path.Combine(directory, "ResponsivenessManager.StartupWorker.exe");
            action.Arguments = $"{kind} {QuoteArgument(directory)}";
            action.WorkingDirectory = directory;
            registered = folder.RegisterTaskDefinition(name, definition, 2, kind == "memory" ? "SYSTEM" : sid, null,
                kind == "memory" ? 5 : 3, null);
            var actual = FindTasks(name).SingleOrDefault(task => task.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (actual?.Description != description) throw new InvalidOperationException("Observation task registration could not be verified.");
            VerifyObservationTask(registered ?? throw new InvalidOperationException("No observation task was returned."), directory, sid, kind);
        }
        finally { Release(registered); Release(definitionObject); Release(folderObject); Release(serviceObject); }
    }

    private static void VerifyObservationTask(object registered, string directory, string sid, string kind)
    {
        object? definitionObject = null, settingsObject = null, principalObject = null, triggersObject = null,
            triggerObject = null, actionsObject = null, actionObject = null;
        try
        {
            dynamic task = registered;
            definitionObject = task.Definition;
            dynamic definition = definitionObject;
            settingsObject = definition.Settings; principalObject = definition.Principal;
            triggersObject = definition.Triggers; actionsObject = definition.Actions;
            dynamic settings = settingsObject; dynamic principal = principalObject;
            dynamic triggers = triggersObject; dynamic actions = actionsObject;
            var system = kind == "memory";
            if (!(bool)settings.Hidden || !(bool)settings.Enabled ||
                (int)principal.RunLevel != TaskRunLevelHighest || (int)principal.LogonType != (system ? 5 : 3) ||
                !TriggerUserMatchesOwner((string)principal.UserId, system ? "S-1-5-18" : sid) ||
                (int)triggers.Count != 1 || (int)actions.Count != 1)
                throw new InvalidOperationException("Observation task settings, principal or item counts could not be verified.");
            triggerObject = triggers.Item(1); actionObject = actions.Item(1);
            dynamic trigger = triggerObject; dynamic action = actionObject;
            if ((int)trigger.Type != (system ? TaskTriggerBoot : TaskTriggerLogon) || !(bool)trigger.Enabled ||
                (!system && !TriggerUserMatchesOwner((string)trigger.UserId, sid)) ||
                (int)action.Type != TaskActionExec ||
                !string.Equals((string)action.Path, Path.Combine(directory, "ResponsivenessManager.StartupWorker.exe"), StringComparison.OrdinalIgnoreCase) ||
                (string)action.Arguments != $"{kind} {QuoteArgument(directory)}" ||
                !string.Equals((string)action.WorkingDirectory, directory, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Observation task trigger or executable action could not be verified.");
        }
        finally
        {
            Release(actionObject); Release(actionsObject); Release(triggerObject); Release(triggersObject);
            Release(principalObject); Release(settingsObject); Release(definitionObject);
        }
    }

    internal static void StopAndDeleteObservationTask(string name, string description)
    {
        var existing = FindTasks(name).SingleOrDefault(task => task.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (existing is null) return;
        if (existing.Description != description) throw new InvalidOperationException("Observation task ownership mismatch; it was not changed.");
        object? serviceObject = null, folderObject = null, taskObject = null;
        try
        {
            serviceObject = CreateService();
            dynamic service = serviceObject;
            service.Connect();
            folderObject = service.GetFolder("\\");
            dynamic folder = folderObject;
            taskObject = folder.GetTask(name);
            dynamic task = taskObject;
            if ((int)task.State == 4)
            {
                var deadline = DateTime.UtcNow.AddSeconds(3);
                while ((int)task.State == 4 && DateTime.UtcNow < deadline) Thread.Sleep(50);
                if ((int)task.State == 4) task.Stop(0);
                deadline = DateTime.UtcNow.AddSeconds(10);
                while ((int)task.State == 4 && DateTime.UtcNow < deadline) Thread.Sleep(50);
                if ((int)task.State == 4) throw new TimeoutException("The exact observation task did not stop; files were retained.");
            }
            DeleteTask(name, description);
        }
        finally { Release(taskObject); Release(folderObject); Release(serviceObject); }
    }

    public static IReadOnlyList<StartupRecordingTaskInfo> FindTasks(string namePrefix)
    {
        EnsureWindows();
        object? serviceObject = null;
        object? folderObject = null;
        object? tasksObject = null;
        try
        {
            serviceObject = CreateService();
            dynamic service = serviceObject;
            service.Connect();
            folderObject = service.GetFolder("\\");
            dynamic folder = folderObject;
            tasksObject = folder.GetTasks(1);
            dynamic tasks = tasksObject;
            var result = new List<StartupRecordingTaskInfo>();
            var count = Convert.ToInt32(tasks.Count);
            for (var index = 1; index <= count; index++)
            {
                object? taskObject = null;
                object? definitionObject = null;
                object? registrationObject = null;
                try
                {
                    taskObject = tasks.Item(index);
                    dynamic task = taskObject;
                    var name = Convert.ToString(task.Name) ?? "";
                    if (!name.StartsWith(namePrefix, StringComparison.OrdinalIgnoreCase))
                        continue;
                    definitionObject = task.Definition;
                    dynamic definition = definitionObject;
                    registrationObject = definition.RegistrationInfo;
                    dynamic registration = registrationObject;
                    var description = Convert.ToString(registration.Description) ?? "";
                    var state = Convert.ToInt32(task.State);
                    result.Add(new StartupRecordingTaskInfo(name, description, state));
                }
                finally
                {
                    Release(registrationObject);
                    Release(definitionObject);
                    Release(taskObject);
                }
            }
            return result;
        }
        finally
        {
            Release(tasksObject);
            Release(folderObject);
            Release(serviceObject);
        }
    }

    public static void RegisterStopTask(
        string taskName,
        string taskDescription,
        string runDirectory,
        string ownerSid,
        int maximumDurationSeconds,
        int postLogonDurationSeconds)
    {
        EnsureWindows();
        object? serviceObject = null;
        object? folderObject = null;
        object? definitionObject = null;
        object? registrationResult = null;
        try
        {
            serviceObject = CreateService();
            dynamic service = serviceObject;
            service.Connect();
            folderObject = service.GetFolder("\\");
            dynamic folder = folderObject;
            definitionObject = service.NewTask(0);
            dynamic definition = definitionObject;

            dynamic registration = definition.RegistrationInfo;
            registration.Description = taskDescription;
            registration.Author = "Responsiveness Manager";
            registration.Source = "Responsiveness Manager next-boot recording";

            dynamic principal = definition.Principal;
            principal.UserId = "SYSTEM";
            principal.LogonType = TaskLogonServiceAccount;
            principal.RunLevel = TaskRunLevelHighest;

            dynamic settings = definition.Settings;
            settings.Enabled = true;
            settings.Hidden = true;
            settings.StartWhenAvailable = true;
            settings.DisallowStartIfOnBatteries = false;
            settings.StopIfGoingOnBatteries = false;
            settings.MultipleInstances = TaskMultipleInstancesIgnoreNew;
            settings.ExecutionTimeLimit = "PT15M";

            dynamic trigger = definition.Triggers.Create(TaskTriggerBoot);
            trigger.Enabled = true;
            trigger.Delay = XmlConvert.ToString(TimeSpan.FromSeconds(maximumDurationSeconds));
            dynamic sizeCheck = definition.Triggers.Create(TaskTriggerBoot);
            sizeCheck.Enabled = true;
            sizeCheck.Delay = "PT1M";
            sizeCheck.Repetition.Interval = "PT1M";
            sizeCheck.Repetition.Duration = XmlConvert.ToString(TimeSpan.FromSeconds(maximumDurationSeconds));
            sizeCheck.Repetition.StopAtDurationEnd = false;
            dynamic logonTrigger = definition.Triggers.Create(TaskTriggerLogon);
            logonTrigger.Enabled = true;
            logonTrigger.UserId = ownerSid;
            logonTrigger.Delay = XmlConvert.ToString(TimeSpan.FromSeconds(postLogonDurationSeconds));

            dynamic action = definition.Actions.Create(TaskActionExec);
            action.Path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                "System32",
                "WindowsPowerShell",
                "v1.0",
                "powershell.exe");
            action.Arguments = $"-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File {QuoteArgument(Path.Combine(runDirectory, "stop.ps1"))}";
            action.WorkingDirectory = runDirectory;

            registrationResult = folder.RegisterTaskDefinition(
                taskName,
                definition,
                TaskCreateOrUpdate,
                "SYSTEM",
                null,
                TaskLogonServiceAccount,
                null);
            var registered = FindTasks(taskName)
                .SingleOrDefault(task => string.Equals(task.Name, taskName, StringComparison.OrdinalIgnoreCase));
            if (registered is null || !string.Equals(registered.Description, taskDescription, StringComparison.Ordinal))
                throw new InvalidOperationException("The SYSTEM coordinator task could not be verified after registration.");
            VerifyStopTask(registrationResult ?? throw new InvalidOperationException("Task registration returned no task."),
                ownerSid, maximumDurationSeconds, postLogonDurationSeconds);
        }
        catch
        {
            try
            {
                var existing = FindTasks(taskName)
                    .SingleOrDefault(task => string.Equals(task.Name, taskName, StringComparison.OrdinalIgnoreCase));
                if (existing is not null && string.Equals(existing.Description, taskDescription, StringComparison.Ordinal))
                    DeleteTask(taskName, taskDescription);
            }
            catch
            {
            }
            throw;
        }
        finally
        {
            Release(registrationResult);
            Release(definitionObject);
            Release(folderObject);
            Release(serviceObject);
        }
    }

    private static void VerifyStopTask(object registeredTask, string ownerSid, int maximumDurationSeconds, int postLogonDurationSeconds)
    {
        object? definitionObject = null;
        object? triggersObject = null;
        object? settingsObject = null;
        try
        {
            dynamic task = registeredTask;
            definitionObject = task.Definition;
            dynamic definition = definitionObject;
            settingsObject = definition.Settings;
            dynamic settings = settingsObject;
            if (!(bool)settings.Hidden)
                throw new InvalidOperationException("The coordinator task was not registered hidden.");
            triggersObject = definition.Triggers;
            dynamic triggers = triggersObject;
            if ((int)triggers.Count != 3)
                throw new InvalidOperationException("The coordinator task does not have all expected triggers.");
            var bootFound = false;
            var logonFound = false;
            var sizeCheckFound = false;
            for (var index = 1; index <= (int)triggers.Count; index++)
            {
                object? triggerObject = null;
                try
                {
                    triggerObject = triggers.Item(index);
                    dynamic trigger = triggerObject;
                    if (!(bool)trigger.Enabled)
                        throw new InvalidOperationException("A coordinator trigger is disabled.");
                    var type = (int)trigger.Type;
                    var delay = XmlConvert.ToTimeSpan((string)trigger.Delay);
                    if (type == TaskTriggerBoot && delay == TimeSpan.FromSeconds(maximumDurationSeconds))
                        bootFound = true;
                    else if (type == TaskTriggerBoot && delay == TimeSpan.FromMinutes(1))
                    {
                        object? repetitionObject = null;
                        try
                        {
                            repetitionObject = trigger.Repetition;
                            dynamic repetition = repetitionObject;
                            sizeCheckFound = XmlConvert.ToTimeSpan((string)repetition.Interval) == TimeSpan.FromMinutes(1) &&
                                XmlConvert.ToTimeSpan((string)repetition.Duration) == TimeSpan.FromSeconds(maximumDurationSeconds) &&
                                !(bool)repetition.StopAtDurationEnd;
                        }
                        finally { Release(repetitionObject); }
                    }
                    else if (type == TaskTriggerLogon && delay == TimeSpan.FromSeconds(postLogonDurationSeconds) &&
                        TriggerUserMatchesOwner((string)trigger.UserId, ownerSid))
                        logonFound = true;
                }

                finally { Release(triggerObject); }
            }
            if (!bootFound || !logonFound || !sizeCheckFound)
                throw new InvalidOperationException("The coordinator trigger timing or user could not be verified.");
        }
        finally
        {
            Release(triggersObject);
            Release(settingsObject);
            Release(definitionObject);
        }
    }

    internal static bool TriggerUserMatchesOwner(string user, string ownerSid)
    {
        var actual = user.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase)
            ? new SecurityIdentifier(user)
            : (SecurityIdentifier)new NTAccount(user).Translate(typeof(SecurityIdentifier));
        return string.Equals(actual.Value, ownerSid, StringComparison.OrdinalIgnoreCase);
    }

    public static void DeleteTask(string taskName, string expectedDescription)
    {
        EnsureWindows();
        var existing = FindTasks(taskName)
            .SingleOrDefault(task => string.Equals(task.Name, taskName, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
            return;
        if (!string.Equals(existing.Description, expectedDescription, StringComparison.Ordinal))
            throw new InvalidOperationException("The task ownership marker does not match; the task was not changed.");

        object? serviceObject = null;
        object? folderObject = null;
        try
        {
            serviceObject = CreateService();
            dynamic service = serviceObject;
            service.Connect();
            folderObject = service.GetFolder("\\");
            dynamic folder = folderObject;
            folder.DeleteTask(taskName, 0);
        }
        finally
        {
            Release(folderObject);
            Release(serviceObject);
        }
    }

    private static object CreateService()
    {
        var serviceType = Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)
            ?? throw new InvalidOperationException("Task Scheduler COM service is unavailable.");
        return Activator.CreateInstance(serviceType)
            ?? throw new InvalidOperationException("Task Scheduler COM service could not be created.");
    }

    private static string QuoteArgument(string value) =>
        "\"" + value.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    private static void EnsureWindows()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Task Scheduler is available only on Windows.");
    }

    private static void Release(object? value)
    {
        if (value is not null && Marshal.IsComObject(value))
            Marshal.FinalReleaseComObject(value);
    }
}
