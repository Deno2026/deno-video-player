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

## Release asset

| | |
|---|---|
| Archive | `mpv-deno-x86_64-v0.42.0-298-g98a00b207.7z` |
| Published with | [v0.5.5](https://github.com/Deno2026/deno-video-player/releases/tag/v0.5.5) |
| mpv | [mpv-player/mpv `489823608`](https://github.com/mpv-player/mpv/commit/489823608d22191fd51fea23521a37555f8963e1) + `0001-ao-add-audio-seek-fade.patch` |

mpv is licensed under GPLv2+ (LGPLv2.1+ for parts); this build links GPL
components, so the binary is distributed under the GPL. The archive contains
mpv's license files and this document.

## How it was built

Cross-compiled for Windows x86_64 with clang on Arch Linux using
[shinchiro/mpv-winbuild-cmake](https://github.com/shinchiro/mpv-winbuild-cmake)
`75033c1e5b207aee88d0c44a5839331ba64dfb5d`, the way
[zhongfly/mpv-winbuild](https://github.com/zhongfly/mpv-winbuild)
`4b2acbd735cb8ed6501fdcd910e152a84221163f` builds it:

1. Apply zhongfly's `patch/0004-curl-rebase-patch.patch` and
   `patch/0999-spirv-cross-shaderc-skip-unused-stuff.patch` to
   mpv-winbuild-cmake, and add the mpv patch step from
   `patch_pr/0000-mpv-add-patch.patch`.
2. Point `packages/game-music-emu.cmake` at
   `https://github.com/libgme/game-music-emu.git` (the Bitbucket mirror
   requires a login).
3. Copy `0001-ao-add-audio-seek-fade.patch` to
   `packages/mpv-0001-ao-add-audio-seek-fade.patch`.
4. Run zhongfly's `build.sh -t 64 -c clang -s true`.

Package revisions used (git sources):

```
amf-headers      https://github.com/GPUOpen-LibrariesAndSDKs/AMF.git            57ee0cfb0e1a08d9041f77435653794c1b012be0
angle-headers    https://github.com/google/angle.git                            dd43f14fc4a2c80a01bf622e8d41a5bdb0e09342
aom              https://aomedia.googlesource.com/aom                           7fe94f565ed3df8e902f13853540392b5a7655f2
avisynth-headers https://github.com/AviSynth/AviSynthPlus.git                   21fdc997f9724b994896ba5520ddf64d677976b3
brotli           https://github.com/google/brotli.git                           717514a67b3f8abf53365d4471a102a60fff8ef5
bzip2            https://gitlab.com/bzip2/bzip2.git                             66c46b8c9436613fd81bc5d03f63a61933a4dcc3
c-ares           https://github.com/c-ares/c-ares.git                           a3d00a8285d5051a7a93600293ebecc4dbe920a9
cppwinrt         https://github.com/microsoft/cppwinrt.git                      de3af5715a9c7bf7a188aa16d949888bd2bf72d1
curl             https://github.com/curl/curl.git                               60e6ee9243c8440e866d7e54959f3317614d8673
dav1d            https://code.videolan.org/videolan/dav1d.git                   cb287e947ecb40e1fb6626212143fdb35743c5a7
davs2            https://github.com/saindriches/davs2.git                       f50435051b72c168c2b566c544e27fcff71ba61a
expat            https://github.com/libexpat/libexpat.git                       e396628bcc10bc9c806065410066bf1857094d95
fast_float       https://github.com/fastfloat/fast_float.git                    dd25733fc73159330a883da357632ca517e17703
ffmpeg           https://github.com/FFmpeg/FFmpeg.git                           59baff1e805c018cbb1461113820b37300639ee0
fontconfig       https://gitlab.freedesktop.org/fontconfig/fontconfig.git       08bf886d7e1b15166d3f9b9659407a6152b0c07a
freetype2        https://github.com/freetype/freetype.git                       696b5265ec9a5c8015d5def6ad46b6472446b76a
fribidi          https://github.com/fribidi/fribidi.git                         15393e4937aa95bcf865d92143735746aeb654fa
game-music-emu   https://github.com/libgme/game-music-emu.git                   579fc3b64ae20fe3c1adbd4561c44c9f222136b9
glad             https://github.com/Dav1dde/glad.git                            77b3de37c6ab0bb4ceec49927e1fc8b30634f7a6
glslang          https://github.com/KhronosGroup/glslang.git                    3bd74a3775e0a65710cbc2d40e9e5e1fc9046342
graphengine      https://github.com/sekrit-twc/graphengine.git                  d75930072c16c4165403ddcbf40d901617daea38
harfbuzz         https://github.com/harfbuzz/harfbuzz.git                       78f3e5c9e1bed4561b7d229b5fb79b422df6107c
highway          https://github.com/google/highway.git                          ace37789586c74f28840d3fabe3078cf04762423
lame             https://gitlab.com/shinchiro/lame.git                          9a5b35c430a2e6d150d65a96c7d7acdd64962a8f
lcms2            https://github.com/mm2/Little-CMS.git                          98220431139b5d71a9543fa8505e94846dc8fcdf
libarchive       https://github.com/libarchive/libarchive.git                   2d3a853910193791ca11e71784542603e17f4924
libaribcaption   https://github.com/xqq/libaribcaption.git                      f1fb3be467dab1418a114439e2e74924d93bfbb0
libass           https://github.com/libass/libass.git                           cd8fce77b7d7886cee431d8a8b168779df518596
libbluray        https://code.videolan.org/videolan/libbluray.git               c0aaaab2150192aa329dd11c5531db545e5d902b
libbs2b          https://github.com/alexmarsev/libbs2b.git                      e7b80c9ca1631e00fbc717f1ebcc2e4ea9e0132c
libdvdcss        https://code.videolan.org/videolan/libdvdcss.git               811ce97a1d4d1c9d936f4b2707f533a9ef768251
libdvdnav        https://code.videolan.org/videolan/libdvdnav.git               5a2f846905ab14e856e102b2f0f91fbab2dfdaf8
libdvdread       https://code.videolan.org/videolan/libdvdread.git              64e2c1fabac7daa69ba09730ef4b6b885b95ddcc
libjpeg          https://github.com/libjpeg-turbo/libjpeg-turbo.git             a09e1684e478f24a7d37b2413e4e4367b0157541
libjxl           https://github.com/libjxl/libjxl.git                           191cf7e134add38459a460624ddb5fe7a16a176c
libmodplug       https://github.com/Konstanty/libmodplug.git                    e1930a2f23607ae1af0ed2362bcc9e49293e2fc7
libmysofa        https://github.com/hoene/libmysofa.git                         648eed03472e6720a1ea45d1a1f86c4efb569ff9
libplacebo       https://github.com/haasn/libplacebo.git                        4945fe7c19d1e72ef4d1d40f60705273c54d5570
libpng           https://github.com/glennrp/libpng.git                          ee7100989ae8d66b35ba400ee489d9cfb8d72dc2
libpsl           https://github.com/rockdaboot/libpsl.git                       06ea770deae17bb2bd4551d3390fe2ef53826a22
libsamplerate    https://github.com/libsndfile/libsamplerate.git                0844c208f683527c08ea8a80acc13b398aa9c8bf
libsdl2          https://github.com/libsdl-org/SDL.git                          e6b2d02cab7a6e0948a607deeb9bcca795cc43f1
libsixel         https://github.com/saitoha/libsixel.git                        af12e5bc6f3f69ad83479da85ddb371420da9b17
libsoxr          https://gitlab.com/shinchiro/soxr.git                          945b592b70470e29f917f4de89b4281fbbd540c0
libsrt           https://github.com/Haivision/srt.git                           562958a9947b6fb08cdd5cf4a5b6698dcd7afa36
libssh           https://gitlab.com/libssh/libssh-mirror.git                    c689fbb1b9cb910bfeecaa971d43959a40c30f35
libudfread       https://code.videolan.org/videolan/libudfread.git              8394f9d70c83138e87a688b65af07f4caa6119ec
libunibreak      https://github.com/adah1972/libunibreak.git                    9266fa15190eb2017476e6315b5176143a8f80b3
libva            https://github.com/intel/libva.git                             20c92c8a306e9a72bc2985ee81f95447f4a1416e
libvpl           https://github.com/intel/libvpl.git                            ec718e8ede859f16d29c3cdeba3a3025031bc83d
libvpx           https://chromium.googlesource.com/webm/libvpx.git              4ecf3369974b6c16db4649ab8e43f6d8f3a22e31
libwebp          https://chromium.googlesource.com/webm/libwebp.git             8d94efee919efbbe816d18c4a43f15bf824a03e8
libxml2          https://github.com/GNOME/libxml2.git                           3acad2a5e40c0aad4ba66d5233424e0916d74460
libzimg          https://github.com/sekrit-twc/zimg.git                         61d7ab240bcb28a8f3161d36a7d27fb1a0576167
libzvbi          https://github.com/zapping-vbi/zvbi.git                        34bb6f660c5c1bacd4a66cc7b22311e4ca3c1ab5
llvm             https://github.com/llvm/llvm-project.git                       8bd1f7f0e77138b8a5a310dd1d74e74510aa32a3
luajit           https://github.com/openresty/luajit2.git                       e4b3e475ec382c200eae1b82c97550dc5a5202c5
mingw-w64        https://github.com/mingw-w64/mingw-w64.git                     d3ebccee8801867aaeb0fe8c0e813945392718e1
mpv              https://github.com/mpv-player/mpv.git                          489823608d22191fd51fea23521a37555f8963e1 + patch
mujs             https://codeberg.org/ccxvii/mujs.git                           3af12daf26d5fcd77f5c4bbd5c7e5f100278de65
nghttp2          https://github.com/nghttp2/nghttp2.git                         6a31f6910e193f8e5e31776325b75ed05dfa2681
nghttp3          https://github.com/ngtcp2/nghttp3.git                          9f2c6106d253655de74b3ac5283e5be36100c90a
ngtcp2           https://github.com/ngtcp2/ngtcp2.git                           560ed2ec1ecc30c853a46da203276734f86e136a
nvcodec-headers  https://github.com/FFmpeg/nv-codec-headers.git                 f2053071ea93137255b6dcf42e9b4c9e0965a44e
ogg              https://github.com/xiph/ogg.git                                be05b13e98b048f0b5a0f5fa8ce514d56db5f822
openal-soft      https://github.com/kcat/openal-soft.git                        a4e571f67b1a0315d31585aea88609260d7402ab
openssl          https://github.com/openssl/openssl.git                         887640206fe03053e7f21e83bf14c425d37547a7
opus             https://github.com/xiph/opus.git                               02ba31e11009478dfde4a0604f2e56a8cefd7548
rubberband       https://github.com/breakfastquay/rubberband.git                da48b9ac0961c3ce31b85ee3f51473e1300a86fa
shaderc          https://github.com/google/shaderc.git                          159cccb8c9cd6df56050da7c9c8b205c51c878ed
speex            https://github.com/xiph/speex.git                              09b569d1b437e5edccf3406a38714ad795e46d38
spirv-cross      https://github.com/KhronosGroup/SPIRV-Cross.git                b0f8c3f0a81a112a1d10c0512491dade8e62fbb6
spirv-headers    https://github.com/KhronosGroup/SPIRV-Headers.git              ce4f29cd5a7b810166292fcf2bb0f7fb9918c60e
spirv-tools      https://github.com/KhronosGroup/SPIRV-Tools.git                97524272e2ed43bb8787f09c3101ea05f981f067
subrandr         https://github.com/afishhh/subrandr.git                        caf1dc6b85ed47da45a0e33185c4fbfb1adb5616
svtav1           https://github.com/AOMediaCodec/SVT-AV1.git                    997cac9ccb55ca91e763019df61d89e5981a490e
uavs3d           https://github.com/uavs3/uavs3d.git                            0e20d2c291853f196c68922a264bcd8471d75b68
uchardet         https://gitlab.freedesktop.org/uchardet/uchardet.git           06029ec3340cdf6bf9a6a537dafb3f39eda0560e
vapoursynth      https://github.com/vapoursynth/vapoursynth.git                 e46204429041e95a881b61eedddd46c08f9a307c
vorbis           https://github.com/xiph/vorbis.git                             c2aa86b05e981c96bf381fc6aa11cdd03eccc2fb
vulkan-header    https://github.com/KhronosGroup/Vulkan-Headers.git             b32b336a4e540ca06c830c48deee337b6f5bca20
vulkan           https://github.com/KhronosGroup/Vulkan-Loader.git              90d565276cbc7d7b50cebe24882ca7ee6515f009
x264             https://code.videolan.org/videolan/x264.git                    0480cb05fa188d37ae87e8f4fd8f1aea3711f7ee
x265             https://github.com/Multicorewareinc/x265.git                   03b580390cc9dd42cdf98bde0d29bd2022087e8c
xxhash           https://github.com/Cyan4973/xxHash.git                         2ec67caeb18ec15ae60c0853174331089acddfc0
xz               https://github.com/tukaani-project/xz.git                      59fe283691c0d18793e3aad43cdf45ea700a3972
zlib             https://github.com/zlib-ng/zlib-ng.git                         7e623fbf6d6f837afd247b7f2836d95edcacabd8
zstd             https://github.com/meta/zstd.git                               6b69fd7c7df1e3568d25217e1f1ca14e128c5718
```

Archive-sourced packages (libiconv 1.19.1, libopenmpt 0.8.10, lzo 2.10,
xvidcore 1.3.7, opus DNN data and the toolchain archives) use the URLs and
hashes pinned in mpv-winbuild-cmake's `packages/*.cmake` at the commit above.
