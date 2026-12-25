# libjpeg-turbo jpegtran provenance

Status: approved release-staging artifact; executable is not committed to git.
Reviewed: 2026-12-24

## Approved Artifact

- Project: libjpeg-turbo
- Version: 3.2.2
- Release: https://github.com/libjpeg-turbo/libjpeg-turbo/releases/tag/3.2.2
- Windows artifact: https://github.com/libjpeg-turbo/libjpeg-turbo/releases/download/3.2.2/libjpeg-turbo-3.2.2-vc-x64.exe
- Windows artifact SHA-256: `840e57bcadd672694fdd7e5c1dee92b46a388a5c07d86cdd7189353ed1f4d702`
- Extracted executable path in artifact: `bin\jpegtran.exe`
- Extracted `jpegtran.exe` SHA-256: `2e096e7606b0d66f5ca520e20e136d778f747e17bcdddedf6518ac44a59d2eca`
- Extracted dependency path in artifact: `bin\jpeg62.dll`
- Extracted `jpeg62.dll` SHA-256: `4babc77702147038a39d0538581aa1b86052a938e6c05e1308750feae3fc9b37`
- Source archive: https://github.com/libjpeg-turbo/libjpeg-turbo/releases/download/3.2.2/libjpeg-turbo-3.2.2.tar.gz
- Source archive SHA-256: `6d47c2b56790451c118a7a5d6a905c7a0f0ca51ba7adeaf5321f576d95ed385a`

## License Files

These files are tracked next to this provenance note and must be copied with any staged runtime:

- `LICENSE.md`, SHA-256 `ba6bceebcba0fdd35488477c2cca8c4632ce82c74dbfbc87d886ce6fc4433579`
- `README.ijg`, SHA-256 `357a81da5557c265bee5306722ca22836ce79b1e0a6486c58023873fa6ce7233`

Both hashes are of the text with LF line endings, which is how git tracks it. The installer ships the two files with CRLF, so the script checks each against its hash and writes it with LF. Staging leaves the tracked copies unchanged, and a text that changed upstream stops the run.

## Release Staging

Run:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\Prepare-JpegTranBundle.ps1 -Force
```

The script downloads only the HTTPS artifact above, verifies the installer SHA-256, extracts `bin\jpegtran.exe` and `bin\jpeg62.dll`, verifies both SHA-256 values, and stages the complete runtime under `src\Images\Codecs\JpegTran` for build/publish output. Runtime binaries remain ignored by git.

After staging, verify:

```powershell
dotnet build Images.sln -c Release
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\Test-ReleaseDiagnostics.ps1 -PortableDir src\Images\bin\Release\net9.0-windows10.0.22621.0 -RequireGhostscript -RequireJpegTran
```
