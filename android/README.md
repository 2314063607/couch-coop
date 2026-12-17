# CouchCoop Android client

The app opens the browser client served by a CouchCoop host. Enter the complete HTTP or HTTPS join URL, including the player name. The phone still needs network access to that host.

Content-addressed render resources are stored under the app's private files directory, with a 512 MiB limit. Keys exclude the seat route and include the host origin and representation query. Hashed JavaScript and CSS also use this cache. The app downloads resources as they are encountered. It requires the host for game state and controls.

The host's browser client supplies the traffic overlay and data-saving settings when the custom host build is deployed. Traffic remains an application estimate and excludes mobile network and virtual LAN overhead.

Build with JDK 17 or later, Android SDK 35 and Gradle 8.10.2. Set `ANDROID_HOME` or create a local `local.properties` containing `sdk.dir`. Run `gradle assembleDebug` from this directory. The output is `app/build/outputs/apk/debug/app-debug.apk`. Debug builds use the local Android debug signing key. Distribution builds should use a stable signing key.

Use a current Android System WebView. Clear app storage to remove cached resources. Uninstalling also removes private cached data. The shell follows same-origin navigation and does not bypass HTTPS certificate checks.
