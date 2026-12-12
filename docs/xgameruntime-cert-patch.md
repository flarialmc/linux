# xgameruntime certificate crash patch

## Symptom

Selecting Play > Servers closes Minecraft and opens Wine's crash debugger console:

```
wine: Unhandled page fault on read access to 0000000000000020 at address 000000007709E248 ... starting debugger...
```

Flarial's crash log reports exception `0xC0000005` in `xgameruntime.dll` at RVA `0xE248`.

## Cause

The GDK-Proton-xuser builtin `xgameruntime.dll` contains `httpclient_ObtainSecurityInformationForUrl`, which queries the server certificate:

```c
WinHttpQueryOption(..., WINHTTP_OPTION_SERVER_CERT_CONTEXT (0x4e), ...)
```

When this query fails:

1. The function checks `GetLastError()` at virtual address `0x1000E880`. If `LastError <= 0`, execution jumps to `0x1000EB72`.
2. At `0x1000EB72`, `je 1000e233` sends `LastError == 0` back into the success branch with a NULL certificate pointer.
3. At `0x1000E248`, `mov r9, [rdx+0x20]` reads through the NULL pointer and faults.

Engines native18 and native20 have identical binary bytes for this library (SHA-256 `f1d5569ce40ab9b973336a5f3cf2e65b367dc535029d243e3850748b16ceb47e`). The addresses in this document are from that build.

Engines native21 and native22 share a rebuilt library (SHA-256 `c10640da818033598d67a5548b124ee810da153c716614f41cd43c10c0c9c344`), where the same jump is at file offset `0xEB32` (virtual address `0x1000EB32`, error exit `0x1000E854`).

Engine native31 ships a stripped rebuild (SHA-256 `594ed109e3a4d88c89543564c03daee43d61dcf0d96bc305795fd7ede11ca2bc`), where `.text` starts at file offset `0x400` (VMA `0x10001000`), the fault is at `0x1000ED28`, the jump is at file offset `0xEA52` (VMA `0x1000F652`), and the error exit is at `0x1000F374`.

## Fix

At file offset `0xEB72` (native18/20), `0xEB32` (native21/22), or `0xEA52` (native31), replace `0F 84 BB F6 FF FF` with `0F 84 1C FD FF FF`. The displacement is relative and `httpclient_ObtainSecurityInformationForUrl` has identical internal layout across these builds, so the 6 patch bytes are the same.

This routes the zero-error failure to the error exit at `0x1000E894`, setting HRESULT `0x80070000` and proceeding through normal request cleanup (`httpclient_CloseRequest`). The game handles the return as a failed URL security check; at worst, a server banner or icon fails to load.

## Location and hook

Wine loads this builtin from the engine directory rather than the Wine prefix's `system32` copy (confirmed via `/proc/<pid>/maps`):

```
<engine>/files/lib/wine/x86_64-windows/xgameruntime.dll
```

`PrefixManager.PatchEngineXgameruntime()` patches this binary at the start of `EnsureSetupAsync` on every launch and inside `RefreshEngineDlls`.

Symlinks are resolved before opening the file. An engine seeded from a BedrockOnLinux installation is patched in place, fixing the crash for BedrockOnLinux as well.

## Safety

- **Guards**: the file is modified only if its full SHA-256 matches a build in `XgrBuilds` and the 6 bytes at that build's offset match `XgrOrig`.
- **Idempotency**: if `XgrPatch` is already present at a build's offset and restoring `XgrOrig` there gives that build's SHA-256, the file is left untouched.
- **Atomic write**: the patched data is written to a temporary file (`.tmp-<guid>`) in the same directory and renamed over the original.
- **Fail-safe**: errors are caught and logged without aborting launch.
- **Log entries**: recorded in `~/.local/share/Flarial/Linux/logs/launch.log`:
  - `xgameruntime patch: applied`
  - `xgameruntime patch: already applied`
  - `xgameruntime patch: unknown hash <sha>`
  - `xgameruntime patch: failed <msg>`

## Self-test

Run `--selftest-engine` with `FLARIAL_TEST_XGR` pointing to a copy of the DLL:

```sh
FLARIAL_TEST_XGR=<path-to-dll-copy> Flarial.Launcher --selftest-engine
```

Verify the 6 patched bytes with `xxd`:

```sh
xxd -s 0xea52 -l 6 <path-to-dll-copy>   # native31; use 0xeb32 for native21/22, 0xeb72 for native18/20
```

Expected output (native31):

```
0000ea52: 0f84 1cfd ffff
```

## New engine builds

If an updated engine changes `xgameruntime.dll`, the SHA-256 check fails, logs `xgameruntime patch: unknown hash <sha>`, and makes no changes.

To support the new build:
1. Disassemble `httpclient_ObtainSecurityInformationForUrl` in the new DLL.
2. Confirm the failure branch and target error cleanup offset.
3. Add its SHA-256 and offset to `XgrBuilds` in `src/Flarial.Runtime.Linux/Prefix/PrefixManager.cs` (and new bytes beside `XgrOrig`/`XgrPatch` if the jump itself changed).
