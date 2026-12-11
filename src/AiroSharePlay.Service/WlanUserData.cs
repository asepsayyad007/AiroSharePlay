// SPDX-License-Identifier: GPL-2.0-only
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace NekoDrop.Service;

/// <summary>
/// Keeps the sign-in of an 802.1X (enterprise) network with its profile (#334).
/// Windows files the user name and password a person typed under the profile's own
/// ID: HKCU\Software\Microsoft\Wlansvc\UserData\Profiles\{profile ID}, encrypted. A profile
/// put back on a new WLAN interface gets a new ID, so Windows found no sign-in and
/// asked again after every hand-back. The encrypted data moves to the new ID as it is:
/// it is never decrypted, and it never leaves that user's registry.
/// </summary>
static class WlanUserData
{
    const string ProfilesKey = @"Software\Microsoft\Wlansvc\UserData\Profiles";

    /// <summary>Whether the profile signs in with 802.1X.</summary>
    internal static bool Enterprise(string xml)
    {
        try
        {
            return System.Xml.Linq.XDocument.Parse(xml).Descendants()
                .Any(e => e.Name.LocalName == "useOneX" && e.Value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// Moves the sign-in from one profile ID to another for every signed-in user. Returns
    /// for how many. It runs as each user, not as SYSTEM: the keys are the user's own, and
    /// a registry link planted there must not lead SYSTEM's writes anywhere else.
    /// </summary>
    public static int Move(Guid from, Guid to)
    {
        if (from == to) return 0;
        int moved = 0;
        foreach (var token in UserTokens())
            using (token)
            {
                try
                {
                    using var user = new WindowsIdentity(token.DangerousGetHandle());
                    if (user.User?.Value is not { } sid) continue;
                    if (WindowsIdentity.RunImpersonated(token, () =>
                        {
                            using var profiles = Registry.Users.OpenSubKey(sid + "\\" + ProfilesKey, writable: true);
                            return profiles is not null && MoveKey(profiles, from, to);
                        })) moved++;
                }
                catch (Exception) { /* this user is asked to sign in again, as before */ }
            }
        return moved;
    }

    /// <summary>The old key goes only once the new one reads back the same. A sign-in already under the new ID is kept.</summary>
    internal static bool MoveKey(RegistryKey profiles, Guid from, Guid to)
    {
        string source = from.ToString("B").ToUpperInvariant(), target = to.ToString("B").ToUpperInvariant();
        using (var old = profiles.OpenSubKey(source))
        {
            if (old is null || old.ValueCount == 0) return false;
            using (var present = profiles.OpenSubKey(target))
                if (present is { ValueCount: > 0 }) return false;
            using var fresh = profiles.CreateSubKey(target);
            foreach (var name in old.GetValueNames())
            {
                var value = old.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames)!;
                fresh.SetValue(name, value, old.GetValueKind(name));
                if (value is byte[] bytes && !(fresh.GetValue(name) is byte[] copy && copy.AsSpan().SequenceEqual(bytes))) return false;
            }
            if (old.SubKeyCount != 0) return true;
        }
        profiles.DeleteSubKey(source, throwOnMissingSubKey: false);
        return true;
    }

    static List<SafeAccessTokenHandle> UserTokens()
    {
        var result = new List<SafeAccessTokenHandle>();
        if (!WTSEnumerateSessions(IntPtr.Zero, 0, 1, out var list, out var count)) return result;
        try
        {
            int size = Marshal.SizeOf<SessionInfo>();
            for (int i = 0; i < count; i++)
            {
                // Sessions with nobody signed in have no token.
                if (WTSQueryUserToken(Marshal.PtrToStructure<SessionInfo>(list + i * size).Id, out var token)) result.Add(token);
                else token.Dispose();
            }
        }
        finally { WTSFreeMemory(list); }
        return result;
    }

    internal static List<string> SelfTest()
    {
        var failures = new List<string>();
        void Check(bool ok, string why) { if (!ok) failures.Add("802.1X sign-in: " + why); }

        const string ns = "http://www.microsoft.com/networking/WLAN/profile/v1";
        Check(Enterprise($"<WLANProfile xmlns='{ns}'><MSM><security><authEncryption><useOneX>true</useOneX></authEncryption></security></MSM></WLANProfile>"),
              "an enterprise profile is recognized");
        Check(!Enterprise($"<WLANProfile xmlns='{ns}'><MSM><security><authEncryption><useOneX>false</useOneX></authEncryption></security></MSM></WLANProfile>") &&
              !Enterprise("not xml"), "other profiles are left alone");

        // A scratch key of its own; Windows' real one is not touched.
        var scratch = @"Software\nekodrop-selftest-" + Guid.NewGuid().ToString("N");
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), c = Guid.NewGuid();
        try
        {
            using var profiles = Registry.CurrentUser.CreateSubKey(scratch);
            byte[]? Data(Guid id)
            {
                using var key = profiles.OpenSubKey(id.ToString("B"));
                return key?.GetValue("MSMUserData") as byte[];
            }
            void Put(Guid id, byte[] data)
            {
                using var key = profiles.CreateSubKey(id.ToString("B"));
                key.SetValue("MSMUserData", data, RegistryValueKind.Binary);
            }
            Put(a, [1, 2, 3]);
            Check(MoveKey(profiles, a, b) && Data(b) is [1, 2, 3] && Data(a) is null, "it follows the profile to its new ID");
            Check(!MoveKey(profiles, a, b) && Data(b) is [1, 2, 3], "nothing to move changes nothing");
            Put(c, [9]);
            Check(!MoveKey(profiles, b, c) && Data(c) is [9] && Data(b) is [1, 2, 3], "a newer sign-in is not overwritten");
        }
        catch (Exception e) { Check(false, e.Message); }
        finally { Registry.CurrentUser.DeleteSubKeyTree(scratch, throwOnMissingSubKey: false); }
        return failures;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SessionInfo
    {
        public uint Id;
        public IntPtr Station;
        public int State;
    }

    [DllImport("wtsapi32.dll", EntryPoint = "WTSEnumerateSessionsW", SetLastError = true)]
    static extern bool WTSEnumerateSessions(IntPtr server, uint reserved, uint version, out IntPtr sessions, out uint count);
    [DllImport("wtsapi32.dll")] static extern void WTSFreeMemory(IntPtr memory);
    [DllImport("wtsapi32.dll", SetLastError = true)] static extern bool WTSQueryUserToken(uint session, out SafeAccessTokenHandle token);
}
