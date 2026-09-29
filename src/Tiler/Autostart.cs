using System;
using System.Security;
using System.Security.Principal;

namespace Tiler;

/// <summary>
/// Starts Tiler at logon through a Task Scheduler task with the highest run level: it comes up elevated
/// without a UAC prompt. Running the task by hand does the same, so an ordinary start can skip the prompt too.
/// Registering such a task takes administrator rights; querying and running it doesn't.
/// </summary>
internal static class Autostart
{
    const string TaskName = "Tiler";
    const int CreateOrUpdate = 6;
    const int LogonInteractiveToken = 3;

    /// <summary>The exe the task starts, or null when there is no task.</summary>
    public static string? RegisteredPath()
    {
        try
        {
            var task = Folder().GetTask(TaskName);
            return (string)task.Definition.Actions.Item(1).Path;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static bool IsRegisteredHere() =>
        string.Equals(RegisteredPath(), Environment.ProcessPath, StringComparison.OrdinalIgnoreCase);

    public static bool Enable()
    {
        try
        {
            string user = WindowsIdentity.GetCurrent().Name;
            Folder().RegisterTask(TaskName, Definition(user, Environment.ProcessPath!), CreateOrUpdate, null, null, LogonInteractiveToken);
            Log.Info($"Autostart registered for {Environment.ProcessPath}");
            return true;
        }
        catch (Exception e)
        {
            Log.Error("Could not register autostart", e);
            return false;
        }
    }

    public static bool Disable()
    {
        try
        {
            Folder().DeleteTask(TaskName, 0);
            Log.Info("Autostart removed");
            return true;
        }
        catch (Exception e)
        {
            Log.Error("Could not remove autostart", e);
            return false;
        }
    }

    /// <summary>Starts this exe elevated through the task, without a prompt. False when the task starts another exe or can't be run.</summary>
    public static bool TryRunElevated()
    {
        if (!IsRegisteredHere())
            return false;
        try
        {
            Folder().GetTask(TaskName).Run(null);
            return true;
        }
        catch (Exception e)
        {
            Log.Error("Could not run the autostart task", e);
            return false;
        }
    }

    static dynamic Folder()
    {
        dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!)!;
        service.Connect();
        return service.GetFolder(@"\");
    }

    /// <summary>
    /// The scheduler's defaults don't suit an app that runs all day: it would be stopped after three days,
    /// not start on battery and run at low priority.
    /// </summary>
    static string Definition(string user, string exe) => $"""
        <?xml version="1.0" encoding="UTF-16"?>
        <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
          <RegistrationInfo>
            <Description>Tiler: раскладка окон</Description>
          </RegistrationInfo>
          <Triggers>
            <LogonTrigger>
              <Enabled>true</Enabled>
              <UserId>{SecurityElement.Escape(user)}</UserId>
            </LogonTrigger>
          </Triggers>
          <Principals>
            <Principal id="Author">
              <UserId>{SecurityElement.Escape(user)}</UserId>
              <LogonType>InteractiveToken</LogonType>
              <RunLevel>HighestAvailable</RunLevel>
            </Principal>
          </Principals>
          <Settings>
            <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
            <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
            <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
            <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
            <Priority>4</Priority>
            <IdleSettings>
              <StopOnIdleEnd>false</StopOnIdleEnd>
              <RestartOnIdle>false</RestartOnIdle>
            </IdleSettings>
          </Settings>
          <Actions Context="Author">
            <Exec>
              <Command>{SecurityElement.Escape(exe)}</Command>
            </Exec>
          </Actions>
        </Task>
        """;
}
