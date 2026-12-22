# mpv build used by Deno Video Player

Deno Video Player plays media through mpv. Since v0.5.5 it downloads an mpv
build published with its own GitHub releases, made from upstream mpv plus one
patch:

- `0001-ao-add-audio-seek-fade.patch` adds `--audio-seek-fade=<seconds>`.
  When audio output is flushed while audio is playing (seeking, switching
  files), the audio that was about to play fades out and the following audio
  fades in, so the splice no longer clicks. Deno Video Player sets it to
  0.015 s. Without the option mpv behaves exactly like upstream.

If that download is unavailable, the player falls back to the community build
from [zhongfly/mpv-winbuild](https://github.com/zhongfly/mpv-winbuild), which
plays normally without the seek fade.

## Release assets

Published with [v0.5.5](https://github.com/Deno2026/deno-video-player/releases/tag/v0.5.5):

| File | Contents |
|---|---|
| `mpv-deno-x86_64-v0.42.0-298-g98a00b207.7z` | `mpv.exe`, mpv's license files, this document and the patch |
| `mpv-deno-x86_64-v0.42.0-298-g98a00b207-source.tar.xz` | Complete corresponding source of that `mpv.exe` |

mpv is [mpv-player/mpv `489823608`](https://github.com/mpv-player/mpv/commit/489823608d22191fd51fea23521a37555f8963e1)
with `0001-ao-add-audio-seek-fade.patch` applied. mpv is licensed under GPLv2+
(LGPLv2.1+ for parts); this build links GPL components, so the binary is
distributed under the GPL.

## Source archive

- `packages/`: every package compiled into `mpv.exe`, exactly as it was built
  (git sources at the commits in `PACKAGES.txt` with the listed local patches
  applied, release archives as downloaded). Rust packages (`subrandr`,
  `fontconfig`) include the locked crate sources in `vendor/`. The compiler
  toolchain (GCC, LLVM, Rust) is not included.
- `mpv-winbuild-cmake/`: the build scripts as configured for this build,
  including every per-package patch and build step.
- `mpv-winbuild/`: zhongfly's `build.sh` and patches.
- `BUILD-mpv-only.sh`: the commands that compiled this `mpv.exe` from that tree.
- `PACKAGES.txt`: upstream URL and commit of every git package and the local
  patches on top. The same list is in this folder.

## How it was built

Cross-compiled for Windows x86_64 with clang on Arch Linux:

1. [shinchiro/mpv-winbuild-cmake](https://github.com/shinchiro/mpv-winbuild-cmake)
   `75033c1e5b207aee88d0c44a5839331ba64dfb5d` with
   [zhongfly/mpv-winbuild](https://github.com/zhongfly/mpv-winbuild)
   `4b2acbd735cb8ed6501fdcd910e152a84221163f`'s
   `patch/0004-curl-rebase-patch.patch`,
   `patch/0999-spirv-cross-shaderc-skip-unused-stuff.patch` and the mpv patch
   step from `patch_pr/0000-mpv-add-patch.patch`.
2. `packages/game-music-emu.cmake` pointed at
   `https://github.com/libgme/game-music-emu.git` (the Bitbucket mirror
   requires a login).
3. `0001-ao-add-audio-seek-fade.patch` copied to
   `packages/mpv-0001-ao-add-audio-seek-fade.patch`.
4. zhongfly's `build.sh -t 64 -c clang -s true` built the toolchain and every
   package; mpv was then compiled from those sources with `BUILD-mpv-only.sh`.
   `build.sh` moves every package to its newest commit first, so on its own it
   does not reproduce this build; use the revisions in `PACKAGES.txt`.
