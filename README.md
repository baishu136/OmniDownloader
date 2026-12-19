<div align="center">

# OmniDownloader

<p>
  <a href="README.md">English</a> •
  <a href="README_ZH.md">简体中文</a> •
  <a href="README_ZH_TW.md">繁體中文</a> •
  <a href="README_JA.md">日本語</a>
</p>

[![Release](https://img.shields.io/github/v/release/baishu136/OmniDownloader?color=blue&label=Release)](https://github.com/baishu136/OmniDownloader/releases)
[![Android](https://img.shields.io/badge/Android-Jetpack%20Compose-green.svg)](app)
[![iOS](https://img.shields.io/badge/iOS-SwiftUI%20Native-orange.svg)](OmniDownloader-iOS)
[![Windows](https://img.shields.io/badge/Windows-WinUI%203%20%2B%20Web-blue.svg)](windows)
[![License](https://img.shields.io/badge/License-MIT-orange.svg)](LICENSE)

<p align="center">
  <img src="docs/images/screenshot.jpg" alt="OmniDownloader Screenshot" />
</p>

<p align="center">
  <img src="docs/images/screenshot-rules.jpg" alt="OmniDownloader Windows Desktop Download Rules" />
</p>

</div>

---

## Overview & Features

**OmniDownloader** is a modern, cross-platform media downloader built for convenient, comprehensive local downloading and a smooth native client experience. It natively supports **Android, iOS, and Windows**; if you need a **macOS** build, you can package and compile from the repository source.

- **Multi-Platform Extraction & Capture**: Native adapters for Bilibili (4K/1080P60 DASH & multi-part playlists), Douyin, Kuaishou, Xiaohongshu, Weibo, Heybox, YouTube, TikTok, X (Twitter), Instagram, Facebook, Pixiv (including Ugoira & creator gallery batch scraping), Reddit, and Pinterest. Windows and Android also bundle `yt-dlp` covering 1,600+ websites, plus built-in browser media capture and custom relay site support.
- **Flexible Export & Transcoding**: Lossless `MP4` video+audio muxing, video-only export, audio extraction (`MP3` / `M4A` / `FLAC` / `OPUS`), bidirectional `GIF` ↔ `MP4` FFmpeg conversion, HDR stream badges, original image & HD cover saving, and image-gallery ZIP archiving.
- **Batch Queue & Download Rules**: Multi-link / TXT import, automatic deduplication, and grouped collection progress cards. Windows includes a Download Rules engine to match by platform, URL, title/author keywords, and duration for automatic download actions, quality fallbacks, duplicate handling, and categorized folders.
- **Isolated Sessions & Local Security**: Per-platform isolated browser login and Netscape `cookies.txt` import with OS-level encrypted credential storage (Windows DPAPI / Android Keystore AES-GCM / iOS Keychain), HTTP/HTTPS/SOCKS5 proxy support, and full 4-language UI (**English, 简体中文, 繁體中文, 日本語**).

---

## Downloads & Supported Platforms

- **Official GitHub Releases**: [https://github.com/baishu136/OmniDownloader/releases/latest](https://github.com/baishu136/OmniDownloader/releases/latest)
- **Windows x64 portable** [OmniDownloader 1.0.0](https://github.com/baishu136/OmniDownloader/releases/tag/v1.0.0)
- **Android Latest APK**: [OmniDownloader\_LATEST.apk](https://github.com/baishu136/OmniDownloader/releases/latest/download/OmniDownloader_LATEST.apk)
- **Full Source Archive**: [OmniDownloader\_Source\_LATEST.zip](https://github.com/baishu136/OmniDownloader/releases/latest/download/OmniDownloader_Source_LATEST.zip)

| Platform | System Requirements | Installation & Notes |
| :--- | :--- | :--- |
| **Android** | Android 8.0 or later | Download and install the latest APK |
| **Windows** | Windows 10 / 11 (64-bit) | Download the portable bundle from Latest Release and extract ([Windows Guide](windows/README.md)) |
| **iOS** | iOS 15.0 or later | Requires self-signing or sideloading ([iOS Build \& Sideload Guide](OmniDownloader-iOS/README_IOS.md)) |
| **Web (v1.7.65 and earlier)** | Local browser via companion service | Bundled in Windows release or standalone archive, listens on `127.0.0.1:58000` by default |

---

## FAQ

### Quick Troubleshooting

If parsing fails, downloads stall, or the app behaves unexpectedly, try these steps first:

1. Update OmniDownloader to the latest version.
2. Check and update `yt-dlp` and other bundled components (if supported by your client).
3. Verify the original URL opens and plays normally in a regular browser.
4. Check your network connection and proxy settings.
5. For platforms requiring login, verify that your Cookie session is still valid.
6. Check free disk space and write permissions on the download folder.
7. Restart the app and re-parse the link.

If the issue persists, save the full error message for troubleshooting or reporting.

<details>
<summary><strong>1. Parsing & Download Issues</strong></summary>

#### `Unsupported URL`
The current extractor cannot recognize or handle the link.
- Use the full URL of the specific post or video page.
- Open short links in a browser first and copy the resolved destination URL.
- Avoid pasting search pages or unsupported profile/collection pages.
- Update `yt-dlp`.
- If it still fails, submit the link and error log in an issue.

#### `No video formats found`
The extractor could not retrieve downloadable media formats. Common causes include login requirements, expired Cookies, platform API changes, regional/account restrictions, unfinished video processing, or outdated components.
1. Confirm the video plays normally in a browser.
2. Update `yt-dlp`.
3. Sign in again or import a valid Cookie for that platform.
4. Switch to a network that can access the platform cleanly.
5. Test another public video on the same platform—if only one item fails, it is usually restricted by that specific post.

#### `HTTP Error 403: Forbidden`
The server rejected the request due to authentication, IP risk controls, expired temporary media URLs, or platform restrictions.
- Re-parse the original link instead of retrying expired stream URLs in old tasks.
- Update download components and verify your Cookie session.
- Keep your browser and OmniDownloader on the same stable network environment.
- Lower concurrent parsing and download limits.

#### `HTTP Error 429: Too Many Requests`
Too many requests triggered platform rate limiting.
- Pause batch tasks and lower concurrency.
- Wait for the cooldown to expire and avoid resubmitting the same URL repeatedly.

#### `HTTP Error 404` or `410`
The target media may have been deleted, expired, or made private. Re-check the original link to confirm the content still exists.

#### Parsing succeeded, but downloading failed
Parsing and downloading are separate stages. Even after title, thumbnail, and formats load, downloads can still fail due to CDN reachability, expired stream URLs, changed permissions, unwritable directories, or muxing errors. Re-parse and retry while checking network, folder permissions, and logs.

#### Download progress stuck at 0%
The engine may be connecting, resolving media segments, waiting in the queue, or reconnecting. Check your network, reduce concurrency, pause heavy bandwidth apps, or cancel and re-parse the task.

#### Why is the download speed slow?
Speed depends on the platform CDN, local network, proxy node quality, platform throttling, concurrency, and disk speed. Try switching networks, reducing concurrent tasks, or tuning download settings. Increasing thread count does not always improve speed and may trigger rate limits.

#### Can interrupted downloads be resumed?
Depends on the platform, media type, whether temporary files remain intact, and server range-request support. Regular files can often resume, while segmented streams, expired URLs, or tasks already in transcoding may require restarting. Do not manually delete temporary files before completion.

#### Still unable to download after updating the app
App versions and extractor component versions are separate. Check `yt-dlp`, `yt-dlp-ejs`, and `FFmpeg` in component management if available. When a platform changes its API, you may also need to wait for an upstream extractor or client update.

</details>

<details>
<summary><strong>2. Cookies & Login Sessions</strong></summary>

#### What is a Cookie?
Cookies store website login sessions and authentication state. Some platforms allow public downloads without login, while high resolutions, age-restricted posts, or protected resources require an authenticated session.

#### Which platforms may require Cookies?

| Platform | Common Login Requirements |
| :--- | :--- |
| Bilibili | High resolution, high frame rate, and restricted content |
| YouTube | Bot/identity verification and restricted content |
| Instagram | Login checks and rate-limit mitigation |
| X / Twitter | Account verification and restricted media |
| TikTok | Certain posts and access verification |
| Douyin | Certain APIs and login verification |
| Xiaohongshu | Certain notes and API verification |
| Kuaishou | Certain posts and account verification |
| Facebook | Login-only content |
| Pixiv | Restricted artworks and login-only content |

> Not every platform or post requires Cookies.

#### How do I configure Cookies?
Depending on your client, you can:
- Sign in through the client's isolated login window (Windows isolated Edge / WebView2, Android WebView, iOS WKWebView).
- Manually import a Netscape-format `cookies.txt` file.
- Use QR sign-in or `SESSDATA` quick setup for Bilibili.

#### What format should `cookies.txt` use?
Standard **Netscape Cookie file format**. Plain JSON, HTML source, or renamed text files will not work. Ensure the file matches the target platform and is still valid.

#### Why does it still ask to log in after I signed in?
Common causes: the login window session was not saved/synced, the Cookie expired or was revoked, the export is incomplete, it was imported under the wrong platform, login and download used different networks, or the platform triggered an extra security challenge. Sign in again, save the session, and re-parse.

#### Why do Cookies expire automatically?
Signing out, changing passwords, switching devices/networks, natural session expiration, or security challenges can invalidate Cookies. Cookies are not permanent.

</details>

<details>
<summary><strong>3. Quality, Formats & Media Processing</strong></summary>

#### Why can't I download 1080P, 2K, or 4K?
OmniDownloader can only download streams actually offered by the platform to your current session. Maximum quality depends on source resolution, platform transcoding, account tier, codec, API availability, and extractor support. Try re-parsing with a valid login session.

#### Why does available quality differ from the official app?
Official apps and third-party extractors may use different APIs, codecs, and access permissions. Quality shown in the official app is not guaranteed to be exposed through third-party endpoints.

#### Does OmniDownloader upscale video quality?
No. It never invents detail absent from the source. To preserve original quality, choose original streams and lossless muxing instead of unnecessary re-encoding.

#### Why does my downloaded video have no sound?
You may have selected a video-only format, or audio muxing failed. Choose a video+audio mode, verify `FFmpeg` is intact, re-download, and test with a player that supports the codec.

#### Why did I get separate video and audio files?
Platforms like Bilibili and YouTube use DASH separate streams for high resolutions, which `FFmpeg` merges afterward. If two separate files remain, check the log for merge errors.

#### Why won't an MP4 file play?
MP4 is a container that may hold HEVC or AV1 streams unsupported by older players, or merging may have been interrupted. Use a modern player (e.g., VLC/mpv) or transcode to H.264 + AAC when needed.

#### Why isn't an exported FLAC file truly lossless?
Converting a lossy source audio stream to FLAC cannot restore lost audio data. Outputting in a lossless container does not make a lossy source lossless.

#### Why are converted GIF files so large?
GIF compression is far less efficient than modern video codecs. Lower the resolution, frame rate, duration, or color count—or use MP4 where supported.

#### Why does the downloaded video still have a watermark?
Watermark-free downloading relies on clean official media streams. If a watermark is burned directly into the source video frames, standard downloading cannot remove it.

#### Why do HDR video colors look washed out or wrong?
Your player, monitor, or OS may not support that HDR transfer format or tone mapping. Use an HDR-capable player or convert to SDR for standard displays.

#### `Requested format is not available`
The selected format expired or is unavailable under your current session. Re-parse the URL and select from the refreshed format list.

#### `FFmpeg not found` or merge failure
Verify the `FFmpeg` binary is intact, not quarantined by antivirus software, and that the output folder is writable. Use built-in component repair/update if available.

</details>

<details>
<summary><strong>4. Network & Proxy</strong></summary>

#### Why can my browser play the video while OmniDownloader cannot download it?
Your browser and the download engine may use different proxies, DNS settings, sessions, request headers, or media CDNs. Check OmniDownloader's proxy settings and ensure your proxy client routes the app process.

#### How should I configure a proxy?
Enter your proxy address and port in client settings. Distinguish between HTTP proxy, SOCKS5 proxy, system proxy, and TUN mode—do not enter your proxy client's web UI/dashboard port by mistake.

#### Why do domestic sites work while overseas sites fail (or vice versa)?
Different platforms use different servers, CDNs, and routing rules. Confirm your active network/proxy can reach both the site and its media CDN.

</details>

<details>
<summary><strong>5. Client Runtime Issues (Android / Windows)</strong></summary>

#### Blank white screen on startup (Android)
Some devices may launch normally once and show a white screen on subsequent launches. Restart the app and update to the latest release; if clearing data is required every time, report your device model, OS version, and reproduction steps.

#### Downloads stop in background or slow down when screen is locked (Android)
OEM battery savers and Wi-Fi sleep policies (vivo, iQOO, Xiaomi, OPPO, etc.) often restrict background tasks. Exclude OmniDownloader from battery optimization, allow background execution and notifications, and avoid swiping the app away during large downloads.

#### Phone heats up or drains battery quickly while downloading
High-speed transfers, muxing, and especially high-res video or GIF transcoding are CPU-intensive. Reduce concurrent tasks and avoid unnecessary transcoding.

#### Cannot connect to local service (Windows)
The Windows client relies on its local core service for parsing, downloading, and queue management. Failures usually stem from port conflicts (default `127.0.0.1:58000`), crashed background processes, incomplete extraction, or firewall/antivirus blocks.
1. Fully exit OmniDownloader and check Task Manager for leftover processes.
2. Restart the app and verify local service port settings.
3. Re-extract the full release archive if needed.

#### Built-in browser fails to launch or shows blank (Windows)
Windows Browser Assist relies on `WebView2`, and isolated login windows rely on Microsoft Edge. Verify `WebView2 Runtime` and Edge are installed, Windows updates are current, proxy rules apply, and package files are intact.

#### Window transparency/backdrop glitch (Windows)
Windows builds, GPU drivers, system transparency settings, and capture permissions affect backdrop materials (unsupported environments fall back automatically). Update GPU drivers, check Windows transparency/capture settings, toggle materials, or use Default/Solid backdrop.

#### Cannot delete or move downloaded files
The file may still be locked by the download engine, `FFmpeg`, the built-in/external player, or Explorer preview. Stop active tasks or close previews first.

#### Will updating the app delete existing downloaded files?
Normal updates never delete files saved in your separate download directory.

</details>

<details>
<summary><strong>6. Platform-Specific Issues</strong></summary>

- **Bilibili**
  - **Cannot select 1080P60, 1080P+, or 4K**: Verify login status and account privileges, then re-parse.
  - **Incomplete collection or multi-part parsing**: Use the full video page URL and check multi-part selection options.
  - **Collection cover mismatch**: Download the specific cover manually for now and report the URL.
  - **Cannot connect to `api.bilibili.com`**: Check network, DNS, and proxy rules.
- **YouTube**
  - **`Sign in to confirm you're not a bot`**: Update components, check your valid login session and network, and complete verification.
  - **Missing video formats**: Verify `yt-dlp`, `yt-dlp-ejs`, and the JS runtime are intact (Windows bundles `Deno`; Android bundles `QuickJS`).
  - **`PO Token` or `SABR` warnings**: Related to YouTube access verification/transport changes—update components and follow upstream `yt-dlp` guidance.
  - **Livestreams fail to download**: Depends on live state and extractor support; retry once the replay VOD is published.
- **Douyin / Kuaishou / Xiaohongshu / TikTok**
  - **Unrecognized share link**: Open the short link in a browser and paste the resolved full post URL.
  - **Highest quality unavailable**: The platform endpoint may only expose certain qualities to the current method.
  - **Incomplete image gallery**: May result from post type, login state, or API changes; update and retry.
- **Instagram / Facebook / X**
  - **No video formats found**: Check whether the post is public, requires login, and whether Cookies are valid.
  - **All links on a platform suddenly fail**: Likely an API change, verification challenge, or rate limit; update components and test with another public post.
  - **Partial media extracted from image posts**: Different post layouts use different endpoints and may not all be covered simultaneously.
- **Pixiv**
  - **Images fail to download**: Verify the artwork is accessible and your account session meets access requirements.
  - **Ugoira cannot save as video/GIF**: Pixiv Ugoira consists of frame archives + timing metadata requiring conversion; verify `FFmpeg` is working properly.

</details>

<details>
<summary><strong>7. Download Components & Updates</strong></summary>

- **What is `yt-dlp`?**  
  An open-source media extraction and download component used alongside OmniDownloader's native site adapters. Repositories: [yt-dlp](https://github.com/yt-dlp/yt-dlp) · [yt-dlp-nightly-builds](https://github.com/yt-dlp/yt-dlp-nightly-builds).
- **What is `FFmpeg`?**  
  Handles audio/video muxing, container remuxing, audio extraction, transcoding, and GIF ↔ MP4 conversion. Repository: [FFmpeg](https://github.com/FFmpeg/FFmpeg).
- **What are `Deno` / `QuickJS`?**  
  JavaScript runtimes (Windows bundles `Deno`; Android bundles `QuickJS`) paired with `yt-dlp-ejs` to solve YouTube JavaScript challenges—not standalone downloaders.
- **`yt-dlp` Stable vs. Nightly**

  | Channel | Characteristics |
  | :--- | :--- |
  | **Stable** | Official releases with higher stability (default for built-in client updates) |
  | **Nightly** | Frequent builds with earlier platform fixes, but higher risk of regressions |

- **Why didn't updating `yt-dlp` fix my issue?**  
  Some platforms use OmniDownloader's own native extractors, session handling, muxing, or UI logic, which are independent of `yt-dlp`.

</details>

<details>
<summary><strong>8. Other Questions</strong></summary>

- **Why does a supported platform still fail on certain links?**  
  Platform support does not guarantee every post type, URL format, resolution, or account-gated item, and upstream APIs change over time.
- **Are DRM-protected streams supported?**  
  No. OmniDownloader does not bypass or decrypt DRM; it is intended for media you are authorized to access and archive.
- **Do downloads go through third-party servers?**  
  Local parsing and downloading run directly on your device. Requests only touch external services if you explicitly enable a third-party relay or proxy.
- **Is OmniDownloader free?**  
  Yes. It is open source and free via the official GitHub repository—no license keys required. Third-party platform subscriptions are separate.
- **Does it support every website?**  
  No. Compatibility depends on native adapters, `yt-dlp` extractors, and site access restrictions.

</details>

---

## Common Error Reference

<details>
<summary><strong>0. OmniDownloader Built-in Error Codes</strong></summary>

| Error Code | Meaning | How to Fix |
| :--- | :--- | :--- |
| `[AUTH_REQUIRED]` | Login or authorization required | Sign in to the platform or import valid Cookies and re-parse |
| `[COOKIE_INVALID]` | Cookie file invalid or unreadable | Ensure standard Netscape format; sign in or re-export |
| `[CHALLENGE_REQUIRED]` | Captcha or bot verification triggered | Complete verification in the built-in browser or official site |
| `[BROWSER_ASSIST_REQUIRED]` | No public direct stream on page | Open and play the target media in Browser Assist to capture |
| `[MEDIA_ID_MISMATCH]` | Returned item does not match target ID | Refused to download recommended video; check URL or log in |
| `[MEDIA_UNCONFIRMED]` | No valid media stream retrieved | Retry, verify session, or update extractors |
| `[PREVIEW_ONLY]` | Only preview clip retrieved | Check membership or creator-tier permissions |
| `[ACCESS_DENIED]` | Account lacks access permission | Verify post visibility and active account |
| `[QUALITY_UNAVAILABLE]` | Requested resolution/codec unavailable | Re-parse and pick from available formats |
| `[SOURCE_EXPIRED]` | Temporary stream URL expired | Re-parse the URL to refresh stream links |
| `[RATE_LIMITED]` | Too many requests | Pause batch queue, lower concurrency, and wait |
| `[PROXY_ERROR]` | Proxy connection or handshake failed | Check proxy protocol/port; clear app proxy if using system VPN |
| `[NETWORK_ERROR]` | Network request failed | Check network, DNS, and firewall |
| `[CONTENT_UNAVAILABLE]` | Deleted, private, or restricted content | Confirm the post is still accessible in a browser |
| `[NO_MEDIA]` | Not a supported video/audio post | Ensure URL points to a media post; use image export for galleries |
| `[EXTRACTOR_CHANGED]` | Platform layout or API changed | Update OmniDownloader / `yt-dlp`, or open an Issue |
| `[ENGINE_UNAVAILABLE]` | Engine component missing or incompatible | Verify release package integrity or repair components |
| `[POSTPROCESS_FAILED]` | Muxing or transcoding failed | Check FFmpeg and disk space; inspect full logs |
| `[EXPORT_FAILED]` | Final file write/export failed | Check folder permissions, free space, and path length |

</details>

<details>
<summary><strong>1. Network & Connection Errors</strong></summary>

| Error Keyword | Likely Cause | Troubleshooting |
| :--- | :--- | :--- |
| `Connection timed out` | Connection timed out | Check network, proxy, and firewall |
| `Read timed out` | Server response timed out | Switch networks or lower concurrency |
| `Connection refused` | Target service refused connection | Check proxy port and local service |
| `Connection reset by peer` | Connection reset by remote host | Check network stability and re-parse |
| `RemoteDisconnected` | Server closed connection early | Reduce request rate and retry |
| `Network is unreachable` | Cannot reach target network | Check network connection and proxy routing |
| `Failed to establish a new connection` | Connection could not be established | Check proxy, DNS, and firewall |
| `Failed to resolve hostname` | DNS resolution failed | Check or switch DNS servers |
| `getaddrinfo failed` | Domain lookup failed | Check DNS and network settings |
| `ProxyError` | Proxy connection error | Check proxy protocol, host, and port |
| `SSLError` | SSL/TLS handshake error | Check system clock, certificates, and proxy |
| `Certificate verify failed` | SSL certificate verification failed | Update system certificates; check HTTPS interception |
| `IncompleteRead` | Incomplete data transfer | Switch to a stable network and re-download |
| `Unexpected EOF` | Transfer ended unexpectedly | Check network and re-parse |

</details>

<details>
<summary><strong>2. HTTP Status Code Errors</strong></summary>

| Error Keyword | Likely Cause | Troubleshooting |
| :--- | :--- | :--- |
| `HTTP Error 400` | Bad request parameters | Update extractors; check Cookie format |
| `HTTP Error 401` | Unauthorized | Sign in again or import valid Cookies |
| `HTTP Error 403` | Access forbidden | Check account permissions, network, and fresh stream URL |
| `HTTP Error 404` | Resource not found | Verify original URL and re-parse |
| `HTTP Error 410` | Resource permanently removed | Confirm the content still exists |
| `HTTP Error 416` | Invalid byte range | Re-parse and restart download |
| `HTTP Error 429` | Rate limit exceeded | Pause queue, lower concurrency, and wait |
| `HTTP Error 451` | Unavailable for legal reasons | Check regional/legal access restrictions |
| `HTTP Error 500` | Internal server error | Retry later |
| `HTTP Error 502` | Bad gateway | Check proxy or relay service |
| `HTTP Error 503` | Service temporarily unavailable | Check platform service status |
| `HTTP Error 504` | Gateway timeout | Switch networks or check relay service |

</details>

<details>
<summary><strong>3. URL & Media Extraction Errors</strong></summary>

| Error Keyword | Likely Cause | Troubleshooting |
| :--- | :--- | :--- |
| `Unsupported URL` | Unsupported link type | Use full post URL and update extractors |
| `Invalid URL` | Malformed or incomplete URL | Re-copy the original link |
| `No video formats found` | No downloadable formats returned | Check login, network, and extractors |
| `No suitable extractor` | No matching extractor | Update `yt-dlp` and check platform support |
| `Unable to extract` | Metadata extraction failed | Update components and test other links |
| `Unable to extract initial data` | Webpage data extraction failed | Check login state and platform API changes |
| `Failed to parse JSON` | Unexpected API response | Check network, login, and extractor version |
| `JSONDecodeError` | Non-JSON response received | Check if a captcha or error page was returned |
| `Video unavailable` | Video cannot be accessed | Check post status and permissions |
| `Private video` | Private video | Verify your account has access |
| `This video is not available` | Content unavailable | Check source post and platform limits |
| `This live event has not started` | Livestream not started | Retry after stream starts or replay is available |
| `Requested format is not available` | Selected quality/format unavailable | Re-parse and choose an available format |
| `No matching formats` | Filters too strict | Relax quality or codec constraints |
| `DRM protected` | Content uses DRM | DRM-protected streams are not supported |

</details>

<details>
<summary><strong>4. Cookie & Authentication Errors</strong></summary>

| Error Keyword | Likely Cause | Troubleshooting |
| :--- | :--- | :--- |
| `Login required` | Platform requires login | Sign in and save session |
| `Authentication required` | Missing authentication | Configure valid Cookies |
| `Authentication failed` | Authentication rejected | Sign in again and re-import Cookies |
| `Sign in to confirm you're not a bot` | YouTube bot check | Complete verification; check session and network |
| `Sign in to confirm your age` | Age-restricted content | Use an eligible signed-in account |
| `Invalid cookies` | Invalid Cookie data | Re-export and import valid Cookies |
| `Cookies are no longer valid` | Session invalidated | Sign in again |
| `does not look like a Netscape format cookies file` | Wrong Cookie file format | Import a standard Netscape `cookies.txt` |
| `CookieLoadError` / `http.cookiejar.LoadError` | Failed to parse Cookie file | Check file encoding and Netscape format |
| `Session expired` | Login session expired | Sign in again |

</details>

<details>
<summary><strong>5. Download Stage Errors</strong></summary>

| Error Keyword | Likely Cause | Troubleshooting |
| :--- | :--- | :--- |
| `Unable to download video data` | Media transfer failed | Inspect the underlying error message |
| `Unable to download webpage` | Webpage fetch failed | Check network, login, and HTTP status |
| `Unable to download API page` | Platform API request failed | Check network and extractors |
| `ContentTooShortError` | Truncated download | Switch networks and re-download |
| `fragment not found` | Media segment missing | Re-parse to refresh segment URLs |
| `giving up after retries` | Exceeded retry limit | Check root cause instead of infinite retries |
| `The downloaded file is empty` | Zero bytes received | Check media URL, permissions, and format |
| `Unable to resume` | Resume failed | Keep temp files or create a fresh task |
| `Unable to rename file` | Rename failed | Check file locks, path, and permissions |
| `HTTP Error 403 during download` | Media CDN rejected transfer | Re-parse and verify login and network |

</details>

<details>
<summary><strong>6. FFmpeg & Media Processing Errors</strong></summary>

| Error Keyword | Likely Cause | Troubleshooting |
| :--- | :--- | :--- |
| `FFmpeg not found` | Missing FFmpeg binary | Repair/update FFmpeg; check antivirus quarantine |
| `ffmpeg exited with code 1` | Media processing failed | Inspect full FFmpeg error output |
| `Invalid data found when processing input` | Corrupted or invalid input | Re-download and verify source file |
| `moov atom not found` | Incomplete/corrupted MP4 | Re-download or check muxing step |
| `Unknown encoder` | Encoder unavailable | Check FFmpeg build support |
| `Encoder not found` | Requested encoder missing | Switch codec or repair FFmpeg |
| `Decoder not found` | Missing decoder | Update FFmpeg |
| `Error initializing output stream` | Incompatible output parameters | Reset transcoding settings to default |
| `Could not write header` | Muxing/write failed | Check container, codec, and folder permissions |
| `Error opening output file` | Cannot create output file | Check file path and write permissions |
| `Unable to merge formats` | Video/audio merge failed | Check FFmpeg, temp files, and free space |
| `Conversion failed` | Transcoding failed | Check preceding detailed error log |
| `Cannot allocate memory` | Out of memory | Lower concurrency and transcoding load |

</details>

<details>
<summary><strong>7. Filesystem & Storage Errors</strong></summary>

| Error Keyword | Likely Cause | Troubleshooting |
| :--- | :--- | :--- |
| `Permission denied` | Insufficient permissions | Grant access or choose another folder |
| `Access is denied` | OS blocked file access | Check permissions and file locks |
| `No space left on device` | Disk full | Free up space or change output drive |
| `Disk quota exceeded` | Storage quota reached | Free up space or check quota limits |
| `Read-only file system` | Read-only target storage | Select a writable directory |
| `FileNotFoundError` | Missing file or directory | Verify output path and temp files |
| `File name too long` | Path/filename exceeds OS limit | Shorten filename or choose a shallower folder |
| `Invalid argument` | Illegal path or parameter | Check filename characters and custom options |
| `WinError 32` | File in use by another process | Close players or Explorer preview |
| `WinError 5` | Windows access denied | Check permissions and security software |
| `File already exists` | Target file exists | Rename or adjust duplicate policy |
| `Input/output error` | Disk I/O failure | Check drive health and filesystem |

</details>

<details>
<summary><strong>8. Bilibili-Specific Errors</strong></summary>

| Error Keyword | Likely Cause | Troubleshooting |
| :--- | :--- | :--- |
| `412 Precondition Failed` | Platform anti-abuse block | Lower request rate; check login and network |
| `-101` | Not logged in | Configure a valid login session |
| `-111` | CSRF check failed | Sign in again with a complete session |
| `-400` | Invalid request parameters | Update extractors |
| `-403` / `-10403` | Insufficient permissions or regional/copyright restriction | Check account privileges and region |
| `-404` | Resource not found | Verify video availability |
| `-412` | Request blocked | Pause requests and check network |
| `-509` | Rate limit exceeded | Lower concurrency and request frequency |
| `-352` | Risk control / verification | Complete verification on Bilibili |
| `Failed to connect to api.bilibili.com` | Cannot reach Bilibili API | Check DNS, network, and proxy |

</details>

<details>
<summary><strong>9. YouTube-Specific Errors</strong></summary>

| Error Keyword | Likely Cause | Troubleshooting |
| :--- | :--- | :--- |
| `Sign in to confirm you're not a bot` | Bot verification required | Check login session and network |
| `No supported JavaScript runtime could be found` | Missing JS runtime | Check bundled `Deno` (Windows) or `QuickJS` (Android) |
| `Signature extraction failed` | Signature parsing failed | Update `yt-dlp` and related components |
| `nsig extraction failed` | JS challenge failed | Update `yt-dlp`, JS runtime, and `yt-dlp-ejs` |
| `n challenge solving failed` | JS challenge solver failed | Check `Deno` / `QuickJS` and `yt-dlp-ejs` |
| `PO Token` | Extra access token required | Update components; see upstream `yt-dlp` docs |
| `SABR` | Transport protocol change | Update `yt-dlp` and try alternate formats |
| `Only images are available for download` | No A/V streams returned | Check JS runtime and extractors |
| `The following content is not available on this app` | Client/access restriction | Update components and check video access |

</details>

<details>
<summary><strong>10. Instagram / X / Facebook Errors</strong></summary>

| Error Keyword | Likely Cause | Troubleshooting |
| :--- | :--- | :--- |
| `No video formats found` | No media formats returned | Check Cookies and update extractors |
| `Login required` | Login required | Configure a valid session |
| `Rate-limit reached` | Rate limit triggered | Pause tasks and lower concurrency |
| `This tweet is unavailable` | Post inaccessible | Check original URL and visibility |
| `Unable to extract media` | Media extraction failed | Update components and check post type |
| `Please wait a few minutes before you try again` | Temporary platform block | Stop retrying and wait for cooldown |

</details>

<details>
<summary><strong>11. Windows Client Runtime Errors</strong></summary>

| Error Keyword | Likely Cause | Troubleshooting |
| :--- | :--- | :--- |
| `Windows App Runtime` | Missing or damaged self-contained runtime files | Re-extract the full official release archive; do not move only the `.exe` |
| `0xc000007b` | Dependency/architecture mismatch | Re-extract full archive; check Visual C++ Redistributable |
| `0xc0000135` | Missing required runtime | Re-extract full archive; check .NET dependencies |
| `DLL not found` | Missing DLL | Check package integrity and antivirus quarantine |
| `WebView2 Runtime not found` | Missing browser runtime | Install Microsoft Edge WebView2 Runtime |
| `ModuleNotFoundError` | Missing Python module | Verify core engine files; re-extract release |
| `Address already in use` | Local service port occupied | Check port (default `58000`) and lingering processes |
| `WinError 10048` | Local port already in use | Check running local service processes |
| `WinError 10061` | Local connection refused | Verify the core service started successfully |
| `Failed to start server` | Core service failed to launch | Check service logs and bundled components |

</details>

<details>
<summary><strong>12. Android Client Runtime Errors</strong></summary>

| Error Keyword / Symptom | Likely Cause | Troubleshooting |
| :--- | :--- | :--- |
| `INSTALL_FAILED_UPDATE_INCOMPATIBLE` | APK signature mismatch | Back up data and uninstall the previous version |
| `INSTALL_FAILED_INSUFFICIENT_STORAGE` | Not enough storage | Free up device storage |
| `INSTALL_FAILED_OLDER_SDK` | Android version too old | Requires Android 8.0 or later |
| `SecurityException` | Permission or system restriction | Check app permissions and OS compatibility |
| `EACCES` | Storage permission denied | Re-grant access or choose another save folder |
| `ENOSPC` | Storage full | Free up device storage |
| `OutOfMemoryError` | Out of memory | Reduce concurrent tasks and restart app |
| `ANR` | App Not Responding | Restart app and submit reproduction details |
| `SIGSEGV` | Native component crash | Update app and attach crash logs |
| White screen on launch | Corrupted init/persisted state | Force stop, clear cache, and update |
| Background download stops | OS background restrictions | Disable battery optimization and allow background activity |

</details>

---

## Issue Reporting

If the steps above do not resolve your issue, please open an issue on [GitHub Issues](https://github.com/baishu136/OmniDownloader/issues).

- **Please include**: OmniDownloader version, client platform (Android / Windows / iOS / Web), target platform with a public sample URL, and the full error log.
- **Helpful extras**: OS version, device/hardware specs, `yt-dlp` / component versions, whether Cookies or a proxy are enabled, reproduction steps, and screenshots/recordings.

> **Privacy Reminder**: Always sanitize logs and screenshots before posting. **Never share Cookies, tokens, passwords, or other sensitive credentials publicly.**

---

## Build & Quick Start

See platform-specific docs for detailed build instructions and dependencies:

- **Windows (Python 3.12 + .NET 8 / Windows App SDK 1.6)**: See [windows/README.md](windows/README.md) and [windows/winui3/README.md](windows/winui3/README.md)
  ```powershell
  # Run local core service for debugging
  python -m uvicorn omni_server:app --app-dir windows --host 127.0.0.1 --port 58000

  # Build and launch WinUI 3 client
  powershell -ExecutionPolicy Bypass -File "windows\winui3\build_winui.ps1" -RunApp
  ```
- **Android (Gradle / Android Studio)**: Run `./gradlew assembleDebug` from the repository root.
- **iOS (Xcode 16.4+)**: Open `OmniDownloader-iOS/OmniDownloader.xcodeproj`; see [OmniDownloader-iOS/README\_IOS.md](OmniDownloader-iOS/README_IOS.md) for signing and CI details.
- **Local CLI**: Control the Windows local REST API queue via CLI; see [agent-harness/OMNIDOWNLOADER.md](agent-harness/OMNIDOWNLOADER.md).

---

## License & Disclaimer

Licensed under the [MIT License](LICENSE).

Parts of OmniDownloader rely on third-party platform interfaces and open-source download components; API changes, access limits, and network conditions may affect availability. Only download content you have the legal right to access and archive, and comply with all applicable laws and platform terms of service.

---

## ☕ Sponsorship & Support

If you find this project helpful, feel free to buy the author a coffee! Your support is the greatest motivation to maintain and improve this project.

- **Afdian (爱发电)**: [https://afdian.com/a/BaiShu123987](https://afdian.com/a/BaiShu123987)
- **Reward QR code** (scan to support):

<p align="center">
  <img src="docs/images/sponsor_reward.png" width="240" alt="Reward QR code" />
</p>

---

## Star History

[Star History Chart](https://www.star-history.com/#baishu136/OmniDownloader&Date)
