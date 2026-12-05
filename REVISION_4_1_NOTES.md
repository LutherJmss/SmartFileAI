# SmartFileAI R4.1 Revision Notes

Baseline: 1R4 source ZIP (SHA-256 8fbf2423747e0c7e479fe1f06ad8a2647983b5f5cba3832cecf95266b41e11e3),
REVISION_4_MANIFEST_SHA256.txt (95 records). The GitHub dev commit ecf755b carries the same content
(differences against the ZIP are line endings only).

## Change

- Quarantine and restore now move the file through one verified, still-held object handle
  (`VerifiedFileMove`): the same handle carries validation, content hashing, the rename and the check
  after it. No path is resolved a second time and there is no fallback to a path string, a copy, a
  Shell call or a permanent delete.
- The source is opened with DELETE access and shares reading only, so between validation and rename
  no other process can write, delete, move or replace the object. A sharing conflict is reported as
  such and nothing is persisted. The quarantine directory is only created after the object has been
  verified.
- The rename is issued through `NtSetInformationFile(FileRenameInformation)` relative to a held
  directory handle on the same volume, never replacing an existing name. The target directory is
  validated through that handle first: a real directory, not a reparse point, at the expected path,
  on the object's volume. Held without delete sharing, it cannot be renamed or deleted meanwhile.
- The volume serial number and the 128-bit kernel file id (`FILE_ID_INFO`) of the object are persisted
  (`QuarantineItems.VolumeSerial`, `FileId`). Restore, reconciliation and the post-move check compare
  object identity first and SHA-256 content second.
- Records written by 1R4 have no object identity. They are verified by content; once verified the
  kernel identity is bound to the record. If the content does not match, the record stays
  NeedsReview and nothing is moved.
- Volumes whose file system provides no kernel file id are refused before anything is created or
  persisted: stable object identity cannot be guaranteed there. On this machine exFAT answered
  ERROR_INVALID_PARAMETER to the file id query; NTFS is verified, ReFS exposes the same API but
  could not be exercised here.
- The production fault hook is a no-op. The application no longer reads SMARTFILEAI_QUARANTINE_FAULT
  and has no fault-injection exit path. Tests and the separate fault host pass hooks explicitly;
  `tests/SmartFileAI.QuarantineFaultHost` terminates its own process after the move for real-machine
  acceptance and is referenced by nothing in the product.
- Added 18 regression tests; total 292 (274 baseline preserved).

## Limits

- Files only; no directories, permanent purge, auto-expiry or batch operations.
- While a file is being verified its handle denies writers and deleters; readers that do not share
  delete cannot open it either. Large files extend this window by the time a full read takes.
- Identity uses the kernel file id plus a full SHA-256; quarantine, restore and each reconciliation
  read the whole file.
- Quarantine is refused on file systems without kernel file ids (exFAT on this machine). 1R4 records
  on such a volume stay restorable through content verification.
- This round validates the application-level recoverable quarantine; it does not change Shell delete
  behavior and does not claim that quarantine frees disk space.

No Git push, no Release publication, no real AI call.
