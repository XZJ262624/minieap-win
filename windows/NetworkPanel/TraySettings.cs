using System;
using System.IO;
using Microsoft.Win32;

namespace MiniEapPanel
{
    enum StartupState { Off, On, Conflict, Unavailable }

    static class TraySettings
    {
        const string StartupKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string StartupName = "MiniEAPNetworkTray";
        const string Preferences = @"Software\MiniEAP\NetworkPanel";

        internal static string Command(string exe) { return "\"" + Path.GetFullPath(exe) + "\""; }

        internal static StartupState Classify(object value, string exe)
        {
            if (value == null) return StartupState.Off;
            return String.Equals(value as string, Command(exe), StringComparison.OrdinalIgnoreCase)
                ? StartupState.On : StartupState.Conflict;
        }

        static StartupState State(RegistryKey key, string exe)
        {
            if (key == null) return StartupState.Off;
            object value = key.GetValue(StartupName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (value == null && Array.Exists(key.GetValueNames(), n => n.Equals(StartupName, StringComparison.OrdinalIgnoreCase)))
                return StartupState.Conflict;
            return Classify(value, exe);
        }

        internal static StartupState GetStartup(string exe)
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(StartupKey)) return State(key, exe);
            }
            catch (Exception) { return StartupState.Unavailable; }
        }

        internal static bool SetStartup(string exe, bool enable)
        {
            try
            {
                using (var key = Registry.CurrentUser.CreateSubKey(StartupKey))
                {
                    StartupState state = State(key, exe);
                    if (state == StartupState.Conflict) return false;
                    if (enable && state == StartupState.Off)
                        key.SetValue(StartupName, Command(exe), RegistryValueKind.String);
                    if (!enable && state == StartupState.On) key.DeleteValue(StartupName);
                    return State(key, exe) == (enable ? StartupState.On : StartupState.Off);
                }
            }
            catch (Exception) { return false; }
        }

        internal static bool RecoveryEnabled(bool proxy)
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(Preferences))
                    return key != null && Object.Equals(key.GetValue(proxy ? "RecoverProxy33" : "RecoverCampus33"), 1);
            }
            catch (Exception) { return false; }
        }

        internal static bool SetRecovery(bool proxy, bool enable)
        {
            try
            {
                using (var key = Registry.CurrentUser.CreateSubKey(Preferences))
                    key.SetValue(proxy ? "RecoverProxy33" : "RecoverCampus33", enable ? 1 : 0, RegistryValueKind.DWord);
                return true;
            }
            catch (Exception) { return false; }
        }

        internal static bool Notifications()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(Preferences))
                    return key == null || !Object.Equals(key.GetValue("Notifications"), 0);
            }
            catch (Exception) { return true; }
        }

        internal static bool SetNotifications(bool enable)
        {
            try
            {
                using (var key = Registry.CurrentUser.CreateSubKey(Preferences))
                    key.SetValue("Notifications", enable ? 1 : 0, RegistryValueKind.DWord);
                return true;
            }
            catch (Exception) { return false; }
        }
    }
}
