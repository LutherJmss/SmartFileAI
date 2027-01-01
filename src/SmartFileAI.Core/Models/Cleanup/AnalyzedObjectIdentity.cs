namespace SmartFileAI.Core.Models.Cleanup;

public sealed record AnalyzedObjectIdentity(ulong VolumeSerialNumber, string FileIdHex)
{
    public bool IsValid => new FileObjectIdentity(VolumeSerialNumber, FileIdHex).IsValid;
    public FileObjectIdentity ToFileObjectIdentity() => new(VolumeSerialNumber, FileIdHex);
}
