# Android build toolchain for Soapcast: .NET SDK + android workload + JDK + Android SDK. Nothing Android-related is
# needed on the host. libVLC comes prebuilt from NuGet (VideoLAN.LibVLC.Android), so no NDK.
#   docker build -t soapcast-android-build build/android
#   build/android/build.sh [Debug|Release]
FROM mcr.microsoft.com/dotnet/sdk:11.0.100-resolute

# USER: the workload's Android SDK installer refuses to unpack without it.
ENV USER=root \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1 \
    DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 \
    JAVA_HOME=/usr/lib/jvm/java-21-openjdk-amd64 \
    ANDROID_HOME=/opt/android-sdk

RUN apt-get update \
 && apt-get install -y --no-install-recommends openjdk-21-jdk-headless unzip clang zlib1g-dev \
 && rm -rf /var/lib/apt/lists/*

RUN dotnet workload install android

# Let the workload fetch the Android SDK parts it needs (platform, build-tools, platform-tools),
# then warm the NuGet cache with one throwaway build.
RUN dotnet new android -o /tmp/warm \
 && dotnet build /tmp/warm -t:InstallAndroidDependencies -f net11.0-android \
      -p:AndroidSdkDirectory=$ANDROID_HOME -p:JavaSdkDirectory=$JAVA_HOME -p:AcceptAndroidSDKLicenses=True \
 && dotnet build /tmp/warm -c Debug -p:AndroidSdkDirectory=$ANDROID_HOME -p:JavaSdkDirectory=$JAVA_HOME \
 && rm -rf /tmp/warm

WORKDIR /src
