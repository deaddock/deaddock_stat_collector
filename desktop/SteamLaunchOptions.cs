using System.Diagnostics;

internal static class SteamLaunchOptions
{
    internal static ProcessStartInfo Request(string steamExecutable)
    {
        return new ProcessStartInfo(steamExecutable, "steam://run/1422450//-condebug") { UseShellExecute = false };
    }
}
