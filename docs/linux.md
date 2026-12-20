# Aurora on Linux

Aurora targets **x86-64 Linux with glibc**. The Linux desktop uses Avalonia and the same .NET 10 models and services as the WPF application. The Windows solution and installer remain separate. The Linux archive contains its own .NET runtime. It does not include Steam, the game, or Proton.

## Run a release

Use a graphical desktop with X11 or XWayland, fontconfig, FreeType, the standard X11 client libraries, and fonts covering Simplified Chinese. A typical Ubuntu 24.04 desktop has the required libraries. WSLg can display the application. A file chooser needs a working desktop portal, GTK or the Avalonia fallback dialog. Opening folders and external links uses desktop handlers. Launching via Steam requires a Linux Steam installation with a working `steam://` handler.

Put the archive and `SHA256SUMS.txt` in a new directory. From that directory run

```bash
sha256sum --check --ignore-missing SHA256SUMS.txt
tar -xzf Aurora-0.2.1-linux-x64.tar.gz
./Aurora/Aurora
```

Keep the rest of the extracted directory with the executable. Use a filesystem that permits execution. To update, exit Aurora, extract the newer archive into a fresh directory, and run the new executable. The **设置** page checks for official GitHub release assets named `Aurora-<version>-linux-x64.tar.gz` on numeric `v<version>` tags. It downloads a new file only after finding a matching SHA-256 entry and verifies the file before saving. It does not overwrite a running installation or run the Windows updater. When publishing Windows and Linux packages together, combine both platforms' checksum entries into one `SHA256SUMS.txt`.

### Start from Windows with WSLg

Keep a single Linux archive, its checksum file and `Start-AuroraWSL.ps1` together. From that directory run

```powershell
.\Start-AuroraWSL.ps1 -Distribution Ubuntu-24.04
```

The helper checks the archive on Windows and forwards it through the WSL network share. It extracts to a unique Linux temporary directory and removes the temporary copy on normal exit. The helper does not need `/mnt/c` or a Linux SDK. A second launch of the same configuration activates the first window. For a persistent install, use the Linux extraction procedure instead.

WSL tests exercise the Linux application and filesystem. A Windows Steam library on the host does not automatically become a Linux Steam library, and the Linux process check cannot see games running on the Windows host. Avoid pointing the application at a Windows game that might be running.

## Configure a game

1. Open **版本管理**. Choose a discovered installation, browse for the game directory, or paste its absolute path. The locator checks the default Steam, Flatpak and Snap locations and additional libraries in `libraryfolders.vdf`. It follows Steam directory aliases and keeps paths with different capitalization distinct.
2. Open **UMM 环境** to deploy the bundled UnityModManager kernel or select an alternative. The game must use Unity Mono with a matching `_Data/Managed` directory. The installer rejects IL2CPP. Keep a copy of any custom launcher configuration.
3. For Steam, add the appropriate launch option to the game's properties. Preserve any unrelated launch options. Remove Aurora's option when you uninstall UMM.
4. Choose **在线 Mod** or use **已安装 → 安装本地 ZIP**. Only install trusted mods. A UMM mod can run native code or depend on Windows libraries. A compatible package format alone does not establish Linux compatibility.

| Game | Executable and data directory | Steam launch option |
| --- | --- | --- |
| Native Linux | `ADanceOfFireAndIce`, `ADanceOfFireAndIce_Data` | `sh ./aurora-umm.sh %command%` |
| Windows under Proton | `A Dance of Fire and Ice.exe`, `A Dance of Fire and Ice_Data` | `WINEDLLOVERRIDES="winhttp=n,b" %command%` |

Native direct launch also works outside a Steam library. It applies the UMM wrapper automatically after deployment. Direct launch requires execute permission on the game binary. Steam launch is offered only when Aurora can identify a single installation with `appmanifest_977950.acf`. Proton needs Steam to select the compatibility runtime and prefix. If both binaries are present, Aurora prefers the native copy. Remove stale files through Steam or select a separate game installation if this is unintended.

The native wrapper uses the x64 Linux build of [UnityDoorstop 4.5.0](https://github.com/NeighTools/UnityDoorstop/releases/tag/v4.5.0). Its separate library, license, release provenance and corresponding source archive are under `Resources/UmmLoader`. The native layout follows [Steam Linux depot 977954](https://steamdb.info/depot/977954/). Aurora does not install MelonLoader. The Mod installer refuses to merge or remove linked Mod directories to protect files outside the game.

## User data

| Contents | Default directory | Override |
| --- | --- | --- |
| Settings, favorites, mappings, kernels and launch image | `~/.config/AdofaiModManager` | `XDG_CONFIG_HOME` |
| Logs | `~/.local/state/AdofaiModManager/logs` | `XDG_STATE_HOME` |
| API responses, icons and Mod archives | `~/.cache/AdofaiModManager` | `XDG_CACHE_HOME` |

The override specifies the absolute parent directory. Relative overrides are ignored. Settings files can contain API keys. Review exported diagnostics for personal information before sharing them.

## Build from a source download

Clone the repository or unpack GitHub's **Download ZIP**. Use the directory containing `build.sh`. Running the script through Bash also works if the archive extractor discarded its executable bit. The build needs no Git metadata or display.

```bash
bash build.sh
./dist/publish-linux/Aurora
```

Use `bash build.sh --run` to build and launch in one step from an X11 or XWayland session. Keep the whole `dist/publish-linux` directory together. The executable uses the runtime next to it. You can copy this directory to another compatible machine.

The script targets glibc on x86-64. The included native loader currently precludes ARM64 and musl targets. It first checks the SDK selected by `dotnet --version`. If no compatible SDK is available, it downloads the [Microsoft .NET SDK for Linux x64](https://dotnet.microsoft.com/en-us/download/dotnet/10.0), verifies the pinned SHA-512 digest before extraction and reuses it under `${XDG_CACHE_HOME:-$HOME/.cache}/adofai-aurora`. It never invokes sudo or changes the shell profile. Pass `--system-sdk` to require an existing SDK on PATH. NuGet may still need network access for package restore.

The SDK download requires CA certificates, curl or wget, tar, gzip and sha512sum. A minimal image may also need the following native libraries. The table lists examples for common releases. Package names can change between releases.

| System | Build dependencies to check | Desktop dependencies to check |
| --- | --- | --- |
| Ubuntu 24.04 / Linux Mint 22 | `libicu74 libssl3t64 libstdc++6 zlib1g` | `libgtk-3-0t64 libsm6 xdg-utils fonts-noto-cjk` |
| Debian 12 / 13 | `libicu72 libssl3` on 12 or `libicu76 libssl3t64` on 13, plus `libstdc++6 zlib1g` | `libgtk-3-0` on 12 or `libgtk-3-0t64` on 13, plus `libsm6 xdg-utils fonts-noto-cjk` |
| Arch / Manjaro | `icu krb5 zlib` and the provider of `libssl.so.3` | `gtk3 libsm xdg-utils noto-fonts-cjk` |
| Fedora / RHEL family | `libicu libstdc++ krb5-libs` and the provider of `libssl.so.3` | `gtk3 libSM xdg-utils` and a CJK font |
| openSUSE | `libstdc++6 libopenssl3` and the current ICU runtime | `libgtk-3-0 libSM6 xdg-utils` and a CJK font |

On Wayland, enable XWayland in the compositor. A missing `DISPLAY` prevents `--run` from opening the window but leaves the compiled files available. If the source or cache filesystem is mounted with `noexec`, use an executable Linux filesystem for those directories.

## Build and test

Use a .NET 10 SDK or a compatible newer SDK. The Linux solution excludes WPF, the registry-based installer and Windows test cases. It runs the portable regression suites alongside Linux-specific tests. The original Windows test project still runs its full suite.

```bash
dotnet build Aurora.Linux.slnx -c Release -warnaserror
dotnet test --project tests/Aurora.Linux.Tests -c Release --no-build
dotnet run --project src/Aurora.Linux
bash installer/build-linux.sh
bash installer/test-linux.sh dist/linux/Aurora-0.2.1-linux-x64.tar.gz
```

The last command needs an X11 display and `xwininfo`. CI uses `xvfb-run -a`. This smoke test starts the extracted GUI with a temporary home, detects its window, and checks single-instance activation. The service tests use disposable game fixtures, including a script that verifies the actual shared library is mapped when launching through the wrapper. In-game behavior still needs a real Steam installation and a compatible Mod.

For a Windows cross-build, run

```powershell
dotnet publish src/Aurora.Linux -c Release -r linux-x64 --self-contained true -o dist/publish-linux
dotnet publish tests/Aurora.Linux.Tests -c Release -r linux-x64 --self-contained true -o dist/test-linux
```

Transfer both directories and the installer scripts to a Linux filesystem. From the repository root in Linux run

```bash
chmod +x dist/test-linux/Aurora.Linux.Tests
./dist/test-linux/Aurora.Linux.Tests
bash installer/build-linux.sh "$PWD/dist/publish-linux" 0.2.1
bash installer/test-linux.sh dist/linux/Aurora-0.2.1-linux-x64.tar.gz
```

The packaging script restores Linux execute permissions, creates a single top-level `Aurora/` folder and writes the compressed archive and checksum file under `dist/linux/`.
