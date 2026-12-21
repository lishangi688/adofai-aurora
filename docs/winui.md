# Aurora on WinUI 3

The desktop app is based on [PR #19](https://github.com/lishangi688/adofai-aurora/pull/19) at `dc497b9483be93bc82c01075f519c44f880e9c2f`. It keeps the PR's version number, `Aurora.exe`, Windows login-session activation, data formats, UMM payload and release layout.

## Build on Windows x64

Use a .NET SDK that targets .NET 10. Open `AdofaiModManager.slnx` in Visual Studio or run the commands below from the repository root. NuGet restores the [WinUI module of the Windows App SDK](https://www.nuget.org/packages/Microsoft.WindowsAppSDK.WinUI/2.7.2), the XAML compiler and the Windows SDK build tools. The application has no WPF or WebView host.

```powershell
dotnet build AdofaiModManager.slnx -c Release -warnaserror
dotnet test --project tests/Aurora.Tests -c Release --no-build
dotnet run --project tools/LoaderSmokeTest -c Release --no-build
```

The target framework uses the Windows 10 build 19041 API surface. The app declares build 17763 as its minimum and guards the newer animation notification API. See Microsoft's [Windows version overview](https://learn.microsoft.com/en-us/windows/apps/get-started/versioning-overview).

## Publish and check a portable build

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File installer/build-installer.ps1
pwsh -NoProfile -File installer/test-portable.ps1 -Launch
```

The packaging script creates `dist\Aurora` and a ZIP with the executable at its root. It validates the application resource index, runtime libraries, artwork and loader before compression. Use a dedicated build directory because the script replaces old release artifacts under `dist`. To build the optional setup executable, install Inno Setup 6 and pass `-Installer` to the packaging script.

The project uses [self-contained deployment](https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/self-contained-deploy/deploy-self-contained-apps) for the Windows App SDK. The packaging script adds the .NET runtime. For a direct publish, use the same runtime identifier and keep the complete output together.

```powershell
dotnet publish src/AdofaiModManager -c Release -r win-x64 --self-contained true -p:DebugType=none -o dist/Aurora
```

`Aurora.pri` contains the app's compiled XAML resources. `PublishAuroraResources` explicitly includes the generated index in the publish output. For WebP prerequisites and image limits see [Launch page backgrounds](launch-backgrounds.md).

## Test without changing a game installation

Close any running copy of Aurora before exercising startup. The optional `-Launch` check opens the published app with a temporary game directory and an old single-directory settings file. It verifies migration, local loading of WinUI and .NET, second-launch activation and clean shutdown. It leaves its own settings and logs in `artifacts\winui-*`. Omit `-Launch` for a file-only check.

By default the application uses `%APPDATA%\AdofaiModManager` for settings, favorites, bindings and launch backgrounds, and `%LOCALAPPDATA%\AdofaiModManager` for cache and logs. The test process sets `AURORA_DATA_ROOT` to an absolute path to redirect those locations to `Roaming` and `Local` beneath it. **This variable redirects app data only.** For interactive tests, point `GamePath` at a disposable directory before starting the app. A new empty profile can still discover a real Steam installation.

The source and update checks contact external services. Pass an explicit disposable game directory with a `Mods` subdirectory to the update check.

```powershell
dotnet run --project tools/SourceSmokeTest -c Release --no-build
dotnet run --project tools/UpdateSmokeTest -c Release --no-build -- $testGameDirectory
```

## UI and services

- The shell hosts seven native XAML pages in a `NavigationView`. It keeps page state across navigation and discards directory-specific pages when the active game changes.
- The window uses a per-monitor DPI manifest and a fitted viewport for small work areas. WinUI handles scrolling, input, focus, dialogs, and light, dark and system themes.
- File and folder pickers are tied to the active window. `DialogHost` associates each dialog with the current XAML root and prevents overlapping modal operations.
- Image decoders pass premultiplied BGRA pixels to the UI thread. The page owns the playback session and releases it when hidden or when the game starts. The poster and optional animation stay compatible with existing configurations.
- The online list retains a selected version and file across asynchronous refreshes. If the file disappears, the user must choose another compatible archive before installing.
- The installed list supports name, ID and author searches combined with the enabled, disabled and update filters. It preserves unchanged rows during background scans.

Before releasing a build, exercise both first-run and migrated profiles, test navigation at high DPI, change the theme while a status message is visible, and check a local ZIP install and removal on a disposable instance. Test Steam and in-game loader behavior separately on a machine with the game installed.
