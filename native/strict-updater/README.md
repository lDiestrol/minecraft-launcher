# Strict native updater (Velopack 1.2.161)

This directory contains a source patch, a pinned build identity, the local build recipe,
and packaging tests. It is not a replacement storage/update architecture. Current
qualification and remaining gates are recorded in `docs/PROJECT_LEDGER.md`.

## Current qualification: BLOCKED (R01.2.1, 2026-10-31)

Windows implicit logging is console-only: default is None, with no path helper
calls. Explicit --log accepts only a new absolute local file with checked
non-reparse parents held without DELETE sharing. The file denies WRITE/DELETE
sharing. No append, rotation, parent creation or alternate destination is used.
Writer/flush failures prevent success; finish/Drop close the file on error.
Explicit log within a mutating App may intentionally block that operation; choose
a durable path outside App. Installed uninstall/restart logging is NOT RUN.

Original R01.2 isolation FAIL / original-state INCONCLUSIVE and its evidence are
preserved. The new D: test sequence stopped after external watcher events for
LocalAppData/Microsoft/PowerShell/StartupProfileData-NonInteractive. Kernel PID
attribution is unavailable. Velopack hashes did not change. The event is not proof
that updater wrote the cache, and was not waived. Remaining logging/native/SDK/
package/full regression tests are NOT RUN. No qualification PASS is claimed.

## Native contract

Base source: `92d6a1c91716729d449034df5c50307dcce39493`.
`velopack-1.2.161.patch` changes Windows locator construction to return `Result`,
propagates it through every `new_with_manifest` caller, and removes both the
LocalAppData copy and the custom-cache-to-default-cache fallback. These errors are
unconditional: there is no switch to re-enable the old behavior.

`patch` now uses its supplied root/cache context and fails if that installation
cannot be located; it does not substitute OS TEMP. Windows patch/apply hold checked
non-reparse directory objects without DELETE sharing. Apply does not self-elevate
when root access is lost. Package ID mismatch, payload traversal/Windows symlink
entries, updater synchronization and stub extraction failures propagate as errors.
The one-byte CreateNew/delete-on-close probe also checks write/flush errors without
truncating an existing fixed-name probe.

This generic native CLI does not replace Launcher installation authority: R01 still
checks its product, records, registration, locator and actual App before dispatch.
Required registry/updater/stub/updated-hook failures propagate. Advisory obsolete
hook, shell presentation and owned-backup cleanup remain best effort. This is not
an atomic update transaction. A late Apply failure can leave synthetic App
changes and returns failure; rollback is not claimed.

## Build and provenance

`identity.json` is an audit manifest, not runtime authority. The production policy
uses the SHA-256 and length compiled into `StrictUpdaterIdentity.cs`.

Final icon-normalized Update.exe: 5,342,720 bytes, SHA-256
`FB62668CB184757082A15844205509695ED7AD5F7A79426040D333A8ECFD3642`.
Rust/Cargo 1.99.1, target `x86_64-pc-windows-msvc`; LLVM/LLD 23.1.4;
Microsoft CRT 14.44.17.14 payloads and Windows SDK 10.0.26100.
Tool/download digests are in `toolchain-lock.json`; complete build arguments and
raw digest are in `identity.json`. External Cargo dependency versions are unchanged;
workspace version stamping changes `0.0.0-local` to `1.2.161`.

Executed recipe: Build-Native.ps1, with Cargo/cache/target/TEMP on
D:/LauncherBuild/R012. Existing C:/LauncherR01/artifacts/r012/tools are read only.
No-hardlinks source clone has the pinned base, core.autocrlf=false and this patch.
Verify-Source.py includes newly added untracked source in complete patch comparison.
Build-Local.ps1 no longer writes former C: caches: it delegates to D: and refuses
continuation while TESTING-BLOCKED.json exists. Do not remove incident evidence or
resume native tests in this task. Its delegation guard itself was not executed.

All changed Rust files passed rustfmt 1.99.1 with rustfmt-strict.toml, a stable
subset of upstream options, not whole-upstream nightly formatting. Updater, Setup
and Stub compile; Setup/Stub were not executed. Icon ResourceTool uses pinned vpk
1.2.161 dependencies on D:, and repeated icon normalization is byte-identical.
Executed arguments/exits are saved in D:/LauncherBuild/R012/artifacts/provenance.json
and native-build-a/b.json. Working disk preflight and minimum 6 GiB reserve are
required before the recorded recipe. No existing ACL/global environment changes.

R01.2.1 reproducibility was checked with two completed binary compilations using the same
pinned toolchain/dependency cache (the second forced by a timestamp-only touch).
The Build-Local delegation guard was not replayed after the stop condition. Historical R01.2 initial
`/Brepro /timestamp:0` builds still varied in their CodeView GUID; the final bin-only
`-Clink-arg=/debug:none` removes that nonshipping debug record. Code/data comparisons
and both attempts are retained. An independent clean machine build is NOT RUN.
The earlier GNU ABI experiment is not a shipping binary. xwin's final alias creation
failed without symlink privilege; the verified physical headers/libs used here were
already extracted and builds succeeded without that alias or a privilege change.

## SDK and packaging boundary

`StrictUpdateManager` keeps a verified READ-only/no-WRITE/no-DELETE updater handle
for all SDK Download activity, including actual native delta execution. SDK's
best-effort Squirrel.exe overwrite therefore fails without changing that object.
A successful download additionally requires an independently checked full package,
unique canonical updater entry and manifest. Cached packages are checked before the
SDK's early-return path; Apply reopens and pins both the native binary and package
through process creation. A stock updater fails before SDK Download begins.

Native delta reconstruction can produce different ZIP compression bytes from the
published full. Only a successful SDK checksum-verified delta invocation with a
verified base may create an in-memory binding to the reconstructed container's
actual digest, after updater/manifest verification. That binding is rechecked before
Apply. It is never inferred from an arbitrary cache file, never persisted as an
untrusted receipt, and is lost on restart: a cached reconstructed ZIP whose digest
does not equal the published full then remains blocked. Resumable cross-session
delta provenance is not implemented.

The release script requires an explicit strict binary and the hash-pinned official
vpk archive. `scripts/strict-updater-package.py prepare` uses verified archive bytes
to create a fresh private vpk tree, replacing only its private x64 helper. `verify`
checks actual full packages, Portable.zip and the Setup embedded nupkg. Every delta
is reconstructed by the real strict binary in a fresh synthetic root, then its
file contents and updater are compared to the target full. No Setup is executed.
Malformed/ambiguous paths, diagnostic EXEs and private certificate bundles are
rejected. Source defaults cannot silently choose a stock helper.

```powershell
python -B native/strict-updater/tests/test_packaging.py
```

Tests require LAUNCHER_R012_WORKSPACE=D:/LauncherBuild/R012, R012_VPK_ARCHIVE
pointing to the readonly pinned archive, native-output/Update.exe and
tools/stock-update_x64.exe. Synthetic roots are exclusively under sdk-tests;
missing inputs fail, rather than being counted as mock successes. Managed tests use
the real SDK, including native delta; the Apply dispatch seam records creation
arguments without updating an installed Launcher. Separate portable fixtures execute
real native Apply. The production release script itself was not run in this task;
only historical R01.2 harmless synthetic vpk inputs were packaged. R01.2.1 package
and SDK execution stopped before reaching those checks.

## Qualification boundaries

Custom Apply/delta admission in `UpdateInstallation.EnsureNativePathsSafe` remains
blocked. Missing physical disk-full/detach coverage is not replaced with sharing-error
tests. D: is a new logical NTFS partition sharing the system physical disk, not a disposable fault volume. FilesystemWatcher proves no observed mutations for
the tested unique LocalAppData IDs, not the absence of every failed syscall.
Native Rust unit testing was scoped to `--lib strict_`; the initially attempted
upstream integration-test compile failed on private `download` module imports and
is retained, not reported as a complete upstream test pass.

First stock v0.6.0 transition remains blocked: the old managed SDK may relocate
before the new package is used, and the ordinary native obsolete hook can execute
that old SDK again. Merely shipping a strict Squirrel.exe in a full package does not
solve this. The minimal next bootstrap to review is an explicit verified staging
entry that authenticates the old App/data, keeps the old launcher closed, invokes
the strict updater with explicit paths, and exposes existing internal `PostOnly`
hook mode instead of running the old obsolete hook. Updater synchronization must
precede new post-hook code. This entry/ordering change is not implemented or claimed
safe here; installed bootstrap/full/delta/restart/data-preservation E2E needs a
separate authorization. No automatic replacement/reinstall/migration is performed.

CI provisioning of the exact pinned binary/tool archive is still required. The
existing package workflow does not supply the new mandatory inputs and is blocked;
it must not be bypassed with the stock tool. Native source/SDK maintenance and all
remaining qualification gates require independent Code Review before release.
