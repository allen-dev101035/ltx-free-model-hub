# LFMH (LTX Free Models Hub)

LFMH is a Windows desktop dashboard for managing a compatible local `lfmh` model gateway.

## Website and downloads

- Website: https://allen-dev101035.github.io/ltx-free-model-hub/
- Download: https://allen-dev101035.github.io/ltx-free-model-hub/download/
- Releases: https://github.com/allen-dev101035/ltx-free-model-hub/releases

The Windows x64 ZIP is published as a GitHub Release asset. It is a self-contained .NET 8 WPF application; the separate `lfmh` gateway executable/package must be installed independently and available on `PATH`.

## Build from source

```powershell
dotnet publish LfmhUi.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -o publish
```

Run `publish\LfmhUi.exe` on Windows 10/11 x64. The app keeps its configuration and gateway access-key hash in the current user's `.lfmh` directory.

## Publishing

Pushing a version tag such as `v1.0.0` runs the Windows release workflow, packages the self-contained output as `LfmhUi-win-x64.zip`, and attaches it to a GitHub Release. Changes under `site\` are deployed to GitHub Pages from the `ltx-free-model-hub` branch.
