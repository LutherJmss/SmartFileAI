namespace SmartFileAI.Core.Models;

/// <summary>
/// Kernel identity of one file object as reported by FILE_ID_INFO: the 64-bit volume serial number
/// and the 128-bit file identifier. A rename changes neither, so the identity survives a
/// quarantine or restore move and can be persisted to verify the same object after a restart.
/// </summary>
public readonly record struct FileObjectIdentity(ulong VolumeSerialNumber, string FileIdHex)
{
    public string VolumeSerialHex => VolumeSerialNumber.ToString("X16");

    public bool IsSameObject(FileObjectIdentity other)
        => VolumeSerialNumber == other.VolumeSerialNumber
            && string.Equals(Normalize(FileIdHex), Normalize(other.FileIdHex), StringComparison.Ordinal);

    public bool IsSameVolume(FileObjectIdentity other) => VolumeSerialNumber == other.VolumeSerialNumber;

    /// <summary>
    /// Parses a persisted pair. Returns null when either part is missing or malformed, which is the
    /// normal state of a 1R4 record that predates object identity.
    /// </summary>
    public static FileObjectIdentity? FromPersisted(string? volumeSerialHex, string? fileIdHex)
    {
        if (!ulong.TryParse(volumeSerialHex, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out ulong volume)
            || string.IsNullOrWhiteSpace(fileIdHex) || Normalize(fileIdHex).Length != 32)
            return null;
        return new FileObjectIdentity(volume, Normalize(fileIdHex));
    }

    private static string Normalize(string hex) => (hex ?? string.Empty).Trim().ToUpperInvariant();
}
