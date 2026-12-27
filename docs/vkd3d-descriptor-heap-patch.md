# vkd3d-proton descriptor heap patch

## Symptom

On Intel GPUs, Flarial's menu, FPS counter and other HUD elements are invisible. Opening the menu still blurs the game (#5, #28, #32).

## Cause

Flarial draws its menu and HUD with Dear ImGui on Direct3D 12. For each frame it binds its texture heap and its sampler heap in two separate calls:

```cpp
commandList->SetDescriptorHeaps(1, &textureHeap);
commandList->SetDescriptorHeaps(1, &samplerHeap);
```

vkd3d-proton 3.0.1 has two ways to bind heaps. AMD uses `VK_EXT_descriptor_buffer`, where any change rebinds everything. Intel's Vulkan driver has too small a descriptor buffer range, so vkd3d-proton uses descriptor sets there and logs:

```
vkd3d_global_descriptor_buffer_init: Small descriptor heap detected, falling back to MUTABLE_SINGLE_SET.
```

On that path `d3d12_command_list_set_descriptor_heaps_sets()` stores the sets that still have to be bound in `descriptor_heap_dirty_mask`, and each call overwrites the mask instead of adding to it. The second call drops the pending texture bind, so ImGui samples an unbound texture. The blur is drawn through Direct3D 11 and keeps working.

Direct3D 12 says each `SetDescriptorHeaps` call replaces the previous heaps, so the client should pass both heaps in one call. Windows drivers and vkd3d-proton's other path accept the split calls. The release client's repository is archived, so the launcher makes this path accept them too.

## Fix

`d3d12core.dll` of engine native31 (SHA-256 `fb087ac16045927ffe2003ef210925b53d701add127927957fc0e8647c89b8aa`, vkd3d-proton 3.0.1 `3b10bd7a7ec6a73`) writes the mask for the graphics and compute bindings at file offset `0xB32CA`:

```
4C 89 9B 78 14 00 00    mov [rbx+0x1478], r11
4C 89 9B B0 1E 00 00    mov [rbx+0x1EB0], r11
```

Changing `89` to `09` in both turns `mov` into `or`, so a pending bind is kept until the next draw. A set that is bound again without having changed is harmless.

The patched file's SHA-256 is `7b477320ae6097665d1bf0a9d793f100689049528d01a5fe58419c4249f38f17`.

## Location and hook

```
<engine>/files/lib/wine/vkd3d-proton/x86_64-windows/d3d12core.dll
```

Proton copies this file into the prefix's `system32` on every launch. `PrefixManager.PatchEngineDlls()` patches it together with `xgameruntime.dll`, with the same guards, atomic write and log entries (`d3d12core patch: ...`). See [xgameruntime-cert-patch.md](xgameruntime-cert-patch.md).

## Reproducing without an Intel GPU

Set `custom_env` in `settings.json` to `VKD3D_DISABLE_EXTENSIONS=VK_EXT_descriptor_buffer`. This moves AMD onto the same path. The unbound texture is undefined behaviour: AMD's driver shows noise in place of the UI and can lose the GPU context, instead of drawing nothing.

## Self-test

```sh
FLARIAL_TEST_D3D12CORE=<path-to-dll-copy> Flarial.Launcher --selftest-engine
```

It exits with 1 if the copy is missing or is not a known build.

## New engine builds

A different `d3d12core.dll` is left alone and logged as `d3d12core patch: unknown hash <sha>`. Find the two stores at the end of `d3d12_command_list_SetDescriptorHeaps` in the new build and add its SHA-256 and offset to `HeapBuilds` in `PrefixManager.cs`. If the bytes differ, also update `HeapOrig` and `HeapPatch`. The patch can go once vkd3d-proton keeps the mask itself.
