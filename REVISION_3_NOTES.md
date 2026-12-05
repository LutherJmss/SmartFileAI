# SmartFileAI Phase 7B-2B-1R3 Revision Notes

Baseline: 7B-2B-1R2 source ZIP (SHA-256 f90595d1cd7b62b85dffa6b54f1a0435b525b3cb24515961e02765067462ea90),
REVISION_2_MANIFEST_SHA256.txt (SHA-256 7b5b4472f86d377761d6390940e799242a00eb2f88765bbcdac9ac8402067dd4).

## Change

- IFileOperationProgressSink::PreDeleteItem now inspects TSF_DELETE_RECYCLE_IF_POSSIBLE (0x80).
  If the flag is absent, the sink returns E_ABORT before the delete begins; the service reports
  RecycleUnsupported and preserves the file/index.
- Added a file-level pre-deletion policy/capacity guard:
  - reads the per-volume Explorer BitBucket NukeOnDelete and MaxCapacity values;
  - rejects disabled bins, zero/unknown capacity, unreadable policy, unreadable item size,
    and items larger than the configured bin capacity before any Shell call.
- PostDeleteItem.psiNewlyCreated remains the post-deletion proof; a null value is
  RecycleOutcomeUnknown, never success.
- Added 9 regression tests; total 259 (250 baseline preserved).

Observed limitation: Windows Shell set TSF_DELETE_RECYCLE_IF_POSSIBLE for a 2 MiB file with a
1 MiB bin capacity and then permanently deleted it. The PreDelete flag is therefore necessary
but not a formal guarantee; the capacity/policy guard is what protects that detectable branch.
Residual non-detectable cases remain post-hoc only, so the acceptance verdict is BLOCKED.

No Git push, no Release publication, no real AI call.
