using System.Runtime.InteropServices;
using System.Security.Principal;

namespace Run;

// The process keeps the environment it started with, so a PATH entry added
// by an installer (or by editing the variables in Settings) is not seen by
// commands launched from here until the app restarts. Explorer avoids this by
// rebuilding its environment when Windows broadcasts WM_SETTINGCHANGE with
// "Environment"; this does the same.
internal static class EnvironmentRefresher
{
    public static void Refresh()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent(
                TokenAccessLevels.Query | TokenAccessLevels.Duplicate | TokenAccessLevels.Impersonate);

            // Builds the environment a new logon of this user would get:
            // system variables, then user variables, with the user's PATH
            // appended to the system PATH.
            if (!NativeMethods.CreateEnvironmentBlock(out var block, identity.Token, false))
                return;

            try
            {
                foreach (var (name, value) in ReadBlock(block))
                {
                    if (!string.Equals(Environment.GetEnvironmentVariable(name), value, StringComparison.Ordinal))
                        Environment.SetEnvironmentVariable(name, value);
                }
            }
            finally
            {
                NativeMethods.DestroyEnvironmentBlock(block);
            }
        }
        catch { }
    }

    private static List<(string Name, string Value)> ReadBlock(IntPtr block)
    {
        var result = new List<(string, string)>();
        var ptr = block;
        while (true)
        {
            var entry = Marshal.PtrToStringUni(ptr);
            if (string.IsNullOrEmpty(entry))
                break;
            ptr += (entry.Length + 1) * sizeof(char);

            // Skip the per-drive "=C:=C:\..." entries.
            int eq = entry.IndexOf('=', 1);
            if (eq <= 0 || entry[0] == '=')
                continue;
            result.Add((entry[..eq], entry[(eq + 1)..]));
        }
        return result;
    }
}
