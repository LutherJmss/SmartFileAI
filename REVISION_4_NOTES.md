# SmartFileAI Phase 7B-2B-1R4 Revision Notes

Baseline: 7B-2B-1R3 source ZIP (SHA-256 97bbd3ec36b4558f6b73618aa8d6dc87d4b4de1cc472a2e78cde3d829804bc31),
REVISION_3_MANIFEST_SHA256.txt (SHA-256 b4dd575342ec89f4c0e3996fe477b48209e00343a93a9c7bf4ec74fd6b2f2bbba).

## Change

- Added an application-level quarantine (isolation) service:
  - supported target: ordinary file on a local fixed volume, same-volume app quarantine directory;
  - source and destination identity checked with size + SHA-256 while holding the source open;
  - intent persisted before the move; status committed after the move; startup reconciliation
    handles crashes on both sides of both boundaries;
  - restore never overwrites: a same-name file at the original path produces Conflict and both
    files are preserved;
  - duplicate/concurrent requests are serialized and return the existing record, no second move.
- Added QuarantineItems table with in-place upgrade for old databases.
- Added QuarantineWindow (list original path/time/status; restore selected; 0-byte warning).
- Main window now exposes 移入隔离区 and 隔离区; old recycle/permanent-delete buttons, context
  menu items and Shift+Delete shortcut are removed.
- FileOperationService is fail-closed by default: direct calls to the old destructive entry are
  rejected unless a legacy test explicitly opts in with allowDestructiveOperations: true.
- Scanner, cleanup analyzer and file lists exclude the .smartfileai-quarantine directory.
- Added 15 quarantine regression tests; total 274 (259 baseline preserved).

## Limits

- Files only; no directories, permanent purge, auto-expiry or batch operations.
- Quarantine root is <volume>\.smartfileai-quarantine; if it cannot be created/written safely,
  the operation is refused and the file stays in place.
- Identity is full SHA-256; large-file quarantine/restore pays a full read cost.
- This round validates app-level recoverable quarantine; it does not fix Shell delete behavior
  and does not claim that quarantine frees disk space.

No Git push, no Release publication, no real AI call.
