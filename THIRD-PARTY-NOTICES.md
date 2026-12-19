# Third-Party Notices

## LAME 3.100 (libmp3lame)

- Component: `libmp3lame`
- Version: `3.100`
- Source: <https://downloads.sourceforge.net/project/lame/lame/3.100/lame-3.100.tar.gz>
- Source SHA-256: `ddfe36cab873794038ae2c1210557ad34857a4b6bdc515785d1da9e175b1da1e`
- License: GNU Library General Public License, version 2 (LGPL-2.0). The full license text is in [`licenses/LGPL-2.0.txt`](licenses/LGPL-2.0.txt).

`libmp3lame` is used only as an MP3 encoder. It is loaded as a separate,
replaceable dynamic library; it is never statically linked into the
application. No prebuilt LAME binaries are downloaded from NuGet or other
package sites.

### How the library is built

The GitHub Actions workflow
[`.github/workflows/build-lame.yml`](.github/workflows/build-lame.yml) downloads
the pinned LAME 3.100 source archive, verifies its SHA-256 checksum, and builds
the shared library on a matching native runner for each target:

| Runtime identifier | Runner | Library file |
| --- | --- | --- |
| `win-x64` | `windows-latest` | `libmp3lame.dll` |
| `win-arm64` | `windows-11-arm` | `libmp3lame.dll` |
| `osx-x64` | `macos-15-intel` | `libmp3lame.dylib` |
| `osx-arm64` | `macos-latest` | `libmp3lame.dylib` |
| `linux-x64` | `ubuntu-latest` | `libmp3lame.so.0` |
| `linux-arm64` | `ubuntu-24.04-arm` | `libmp3lame.so.0` |

The Linux and macOS libraries are built with LAME's Autotools build
(`--enable-shared --disable-static --disable-frontend --disable-decoder`). The
Windows libraries are built directly from the official LAME 3.100 source list
using MSVC `cl` and `link` with `include/lame.def` exports. The build cache is
keyed by LAME version, runtime identifier and build-script contents.

CI test jobs download the library artifact produced in the same workflow run
and set `LAME_LIBRARY_PATH` to it. Packaging jobs download the same artifact
into `build/native/<rid>/` before `dotnet publish`, so the app ships:

```text
runtimes/<rid>/native/libmp3lame.dll   (Windows)
runtimes/<rid>/native/libmp3lame.dylib (macOS)
runtimes/<rid>/native/libmp3lame.so.0  (Linux)
```

### Replacing the library

Users may replace the bundled library with another compatible build of LAME
without rebuilding the application. Keep the file name and target
architecture, and place the replacement in one of these locations (checked in
this order):

1. The path in the `LAME_LIBRARY_PATH` environment variable.
2. `runtimes/<rid>/native/` next to the application executable.
3. The application executable's own folder.

A replacement must export the C API functions the converter calls:
`get_lame_version`, `lame_init`, `lame_set_in_samplerate`,
`lame_set_out_samplerate`, `lame_set_num_channels`, `lame_set_brate`,
`lame_set_mode`, `lame_set_quality`, `lame_set_VBR`, `lame_init_params`,
`lame_encode_buffer_interleaved_ieee_float`, `lame_encode_flush` and
`lame_close`.

### Building for local development

On Linux or macOS, build the source-verified library into the path the app
expects for the current runtime identifier:

```bash
bash build/native/fetch-lame.sh .lame-src
bash build/native/build-lame-unix.sh .lame-src/lame-3.100 build/native/linux-x64 linux
# macOS example:
# bash build/native/build-lame-unix.sh .lame-src/lame-3.100 build/native/osx-arm64 macos
```

On Windows, run `fetch-lame.sh` from Git Bash, then from PowerShell:

```powershell
./build/native/build-lame-windows.ps1 -SourceDir .lame-src/lame-3.100 -OutputDir build/native/win-x64 -Arch x64
# Windows arm64: -OutputDir build/native/win-arm64 -Arch arm64
```

Alternatively, point `LAME_LIBRARY_PATH` at a library built elsewhere.
