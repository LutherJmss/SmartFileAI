namespace SmartFileAI.Core.Models.Enums;

/// <summary>
/// Persisted provenance of a quarantine record's kernel object identity (VolumeSerial + FileId).
/// Only identities captured directly from the verified source file handle at quarantine time grant
/// permanent-deletion eligibility; identities learned later from content matching remain valid for
/// legacy restore compatibility only.
/// </summary>
public enum QuarantineIdentityProvenance
{
    /// <summary>
    /// Unknown provenance (pre-identity 1R4 record or pre-upgrade historical database record).
    /// Restorable, but never eligible for irreversible permanent deletion (fail-closed).
    /// </summary>
    Unknown = 0,

    /// <summary>
    /// Captured directly from the open source file handle before moving into quarantine.
    /// </summary>
    CapturedAtQuarantine = 1,

    /// <summary>
    /// Learned later via content-hash matching during startup reconciliation or legacy restore.
    /// Usable for compatible restore only; never eligible for irreversible permanent deletion.
    /// </summary>
    LegacyContentBound = 2
}