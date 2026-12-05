# SmartFileAI Phase 7B-2B-1R2 Revision Notes

Baseline: 7B-2B-1R source ZIP (SHA-256 7ec71f967947d2ec026d4dc810fe1e8e04c49de2ad9558b3b951307d2bb0c0da),
70-file SOURCE_MANIFEST_SHA256.txt (SHA-256 9e7da83fb954e2946e327c4b393f9f7c4c5f30ac2af9ae907f90a8d63f6a70e0).

## Change

- Added a pre-flight volume check before any side-effecting Shell call:
  subst/alias mappings, network redirectors, removable/non-fixed volumes, folder-mounted
  volumes, unsupported device paths and inspection failures are rejected with the original
  file untouched.
- Recycle success now requires per-item proof from IFileOperationProgressSink.PostDeleteItem:
  the callback must fire, its HRESULT must be non-negative, and psiNewlyCreated must be
  non-null (the item's Recycle Bin location). HRESULT success and the original path
  disappearing are no longer sufficient.
- Outcome unknown (operation may have happened but recycling cannot be proven) is a distinct
  result; the UI and audit log mark it for verification and never claim success or preservation.
- Rejection reasons flow to the UI and OperationLogs; the index row is retained on rejection.
- Added SMARTFILEAI_DB_PATH environment override for isolated acceptance databases.
- Added 15 regression tests; total 250 (235 baseline preserved).

No Git push, no Release publication, no real AI call.
