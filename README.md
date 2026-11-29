<p align="center">
  <img src=".github/readme/icon.png" width="96" alt="">
</p>
<h1 align="center">Soapcast</h1>
<p align="center">
  An Android app that plays videos from other apps or links on network TVs, with subtitles,<br>and works as a remote for several TV platforms.
</p>

<table align="center">
  <tr>
    <td align="center"><img src=".github/readme/cast.gif" width="250" alt="Casting a video handed over by another app"></td>
    <td align="center"><img src=".github/readme/remote.png" width="250" alt="Remote screen"></td>
  </tr>
  <tr>
    <td align="center"><sub>Cast sheet</sub></td>
    <td align="center"><sub>Remote</sub></td>
  </tr>
</table>

## How it works

1. **Hand over a video.** Open or share a video or link with Soapcast from another app, or pick a file or paste a link
   on the Home screen.
2. **Pick a TV.** A sheet opens over the sending app. It looks up the title from the file name, lists subtitle
   languages and shows the TVs found on the Wi-Fi. *Not this title?* corrects a wrong match.
3. **Play.** The phone serves the video to the TV, changing it only as much as the TV needs (see
   [Formats](#formats)).
4. **Control.** Pause, seek, skip 30 seconds or stop from the sheet or the notification, or open the remote. When
   the sheet closes, the playback position goes back to the app that handed the video over.

Opening Soapcast from its icon shows **Your TVs**: the remembered TVs, each with a remote and a *Play a video*
shortcut.

## TVs

| TV | Plays through | Subtitles | Remote |
|---|---|---|---|
| Google TV, Android TV, Chromecast | Google Cast (no Play Services needed) | WebVTT track | D-pad, keys and text, after pairing once with a code shown on the TV |
| LG webOS | DLNA | SRT, if the TV reads it | Touchpad and D-pad |
| Samsung Tizen | DLNA | SRT, if the TV reads it | D-pad, keys and text |
| Roku | Roku | None | D-pad, keys and text |
| Kodi | Kodi JSON-RPC (found on the network or added by address) | SRT (Kodi 20+) | D-pad, keys and text |
| Other DLNA/UPnP renderers | DLNA | SRT, if the renderer reads it | None |

Videos can also play in the phone's own player or go to the TV through screen mirroring (Miracast). An Android TV
with network ADB enabled also gets a live view of its screen with tap and swipe; this gives full device access, so
use it only on your own TV.

## Formats

Input can be a plain video file or URL, a local file, or an HLS, DASH, RTSP or RTMP stream. The original file is sent
when the TV can play it. Otherwise [libVLC](https://www.videolan.org/vlc/libvlc.html) works on the phone in steps,
going one step further each time the TV rejects the result:

1. rewrap into a container the TV accepts (MPEG-TS or MKV),
2. convert the audio to AAC (unless Dolby passthrough is on in Settings, for an AV receiver or soundbar),
3. convert the video to H.264 720p.

## Subtitles and titles

Subtitles passed along by the sending app are always offered. Title lookup and subtitle search use sources you set,
and none are bundled. Set them in Settings → Sources, or put a `sources.json` in `Android/data/app.soapcast/files/`
with a title catalog search URL and any number of subtitle sources:

```json
{
  "catalogSearch": "https://catalog.example.org/catalog/{type}/search={query}.json",
  "subtitles": [
    { "name": "Example subtitles", "url": "https://subtitles.example.org" }
  ]
}
```

`{type}` and `{query}` are filled in for each lookup. Subtitle text is decoded with the right character set for its
language before it is sent to the TV.

## Requirements and privacy

- Android 10 or newer (arm64), on the same Wi-Fi as the TV.
- No telemetry and no crash reporting. Crash details go to a local file; Settings → Troubleshooting has a self-check
  and the app log.
- While casting, the relay answers only the selected TV. With root access it also adds a firewall rule for the relay
  port.

## Build

```
build/android/build.sh Release    # needs Docker -> out/apk-release/app.soapcast-Signed.apk
```

`tests/` holds the unit tests (run in the same Docker image), a stub TV server for the Google TV, webOS, Tizen and
ADB protocols, and `tests/smoke.sh`, a check against a connected device.

## License

Soapcast is released under the [MIT License](LICENSE). It uses:

| Component | Used for | License |
|---|---|---|
| [libVLC](https://www.videolan.org/vlc/libvlc.html) | Probing, rewrapping and converting videos; the phone's own player | LGPL-2.1+ (unmodified) |
| [LibVLCSharp](https://code.videolan.org/videolan/LibVLCSharp) | .NET bindings for libVLC | LGPL-2.1+ (unmodified) |
| [SharpCaster](https://github.com/Tapanila/SharpCaster) | Google Cast | MIT |
| [Zeroconf](https://github.com/novotnyllc/Zeroconf) | Finding TVs over mDNS | MIT |
| [Google.Protobuf](https://github.com/protocolbuffers/protobuf) | Cast messages (through SharpCaster) | BSD-3-Clause |

The Android TV remote messages follow Google's `polo.proto` and the `remotemessage.proto` of
[androidtvremote2](https://github.com/tronikos/androidtvremote2) (Apache-2.0).
