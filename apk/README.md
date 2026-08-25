# Loki Android client

This directory is reserved for the Cake Proxy VPN Android application.

Keep Android-specific source, Gradle configuration, tests and build output
inside `apk/`. Shared product documentation, legal texts and cross-platform
contracts belong at the repository root.

When the Android client telemetry transport is implemented, its device snapshot
must report `platform: "android"` (and may report `deviceType: "mobile-android"`).
Watcher already accepts and displays this platform alongside Windows clients.
