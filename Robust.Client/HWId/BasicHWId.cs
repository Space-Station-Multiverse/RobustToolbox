using System;
using System.IO;
using System.Security.Cryptography;
using Microsoft.Win32;
using Robust.Client.Utility;
using Robust.Shared.IoC;
using Robust.Shared.Network;

namespace Robust.Client.HWId;

internal sealed partial class BasicHWId : IHWId
{
    [Dependency] private IGameControllerInternal _gameController = default!;

    public const int LengthHwid = 32;

    public byte[] GetLegacy()
    {
        if (OperatingSystem.IsBrowser())
            return GetBrowserHWid();
        if (OperatingSystem.IsWindows())
            return GetWindowsHWid("Hwid");
        else
            return GetFileHWid(true); // Technically this was never supported for legacy upstream, but no reason not to add it while MV hasn't done modern version yet

        return [];
    }

    public byte[] GetModern()
    {
        byte[] raw;

        if (OperatingSystem.IsBrowser())
            raw = GetBrowserHWid();
        else if (OperatingSystem.IsWindows())
            raw = GetWindowsHWid("Hwid2");
        else
            raw = GetFileHWid(false);

        return [0, .. raw];
    }

    /// <summary>Browser WASM has no persistent user-data directory for a .hwid file; for now, testing with
	/// a per-session id (the server only needs the 33-byte payload to be consistent per login).</summary>
    private static byte[] GetBrowserHWid()
    {
        var id = new byte[LengthHwid];
        RandomNumberGenerator.Fill(id);
        return id;
    }

    private static byte[] GetWindowsHWid(string keyName)
    {
        const string wizDenkeyPath = @"HKEY_CURRENT_USER\SOFTWARE\Space Wizards\Robust";
        const string multiverseKeyPath = @"HKEY_CURRENT_USER\SOFTWARE\SSMV\Robust";

        // Prefer MV key if it exists
        var regKey = Registry.GetValue(multiverseKeyPath, keyName, null);
        if (regKey is byte[] { Length: LengthHwid } bytesMV)
            return bytesMV;

        // If not, fallback to wizden:
        regKey = Registry.GetValue(wizDenkeyPath, keyName, null);
        if (regKey is byte[] { Length: LengthHwid } bytesWizDen)
            return bytesWizDen;

        // No hwid at all, write to MV:
        var newId = new byte[LengthHwid];
        RandomNumberGenerator.Fill(newId);
        Registry.SetValue(
            multiverseKeyPath,
            keyName,
            newId,
            RegistryValueKind.Binary);

        return newId;
    }

    private byte[] GetFileHWid(bool legacy)
    {
        var path = UserDataDir.GetRootUserDataDir(_gameController);
        var hwidPath = Path.Combine(path, ".hwid");

        if (legacy)
            hwidPath += "-legacy";

        var value = ReadHWidFile(hwidPath);
        if (value != null)
            return value;

        value = RandomNumberGenerator.GetBytes(LengthHwid);
        File.WriteAllBytes(hwidPath, value);

        return value;
    }

    private static byte[]? ReadHWidFile(string path)
    {
        try
        {
            var value = File.ReadAllBytes(path);
            if (value.Length == LengthHwid)
                return value;
        }
        catch (FileNotFoundException)
        {
            // First time the file won't exist.
        }

        return null;
    }
}
