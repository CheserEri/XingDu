using System.Runtime.InteropServices;

namespace XingDu.Shared;

/// <summary>
/// P/Invoke surface for the self-written Windows native media engine (xingdu_media.dll):
/// DXGI Desktop Duplication capture, Media Foundation H.264/HEVC hardware encoding and decoding.
/// </summary>
public static unsafe class XingDuNativeMethods
{
    private const string MediaDll = "xingdu_media";

    // ---------------- Core / desktop config ----------------

    [DllImport(MediaDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int XingDu_set_tailscale_json([MarshalAs(UnmanagedType.LPUTF8Str)] string routes);

    [DllImport(MediaDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int XingDu_media_startup();

    [DllImport(MediaDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void XingDu_media_set_convert_mode(int mode);

    [DllImport(MediaDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int XingDu_media_get_convert_mode();

    // ---------------- Encoder (H.264 / HEVC via Media Foundation) ----------------

    [DllImport(MediaDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr XingDu_encoder_create(
        int width, int height, int fps, int bitrateBps, byte preferredCodec,
        out byte outActualCodec, out byte outIsHw);

    [DllImport(MediaDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void XingDu_encoder_destroy(IntPtr enc);

    [DllImport(MediaDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void XingDu_encoder_force_keyframe(IntPtr enc);

    [DllImport(MediaDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int XingDu_encoder_set_bitrate(IntPtr enc, int bitrateBps, int fps);

    [DllImport(MediaDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int XingDu_encoder_encode_bgra(
        IntPtr enc, byte* bgraData, int bgraStride, ulong timestampUs,
        byte* outBuf, int outBufCapacity, out byte outIsKeyframe);

    // ---------------- Decoder (H.264 / HEVC via Media Foundation) ----------------

    [DllImport(MediaDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr XingDu_decoder_create(byte codec);

    [DllImport(MediaDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void XingDu_decoder_destroy(IntPtr dec);

    [DllImport(MediaDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int XingDu_decoder_decode_annexb(
        IntPtr dec, byte* annexbData, int annexbLen, ulong timestampUs,
        byte* outBgra, int outBgraStride, int outCapacity,
        out int outWidth, out int outHeight);

    [DllImport(MediaDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int XingDu_decoder_copy_last_bgra(
        IntPtr dec, byte* outBgra, int outBgraStride, int outCapacity);

    [DllImport(MediaDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void XingDu_decoder_get_last_timing(
        IntPtr dec, out double mftMs, out double nv12CopyMs, out double convertMs,
        out int convertUsedAvx2, out int fullRange);

    [DllImport(MediaDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void XingDu_decoder_get_last_hw_info(
        IntPtr dec, out int usedHw, out double hwDecodeMs, out double hwReadbackMs,
        byte* fallbackReason, int reasonCapacity);

    [DllImport(MediaDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void XingDu_decoder_set_hw_mode(IntPtr dec, int mode);

    // ---------------- Capture ----------------

    [DllImport(MediaDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int XingDu_capture_hwnd_bgra(
        IntPtr hwnd, int dstWidth, int dstHeight, byte* outBgra, int outStride,
        out ulong outFrameHash);

    [DllImport(MediaDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr XingDu_dxgi_capturer_create(out int outScreenW, out int outScreenH);

    [DllImport(MediaDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void XingDu_dxgi_capturer_destroy(IntPtr cap);

    [DllImport(MediaDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int XingDu_dxgi_capturer_grab_bgra(
        IntPtr cap, int dstWidth, int dstHeight, byte* outBgra, int outStride,
        out ulong outFrameHash);

    // ---------------- Input desktop ----------------

    [DllImport(MediaDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int XingDu_sync_thread_to_input_desktop(byte* outNameUtf8, int nameCap);

    [DllImport(MediaDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int XingDu_get_input_desktop_state(byte* outNameUtf8, int nameCap);


    // ---------------- D3D11 DXVA decoder + D3DImage presenter ----------------

    [DllImport(MediaDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int XingDu_decoder_is_d3d(IntPtr dec);

    [DllImport(MediaDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int XingDu_decoder_is_ready(IntPtr dec);

    [DllImport(MediaDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int XingDu_decoder_decode_d3d(
        IntPtr dec, byte* annexbData, int annexbLen, ulong timestampUs,
        out int outWidth, out int outHeight);

    [DllImport(MediaDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr XingDu_d3d_presenter_create();

    [DllImport(MediaDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void XingDu_d3d_presenter_destroy(IntPtr presenter);

    [DllImport(MediaDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int XingDu_d3d_presenter_present(
        IntPtr dec, IntPtr presenter, out IntPtr d3d9Surface, out int surfaceChanged,
        out int outWidth, out int outHeight);

    // ---------------- Audio (phase 1 stubs) ----------------

    [DllImport(MediaDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr XingDu_aac_encoder_create(int sampleRate, int channels, int bitrateBps);

    [DllImport(MediaDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void XingDu_aac_encoder_destroy(IntPtr enc);

    [DllImport(MediaDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int XingDu_aac_encoder_encode_pcm16(
        IntPtr enc, short* pcmSamples, int frameCount, ulong timestampUs,
        byte* outAac, int outCapacity);

    [DllImport(MediaDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr XingDu_aac_decoder_create(int sampleRate, int channels);

    [DllImport(MediaDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void XingDu_aac_decoder_destroy(IntPtr dec);

    [DllImport(MediaDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int XingDu_aac_decoder_decode_pcm16(
        IntPtr dec, byte* aacData, int aacLen, ulong timestampUs, short* outPcm16, int maxSamples);

    [DllImport(MediaDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr XingDu_wasapi_loopback_create(byte muteHostSpeakers);

    [DllImport(MediaDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void XingDu_wasapi_loopback_set_mute_host(IntPtr cap, byte muteHostSpeakers);

    [DllImport(MediaDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int XingDu_wasapi_loopback_read_pcm16(IntPtr cap, short* outPcm16, int maxFrames);

    [DllImport(MediaDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void XingDu_wasapi_loopback_destroy(IntPtr cap);

    [DllImport(MediaDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr XingDu_waveout_create(int sampleRate, int channels);

    [DllImport(MediaDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int XingDu_waveout_submit_pcm16(IntPtr player, short* pcmSamples, int sampleCount);

    [DllImport(MediaDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void XingDu_waveout_reset(IntPtr player);

    [DllImport(MediaDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void XingDu_waveout_destroy(IntPtr player);
}
