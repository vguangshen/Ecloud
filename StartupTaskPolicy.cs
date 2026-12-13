using System;
using System.Xml;

namespace EcloudKeepAlive
{
    internal static class StartupTaskPolicy
    {
        internal const int S4U = 2;
        internal const int BootTrigger = 8;

        internal static void ConfigureBoot(dynamic definition, string account, string path)
        {
            Configure(definition.Settings);
            definition.RegistrationInfo.Description = "移动云电脑保活：开机后台运行，登录后交给托盘";
            definition.Principal.UserId = account;
            definition.Principal.LogonType = S4U;
            definition.Principal.RunLevel = 0;
            definition.Triggers.Create(BootTrigger).Enabled = true;
            dynamic action = definition.Actions.Create(0);
            action.Path = path;
            action.WorkingDirectory = System.IO.Path.GetDirectoryName(path);
            action.Arguments = "--boot";
        }

        internal static void Configure(dynamic settings)
        {
            settings.Enabled = true;
            settings.StartWhenAvailable = true;
            settings.AllowDemandStart = true;
            // A continuously running tray app must not inherit Task Scheduler's 72-hour limit.
            settings.ExecutionTimeLimit = "PT0S";
            settings.DisallowStartIfOnBatteries = false;
            settings.StopIfGoingOnBatteries = false;
            settings.RestartInterval = "PT1M";
            settings.RestartCount = 3;
            settings.MultipleInstances = 2; // TASK_INSTANCES_IGNORE_NEW
        }

        internal static bool HasUnlimitedExecutionTime(string duration)
        {
            if (string.IsNullOrWhiteSpace(duration)) return false;
            try { return XmlConvert.ToTimeSpan(duration) == TimeSpan.Zero; }
            catch (FormatException) { return false; }
        }
    }
}
