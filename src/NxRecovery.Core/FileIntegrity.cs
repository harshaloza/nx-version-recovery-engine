using System.Security.Cryptography;

namespace NxRecovery.Core;

public enum PartContainer { Unknown, OleCompound, SplmContainer }

public sealed record FileFingerprint(string Path, long Bytes, DateTime LastWriteUtc, string Sha256, PartContainer Container, string First8Hex);

/// <summary>Read-only file checks. Nothing here writes to the inspected file.</summary>
public static class FileIntegrity
{
    static readonly byte[] Ole = { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 };
    static readonly byte[] Splm = "SPLMSSTR"u8.ToArray();

    public static string Sha256(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        return Convert.ToHexString(SHA256.HashData(fs));
    }

    public static FileFingerprint Fingerprint(string path)
    {
        var fi = new FileInfo(path);
        var head = new byte[8];
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            _ = fs.Read(head, 0, 8);
        return new FileFingerprint(fi.FullName, fi.Length, fi.LastWriteTimeUtc, Sha256(path), Classify(head), Convert.ToHexString(head));
    }

    /// <summary>
    /// Container signature only (first 8 bytes). NX 10 and earlier write OLE compound files;
    /// NX 11+ (verified on NX 12.0.2) writes the SPLMSSTR container. This classifies; it never
    /// proves which release saved the part: the part's save history (read by NX 12) does that.
    /// </summary>
    public static PartContainer Classify(ReadOnlySpan<byte> head) =>
        head.StartsWith(Ole) ? PartContainer.OleCompound : head.StartsWith(Splm) ? PartContainer.SplmContainer : PartContainer.Unknown;

    /// <summary>Copies a file and proves the copy is byte-identical; the copy is marked read-only.</summary>
    public static string VerifiedCopy(string source, string destination, string expectedSha256)
    {
        if (File.Exists(destination)) throw new IOException("copy target already exists: " + destination);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(destination)!);
        File.Copy(source, destination, overwrite: false);
        string h = Sha256(destination);
        if (!string.Equals(h, expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new IOException($"copy verification failed for {destination}: {h} != {expectedSha256}");
        File.SetAttributes(destination, File.GetAttributes(destination) | FileAttributes.ReadOnly);
        return h;
    }
}
