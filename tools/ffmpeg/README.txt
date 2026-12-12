EchoGarage Audio-Only LGPL FFmpeg 运行库
========================================

本目录包含用于音频解码的精简版 FFmpeg 7.1.6（win-x64）动态链接库及薄 C-ABI 桥接库：

  avutil-59.dll          1,031 KB  （FFmpeg LGPL v2.1）
  swresample-5.dll         123 KB  （FFmpeg LGPL v2.1）
  avcodec-61.dll         1,398 KB  （FFmpeg LGPL v2.1）
  avformat-61.dll          649 KB  （FFmpeg LGPL v2.1）
  echogarage_ffmpeg.dll     23 KB  （EchoGarage 桥接库，源码见仓库 native\ffmpeg-bridge\eg_ffmpeg_bridge.c）
  LICENSE.LGPLv2.1.txt      26 KB  （GNU Lesser General Public License v2.1 全文）

许可与合规说明
--------------
1. FFmpeg 7.1.6 以纯 LGPL v2.1 配置编译：未启用 --enable-gpl、--enable-version3、
   --enable-nonfree，未链接任何外部编解码器库，仅包含 FFmpeg 原生 LGPL 音频解封装器、
   解析器、解码器与 libswresample。
2. 动态链接：EchoGarage 通过 echogarage_ffmpeg.dll 动态链接上述 4 个 FFmpeg DLL，
   用户可自行替换 ABI 兼容的 LGPL FFmpeg 7.1.x 共享库。
3. 官方源码获取：https://ffmpeg.org/releases/ffmpeg-7.1.6.tar.xz
4. 可复现构建脚本：仓库根目录 scripts\build-ffmpeg.ps1 与 native\ffmpeg-bridge\Dockerfile。
   编译时启用 --enable-w32threads --disable-pthreads 并静态链接 libgcc / libwinpthread
   （MinGW-w64 MIT/BSD 许可），运行期仅依赖 Windows 系统自带 DLL（KERNEL32 / bcrypt / UCRT）。
