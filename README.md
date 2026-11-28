# Soapcast

Send any video on your Android phone to a TV, with subtitles. Open a video with Soapcast from another app (Open with,
Share, or a player app's external-player option) or paste a link, pick a subtitle and a TV.

**TVs:** Google Cast (no Play Services needed), DLNA/UPnP, Roku, Kodi, Miracast mirroring, or the phone itself.

**Sources:** HTTP(S) links (including media servers on your network or phone), local and shared files, HLS/DASH
playlists, RTSP/RTMP. Headers, a title, a start position and subtitle files passed by the sending app are used, and the
position is handed back when you leave.

## How it plays
The TV pulls everything from one relay port on the phone, with a random per-session token.
- **Direct:** files the TV can play are passed through as they are, with native seeking.
- **Remux:** otherwise [libVLC](https://www.videolan.org/vlc/libvlc.html) rewraps the video (MPEG-TS, or MKV for HEVC
  on Cast) and converts audio the TV can't take (DTS, multichannel AAC, AC-3 unless passthrough is on) to AAC.
- **Transcode:** video codecs the TV can't play become H.264 720p.
- **Fallback:** if the TV rejects a format, it steps down by itself: original → rewrap with AAC → H.264.

With root, an iptables chain keeps the relay port closed to everyone except the chosen TV.

## Subtitles
Pick any language the sources offer, then a file in it; the app remembers the last language you picked. Subtitles
are converted to WebVTT or SRT in UTF-8, including from legacy code pages.

Online lookup needs sources, which you add under **Settings → Sources** or by copying a `sources.json` to
`Android/data/app.soapcast/files/` ([example](config/sources.example.json)):
- `catalogSearch`: a title search URL with `{type}` (`movie`/`series`) and `{query}`, answering
  `{"metas":[{"id","name","year"}]}`.
- `subtitles`: sources answering `{url}/subtitles/{type}/{id}/{extra}.json` with `{"subtitles":[{"url","lang"}]}`.
  Soapcast sends the file name, size and movie hash so sources can rank matching files first.

Without sources it still casts, with the subtitles the sending app provided.

## Privacy
No telemetry, analytics, ads or crash reporting. Soapcast only talks to the video's own server, the sources you set,
and the TVs on your Wi-Fi. Nothing is backed up.

## Build
Needs Docker only.

```
build/android/build.sh Release    # -> out/apk-release/app.soapcast-Signed.apk
```

Without `release.keystore` the APK is signed with the build image's debug key; see the script for release signing.
The APK is arm64 only. The code is C# (.NET for Android); `src/Soapcast.Core` is platform-free and holds the casting
logic.

## License
MIT (see [LICENSE](LICENSE)). Third-party components: libVLC and LibVLCSharp (LGPL-2.1-or-later, unmodified shared
libraries), SharpCaster (MIT), Zeroconf (MIT), Google.Protobuf (BSD-3-Clause).
