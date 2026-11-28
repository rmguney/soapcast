# Soapcast

Send any video on your Android phone to a TV, with subtitles, and control the TV from the phone.

## Casting
Open a video with Soapcast from any app (Open with, Share, external player) or paste a link, then pick a TV:
Google Cast (no Play Services), DLNA/UPnP, Roku, Kodi, Miracast, or the phone itself. Links, local files, HLS/DASH and
RTSP/RTMP work.

Files the TV can play are passed through as they are; otherwise [libVLC](https://www.videolan.org/vlc/libvlc.html)
rewraps or transcodes them, stepping down by itself if the TV rejects a format.

## Subtitles
Pick any language, then a file. Lookup uses the sources you add under Settings → Sources, or a `sources.json` in
`Android/data/app.soapcast/files/` ([example](config/sources.example.json)).

## Remote control
| TV | Mode |
|---|---|
| Android TV / Google TV with network debugging (port 5555) | Live screen: tap and swipe on a mirror of the TV |
| Google TV / Android TV | D-pad and keyboard, paired by a code on the TV |
| webOS | Touchpad for the TV's cursor |
| Tizen, Roku, Kodi | D-pad and keyboard |

ADB gives the phone full control of the TV; enable it only on a TV you own.

## Privacy
No telemetry, ads or crash reporting. Soapcast only talks to the video's server, your sources and your TVs.

## Build
```
build/android/build.sh Release    # needs Docker; -> out/apk-release/app.soapcast-Signed.apk (arm64)
```

## License
MIT. Uses libVLC and LibVLCSharp (LGPL-2.1+, unmodified), SharpCaster (MIT), Zeroconf (MIT) and Google.Protobuf
(BSD-3-Clause). The Android TV remote messages follow Google's polo.proto and androidtvremote2 (Apache-2.0).
