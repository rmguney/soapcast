# Soapcast

Send any video on your Android phone to a TV, with subtitles, and use the phone as the TV's remote.

- **Cast:** open or share a video with Soapcast, pick subtitles, tap a TV. Google Cast (no Play Services), DLNA, Roku,
  Kodi, screen mirroring or the phone itself; [libVLC](https://www.videolan.org/vlc/libvlc.html) rewraps or transcodes
  what the TV can't play.
- **Remote:** D-pad and keyboard for Google TV, Tizen, webOS, Roku and Kodi; a live, touchable screen for Android TVs
  with network ADB (enable it only on a TV you own).
- **Subtitles:** from the sources you add in Settings, or a `sources.json` in `Android/data/app.soapcast/files/`
  ([example](config/sources.example.json)).
- **Privacy:** no telemetry, ads or crash reporting.

## Build
```
build/android/build.sh Release    # needs Docker; -> out/apk-release/app.soapcast-Signed.apk (arm64)
```

## License
MIT. Uses libVLC and LibVLCSharp (LGPL-2.1+, unmodified), SharpCaster (MIT), Zeroconf (MIT) and Google.Protobuf
(BSD-3-Clause). The Android TV remote messages follow Google's polo.proto and androidtvremote2 (Apache-2.0).
