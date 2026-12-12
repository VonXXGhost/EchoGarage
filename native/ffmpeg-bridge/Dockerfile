# Reproducible Audio-Only LGPL v2.1 FFmpeg (win-x64) + EchoGarage C bridge build
# Produces 5 DLLs with zero GPL/nonfree code and zero MinGW runtime DLL dependencies:
#   avutil-59.dll, swresample-5.dll, avcodec-61.dll, avformat-61.dll, echogarage_ffmpeg.dll

FROM alpine:latest

ARG FFMPEG_VERSION=7.1.6

RUN apk add --no-cache \
    bash \
    ca-certificates \
    coreutils \
    curl \
    diffutils \
    gcc \
    make \
    mingw-w64-gcc \
    musl-dev \
    nasm \
    perl \
    pkgconf \
    tar \
    xz

WORKDIR /build

RUN curl -fsSL "https://ffmpeg.org/releases/ffmpeg-${FFMPEG_VERSION}.tar.xz" -o ffmpeg.tar.xz \
    && tar -xJf ffmpeg.tar.xz \
    && mv "ffmpeg-${FFMPEG_VERSION}" ffmpeg-src \
    && rm ffmpeg.tar.xz

# Configure pure LGPL v2.1 audio-only shared FFmpeg for Windows x64:
# - No --enable-gpl, no --enable-version3, no --enable-nonfree
# - --disable-autodetect + --enable-w32threads + static libgcc/winpthread => only Windows system DLLs needed
RUN rm -f /usr/x86_64-w64-mingw32/lib/libwinpthread.dll.a \
    && cd /build/ffmpeg-src && ./configure \
    --prefix=/build/install \
    --enable-cross-compile \
    --arch=x86_64 \
    --target-os=mingw32 \
    --cross-prefix=x86_64-w64-mingw32- \
    --pkg-config=pkg-config \
    --enable-shared \
    --disable-static \
    --disable-debug \
    --enable-stripping \
    --disable-autodetect \
    --enable-w32threads \
    --disable-pthreads \
    --disable-programs \
    --disable-doc \
    --disable-network \
    --disable-avdevice \
    --disable-avfilter \
    --disable-swscale \
    --disable-postproc \
    --disable-everything \
    --enable-avutil \
    --enable-swresample \
    --enable-avcodec \
    --enable-avformat \
    --enable-demuxer=wav,w64,aiff,flac,mp3,mov,aac,ogg,ape,asf,matroska,wv,tta,tak,mpc,mpc8,dsf,iff \
    --enable-parser=flac,mpegaudio,aac,aac_latm,vorbis,opus,tak \
    --enable-decoder=flac,alac,ape,mp3,mp3float,mp3adu,mp3adufloat,mp3on4,mp3on4float,mp2,mp2float,mp1,mp1float,aac,aac_fixed,aac_latm,opus,vorbis,wmav1,wmav2,wmapro,wmalossless,wmavoice,wavpack,tta,tak,pcm_u8,pcm_s8,pcm_s16le,pcm_s16be,pcm_s24le,pcm_s24be,pcm_s32le,pcm_s32be,pcm_f32le,pcm_f32be,pcm_f64le,pcm_f64be,pcm_s16le_planar,pcm_s24daud,pcm_alaw,pcm_mulaw,pcm_u16le,pcm_u16be,pcm_u24le,pcm_u24be,pcm_u32le,pcm_u32be,adpcm_ms,adpcm_ima_wav,adpcm_ima_qt \
    --extra-ldflags="-static-libgcc" \
    --extra-libs="-Wl,-Bstatic -lwinpthread -Wl,-Bdynamic" \
    && make -j"$(nproc)" \
    && make install

COPY eg_ffmpeg_bridge.c /build/eg_ffmpeg_bridge.c

RUN x86_64-w64-mingw32-gcc -O2 -Wall -Wextra -Werror -shared \
    -I/build/install/include \
    /build/eg_ffmpeg_bridge.c \
    -L/build/install/bin \
    -lavformat -lavcodec -lswresample -lavutil \
    -static-libgcc \
    -s \
    -o /build/install/bin/echogarage_ffmpeg.dll

# Collect output artifacts and verify zero external MinGW runtime DLL dependencies
RUN mkdir -p /out \
    && cp /build/install/bin/avutil-*.dll /out/ \
    && cp /build/install/bin/swresample-*.dll /out/ \
    && cp /build/install/bin/avcodec-*.dll /out/ \
    && cp /build/install/bin/avformat-*.dll /out/ \
    && cp /build/install/bin/echogarage_ffmpeg.dll /out/ \
    && cp /build/ffmpeg-src/COPYING.LGPLv2.1 /out/LICENSE.LGPLv2.1.txt \
    && echo "=== DLL sizes ===" && ls -lh /out/ \
    && echo "=== DLL imports ===" \
    && for f in /out/*.dll; do \
         echo "--- $f ---"; \
         x86_64-w64-mingw32-objdump -p "$f" | grep "DLL Name:"; \
         if x86_64-w64-mingw32-objdump -p "$f" | grep -qiE "libwinpthread|libgcc|libstdc"; then \
           echo "ERROR: $f still imports MinGW runtime DLL!"; exit 1; \
         fi; \
       done
