/*
 * EchoGarage FFmpeg Audio-Only LGPL Bridge (echogarage_ffmpeg.dll)
 *
 * Dynamically links against LGPL v2.1 FFmpeg shared libraries
 * (avutil, swresample, avcodec, avformat) to expose a minimal,
 * ABI-stable C interface for .NET P/Invoke:
 *   - Custom AVIOContext callbacks so C# owns FileStream with
 *     FileShare.ReadWrite | FileShare.Delete (ADR-020).
 *   - Native sample rate & channel layout preserved; output converted
 *     to interleaved IEEE float32 via libswresample.
 *   - Sample-accurate seeking with preroll trimming and overshoot fallback.
 */

#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include <stdio.h>

#include <libavformat/avformat.h>
#include <libavcodec/avcodec.h>
#include <libavutil/avutil.h>
#include <libavutil/channel_layout.h>
#include <libavutil/error.h>
#include <libavutil/log.h>
#include <libavutil/mem.h>
#include <libavutil/opt.h>
#include <libavutil/samplefmt.h>
#include <libswresample/swresample.h>

#ifdef _WIN32
#define EG_API __declspec(dllexport)
#else
#define EG_API __attribute__((visibility("default")))
#endif

#define EG_IO_BUFFER_SIZE 65536
#define EG_SEEK_SET 0
#define EG_SEEK_CUR 1
#define EG_SEEK_END 2
#define EG_SEEK_SIZE 0x10000

typedef int (*eg_read_cb)(void* opaque, uint8_t* buf, int buf_size);
typedef int64_t (*eg_seek_cb)(void* opaque, int64_t offset, int whence);

typedef struct {
    int32_t sample_rate;
    int32_t channels;
    int32_t bits_per_sample;
    int32_t is_lossless;
    uint64_t channel_mask;
    int64_t duration_us;
    int64_t total_frames;
    char codec_name[64];
    char codec_long_name[128];
} eg_audio_info;

typedef struct {
    eg_read_cb read_cb;
    eg_seek_cb seek_cb;
    void* user_opaque;

    AVIOContext* avio_ctx;
    AVFormatContext* fmt_ctx;
    AVCodecContext* dec_ctx;
    SwrContext* swr_ctx;
    AVPacket* pkt;
    AVFrame* frame;

    int stream_index;
    AVRational time_base;
    int64_t base_pts;
    int has_observed_first_pts;
    int has_seeked;

    int out_sample_rate;
    int out_channels;
    AVChannelLayout out_ch_layout;

    enum AVSampleFormat swr_in_fmt;
    int swr_in_rate;
    int swr_in_channels;
    AVChannelLayout swr_in_layout;
    int swr_initialized;

    int is_lossless;
    enum AVCodecID codec_id;

    float* leftover;
    int leftover_cap_floats;
    int leftover_offset_floats;
    int leftover_count_floats;

    int64_t current_frame;
    int64_t total_frames;
    int decoder_draining;
    int swr_flushed;
    int eof;
} eg_decoder;

static void write_err(char* err_buf, int err_buf_len, const char* msg) {
    if (!err_buf || err_buf_len <= 0) {
        return;
    }
    if (!msg) {
        err_buf[0] = '\0';
        return;
    }
    snprintf(err_buf, (size_t)err_buf_len, "%s", msg);
}

static void write_av_err(char* err_buf, int err_buf_len, const char* prefix, int averr) {
    if (!err_buf || err_buf_len <= 0) {
        return;
    }
    char av_msg[128];
    av_strerror(averr, av_msg, sizeof(av_msg));
    if (prefix && prefix[0] != '\0') {
        snprintf(err_buf, (size_t)err_buf_len, "%s: %s", prefix, av_msg);
    } else {
        snprintf(err_buf, (size_t)err_buf_len, "%s", av_msg);
    }
}

static int eg_avio_read(void* opaque, uint8_t* buf, int buf_size) {
    eg_decoder* dec = (eg_decoder*)opaque;
    if (!dec || !dec->read_cb) {
        return AVERROR(EIO);
    }
    int n = dec->read_cb(dec->user_opaque, buf, buf_size);
    if (n == 0) {
        return AVERROR_EOF;
    }
    if (n < 0) {
        return AVERROR(EIO);
    }
    return n;
}

static int64_t eg_avio_seek(void* opaque, int64_t offset, int whence) {
    eg_decoder* dec = (eg_decoder*)opaque;
    if (!dec || !dec->seek_cb) {
        return AVERROR(ENOSYS);
    }
    if (whence & AVSEEK_SIZE) {
        int64_t sz = dec->seek_cb(dec->user_opaque, 0, EG_SEEK_SIZE);
        return sz >= 0 ? sz : AVERROR(ENOSYS);
    }
    int origin = whence & ~AVSEEK_FORCE;
    if (origin != EG_SEEK_SET && origin != EG_SEEK_CUR && origin != EG_SEEK_END) {
        return AVERROR(EINVAL);
    }
    int64_t pos = dec->seek_cb(dec->user_opaque, offset, origin);
    return pos >= 0 ? pos : AVERROR(EIO);
}

static int ensure_swr(eg_decoder* dec, enum AVSampleFormat in_fmt, int in_rate, const AVChannelLayout* in_layout) {
    AVChannelLayout resolved_in = {0};
    int ret = 0;

    if (in_layout && in_layout->nb_channels > 0 && in_layout->order != AV_CHANNEL_ORDER_UNSPEC) {
        ret = av_channel_layout_copy(&resolved_in, in_layout);
        if (ret < 0) {
            return ret;
        }
    } else {
        int ch = (in_layout && in_layout->nb_channels > 0) ? in_layout->nb_channels : dec->out_channels;
        av_channel_layout_default(&resolved_in, ch);
    }

    if (dec->swr_initialized &&
        dec->swr_in_fmt == in_fmt &&
        dec->swr_in_rate == in_rate &&
        dec->swr_in_channels == resolved_in.nb_channels &&
        av_channel_layout_compare(&dec->swr_in_layout, &resolved_in) == 0) {
        av_channel_layout_uninit(&resolved_in);
        return 0;
    }

    if (dec->swr_ctx) {
        swr_free(&dec->swr_ctx);
    }
    dec->swr_initialized = 0;
    dec->swr_in_channels = 0;
    av_channel_layout_uninit(&dec->swr_in_layout);

    ret = swr_alloc_set_opts2(
        &dec->swr_ctx,
        &dec->out_ch_layout,
        AV_SAMPLE_FMT_FLT,
        dec->out_sample_rate,
        &resolved_in,
        in_fmt,
        in_rate,
        0,
        NULL);
    if (ret < 0) {
        av_channel_layout_uninit(&resolved_in);
        return ret;
    }

    ret = swr_init(dec->swr_ctx);
    if (ret < 0) {
        swr_free(&dec->swr_ctx);
        av_channel_layout_uninit(&resolved_in);
        return ret;
    }

    dec->swr_in_fmt = in_fmt;
    dec->swr_in_rate = in_rate;
    dec->swr_in_channels = resolved_in.nb_channels;
    dec->swr_in_layout = resolved_in;
    dec->swr_initialized = 1;
    return 0;
}

static void reset_swr(eg_decoder* dec) {
    if (dec->swr_ctx) {
        /* Re-init clears internal resampling delay buffers cleanly. */
        swr_init(dec->swr_ctx);
    }
}

static int ensure_leftover_capacity(eg_decoder* dec, int needed_floats) {
    if (needed_floats <= 0) {
        return AVERROR(EINVAL);
    }
    if (needed_floats > (1 << 28)) {
        return AVERROR(ENOMEM);
    }
    if (needed_floats <= dec->leftover_cap_floats) {
        return 0;
    }
    int new_cap = dec->leftover_cap_floats > 0 ? dec->leftover_cap_floats : 8192;
    while (new_cap < needed_floats) {
        if (new_cap > (1 << 27)) {
            new_cap = (1 << 28);
        } else {
            new_cap *= 2;
        }
    }
    float* new_buf = (float*)av_realloc(dec->leftover, (size_t)new_cap * sizeof(float));
    if (!new_buf) {
        return AVERROR(ENOMEM);
    }
    dec->leftover = new_buf;
    dec->leftover_cap_floats = new_cap;
    return 0;
}

static void clear_leftover(eg_decoder* dec) {
    dec->leftover_offset_floats = 0;
    dec->leftover_count_floats = 0;
}

static int decode_next_frame(eg_decoder* dec, int* got_frame) {
    *got_frame = 0;
    for (;;) {
        int ret = avcodec_receive_frame(dec->dec_ctx, dec->frame);
        if (ret == 0) {
            *got_frame = 1;
            return 0;
        }
        if (ret == AVERROR_EOF) {
            dec->eof = 1;
            return 0;
        }
        if (ret != AVERROR(EAGAIN)) {
            return ret;
        }

        if (dec->decoder_draining) {
            dec->eof = 1;
            return 0;
        }

        int read_ret;
        for (;;) {
            av_packet_unref(dec->pkt);
            read_ret = av_read_frame(dec->fmt_ctx, dec->pkt);
            if (read_ret == AVERROR_EOF) {
                dec->decoder_draining = 1;
                int flush_ret = avcodec_send_packet(dec->dec_ctx, NULL);
                if (flush_ret < 0 && flush_ret != AVERROR_EOF) {
                    return flush_ret;
                }
                break;
            }
            if (read_ret < 0) {
                return read_ret;
            }
            if (dec->pkt->stream_index != dec->stream_index) {
                continue;
            }
            int send_ret = avcodec_send_packet(dec->dec_ctx, dec->pkt);
            av_packet_unref(dec->pkt);
            if (send_ret < 0) {
                /* Skip corrupt packets gracefully instead of aborting playback unless fatal. */
                if (send_ret == AVERROR_INVALIDDATA) {
                    continue;
                }
                return send_ret;
            }
            break;
        }
    }
}

static int convert_frame_to_leftover(eg_decoder* dec, int skip_frames) {
    AVFrame* f = dec->frame;
    int in_rate = f->sample_rate > 0 ? f->sample_rate : dec->out_sample_rate;
    int ret = ensure_swr(dec, (enum AVSampleFormat)f->format, in_rate, &f->ch_layout);
    if (ret < 0) {
        return ret;
    }

    if (dec->out_channels <= 0) {
        clear_leftover(dec);
        return AVERROR(EINVAL);
    }

    int64_t delay = swr_get_delay(dec->swr_ctx, in_rate);
    int64_t max_out_frames = av_rescale_rnd(
        delay + (int64_t)f->nb_samples,
        dec->out_sample_rate,
        in_rate,
        AV_ROUND_UP);
    if (max_out_frames == 0) {
        clear_leftover(dec);
        return 0;
    }
    if (max_out_frames < 0 || max_out_frames > ((int64_t)(1 << 28)) / dec->out_channels) {
        clear_leftover(dec);
        return AVERROR(ENOMEM);
    }

    int64_t needed_floats = max_out_frames * (int64_t)dec->out_channels;
    ret = ensure_leftover_capacity(dec, (int)needed_floats);
    if (ret < 0) {
        return ret;
    }

    uint8_t* out_planes[1] = { (uint8_t*)dec->leftover };
    int converted_frames = swr_convert(
        dec->swr_ctx,
        out_planes,
        (int)max_out_frames,
        (const uint8_t**)f->extended_data,
        f->nb_samples);
    if (converted_frames < 0) {
        clear_leftover(dec);
        return converted_frames;
    }

    if (skip_frames >= converted_frames) {
        clear_leftover(dec);
        return converted_frames;
    }

    if (skip_frames < 0) {
        skip_frames = 0;
    }

    dec->leftover_offset_floats = skip_frames * dec->out_channels;
    dec->leftover_count_floats = (converted_frames - skip_frames) * dec->out_channels;
    return converted_frames;
}

static int flush_swr_to_leftover(eg_decoder* dec) {
    if (!dec->swr_ctx || dec->swr_flushed) {
        return 0;
    }
    dec->swr_flushed = 1;
    if (dec->out_channels <= 0) {
        return 0;
    }

    int64_t delay = swr_get_delay(dec->swr_ctx, dec->out_sample_rate);
    if (delay <= 0) {
        return 0;
    }
    if (delay > ((int64_t)(1 << 28)) / dec->out_channels) {
        return AVERROR(ENOMEM);
    }

    int64_t needed_floats = delay * (int64_t)dec->out_channels;
    int ret = ensure_leftover_capacity(dec, (int)needed_floats);
    if (ret < 0) {
        return ret;
    }

    uint8_t* out_planes[1] = { (uint8_t*)dec->leftover };
    int converted_frames = swr_convert(
        dec->swr_ctx,
        out_planes,
        (int)delay,
        NULL,
        0);
    if (converted_frames <= 0) {
        clear_leftover(dec);
        return converted_frames;
    }

    dec->leftover_offset_floats = 0;
    dec->leftover_count_floats = converted_frames * dec->out_channels;
    return converted_frames;
}

static int try_convert_frame_directly(eg_decoder* dec, float* dst_samples, int max_out_floats, int* out_written_floats) {
    *out_written_floats = 0;
    AVFrame* f = dec->frame;
    int in_rate = f->sample_rate > 0 ? f->sample_rate : dec->out_sample_rate;
    int ret = ensure_swr(dec, (enum AVSampleFormat)f->format, in_rate, &f->ch_layout);
    if (ret < 0) {
        return ret;
    }
    if (dec->out_channels <= 0 || in_rate != dec->out_sample_rate) {
        return 0;
    }
    if (swr_get_delay(dec->swr_ctx, in_rate) != 0) {
        return 0;
    }

    int64_t needed_floats = (int64_t)f->nb_samples * (int64_t)dec->out_channels;
    if (needed_floats <= 0 || needed_floats > (int64_t)max_out_floats) {
        return 0;
    }

    uint8_t* out_planes[1] = { (uint8_t*)dst_samples };
    int converted_frames = swr_convert(
        dec->swr_ctx,
        out_planes,
        f->nb_samples,
        (const uint8_t**)f->extended_data,
        f->nb_samples);
    if (converted_frames < 0) {
        return converted_frames;
    }

    *out_written_floats = converted_frames * dec->out_channels;
    return 1;
}

static void decoder_destroy(eg_decoder* dec) {
    if (!dec) {
        return;
    }
    if (dec->frame) {
        av_frame_free(&dec->frame);
    }
    if (dec->pkt) {
        av_packet_free(&dec->pkt);
    }
    if (dec->swr_ctx) {
        swr_free(&dec->swr_ctx);
    }
    dec->swr_initialized = 0;
    dec->swr_in_channels = 0;
    av_channel_layout_uninit(&dec->swr_in_layout);
    av_channel_layout_uninit(&dec->out_ch_layout);
    if (dec->dec_ctx) {
        avcodec_free_context(&dec->dec_ctx);
    }
    if (dec->fmt_ctx) {
        avformat_close_input(&dec->fmt_ctx);
    }
    if (dec->avio_ctx) {
        av_freep(&dec->avio_ctx->buffer);
        avio_context_free(&dec->avio_ctx);
    }
    if (dec->leftover) {
        av_freep(&dec->leftover);
    }
    av_free(dec);
}

static int detect_source_bits_per_sample(
    const AVCodecParameters* codecpar,
    const AVCodecContext* dec_ctx,
    int* out_is_lossless) {
    const AVCodecDescriptor* desc = avcodec_descriptor_get(codecpar->codec_id);
    int lossless = (desc && (desc->props & AV_CODEC_PROP_LOSSLESS)) ? 1 : 0;
    if (out_is_lossless) {
        *out_is_lossless = lossless;
    }
    if (!lossless) {
        return 0;
    }
    if (codecpar->bits_per_raw_sample > 0) {
        return codecpar->bits_per_raw_sample;
    }
    if (dec_ctx->bits_per_raw_sample > 0) {
        return dec_ctx->bits_per_raw_sample;
    }
    if (codecpar->bits_per_coded_sample > 0) {
        return codecpar->bits_per_coded_sample;
    }
    int pcm_bits = av_get_bits_per_sample(codecpar->codec_id);
    if (pcm_bits > 0) {
        return pcm_bits;
    }
    int fmt_bytes = av_get_bytes_per_sample(dec_ctx->sample_fmt);
    return fmt_bytes > 0 ? fmt_bytes * 8 : 0;
}

static int seek_stream_to_start(eg_decoder* dec) {
    int ret = av_seek_frame(dec->fmt_ctx, dec->stream_index, dec->base_pts, AVSEEK_FLAG_BACKWARD);
    if (ret < 0) {
        ret = avformat_seek_file(dec->fmt_ctx, dec->stream_index, INT64_MIN, dec->base_pts, dec->base_pts, AVSEEK_FLAG_BACKWARD);
    }
    if (ret < 0 &&
        dec->fmt_ctx->pb &&
        (ret == AVERROR(ENOSYS) ||
         (dec->fmt_ctx->iformat &&
          (dec->fmt_ctx->iformat->flags & (AVFMT_NOBINSEARCH | AVFMT_NOGENSEARCH)) ==
              (AVFMT_NOBINSEARCH | AVFMT_NOGENSEARCH)))) {
        if (avio_seek(dec->fmt_ctx->pb, 0, SEEK_SET) >= 0) {
            ret = avformat_flush(dec->fmt_ctx);
        }
    }
    avcodec_flush_buffers(dec->dec_ctx);
    reset_swr(dec);
    clear_leftover(dec);
    dec->decoder_draining = 0;
    dec->swr_flushed = 0;
    dec->eof = 0;
    return ret;
}

EG_API void eg_ffmpeg_version(char* buf, int buf_len) {
    if (!buf || buf_len <= 0) {
        return;
    }
    unsigned ac = avcodec_version();
    unsigned af = avformat_version();
    unsigned au = avutil_version();
    unsigned sw = swresample_version();
    snprintf(
        buf,
        (size_t)buf_len,
        "FFmpeg %s (avcodec %u.%u.%u, avformat %u.%u.%u, avutil %u.%u.%u, swresample %u.%u.%u)",
        av_version_info(),
        AV_VERSION_MAJOR(ac), AV_VERSION_MINOR(ac), AV_VERSION_MICRO(ac),
        AV_VERSION_MAJOR(af), AV_VERSION_MINOR(af), AV_VERSION_MICRO(af),
        AV_VERSION_MAJOR(au), AV_VERSION_MINOR(au), AV_VERSION_MICRO(au),
        AV_VERSION_MAJOR(sw), AV_VERSION_MINOR(sw), AV_VERSION_MICRO(sw));
}

EG_API int eg_decoder_open(
    eg_read_cb read_cb,
    eg_seek_cb seek_cb,
    void* opaque,
    const char* filename_hint,
    eg_audio_info* out_info,
    void** out_handle,
    char* err_buf,
    int err_buf_len) {
    av_log_set_level(AV_LOG_QUIET);

    if (!read_cb || !seek_cb || !out_handle || !out_info) {
        write_err(err_buf, err_buf_len, "Invalid decoder open arguments.");
        return AVERROR(EINVAL);
    }

    *out_handle = NULL;
    memset(out_info, 0, sizeof(*out_info));

    eg_decoder* dec = (eg_decoder*)av_mallocz(sizeof(eg_decoder));
    if (!dec) {
        write_err(err_buf, err_buf_len, "Out of memory allocating decoder state.");
        return AVERROR(ENOMEM);
    }

    dec->read_cb = read_cb;
    dec->seek_cb = seek_cb;
    dec->user_opaque = opaque;
    dec->stream_index = -1;

    uint8_t* io_buf = (uint8_t*)av_malloc(EG_IO_BUFFER_SIZE);
    if (!io_buf) {
        decoder_destroy(dec);
        write_err(err_buf, err_buf_len, "Out of memory allocating IO buffer.");
        return AVERROR(ENOMEM);
    }

    dec->avio_ctx = avio_alloc_context(
        io_buf,
        EG_IO_BUFFER_SIZE,
        0,
        dec,
        eg_avio_read,
        NULL,
        eg_avio_seek);
    if (!dec->avio_ctx) {
        av_free(io_buf);
        decoder_destroy(dec);
        write_err(err_buf, err_buf_len, "Failed to allocate AVIOContext.");
        return AVERROR(ENOMEM);
    }

    dec->fmt_ctx = avformat_alloc_context();
    if (!dec->fmt_ctx) {
        decoder_destroy(dec);
        write_err(err_buf, err_buf_len, "Failed to allocate AVFormatContext.");
        return AVERROR(ENOMEM);
    }

    dec->fmt_ctx->pb = dec->avio_ctx;
    dec->fmt_ctx->flags |= AVFMT_FLAG_CUSTOM_IO;
    /* Allow probing past large embedded album artwork (up to 16 MB). */
    dec->fmt_ctx->probesize = 16 * 1024 * 1024;
    dec->fmt_ctx->max_analyze_duration = 5 * AV_TIME_BASE;

    int ret = avformat_open_input(&dec->fmt_ctx, filename_hint ? filename_hint : "", NULL, NULL);
    if (ret < 0) {
        decoder_destroy(dec);
        write_av_err(err_buf, err_buf_len, "FFmpeg failed to open audio stream", ret);
        return ret;
    }

    ret = avformat_find_stream_info(dec->fmt_ctx, NULL);
    if (ret < 0) {
        decoder_destroy(dec);
        write_av_err(err_buf, err_buf_len, "FFmpeg failed to inspect audio stream", ret);
        return ret;
    }

    const AVCodec* codec = NULL;
    ret = av_find_best_stream(dec->fmt_ctx, AVMEDIA_TYPE_AUDIO, -1, -1, &codec, 0);
    if (ret < 0 || !codec) {
        decoder_destroy(dec);
        write_av_err(err_buf, err_buf_len, "No supported audio stream found", ret < 0 ? ret : AVERROR_DECODER_NOT_FOUND);
        return ret < 0 ? ret : AVERROR_DECODER_NOT_FOUND;
    }
    dec->stream_index = ret;

    /* Discard non-audio streams (e.g., attached cover art) to avoid unnecessary packet reads. */
    for (unsigned i = 0; i < dec->fmt_ctx->nb_streams; i++) {
        if ((int)i != dec->stream_index) {
            dec->fmt_ctx->streams[i]->discard = AVDISCARD_ALL;
        }
    }

    AVStream* stream = dec->fmt_ctx->streams[dec->stream_index];
    dec->time_base = stream->time_base;
    dec->base_pts = (stream->start_time != AV_NOPTS_VALUE) ? stream->start_time : 0;
    dec->codec_id = stream->codecpar->codec_id;

    dec->dec_ctx = avcodec_alloc_context3(codec);
    if (!dec->dec_ctx) {
        decoder_destroy(dec);
        write_err(err_buf, err_buf_len, "Failed to allocate AVCodecContext.");
        return AVERROR(ENOMEM);
    }

    ret = avcodec_parameters_to_context(dec->dec_ctx, stream->codecpar);
    if (ret < 0) {
        decoder_destroy(dec);
        write_av_err(err_buf, err_buf_len, "Failed to copy codec parameters", ret);
        return ret;
    }

    dec->dec_ctx->pkt_timebase = stream->time_base;
    /* Keep single-threaded decoding per reader for predictable low latency and clean flushing. */
    dec->dec_ctx->thread_count = 1;

    ret = avcodec_open2(dec->dec_ctx, codec, NULL);
    if (ret < 0) {
        decoder_destroy(dec);
        write_av_err(err_buf, err_buf_len, "Failed to open audio codec", ret);
        return ret;
    }

    if (dec->dec_ctx->sample_rate <= 0 || dec->dec_ctx->ch_layout.nb_channels <= 0) {
        decoder_destroy(dec);
        write_err(err_buf, err_buf_len, "Audio stream reported invalid sample rate or channel count.");
        return AVERROR_INVALIDDATA;
    }

    dec->out_sample_rate = dec->dec_ctx->sample_rate;
    dec->out_channels = dec->dec_ctx->ch_layout.nb_channels;
    if (dec->dec_ctx->ch_layout.order != AV_CHANNEL_ORDER_UNSPEC) {
        ret = av_channel_layout_copy(&dec->out_ch_layout, &dec->dec_ctx->ch_layout);
        if (ret < 0) {
            decoder_destroy(dec);
            write_av_err(err_buf, err_buf_len, "Failed to copy channel layout", ret);
            return ret;
        }
    } else {
        av_channel_layout_default(&dec->out_ch_layout, dec->out_channels);
    }

    ret = ensure_swr(dec, dec->dec_ctx->sample_fmt, dec->dec_ctx->sample_rate, &dec->out_ch_layout);
    if (ret < 0) {
        decoder_destroy(dec);
        write_av_err(err_buf, err_buf_len, "Failed to initialize sample converter", ret);
        return ret;
    }

    dec->pkt = av_packet_alloc();
    dec->frame = av_frame_alloc();
    if (!dec->pkt || !dec->frame) {
        decoder_destroy(dec);
        write_err(err_buf, err_buf_len, "Failed to allocate packet or frame.");
        return AVERROR(ENOMEM);
    }

    int64_t duration_us = 0;
    int64_t total_frames = 0;
    if (stream->duration != AV_NOPTS_VALUE && stream->duration > 0) {
        duration_us = av_rescale_q(stream->duration, stream->time_base, (AVRational){1, AV_TIME_BASE});
        total_frames = av_rescale_q(stream->duration, stream->time_base, (AVRational){1, dec->out_sample_rate});
    } else if (dec->fmt_ctx->duration != AV_NOPTS_VALUE && dec->fmt_ctx->duration > 0) {
        duration_us = dec->fmt_ctx->duration;
        total_frames = av_rescale_q(dec->fmt_ctx->duration, (AVRational){1, AV_TIME_BASE}, (AVRational){1, dec->out_sample_rate});
    }
    dec->total_frames = total_frames;

    int is_lossless = 0;
    int bits_per_sample = detect_source_bits_per_sample(stream->codecpar, dec->dec_ctx, &is_lossless);
    dec->is_lossless = is_lossless;

    out_info->sample_rate = dec->out_sample_rate;
    out_info->channels = dec->out_channels;
    out_info->bits_per_sample = bits_per_sample;
    out_info->is_lossless = is_lossless;
    out_info->channel_mask = (dec->out_ch_layout.order == AV_CHANNEL_ORDER_NATIVE)
        ? dec->out_ch_layout.u.mask
        : 0;
    out_info->duration_us = duration_us;
    out_info->total_frames = total_frames;
    snprintf(out_info->codec_name, sizeof(out_info->codec_name), "%s", codec->name ? codec->name : "");
    snprintf(out_info->codec_long_name, sizeof(out_info->codec_long_name), "%s", codec->long_name ? codec->long_name : "");

    *out_handle = dec;
    return 0;
}

EG_API int eg_decoder_read_float(
    void* handle,
    float* out_samples,
    int max_floats,
    char* err_buf,
    int err_buf_len) {
    eg_decoder* dec = (eg_decoder*)handle;
    if (!dec || !out_samples || max_floats <= 0) {
        return 0;
    }

    int channels = dec->out_channels;
    int requested = max_floats - (max_floats % channels);
    if (requested <= 0) {
        return 0;
    }

    int written = 0;
    while (written < requested) {
        if (dec->leftover_count_floats > 0) {
            int avail = dec->leftover_count_floats;
            int to_copy = requested - written;
            if (to_copy > avail) {
                to_copy = avail;
            }
            to_copy -= to_copy % channels;
            if (to_copy <= 0) {
                break;
            }
            memcpy(
                out_samples + written,
                dec->leftover + dec->leftover_offset_floats,
                (size_t)to_copy * sizeof(float));
            dec->leftover_offset_floats += to_copy;
            dec->leftover_count_floats -= to_copy;
            if (dec->leftover_count_floats == 0) {
                dec->leftover_offset_floats = 0;
            }
            written += to_copy;
            dec->current_frame += to_copy / channels;
            if (dec->current_frame > dec->total_frames) {
                dec->total_frames = dec->current_frame;
            }
            continue;
        }

        if (dec->eof) {
            if (!dec->swr_flushed) {
                int flush_ret = flush_swr_to_leftover(dec);
                if (flush_ret > 0) {
                    continue;
                }
            }
            break;
        }

        int got_frame = 0;
        int ret = decode_next_frame(dec, &got_frame);
        if (ret < 0) {
            write_av_err(err_buf, err_buf_len, "Audio decode error", ret);
            return written > 0 ? written : ret;
        }
        if (!got_frame) {
            if (!dec->swr_flushed) {
                int flush_ret = flush_swr_to_leftover(dec);
                if (flush_ret > 0) {
                    continue;
                }
            }
            break;
        }

        if (!dec->has_observed_first_pts && !dec->has_seeked) {
            int64_t pts = dec->frame->best_effort_timestamp;
            if (pts != AV_NOPTS_VALUE) {
                dec->base_pts = pts;
            }
            dec->has_observed_first_pts = 1;
        }

        int direct_floats = 0;
        int direct_ret = try_convert_frame_directly(
            dec,
            out_samples + written,
            requested - written,
            &direct_floats);
        if (direct_ret < 0) {
            av_frame_unref(dec->frame);
            write_av_err(err_buf, err_buf_len, "Audio sample conversion error", direct_ret);
            return written > 0 ? written : direct_ret;
        }
        if (direct_ret > 0) {
            av_frame_unref(dec->frame);
            written += direct_floats;
            dec->current_frame += direct_floats / channels;
            if (dec->current_frame > dec->total_frames) {
                dec->total_frames = dec->current_frame;
            }
            continue;
        }

        ret = convert_frame_to_leftover(dec, 0);
        av_frame_unref(dec->frame);
        if (ret < 0) {
            write_av_err(err_buf, err_buf_len, "Audio sample conversion error", ret);
            return written > 0 ? written : ret;
        }
    }

    return written;
}

EG_API int eg_decoder_seek_frame(
    void* handle,
    int64_t target_frame,
    char* err_buf,
    int err_buf_len) {
    eg_decoder* dec = (eg_decoder*)handle;
    if (!dec) {
        write_err(err_buf, err_buf_len, "Invalid decoder handle.");
        return AVERROR(EINVAL);
    }

    if (target_frame < 0) {
        target_frame = 0;
    }
    /* Lossy VBR streams without TOC headers can underestimate total_frames; only hard-clamp lossless streams. */
    if (dec->is_lossless && dec->total_frames > 0 && target_frame > dec->total_frames) {
        target_frame = dec->total_frames;
    }

    clear_leftover(dec);

    if (target_frame == 0) {
        int ret = seek_stream_to_start(dec);
        if (ret < 0) {
            write_av_err(err_buf, err_buf_len, "Failed to seek audio stream to start", ret);
            return ret;
        }
        /* Keep has_seeked cleared so first-frame PTS at stream start can still calibrate base_pts. */
        dec->has_seeked = 0;
        dec->current_frame = 0;
        return 0;
    }

    dec->has_seeked = 1;

    /*
     * For all lossy codecs (MP3/AAC/Vorbis/Opus/WMA), pull the seek point ~100 ms earlier
     * so overlap-add / SILK-CELT decoder state converges cleanly before target_frame;
     * preroll frames are PTS-trimmed accurately below.
     */
    int64_t preroll_frames = 0;
    if (!dec->is_lossless) {
        preroll_frames = dec->out_sample_rate / 10;
    }
    int64_t seek_frame = target_frame > preroll_frames ? (target_frame - preroll_frames) : 0;
    int64_t seek_pts = dec->base_pts + av_rescale_q(
        seek_frame,
        (AVRational){1, dec->out_sample_rate},
        dec->time_base);

    int tried_from_start = (seek_frame == 0);
    int at_stream_start = tried_from_start;
    int ret;
    if (tried_from_start) {
        ret = seek_stream_to_start(dec);
    } else {
        ret = av_seek_frame(dec->fmt_ctx, dec->stream_index, seek_pts, AVSEEK_FLAG_BACKWARD);
        if (ret < 0) {
            tried_from_start = 1;
            at_stream_start = 1;
            ret = seek_stream_to_start(dec);
        } else {
            avcodec_flush_buffers(dec->dec_ctx);
            reset_swr(dec);
            clear_leftover(dec);
            dec->decoder_draining = 0;
            dec->swr_flushed = 0;
            dec->eof = 0;
        }
    }

    if (ret < 0) {
        write_av_err(err_buf, err_buf_len, "Failed to seek audio stream", ret);
        return ret;
    }

    /* Decode and trim preroll frames until we land precisely at target_frame. */
    int checked_first_frame = 0;
    int64_t cursor_frame = tried_from_start ? 0 : seek_frame;

    for (;;) {
        int got_frame = 0;
        ret = decode_next_frame(dec, &got_frame);
        if (ret < 0) {
            write_av_err(err_buf, err_buf_len, "Audio decode failed while seeking", ret);
            return ret;
        }
        if (!got_frame) {
            if (!checked_first_frame &&
                !tried_from_start &&
                (dec->total_frames <= 0 || target_frame < dec->total_frames)) {
                tried_from_start = 1;
                checked_first_frame = 1;
                at_stream_start = 1;
                ret = seek_stream_to_start(dec);
                if (ret < 0) {
                    write_av_err(err_buf, err_buf_len, "Fallback seek to start failed", ret);
                    return ret;
                }
                cursor_frame = 0;
                continue;
            }
            dec->current_frame = target_frame;
            return 0;
        }

        int64_t pts = dec->frame->best_effort_timestamp;
        if (at_stream_start) {
            at_stream_start = 0;
            if (!dec->has_observed_first_pts) {
                if (pts != AV_NOPTS_VALUE) {
                    dec->base_pts = pts;
                }
                dec->has_observed_first_pts = 1;
            }
        }

        int64_t frame_start;
        if (pts != AV_NOPTS_VALUE) {
            frame_start = av_rescale_q(
                pts - dec->base_pts,
                dec->time_base,
                (AVRational){1, dec->out_sample_rate});
            cursor_frame = frame_start;
        } else {
            frame_start = cursor_frame;
        }

        /*
         * If the demuxer overshot target_frame (missing/coarse seek table), fall back
         * once to decoding from the start of the stream so we never lose audio.
         */
        if (!checked_first_frame) {
            checked_first_frame = 1;
            if (!tried_from_start && frame_start > target_frame + 1) {
                av_frame_unref(dec->frame);
                tried_from_start = 1;
                at_stream_start = 1;
                ret = seek_stream_to_start(dec);
                if (ret < 0) {
                    write_av_err(err_buf, err_buf_len, "Fallback seek to start failed", ret);
                    return ret;
                }
                cursor_frame = 0;
                continue;
            }
        }

        int in_rate = dec->frame->sample_rate > 0 ? dec->frame->sample_rate : dec->out_sample_rate;
        int64_t est_out_frames = (in_rate == dec->out_sample_rate)
            ? dec->frame->nb_samples
            : av_rescale_rnd(dec->frame->nb_samples, dec->out_sample_rate, in_rate, AV_ROUND_NEAR_INF);

        if (frame_start + est_out_frames <= target_frame) {
            /*
             * Still inside preroll. For lossy codecs with swr, keep swr state untouched
             * when sample rate matches (no resampling delay); just discard frame.
             */
            cursor_frame = frame_start + est_out_frames;
            av_frame_unref(dec->frame);
            continue;
        }

        int skip = (frame_start < target_frame) ? (int)(target_frame - frame_start) : 0;
        int converted = convert_frame_to_leftover(dec, skip);
        av_frame_unref(dec->frame);
        if (converted < 0) {
            write_av_err(err_buf, err_buf_len, "Sample conversion failed while seeking", converted);
            return converted;
        }

        if (dec->leftover_count_floats == 0 && !dec->eof && skip >= converted) {
            /* Rounding meant target is in the next frame. */
            cursor_frame = frame_start + converted;
            continue;
        }

        dec->current_frame = target_frame;
        return 0;
    }
}

EG_API int64_t eg_decoder_tell_frame(void* handle) {
    eg_decoder* dec = (eg_decoder*)handle;
    return dec ? dec->current_frame : 0;
}

EG_API void eg_decoder_close(void* handle) {
    decoder_destroy((eg_decoder*)handle);
}
