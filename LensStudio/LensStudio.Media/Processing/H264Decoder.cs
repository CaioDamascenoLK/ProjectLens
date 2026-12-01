using System.Runtime.InteropServices;
using FFmpeg.AutoGen;
using LensStudio.Core.Diagnostics;

namespace LensStudio.Media.Processing;

/// <summary>Quadro BGR24 (top-down) pronto para preview e para a webcam virtual.</summary>
public sealed class FrameBuffer
{
    public FrameBuffer(int width, int height)
    {
        Width = width;
        Height = height;
        Stride = width * 3;
        Data = new byte[Stride * height];
    }

    public int Width { get; }
    public int Height { get; }
    public int Stride { get; }
    public byte[] Data { get; }
    public long PtsUs { get; set; }
    public int SourceWidth { get; set; }
    public int SourceHeight { get; set; }
}

public static class FfmpegLoader
{
    private static bool _loaded;

    /// <summary>Procura as DLLs do FFmpeg em ./ffmpeg (ou na pasta do executavel). Retorna mensagem de erro ou null.</summary>
    public static string? Load()
    {
        if (_loaded) return null;
        var baseDir = AppContext.BaseDirectory;
        foreach (var dir in new[] { Path.Combine(baseDir, "ffmpeg"), baseDir })
        {
            if (!Directory.Exists(dir) || Directory.GetFiles(dir, "avcodec*").Length == 0) continue;
            ffmpeg.RootPath = dir;
            try
            {
                var v = ffmpeg.avcodec_version();
                Log.I("FFmpeg", $"libavcodec {v >> 16}.{(v >> 8) & 0xFF}.{v & 0xFF} carregado de {dir}");
                _loaded = true;
                return null;
            }
            catch (Exception e)
            {
                return $"DLLs do FFmpeg encontradas em {dir}, mas incompativeis ({e.Message}). Rode Tools\\get-ffmpeg.ps1.";
            }
        }
        return "DLLs do FFmpeg nao encontradas. Rode Tools\\get-ffmpeg.ps1 (veja README).";
    }
}

/// <summary>
/// Decoder H.264 via libavcodec, com decodificacao por hardware D3D11VA quando disponivel
/// (fallback automatico para software). Converte para BGR24 com letterbox no tamanho de saida.
/// </summary>
public sealed unsafe class H264Decoder : IDisposable
{
    // SWS_BILINEAR (valor estavel entre versoes; nas bindings 9.x virou enum SwsFlags).
    private const int SwsBilinear = 2;

    private AVCodecContext* _ctx;
    private AVFrame* _frame;
    private AVFrame* _swFrame;
    private AVPacket* _pkt;
    private SwsContext* _sws;
    private AVBufferRef* _hwDevice;
    private int _lastSrcW, _lastSrcH, _lastSrcFmt = -1;
    private int _dstX, _dstY, _dstW, _dstH;

    public bool HardwareAccelerated { get; }
    public int OutputWidth { get; }
    public int OutputHeight { get; }
    public long DecodedFrames { get; private set; }
    public long DecodeErrors { get; private set; }

    public H264Decoder(int outputWidth, int outputHeight, bool tryHardware)
    {
        OutputWidth = outputWidth;
        OutputHeight = outputHeight;
        var codec = ffmpeg.avcodec_find_decoder(AVCodecID.AV_CODEC_ID_H264);
        if (codec == null) throw new InvalidOperationException("Decoder H.264 nao encontrado no FFmpeg");
        _ctx = ffmpeg.avcodec_alloc_context3(codec);
        _ctx->flags |= ffmpeg.AV_CODEC_FLAG_LOW_DELAY;
        _ctx->thread_type = ffmpeg.FF_THREAD_SLICE; // frame threading adiciona latencia
        _ctx->thread_count = 0;

        if (tryHardware)
        {
            AVBufferRef* hw = null;
            int r = ffmpeg.av_hwdevice_ctx_create(&hw, AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA, null, null, 0);
            if (r >= 0)
            {
                _hwDevice = hw;
                _ctx->hw_device_ctx = ffmpeg.av_buffer_ref(hw);
                HardwareAccelerated = true;
            }
            else
            {
                Log.W("Decoder", $"D3D11VA indisponivel ({Err(r)}); usando decodificacao por software");
            }
        }

        int open = ffmpeg.avcodec_open2(_ctx, codec, null);
        if (open < 0) throw new InvalidOperationException("avcodec_open2: " + Err(open));
        _frame = ffmpeg.av_frame_alloc();
        _swFrame = ffmpeg.av_frame_alloc();
        _pkt = ffmpeg.av_packet_alloc();
        Log.I("Decoder", $"H.264 pronto (hardware={HardwareAccelerated}, saida {outputWidth}x{outputHeight})");
    }

    /// <summary>
    /// Envia um access unit Annex-B ao decoder. Se um quadro ficar pronto, escreve em
    /// <paramref name="target"/> e retorna true.
    /// </summary>
    public bool Decode(ReadOnlySpan<byte> annexB, long ptsUs, FrameBuffer target)
    {
        bool produced = false;
        fixed (byte* p = annexB)
        {
            _pkt->data = p;
            _pkt->size = annexB.Length;
            _pkt->pts = ptsUs;
            int r = ffmpeg.avcodec_send_packet(_ctx, _pkt);
            _pkt->data = null;
            _pkt->size = 0;
            if (r < 0 && r != ffmpeg.AVERROR(ffmpeg.EAGAIN))
            {
                DecodeErrors++;
                return false;
            }
        }
        while (true)
        {
            int r = ffmpeg.avcodec_receive_frame(_ctx, _frame);
            if (r == ffmpeg.AVERROR(ffmpeg.EAGAIN) || r == ffmpeg.AVERROR_EOF) break;
            if (r < 0) { DecodeErrors++; break; }
            AVFrame* src = _frame;
            if (_frame->hw_frames_ctx != null)
            {
                ffmpeg.av_frame_unref(_swFrame);
                int t = ffmpeg.av_hwframe_transfer_data(_swFrame, _frame, 0);
                if (t < 0) { DecodeErrors++; ffmpeg.av_frame_unref(_frame); continue; }
                src = _swFrame;
            }
            Convert(src, target);
            target.PtsUs = _frame->pts;
            target.SourceWidth = src->width;
            target.SourceHeight = src->height;
            DecodedFrames++;
            produced = true;
            ffmpeg.av_frame_unref(_frame);
        }
        return produced;
    }

    private void Convert(AVFrame* src, FrameBuffer target)
    {
        if (src->width != _lastSrcW || src->height != _lastSrcH || src->format != _lastSrcFmt)
        {
            _lastSrcW = src->width;
            _lastSrcH = src->height;
            _lastSrcFmt = src->format;
            // Letterbox: cabe a imagem no quadro de saida mantendo a proporcao.
            double scale = Math.Min((double)OutputWidth / src->width, (double)OutputHeight / src->height);
            _dstW = Math.Max(2, (int)(src->width * scale) & ~1);
            _dstH = Math.Max(2, (int)(src->height * scale) & ~1);
            _dstX = (OutputWidth - _dstW) / 2;
            _dstY = (OutputHeight - _dstH) / 2;
            _sws = ffmpeg.sws_getCachedContext(_sws, src->width, src->height, (AVPixelFormat)src->format,
                _dstW, _dstH, AVPixelFormat.AV_PIX_FMT_BGR24, SwsBilinear, null, null, null);
            Log.I("Decoder", $"Fonte {src->width}x{src->height} ({(AVPixelFormat)src->format}) -> {_dstW}x{_dstH} em {OutputWidth}x{OutputHeight}");
        }
        if (_dstW != OutputWidth || _dstH != OutputHeight) Array.Clear(target.Data);
        fixed (byte* dst = target.Data)
        {
            var dstPtr = new byte*[] { dst + _dstY * target.Stride + _dstX * 3, null, null, null };
            var dstStride = new[] { target.Stride, 0, 0, 0 };
            var srcData = new byte*[] { src->data[0], src->data[1], src->data[2], src->data[3] };
            var srcStride = new[] { src->linesize[0], src->linesize[1], src->linesize[2], src->linesize[3] };
            ffmpeg.sws_scale(_sws, srcData, srcStride, 0, src->height, dstPtr, dstStride);
        }
    }

    /// <summary>Descarta referencias apos perda de pacotes (o proximo keyframe reinicia a decodificacao).</summary>
    public void Flush() => ffmpeg.avcodec_flush_buffers(_ctx);

    private static string Err(int code)
    {
        var buf = stackalloc byte[256];
        ffmpeg.av_strerror(code, buf, 256);
        return Marshal.PtrToStringAnsi((IntPtr)buf) ?? code.ToString();
    }

    public void Dispose()
    {
        if (_ctx == null) return;
        var pkt = _pkt; ffmpeg.av_packet_free(&pkt); _pkt = null;
        var f = _frame; ffmpeg.av_frame_free(&f); _frame = null;
        var sf = _swFrame; ffmpeg.av_frame_free(&sf); _swFrame = null;
        var c = _ctx; ffmpeg.avcodec_free_context(&c); _ctx = null;
        if (_hwDevice != null) { var h = _hwDevice; ffmpeg.av_buffer_unref(&h); _hwDevice = null; }
        if (_sws != null) { ffmpeg.sws_freeContext(_sws); _sws = null; }
    }
}
