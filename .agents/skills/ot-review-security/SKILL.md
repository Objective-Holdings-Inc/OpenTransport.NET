---
name: ot-review-security
description: Security review of auth, limits, frame and wire parsing, TLS and certificate validation, native interop and FFI code in this repo. Runs on a different model from the quality review.
---

# Security review

Run on the strongest available model, and always for changes to: certificate validation,
authentication, limits and fairness, any parser of untrusted bytes (frames, QPACK, varints,
capsules, MessagePack), native interop (`LibraryImport`, function pointers, handles, pinning
and lifetimes), and FFI.

Check: every length is bounded before allocation; every parser refuses malformed input rather
than guessing; no certificate or hostname check is disabled or weakened (a test certificate is
pinned by thumbprint, never trusted blindly); secrets never appear in logs, errors, URLs or
test fixtures; handles are released on every path (including cancellation); unmanaged memory
outlives every native use; no stringly-typed security decisions. A finding names the bytes or
state that triggers it, with a concrete fix. Findings, rounds and merging: `AGENTS.md`,
"Findings are fixed, not deferred".
