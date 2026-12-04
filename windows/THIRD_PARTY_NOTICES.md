# Third-party components

- FFmpeg 7.1 essentials (Gyan build), built with `--enable-gpl --enable-version3`. GPL v3 text is included in `licenses/FFmpeg-GPL-3.txt`. Binary provenance: https://github.com/GyanD/codexffmpeg/releases/tag/7.1 ; upstream source revision: https://github.com/FFmpeg/FFmpeg/commit/b08d7969c5 . Runtime archive and executable hashes are pinned in `runtime-lock.json`.
- Deno 2.9.8, MIT. License included in `licenses/Deno-MIT.txt`. Source: https://github.com/denoland/deno/tree/v2.9.8 .
- Font Awesome Free 6.4.0, license included with the vendored web assets in `_internal/web/static/vendor/fontawesome/`.
- yt-dlp, yt-dlp-ejs, FastAPI, uvicorn, pywebview and other Python dependency versions are recorded in `requirements-lock.txt`; their installed license/metadata files accompany the frozen dependencies where supplied by the packages.

OmniDownloader application and build source accompany this release. Native libraries and third-party code retain their respective licenses.

- Brand cloud artwork: Google Material Icons Outlined, Apache-2.0; source SVG, hashes and license in `shared/icons/material` in the corresponding source package.
- Windows native graphics: Microsoft.Graphics.Win2D 1.2.0, Microsoft Corporation. Upstream source is MIT-licensed; its notice is included in the WinUI client's `Assets/Licenses/Win2D-MIT.txt`. Source: https://github.com/microsoft/Win2D/tree/winappsdk/main . The NuGet package records internal revision `13ef75efabdb97ab9dc7f09565ae15d7d4bd2701`, which could not be resolved publicly. Its legacy license URL currently redirects to general Windows documentation; the bundled upstream notice does not replace the NuGet package's license terms.
- QR code rendering (WinUI 3 client): QRCoder 1.8.0, MIT License. Source: https://github.com/codebude/QRCoder .
