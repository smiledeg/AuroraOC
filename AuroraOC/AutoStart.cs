using System.Diagnostics;

namespace AuroraOC;

/// <summary>
/// Registers / removes a Windows Task Scheduler logon task with highest
/// privileges, so the application starts elevated without a UAC prompt.
/// </summary>
internal static class AutoStart
{
    public const string TaskName = "AuroraOC_AutoStart";
    public const string AutoStartArgument = "--autostart";

    private static (int Code, string Output) Run(string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo("schtasks.exe", arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            if (p == null) return (-1, "无法启动 schtasks.exe");
            string stdout = p.StandardOutput.ReadToEnd();
            string stderr = p.StandardError.ReadToEnd();
            if (!p.WaitForExit(15000))
            {
                try { p.Kill(); } catch { }
                return (-2, "schtasks 超时");
            }
            return (p.ExitCode, (stdout + "\n" + stderr).Trim());
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }

    public static bool IsEnabled()
    {
        try
        {
            return Run($"/Query /TN \"{TaskName}\"") .Code == 0;
        }
        catch
        {
            return false;
        }
    }

    public static (bool Ok, string Message) Enable(string exePath)
    {
        try
        {
            string user = System.Security.Principal.WindowsIdentity.GetCurrent().Name;
            string tr = $"\\\"{exePath}\\\" {AutoStartArgument}";

            // Prefer an 8 second logon delay so the display driver / NVML are ready.
            string args = $"/Create /F /TN \"{TaskName}\" /TR \"{tr}\" /SC ONLOGON /RU \"{user}\" /RL HIGHEST /DELAY 0000:08";
            var r = Run(args);
            if (r.Code != 0)
            {
                // Some Windows builds reject /DELAY together with ONLOGON.
                string args2 = $"/Create /F /TN \"{TaskName}\" /TR \"{tr}\" /SC ONLOGON /RU \"{user}\" /RL HIGHEST";
                r = Run(args2);
            }
            if (r.Code == 0 && IsEnabled()) return (true, "");
            return (false, $"创建计划任务失败（schtasks 退出码 {r.Code}）");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public static (bool Ok, string Message) Disable()
    {
        try
        {
            var r = Run($"/Delete /TN \"{TaskName}\" /F");
            if (r.Code == 0 || !IsEnabled()) return (true, "");
            return (false, $"删除计划任务失败（schtasks 退出码 {r.Code}）");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }
}
