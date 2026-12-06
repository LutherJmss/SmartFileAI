namespace SmartFileAI.Core.Models;

/// <summary>
/// Kernel identity of one file object as reported by FILE_ID_INFO: the 64-bit volume serial number
/// and the 128-bit file identifier. A rename changes neither, so the identity survives a
/// quarantine or restore move and can be persisted to verify the same object after a restart.
/// </summary>
public readonly record struct FileObjectIdentity(ulong VolumeSerialNumber, string FileIdHex)
{
    public string VolumeSerialHex => VolumeSerialNumber.ToString("X16");

    public bool IsValid
    {
        get
        {
            string normalizedId = Normalize(FileIdHex);
            return VolumeSerialNumber != 0 && IsValidHex(normalizedId, 32) && !IsAllZero(normalizedId);
        }
    }

    public bool IsSameObject(FileObjectIdentity other)
        => VolumeSerialNumber == other.VolumeSerialNumber
            && string.Equals(Normalize(FileIdHex), Normalize(other.FileIdHex), StringComparison.Ordinal);

    public bool IsSameVolume(FileObjectIdentity other) => VolumeSerialNumber == other.VolumeSerialNumber;

    /// <summary>
    /// Parses a persisted pair. Returns null when either part is missing, incomplete, non-hex, or zero,
    /// which includes 1R4 records that predate object identity.
    /// </summary>
    public static FileObjectIdentity? FromPersisted(string? volumeSerialHex, string? fileIdHex)
    {
        string normalizedVolume = Normalize(volumeSerialHex ?? string.Empty);
        string normalizedFileId = Normalize(fileIdHex ?? string.Empty);
        if (!IsValidHex(normalizedVolume, 16)
            || !IsValidHex(normalizedFileId, 32)
            || !ulong.TryParse(normalizedVolume, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out ulong volume)
            || volume == 0
            || IsAllZero(normalizedFileId))
            return null;
        return new FileObjectIdentity(volume, normalizedFileId);
    }

    private static string Normalize(string hex) => (hex ?? string.Empty).Trim().ToUpperInvariant();

    private static bool IsValidHex(string value, int expectedLength)
    {
        if (value.Length != expectedLength) return false;
        foreach (char c in value)
        {
            if (!char.IsAsciiHexDigit(c)) return false;
        }
        return true;
    }

    private static bool IsAllZero(string value)
    {
        foreach (char c in value)
        {
            if (c != '0') return false;
        }
        return true;
    }
}