# Launch page backgrounds

Choose a local file under **设置 → 外观与游戏 → 启动页背景**. Settings shows a still by default. **播放预览** starts playback until you stop it or leave the settings group. **恢复默认** restores the original static Aurora artwork.

| Format | Handling | Import limits |
| --- | --- | --- |
| PNG, JPEG, BMP | Windows.Graphics.Imaging still image, scaled to a maximum long edge of 2560 px | 48 MiB, 64 million pixels |
| GIF, APNG, static and animated WebP | First frame as the poster. Multi-frame files loop. The PNG animation control chunk identifies APNG even with a `.png` extension. | 48 MiB for WebP only; 8,847,360 canvas pixels, 10,000 frames |

## Compatibility and packaging

- GIF and APNG use `Windows.Graphics.Imaging.BitmapDecoder` for pixel decoding. A WinUI `WriteableBitmap` displays composited frames. The APNG reader rebuilds one PNG frame at a time and skips a separate default image when present.
- [Imazen.WebP.NativeRuntime.win-x64 1.6.1](https://www.nuget.org/packages/Imazen.WebP.NativeRuntime.win-x64/1.6.1) supplies libwebp independently of Windows Store extensions. The four native DLLs add 459,264 bytes to the uncompressed win-x64 publish directory and require the x64 Visual C++ runtime (`VCRUNTIME140.dll`). The distribution includes the [Imazen MIT license and libwebp BSD license and patent grant](../src/AdofaiModManager/Resources/WebP).
- Convert video sources to animated WebP or APNG before importing them.

## Storage and playback

Aurora keeps the legacy `%APPDATA%\AdofaiModManager\launch-background.png` as a static poster. Its optional `AuroraMotion` PNG text field identifies a local copy of the animation. Aurora prepares the copy before atomically replacing the poster. An import failure preserves the previous selection. Playback failure leaves the poster in place. An unreadable poster falls back to the built-in image.

The launch page releases its player when it leaves the window, the window minimizes, or the game starts. Playback restarts from the beginning when the page becomes eligible again. Windows reduced motion and high contrast keep the poster visible. The existing game status poll detects externally launched games at three-second intervals.

Animated images reuse a canvas and a fixed number of pixel buffers. GIF and APNG read from disk. APNG validates chunks and indexes frame offsets before playback. WebP keeps compressed input in memory. Aurora composites partial updates in order, limits image presentation to 60 Hz and uses 100 ms for zero-duration frames.

For smoother motion use 854 × 480 at 60 fps. For more detail use 1280 × 720 at 30 fps. Higher settings can cause decoding to fall behind real time. These recommendations do not gate import or trigger automatic conversion. The format limits above still apply.

The banner keeps the existing center crop and left gradient. The crop fills the resizable banner without stretching. The gradient keeps the title and launch controls legible on bright frames.

## Windows 10 and 11 x64 verification

1. Upgrade with an existing background. Check the default and legacy PNG, then import each format. Move the source, restart, preview, and restore the default.
2. Check partial transparent frames, uneven durations and a PNG with a separate APNG default image across at least two loops.
3. Switch pages, minimize and restore, toggle Windows animation effects, and launch and exit the game. Check CPU, GPU and handles during playback and while paused.
4. Alternate animations and stills repeatedly. Check that replaced files are released. Remove a saved dynamic copy, then verify that the still remains and the launch button works.

WinUI 3 verification on Windows 11 x64 covered page navigation, importing animated WebP and APNG, preview playback, minimizing and restoring the window, and returning to the built-in artwork. Automated tests also cover image compositing, file release and failure handling. The launcher was exercised with a simulated executable. Windows 10 x64, real-game GPU load and live system accessibility changes remain manual checks.
