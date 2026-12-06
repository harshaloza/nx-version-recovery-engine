using System.Diagnostics;
using Microsoft.Win32;
using NxRecovery.Contracts;

namespace NxRecovery.Core;

/// <summary>One installed NX version, as found on this machine.</summary>
public sealed record NxInstallation
{
    public NxVersion Version { get; init; }
    public string DisplayName { get; init; } = "";
    public string DisplayVersion { get; init; } = "";
    public string BaseDir { get; init; } = "";
    /// <summary>Folder holding run_journal.exe (NX 10: UGII, NX 12: NXBIN).</summary>
    public string BinDir { get; init; } = "";
    public string ManagedDir { get; init; } = "";
    public string RunJournal => Path.Combine(BinDir, "run_journal.exe");
    public string? ParasolidKernel { get; init; }
    public string? NxOpenVersion { get; init; }

    public bool IsUsable => File.Exists(RunJournal) && File.Exists(Path.Combine(ManagedDir, "NXOpen.dll"));
}

public static class NxInstallations
{
    static readonly string[] UninstallRoots =
    {
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
        @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"
    };

    /// <summary>Finds NX 10 and NX 12 from the Windows uninstall registry. Explicit base dirs override detection.</summary>
    public static IReadOnlyDictionary<NxVersion, NxInstallation> Detect(string? nx10BaseOverride = null, string? nx12BaseOverride = null)
    {
        var found = new Dictionary<NxVersion, NxInstallation>();
        if (nx10BaseOverride is not null) found[NxVersion.Nx10] = FromBase(NxVersion.Nx10, nx10BaseOverride, "override", "");
        if (nx12BaseOverride is not null) found[NxVersion.Nx12] = FromBase(NxVersion.Nx12, nx12BaseOverride, "override", "");

        foreach (var root in UninstallRoots)
        {
            using var key = Registry.LocalMachine.OpenSubKey(root);
            if (key is null) continue;
            foreach (var sub in key.GetSubKeyNames())
            {
                using var k = key.OpenSubKey(sub);
                var name = k?.GetValue("DisplayName") as string;
                var loc = k?.GetValue("InstallLocation") as string;
                var ver = k?.GetValue("DisplayVersion") as string ?? "";
                if (name is null || loc is null || !name.StartsWith("Siemens NX ", StringComparison.OrdinalIgnoreCase)) continue;
                NxVersion? v = ver.StartsWith("10.") ? NxVersion.Nx10 : ver.StartsWith("12.") ? NxVersion.Nx12 : null;
                if (v is null || found.ContainsKey(v.Value)) continue;
                found[v.Value] = FromBase(v.Value, loc.TrimEnd('\\'), name, ver);
            }
        }
        return found;
    }

    public static NxInstallation FromBase(NxVersion v, string baseDir, string displayName, string displayVersion)
    {
        string bin = Directory.Exists(Path.Combine(baseDir, "NXBIN")) && File.Exists(Path.Combine(baseDir, "NXBIN", "run_journal.exe"))
            ? Path.Combine(baseDir, "NXBIN") : Path.Combine(baseDir, "UGII");
        string managed = Path.Combine(bin, "managed");
        if (!Directory.Exists(managed)) managed = Path.Combine(baseDir, "UGII", "managed");
        string? ps = TryFileVersion(Path.Combine(bin, "pskernel.dll"));
        string? nxo = TryFileVersion(Path.Combine(managed, "NXOpen.dll"));
        return new NxInstallation
        {
            Version = v, DisplayName = displayName, DisplayVersion = displayVersion,
            BaseDir = baseDir, BinDir = bin, ManagedDir = managed, ParasolidKernel = ps, NxOpenVersion = nxo
        };
    }

    static string? TryFileVersion(string path)
    {
        try { return File.Exists(path) ? FileVersionInfo.GetVersionInfo(path).FileVersion : null; } catch { return null; }
    }
}
