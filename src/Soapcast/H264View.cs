using Android.Content;
using Android.Graphics;
using Android.Media;
using Android.Views;
using Stream = System.IO.Stream;

using Soapcast.Remote;

namespace Soapcast.App;

/// <summary>Shows a raw H.264 (Annex B) stream with Android's hardware decoder, one NAL unit per input buffer, for
/// the lowest latency. A changed SPS (a restarted capture at another size) reconfigures the decoder.</summary>
internal sealed class H264View : TextureView, TextureView.ISurfaceTextureListener
{
    Surface? surface;
    CancellationTokenSource? run;
    readonly TaskCompletionSource<Surface> ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public H264View(Context c) : base(c) { SurfaceTextureListener = this; }

    public event Action<string>? Failed;

    public void Play(Stream h264, int width, int height)
    {
        Stop();
        run = new CancellationTokenSource();
        var token = run.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Decode(h264, width, height, await ready.Task, token);
                if (!token.IsCancellationRequested) Failed?.Invoke("the TV ended the capture (is its screen on?)");
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                Soapcast.Log.W($"screen decode: {e.Message}");
                Failed?.Invoke(e.Message);
            }
            catch (OperationCanceledException) { }
            finally { await h264.DisposeAsync(); }
        });
    }

    public void Stop()
    {
        run?.Cancel();
        run = null;
    }

    /// <summary>A TV screen that isn't changing sends nothing, so a unit is also handed to the decoder (and its
    /// picture shown) once no data has come for a moment, instead of waiting for the next frame.</summary>
    static async Task Decode(Stream input, int width, int height, Surface target, CancellationToken ct)
    {
        MediaCodec? codec = null;
        byte[]? sps = null, pps = null;
        long pts = 0;
        var info = new MediaCodec.BufferInfo();
        var splitter = new AnnexB();
        var buf = new byte[1 << 16];

        void Feed(byte[] nal)
        {
            int type = nal[StartCodeLength(nal)] & 0x1f;
            if (type == 7)
            {
                if (sps is not null && nal.AsSpan().SequenceEqual(sps)) return;
                sps = nal;
                codec?.Stop();
                codec?.Release();
                codec = null;
                return;
            }
            if (type == 8) { pps = nal; return; }
            if (sps is null || pps is null) return;
            if (codec is null)
            {
                var format = MediaFormat.CreateVideoFormat("video/avc", width, height);
                format.SetByteBuffer("csd-0", Java.Nio.ByteBuffer.Wrap(sps));
                format.SetByteBuffer("csd-1", Java.Nio.ByteBuffer.Wrap(pps));
                if (OperatingSystem.IsAndroidVersionAtLeast(30)) format.SetInteger(MediaFormat.KeyLowLatency, 1);
                codec = MediaCodec.CreateDecoderByType("video/avc");
                codec.Configure(format, target, null, MediaCodecConfigFlags.None);
                codec.Start();
            }
            var inIndex = codec.DequeueInputBuffer(100_000);
            if (inIndex < 0) return;
            var b = codec.GetInputBuffer(inIndex)!;
            b.Clear();
            b.Put(nal);
            codec.QueueInputBuffer(inIndex, 0, nal.Length, pts += 16_666, 0);
        }

        void Drain(long timeoutUs)
        {
            if (codec is null) return;
            int outIndex;
            while ((outIndex = codec.DequeueOutputBuffer(info, timeoutUs)) >= 0)
            {
                codec.ReleaseOutputBuffer(outIndex, true);
                timeoutUs = 0;
            }
        }

        try
        {
            var read = input.ReadAsync(buf, ct).AsTask();
            while (true)
            {
                if (await Task.WhenAny(read, Task.Delay(150, ct)) != read)
                {
                    // Quiet: show what has arrived.
                    if (splitter.Flush() is { } last) Feed(last);
                    Drain(20_000);
                    continue;
                }
                int n = await read;
                if (n == 0) break;
                foreach (var nal in splitter.Push(buf.AsSpan(0, n))) Feed(nal);
                Drain(0);
                read = input.ReadAsync(buf, ct).AsTask();
            }
        }
        finally
        {
            try { codec?.Stop(); } catch (Java.Lang.IllegalStateException) { }
            codec?.Release();
        }
    }

    static int StartCodeLength(byte[] nal) => nal.Length > 3 && nal[2] == 0 ? 4 : 3;

    public void OnSurfaceTextureAvailable(SurfaceTexture st, int width, int height)
    {
        surface = new Surface(st);
        ready.TrySetResult(surface);
    }

    public bool OnSurfaceTextureDestroyed(SurfaceTexture st)
    {
        Stop();
        surface?.Release();
        return true;
    }

    public void OnSurfaceTextureSizeChanged(SurfaceTexture st, int width, int height) { }
    public void OnSurfaceTextureUpdated(SurfaceTexture st) { }
}
